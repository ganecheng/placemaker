// Placemaker — City mode: build progress model (GPL-3.0).
//
// Pure state machine over one CityJob: the units are chunks (superblocks) built one at a time;
// tasks (road items, zone cells, utility buildings) are the category counters. The game layer
// feeds events; the UI only sees a snapshot built by CityUi.
//
// Invariants (unit-tested):
//   * Total == Done + Failed + Remaining, always; Total is fixed when the job is created.
//   * Done, Failed and item counters never go down; Percent only goes up and ends at 1.0.
//   * A failed chunk is counted once (Failed) and is never also Done.
//   * Category items: Skipped == Planned - Built (left out by the game or lost in a failed chunk).

using System;
using System.Collections.Generic;

namespace Placemaker.Core.City
{
    public enum CityJobStage
    {
        Idle = 0,
        Building = 1,
        Done = 2,
        Cancelled = 3,
        Failed = 4,
    }

    public enum CityChunkPhase
    {
        Waiting = 0,
        Building = 1,
        Done = 2,
        Failed = 3,
        Cancelled = 4,
    }

    /// <summary>Planned / built / skipped item counts for one category ("roads" in V2).</summary>
    public sealed class CityCategoryCount
    {
        public string Id = "";
        public int Planned;
        public int Built;
        public int Skipped => Math.Max(0, Planned - Built);
    }

    /// <summary>One chunk's live phase and, once finished, its result (for the panel's chunk list).</summary>
    public sealed class CityChunkResult
    {
        public int Index;
        public string Id = "";
        public CityChunkPhase Phase = CityChunkPhase.Waiting;
        public int ItemsPlanned;
        public int ItemsBuilt;
        public int ZoneCellsPlanned;
        public int ZoneCellsBuilt;
        public int WaterItemsPlanned;
        public int WaterItemsBuilt;
        public int PowerItemsPlanned;
        public int PowerItemsBuilt;
        public int ServiceItemsPlanned;
        public int ServiceItemsBuilt;
        public int AmenityItemsPlanned;
        public int AmenityItemsBuilt;
        public int ExternalItemsPlanned;
        public int ExternalItemsBuilt;
        public int GroupId;
        public string ErrorKey = "";
        public object[] ErrorArgs;
        public double Seconds;
    }

    public sealed class CityProgress
    {
        private readonly CityJob _job;
        private readonly List<CityChunkResult> _chunks = new List<CityChunkResult>();
        private readonly List<CityCategoryCount> _categories = new List<CityCategoryCount>();
        private readonly List<CityChunkResult> _failures = new List<CityChunkResult>();

        public CityJob Job => _job;
        public CityJobStage Stage { get; private set; } = CityJobStage.Idle;
        public int Total => _job.Total;

        public int Done { get; private set; }
        public int Failed { get; private set; }
        public int Remaining => Math.Max(0, Total - Done - Failed);

        /// <summary>0..1 over finished chunks (done + failed): monotonic, 1.0 when every chunk is processed.</summary>
        public double Percent => Total <= 0 ? 1.0 : Math.Min(1.0, (Done + Failed) / (double)Total);

        public int CurrentIndex { get; private set; } = -1;
        /// <summary>0..1 inside the current chunk as reported by the build service.</summary>
        public double CurrentFraction { get; private set; }
        public string CurrentId => CurrentIndex >= 0 && CurrentIndex < _chunks.Count ? _chunks[CurrentIndex].Id : "";

        public double ElapsedSeconds { get; private set; }
        public double BuildElapsedSeconds { get; private set; }

        /// <summary>Estimated seconds left from the average time per finished chunk; null until one finished.</summary>
        public double? EtaSeconds
        {
            get
            {
                if (Stage != CityJobStage.Building) return null;
                int resolved = Done + Failed;
                if (resolved <= 0) return null;
                if (Remaining <= 0) return 0.0;
                return BuildElapsedSeconds / resolved * Remaining;
            }
        }

        public string MessageKey { get; private set; } = "";
        public object[] MessageArgs { get; private set; }

        public IReadOnlyList<CityChunkResult> Chunks => _chunks;
        public IReadOnlyList<CityCategoryCount> Categories => _categories;
        /// <summary>(V6) Failed chunks in failure order (single-chunk failures are isolated; the job continues).</summary>
        public IReadOnlyList<CityChunkResult> Failures => _failures;

        public bool Active => Stage == CityJobStage.Building;
        public bool Finished => Stage == CityJobStage.Done || Stage == CityJobStage.Cancelled || Stage == CityJobStage.Failed;

        public CityProgress(CityJob job)
        {
            _job = job ?? throw new ArgumentNullException(nameof(job));
            foreach (var c in job.Chunks)
                _chunks.Add(new CityChunkResult
                {
                    Index = c.Index, Id = c.Id ?? "", ItemsPlanned = Math.Max(0, c.ItemsPlanned),
                    ZoneCellsPlanned = Math.Max(0, c.ZoneCellsPlanned),
                    WaterItemsPlanned = Math.Max(0, c.WaterItemsPlanned),
                    PowerItemsPlanned = Math.Max(0, c.PowerItemsPlanned),
                    ServiceItemsPlanned = Math.Max(0, c.ServiceItemsPlanned),
                    AmenityItemsPlanned = Math.Max(0, c.AmenityItemsPlanned),
                    ExternalItemsPlanned = Math.Max(0, c.ExternalItemsPlanned),
                });
            _categories.Add(new CityCategoryCount { Id = CityJob.RoadsCategoryId, Planned = job.TotalRoadItems });
            if (job.TotalZoneCells > 0)
                _categories.Add(new CityCategoryCount { Id = CityJob.ZonesCategoryId, Planned = job.TotalZoneCells });
            if (job.TotalWaterItems > 0)
                _categories.Add(new CityCategoryCount { Id = CityJob.WaterCategoryId, Planned = job.TotalWaterItems });
            if (job.TotalPowerItems > 0)
                _categories.Add(new CityCategoryCount { Id = CityJob.PowerCategoryId, Planned = job.TotalPowerItems });
            if (job.TotalServiceItems > 0)
                _categories.Add(new CityCategoryCount { Id = CityJob.ServicesCategoryId, Planned = job.TotalServiceItems });
            if (job.TotalAmenityItems > 0)
                _categories.Add(new CityCategoryCount { Id = CityJob.AmenitiesCategoryId, Planned = job.TotalAmenityItems });
            if (job.TotalExternalItems > 0)
                _categories.Add(new CityCategoryCount { Id = CityJob.ExternalCategoryId, Planned = job.TotalExternalItems });
        }

        public CityCategoryCount Category(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < _categories.Count; i++) if (_categories[i].Id == id) return _categories[i];
            return null;
        }

        private bool Bad(int index) => index < 0 || index >= _chunks.Count;

        // ───────────── transitions ─────────────

        public void BeginBuild()
        {
            if (Stage != CityJobStage.Idle) return;
            Stage = CityJobStage.Building;
            ElapsedSeconds = 0;
            BuildElapsedSeconds = 0;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        public void Tick(double seconds)
        {
            if (!Active || !(seconds > 0)) return;
            ElapsedSeconds += seconds;
            BuildElapsedSeconds += seconds;
        }

        public void BeginChunk(int index)
        {
            if (Finished || Bad(index)) return;
            if (Stage == CityJobStage.Idle) Stage = CityJobStage.Building;
            if (Stage != CityJobStage.Building) return;
            var c = _chunks[index];
            if (c.Phase != CityChunkPhase.Waiting) return;
            CurrentIndex = index;
            CurrentFraction = 0;
            c.Phase = CityChunkPhase.Building;
        }

        public void UpdateChunkFraction(double fraction)
        {
            if (Stage != CityJobStage.Building || CurrentIndex < 0) return;
            CurrentFraction = Math.Max(0, Math.Min(1, fraction));
        }

        public void ChunkDone(int index, int groupId, int itemsBuilt, int zoneCellsBuilt, int waterBuilt, int powerBuilt, double seconds) =>
            ChunkDone(index, groupId, itemsBuilt, zoneCellsBuilt, waterBuilt, powerBuilt, 0, 0, seconds);

        /// <summary>(V5) Adds the service buildings and amenity blocks completed inside the chunk.</summary>
        public void ChunkDone(int index, int groupId, int itemsBuilt, int zoneCellsBuilt, int waterBuilt, int powerBuilt,
            int servicesBuilt, int amenitiesBuilt, double seconds) =>
            ChunkDone(index, groupId, itemsBuilt, zoneCellsBuilt, waterBuilt, powerBuilt, servicesBuilt, amenitiesBuilt, 0, seconds);

        /// <summary>(V8) Adds the outside-link items completed inside the synthetic external chunk.</summary>
        public void ChunkDone(int index, int groupId, int itemsBuilt, int zoneCellsBuilt, int waterBuilt, int powerBuilt,
            int servicesBuilt, int amenitiesBuilt, int externalBuilt, double seconds)
        {
            if (Finished || Bad(index)) return;
            var c = _chunks[index];
            if (c.Phase == CityChunkPhase.Done || c.Phase == CityChunkPhase.Failed || c.Phase == CityChunkPhase.Cancelled) return;
            c.Phase = CityChunkPhase.Done;
            c.GroupId = groupId;
            c.ItemsBuilt = Math.Max(0, Math.Min(c.ItemsPlanned, itemsBuilt));
            c.ZoneCellsBuilt = Math.Max(0, Math.Min(c.ZoneCellsPlanned, zoneCellsBuilt));
            c.WaterItemsBuilt = Math.Max(0, Math.Min(c.WaterItemsPlanned, waterBuilt));
            c.PowerItemsBuilt = Math.Max(0, Math.Min(c.PowerItemsPlanned, powerBuilt));
            c.ServiceItemsBuilt = Math.Max(0, Math.Min(c.ServiceItemsPlanned, servicesBuilt));
            c.AmenityItemsBuilt = Math.Max(0, Math.Min(c.AmenityItemsPlanned, amenitiesBuilt));
            c.ExternalItemsBuilt = Math.Max(0, Math.Min(c.ExternalItemsPlanned, externalBuilt));
            c.Seconds = Math.Max(0, seconds);
            Done++;
            var roads = Category(CityJob.RoadsCategoryId);
            if (roads != null) roads.Built += c.ItemsBuilt;
            var zones = Category(CityJob.ZonesCategoryId);
            if (zones != null) zones.Built += c.ZoneCellsBuilt;
            var water = Category(CityJob.WaterCategoryId);
            if (water != null) water.Built += c.WaterItemsBuilt;
            var power = Category(CityJob.PowerCategoryId);
            if (power != null) power.Built += c.PowerItemsBuilt;
            var services = Category(CityJob.ServicesCategoryId);
            if (services != null) services.Built += c.ServiceItemsBuilt;
            var amenities = Category(CityJob.AmenitiesCategoryId);
            if (amenities != null) amenities.Built += c.AmenityItemsBuilt;
            var external = Category(CityJob.ExternalCategoryId);
            if (external != null) external.Built += c.ExternalItemsBuilt;
            if (CurrentIndex == index) { CurrentIndex = -1; CurrentFraction = 0; }
        }

        public void ChunkFailed(int index, string errorKey, object[] errorArgs, double seconds)
        {
            if (Finished || Bad(index)) return;
            var c = _chunks[index];
            if (c.Phase == CityChunkPhase.Done || c.Phase == CityChunkPhase.Failed || c.Phase == CityChunkPhase.Cancelled) return;
            c.Phase = CityChunkPhase.Failed;
            c.ErrorKey = errorKey ?? "";
            c.ErrorArgs = errorArgs;
            c.Seconds = Math.Max(0, seconds);
            Failed++;
            _failures.Add(c);
            if (CurrentIndex == index) { CurrentIndex = -1; CurrentFraction = 0; }
        }

        /// <summary>Cancelled while a chunk is being built: that chunk is marked cancelled (not failed).</summary>
        public void CancelCurrent()
        {
            if (Finished) return;
            if (CurrentIndex >= 0 && CurrentIndex < _chunks.Count)
            {
                var c = _chunks[CurrentIndex];
                if (c.Phase == CityChunkPhase.Building) c.Phase = CityChunkPhase.Cancelled;
            }
            Stage = CityJobStage.Cancelled;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        /// <summary>All chunks processed: Done (even with failed chunks), or Failed when every chunk failed.</summary>
        public void Finish()
        {
            if (Finished) return;
            Stage = Done == 0 && Failed > 0 ? CityJobStage.Failed : CityJobStage.Done;
            if (Stage == CityJobStage.Failed) MessageKey = "Placemaker.City.Error.AllFailed";
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        /// <summary>The job could not run at all (build service missing, nothing planned, ...).</summary>
        public void Abort(string key, params object[] args)
        {
            if (Finished) return;
            Stage = CityJobStage.Failed;
            MessageKey = key ?? "";
            MessageArgs = args;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }
    }
}
