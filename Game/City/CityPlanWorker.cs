// Placemaker — City mode: background city planning (GPL-3.0).
//
// Runs Core/City/CityLayout.Plan + CityChunkPlans.Build on a worker thread with a progress
// fraction (0..1) and cancellation. Latest request wins: Start cancels the previous one and
// stamps a request id; an outcome whose id no longer matches is discarded by the director.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Placemaker.Core.City;

namespace Placemaker.Game.City
{
    public sealed class CityPlanWorker : IDisposable
    {
        public sealed class Outcome
        {
            public int Id;
            public CityScope Scope;
            public CitySite Site;
            public CityLayout Layout;
            public List<CityChunkPlan> Chunks;
            public double Ms;
            public string FailureKey = "";
            public string FailureDetail = "";
            public bool Cancelled;
        }

        private CancellationTokenSource _cts;
        private Task<Outcome> _task;
        private volatile float _progress;
        private int _currentId;
        private int _startedId;

        /// <summary>0..1 of the running request (layout 0–0.8, chunk plans 0.8–1).</summary>
        public float Progress => _progress;
        public bool Running => _task != null && !_task.IsCompleted;
        public int CurrentId => _currentId;

        public void Start(int id, CityScope scope, CitySite site, CityLayoutSettings settings)
        {
            try { _cts?.Cancel(); } catch (Exception) { }
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var sw = Stopwatch.StartNew();
            _startedId = id;
            _currentId = id;
            _progress = 0f;
            _task = Task.Run(() =>
            {
                try
                {
                    var layout = CityLayout.Plan(site, scope, settings, token, p =>
                    {
                        if (_startedId == id) _progress = (float)(p * 0.8);
                    });
                    token.ThrowIfCancellationRequested();
                    var chunks = CityChunkPlans.Build(layout, token, p =>
                    {
                        if (_startedId == id) _progress = (float)(0.8 + 0.2 * p);
                    }, lazy: true);
                    if (_startedId == id) _progress = 1f;
                    sw.Stop();
                    return new Outcome { Id = id, Scope = scope, Site = site, Layout = layout, Chunks = chunks, Ms = sw.Elapsed.TotalMilliseconds };
                }
                catch (OperationCanceledException)
                {
                    return new Outcome { Id = id, Cancelled = true };
                }
                catch (Exception e)
                {
                    sw.Stop();
                    return new Outcome { Id = id, FailureKey = "Placemaker.City.Error.PlanFailed", FailureDetail = e.GetType().Name + ": " + e.Message, Ms = sw.Elapsed.TotalMilliseconds };
                }
            });
        }

        /// <summary>Finished outcome if any (main thread); the director checks the request id.</summary>
        public Outcome TryTake()
        {
            var t = _task;
            if (t == null || !t.IsCompleted) return null;
            _task = null;
            try { return t.Result; }
            catch (Exception) { return null; }
        }

        public void Cancel()
        {
            try { _cts?.Cancel(); } catch (Exception) { }
        }

        public void Dispose()
        {
            Cancel();
            _task = null;
        }
    }
}
