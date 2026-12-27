// Placemaker — whole-city build progress: ordered game-element stages (GPL-3.0).
//
// Pure state machine. The designer plans the city, the game layer feeds events while it adds
// one element after another (roads, water, sewage, power, zoning, education, healthcare, fire,
// police, garbage, deathcare, parks). The UI only sees a snapshot built by CityUi.
//
// Invariants (unit-tested):
//   * Total == sum(Planned), Done == sum(Built), Failed == sum(Failed), Skipped == sum(Skipped).
//   * Remaining == max(0, Total - Done - Failed - Skipped) during the whole run.
//   * Done / Failed / Skipped never go down; Percent is monotonic and reaches 1 when every unit is processed.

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

    public enum CityStageStatus
    {
        Pending = 0,
        Running = 1,
        Done = 2,
        Failed = 3,
        Skipped = 4,
        Cancelled = 5,
    }

    public sealed class CityBuildStage
    {
        /// <summary>Element id: roads, water, sewage, power, zoning, education, healthcare, fire, police, garbage, deathcare, parks.</summary>
        public string Id = "";
        public int Planned;
        public int Built;
        public int Failed;
        public int Skipped;
        public CityStageStatus Status = CityStageStatus.Pending;
        public double Seconds;
        public string ErrorKey = "";
        public object[] ErrorArgs;

        public int Remaining => Math.Max(0, Planned - Built - Failed - Skipped);
    }

    public static class CityBuildOrder
    {
        public static readonly string[] StageIds =
        {
            "roads", "water", "sewage", "power", "zoning",
            "education", "healthcare", "fire", "police", "garbage", "deathcare", "parks",
            "transit", "telecom", "landmarks",
        };
    }

    public sealed class CityProgress
    {
        private readonly List<CityBuildStage> _stages = new List<CityBuildStage>();

        public CityJobStage Stage { get; private set; } = CityJobStage.Idle;
        public IReadOnlyList<CityBuildStage> Stages => _stages;
        public int Total { get; private set; }
        public int Done { get; private set; }
        public int Failed { get; private set; }
        public int Skipped { get; private set; }
        public int Remaining => Math.Max(0, Total - Done - Failed - Skipped);

        /// <summary>0..1 over processed units (built + failed + skipped): monotonic; 1.0 when finished.</summary>
        public double Percent => Total <= 0 ? (Stage == CityJobStage.Building || Stage == CityJobStage.Idle ? 0.0 : 1.0)
            : Math.Min(1.0, (Done + Failed + Skipped) / (double)Total);

        public int CurrentIndex { get; private set; } = -1;
        public double CurrentFraction { get; private set; }
        public string CurrentId => CurrentIndex >= 0 && CurrentIndex < _stages.Count ? _stages[CurrentIndex].Id : "";

        public double ElapsedSeconds { get; private set; }
        public double BuildElapsedSeconds { get; private set; }

        public double? EtaSeconds
        {
            get
            {
                if (Stage != CityJobStage.Building) return null;
                // Units differ by kind (a road piece takes ~6 ms, a zone cell ~0.5 ms, a facility spawn ~0.3 s),
                // so a flat unit rate is wildly wrong right after roads; weight each element instead.
                double seconds = 0;
                for (int i = 0; i < _stages.Count; i++)
                {
                    var s = _stages[i];
                    int left = s.Remaining;
                    if (left <= 0) continue;
                    switch (s.Id)
                    {
                        case "roads": seconds += left * 0.006; break;
                        case "zoning": seconds += left * 0.00055; break;
                        default: seconds += 0.35 + left * 0.08; break;
                    }
                }
                return seconds;
            }
        }

        public string Outcome => Stage == CityJobStage.Done ? "done" : Stage == CityJobStage.Cancelled ? "cancelled"
            : Stage == CityJobStage.Failed ? "failed" : "";
        public string MessageKey { get; private set; } = "";
        public object[] MessageArgs { get; private set; }

        public bool Active => Stage == CityJobStage.Building;
        public bool Finished => Stage == CityJobStage.Done || Stage == CityJobStage.Cancelled || Stage == CityJobStage.Failed;

        /// <summary>Creates the ordered stage list from planned counts (one per element id above).</summary>
        public CityProgress(IReadOnlyDictionary<string, int> planned)
        {
            foreach (var id in CityBuildOrder.StageIds)
            {
                int p = 0;
                if (planned != null) planned.TryGetValue(id, out p);
                p = Math.Max(0, p);
                _stages.Add(new CityBuildStage
                {
                    Id = id,
                    Planned = p,
                    Status = p == 0 ? CityStageStatus.Skipped : CityStageStatus.Pending,
                });
                Total += p;
            }
        }

        public CityBuildStage StageOf(string id)
        {
            for (int i = 0; i < _stages.Count; i++) if (_stages[i].Id == id) return _stages[i];
            return null;
        }

        public int IndexOf(string id)
        {
            for (int i = 0; i < _stages.Count; i++) if (_stages[i].Id == id) return i;
            return -1;
        }

        private bool Bad(int index) => index < 0 || index >= _stages.Count;

        // ───────────── transitions ─────────────

        public void BeginBuild()
        {
            if (Stage != CityJobStage.Idle) return;
            Stage = CityJobStage.Building;
            ElapsedSeconds = 0;
            BuildElapsedSeconds = 0;
            CurrentIndex = -1;
            CurrentFraction = 0;
            for (int i = 0; i < _stages.Count; i++)
            {
                var s = _stages[i];
                if (s.Planned > 0 && s.Status == CityStageStatus.Pending) { CurrentIndex = i; break; }
            }
            if (!Bad(CurrentIndex)) _stages[CurrentIndex].Status = CityStageStatus.Running;
        }

        public void Tick(double seconds)
        {
            if (!Active || !(seconds > 0)) return;
            ElapsedSeconds += seconds;
            BuildElapsedSeconds += seconds;
            if (!Bad(CurrentIndex)) _stages[CurrentIndex].Seconds += seconds;
        }

        public void BeginStage(int index)
        {
            if (Finished || Bad(index)) return;
            if (Stage == CityJobStage.Idle) Stage = CityJobStage.Building;
            if (Stage != CityJobStage.Building) return;
            var s = _stages[index];
            if (s.Planned <= 0 || s.Status == CityStageStatus.Done || s.Status == CityStageStatus.Skipped) return;
            CurrentIndex = index;
            CurrentFraction = 0;
            s.Status = CityStageStatus.Running;
        }

        public void UpdateFraction(double fraction)
        {
            if (Stage != CityJobStage.Building || CurrentIndex < 0) return;
            CurrentFraction = Math.Max(0, Math.Min(1, fraction));
        }

        /// <summary>Stage finished: counts built / failed / skipped units (clamped to the planned units) and advances.</summary>
        public void StageDone(int index, int built, int failed = 0, int skipped = 0)
        {
            if (Finished || Bad(index)) return;
            var s = _stages[index];
            if (s.Status == CityStageStatus.Done || s.Status == CityStageStatus.Skipped) return;
            int b = Math.Max(0, Math.Min(s.Planned, built));
            int f = Math.Max(0, Math.Min(s.Planned - b, failed));
            int k = Math.Max(0, Math.Min(s.Planned - b - f, skipped));
            s.Built = b;
            s.Failed = f;
            s.Skipped = k;
            s.Status = f > 0 && b == 0 ? CityStageStatus.Failed : k > 0 && b == 0 && f == 0 ? CityStageStatus.Skipped : CityStageStatus.Done;
            Done += b;
            Failed += f;
            Skipped += k;
            if (CurrentIndex == index) { CurrentIndex = -1; CurrentFraction = 0; }
            Advance();
        }

        public void StageFailed(int index, string errorKey, object[] errorArgs = null)
        {
            if (Finished || Bad(index)) return;
            var s = _stages[index];
            if (s.Status == CityStageStatus.Done || s.Status == CityStageStatus.Skipped) return;
            int left = s.Remaining;
            s.Failed = s.Planned - s.Built - s.Skipped;
            s.Status = CityStageStatus.Failed;
            s.ErrorKey = errorKey ?? "";
            s.ErrorArgs = errorArgs;
            Failed += left;
            if (CurrentIndex == index) { CurrentIndex = -1; CurrentFraction = 0; }
            Advance();
        }

        private void Advance()
        {
            if (Stage != CityJobStage.Building) return;
            CurrentIndex = -1;
            CurrentFraction = 0;
            for (int i = 0; i < _stages.Count; i++)
            {
                var s = _stages[i];
                if (s.Planned > 0 && s.Status == CityStageStatus.Pending)
                {
                    CurrentIndex = i;
                    s.Status = CityStageStatus.Running;
                    return;
                }
            }
        }

        /// <summary>All stages processed: Done (even with failed units), or Failed when every planned unit failed.</summary>
        public void Finish()
        {
            if (Finished) return;
            Stage = Total > 0 && Failed >= Total && Done == 0 ? CityJobStage.Failed : CityJobStage.Done;
            if (Stage == CityJobStage.Failed) MessageKey = "Placemaker.City.Error.AllFailed";
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        /// <summary>Cancelled by the player: the running stage is marked cancelled, processed units stay counted.</summary>
        public void Cancel()
        {
            if (Finished) return;
            if (!Bad(CurrentIndex))
            {
                var s = _stages[CurrentIndex];
                if (s.Status == CityStageStatus.Running) s.Status = CityStageStatus.Cancelled;
            }
            Stage = CityJobStage.Cancelled;
            CurrentIndex = -1;
            CurrentFraction = 0;
        }

        /// <summary>The build could not run at all (nothing planned, engine missing, ...).</summary>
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
