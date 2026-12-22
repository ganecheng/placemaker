// Placemaker — City mode: job progress model (GPL-3.0).
//
// Pure state machine over one CityJob: stages, the top-level numbers the panel shows (total,
// done, failed, remaining, percent), per-category item counters, per-block results, elapsed /
// ETA. The game layer feeds events; the UI only ever sees a snapshot built from this by CityUi.
//
// Invariants (unit-tested):
//   * Total == Done + Failed + Remaining, always; Total is fixed when the job is created.
//   * Done, Failed and Planned never go down; Percent only goes up and ends at 1.0.
//   * A failed block is counted once (Failed) and is never also Done; a block that failed while
//     planning never appears in the category totals (it planned no items).
//   * Category items: Skipped == Planned - Built (left out by the game or lost in a failed block).

using System;
using System.Collections.Generic;

namespace Placemaker.Core.City
{
    public enum CityJobStage
    {
        Idle = 0,
        Preparing = 1,
        Building = 2,
        Done = 3,
        Cancelled = 4,
        Failed = 5,
    }

    public enum CityBlockPhase
    {
        Waiting = 0,
        Planning = 1,
        Ready = 2,
        Building = 3,
        Done = 4,
        Failed = 5,
        Cancelled = 6,
    }

    /// <summary>Planned / built / skipped item counts for one category ("roads" in V1).</summary>
    public sealed class CityCategoryCount
    {
        public string Id = "";
        public int Planned;
        public int Built;
        public int Skipped => Math.Max(0, Planned - Built);
    }

    /// <summary>One block's live phase and, once finished, its result (for the panel's block list).</summary>
    public sealed class CityBlockResult
    {
        public int Index;
        public string Id = "";
        public CityBlockPhase Phase = CityBlockPhase.Waiting;
        public int ItemsPlanned;
        public int ItemsBuilt;
        public int GroupId;
        public string ErrorKey = "";
        public object[] ErrorArgs;
        public double Seconds;
    }

    public sealed class CityProgress
    {
        private readonly CityJob _job;
        private readonly List<CityBlockResult> _blocks = new List<CityBlockResult>();
        private readonly List<CityCategoryCount> _categories = new List<CityCategoryCount>();

        public CityJob Job => _job;
        public CityJobStage Stage { get; private set; } = CityJobStage.Idle;
        public int Total => _job.Total;

        public int Done { get; private set; }
        public int Failed { get; private set; }
        public int Remaining => Math.Max(0, Total - Done - Failed);

        /// <summary>Blocks whose planning step has finished (ready or failed) — the preparing-stage counter.</summary>
        public int PlannedCount { get; private set; }

        /// <summary>0..1 over finished blocks (done + failed): monotonic, 1.0 when every block is processed.</summary>
        public double Percent => Total <= 0 ? 1.0 : Math.Min(1.0, (Done + Failed) / (double)Total);

        public int CurrentIndex { get; private set; } = -1;
        /// <summary>0..1 inside the current block (planning or building) as reported by the game.</summary>
        public double CurrentFraction { get; private set; }
        public string CurrentId => CurrentIndex >= 0 && CurrentIndex < _blocks.Count ? _blocks[CurrentIndex].Id : "";

        public double ElapsedSeconds { get; private set; }
        /// <summary>Seconds spent in the building stage (the base of the ETA; planning time is excluded).</summary>
        public double BuildElapsedSeconds { get; private set; }

        /// <summary>Estimated seconds left from the average time per finished block; null until one block is finished.</summary>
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

        public IReadOnlyList<CityBlockResult> Blocks => _blocks;
        public IReadOnlyList<CityCategoryCount> Categories => _categories;

        public bool Active => Stage == CityJobStage.Preparing || Stage == CityJobStage.Building;
        public bool Finished => Stage == CityJobStage.Done || Stage == CityJobStage.Cancelled || Stage == CityJobStage.Failed;

        public CityProgress(CityJob job)
        {
            _job = job ?? throw new ArgumentNullException(nameof(job));
            foreach (var b in job.Blocks)
                _blocks.Add(new CityBlockResult { Index = b.Index, Id = b.Id ?? "" });
            foreach (var c in job.Categories)
                _categories.Add(new CityCategoryCount { Id = c });
        }

        public CityCategoryCount Category(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < _categories.Count; i++)
                if (_categories[i].Id == id) return _categories[i];
            return null;
        }

        private bool Bad(int index) => index < 0 || index >= _blocks.Count;

        // ───────────── transitions ─────────────

        public void Begin()
        {
            if (Stage != CityJobStage.Idle) return;
            Stage = CityJobStage.Preparing;
            ElapsedSeconds = 0;
            BuildElapsedSeconds = 0;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        public void Tick(double seconds)
        {
            if (!Active || !(seconds > 0)) return;
            ElapsedSeconds += seconds;
            if (Stage == CityJobStage.Building) BuildElapsedSeconds += seconds;
        }

        public void BeginPlan(int index)
        {
            if (Stage != CityJobStage.Preparing || Bad(index)) return;
            CurrentIndex = index;
            CurrentFraction = 0;
            if (_blocks[index].Phase == CityBlockPhase.Waiting) _blocks[index].Phase = CityBlockPhase.Planning;
        }

        public void UpdatePlanFraction(int index, double fraction)
        {
            if (Stage != CityJobStage.Preparing || Bad(index) || index != CurrentIndex) return;
            CurrentFraction = Math.Max(0, Math.Min(1, fraction));
        }

        public void PlanDone(int index, int items)
        {
            if (Stage != CityJobStage.Preparing || Bad(index)) return;
            if (_blocks[index].Phase != CityBlockPhase.Planning && _blocks[index].Phase != CityBlockPhase.Waiting) return;
            items = Math.Max(0, items);
            _blocks[index].Phase = CityBlockPhase.Ready;
            _blocks[index].ItemsPlanned = items;
            var cat = Category(_job.Blocks[index].CategoryId);
            if (cat != null) cat.Planned += items;
            PlannedCount++;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        public void PlanFailed(int index, string errorKey = "", object[] errorArgs = null)
        {
            if (Stage != CityJobStage.Preparing || Bad(index)) return;
            if (_blocks[index].Phase != CityBlockPhase.Planning && _blocks[index].Phase != CityBlockPhase.Waiting) return;
            _blocks[index].Phase = CityBlockPhase.Failed;
            _blocks[index].ErrorKey = errorKey ?? "";
            _blocks[index].ErrorArgs = errorArgs;
            Failed++;
            PlannedCount++;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        public void BeginBuild(int index)
        {
            if (Finished || Bad(index)) return;
            if (Stage == CityJobStage.Preparing) Stage = CityJobStage.Building;
            if (Stage != CityJobStage.Building) return;
            CurrentIndex = index;
            CurrentFraction = 0;
            if (_blocks[index].Phase == CityBlockPhase.Ready || _blocks[index].Phase == CityBlockPhase.Waiting)
                _blocks[index].Phase = CityBlockPhase.Building;
        }

        public void UpdateBuildFraction(double fraction)
        {
            if (Stage != CityJobStage.Building || CurrentIndex < 0) return;
            CurrentFraction = Math.Max(0, Math.Min(1, fraction));
        }

        public void BlockDone(int index, int groupId, int itemsBuilt, double seconds)
        {
            if (Finished || Bad(index)) return;
            var b = _blocks[index];
            if (b.Phase == CityBlockPhase.Done || b.Phase == CityBlockPhase.Failed || b.Phase == CityBlockPhase.Cancelled) return;
            b.Phase = CityBlockPhase.Done;
            b.GroupId = groupId;
            b.ItemsBuilt = Math.Max(0, Math.Min(b.ItemsPlanned, itemsBuilt));
            b.Seconds = Math.Max(0, seconds);
            Done++;
            var cat = Category(_job.Blocks[index].CategoryId);
            if (cat != null) cat.Built += b.ItemsBuilt;
            if (CurrentIndex == index) { CurrentIndex = -1; CurrentFraction = 0; }
        }

        public void BlockFailed(int index, string errorKey, object[] errorArgs, double seconds)
        {
            if (Finished || Bad(index)) return;
            var b = _blocks[index];
            if (b.Phase == CityBlockPhase.Done || b.Phase == CityBlockPhase.Failed || b.Phase == CityBlockPhase.Cancelled) return;
            b.Phase = CityBlockPhase.Failed;
            b.ErrorKey = errorKey ?? "";
            b.ErrorArgs = errorArgs;
            b.Seconds = Math.Max(0, seconds);
            Failed++;
            if (CurrentIndex == index) { CurrentIndex = -1; CurrentFraction = 0; }
        }

        /// <summary>Cancelled while a block is in planning or building: that block is marked cancelled (not failed).</summary>
        public void CancelCurrent()
        {
            if (Finished) return;
            if (CurrentIndex >= 0 && CurrentIndex < _blocks.Count)
            {
                var b = _blocks[CurrentIndex];
                if (b.Phase == CityBlockPhase.Planning || b.Phase == CityBlockPhase.Building)
                    b.Phase = CityBlockPhase.Cancelled;
            }
            Stage = CityJobStage.Cancelled;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        /// <summary>All blocks processed: Done (even with failed blocks), or Failed when every block failed.</summary>
        public void Finish()
        {
            if (Finished) return;
            Stage = Done == 0 && Failed > 0 ? CityJobStage.Failed : CityJobStage.Done;
            if (Stage == CityJobStage.Failed) MessageKey = "Placemaker.City.Error.AllFailed";
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        /// <summary>The job could not run at all (tools / catalog missing, no recipe, ...).</summary>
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
