using System.Collections.Generic;
using Placemaker.Core.City;
using Placemaker.Core.Tool;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class CityTests
    {
        private static CityJob Job() => CityJob.CreateDemo(CityScope.Tile(new float2(100f, -50f)));

        private static void AssertInvariant(CityProgress p)
        {
            Assert.Equal(p.Total, p.Done + p.Failed + p.Remaining);
            Assert.InRange(p.Percent, 0.0, 1.0);
            foreach (var c in p.Categories)
            {
                Assert.True(c.Built <= c.Planned);
                Assert.Equal(c.Planned - c.Built, c.Skipped);
            }
        }

        // ───────────── job / scope ─────────────

        [Fact]
        public void DemoJobSplitsTileIntoFourBlocksWithGap()
        {
            var scope = CityScope.Tile(new float2(100f, -50f));
            var job = CityJob.CreateDemo(scope);
            Assert.Equal(4, job.Total);
            Assert.Equal(new[] { "A", "B", "C", "D" }, new[] { job.Blocks[0].Id, job.Blocks[1].Id, job.Blocks[2].Id, job.Blocks[3].Id });
            Assert.Equal(new[] { "roads" }, job.Categories);
            var tile = scope.Bounds;
            for (int i = 0; i < job.Blocks.Count; i++)
            {
                var b = job.Blocks[i];
                Assert.Equal(i, b.Index);
                Assert.Equal("roads", b.RecipeId);
                Assert.Equal("roads", b.CategoryId);
                Assert.Equal(288f, b.Size.x, 3);
                Assert.Equal(b.Size.x, b.Size.y, 3);
                Assert.True(b.Min.x >= tile.Min.x - 1e-3f && b.Max.x <= tile.Max.x + 1e-3f);
                Assert.True(b.Min.y >= tile.Min.y - 1e-3f && b.Max.y <= tile.Max.y + 1e-3f);
            }
            // neighbours keep the 24 m gap (no shared border -> no overlapping perimeter roads)
            Assert.Equal(24f, job.Blocks[1].Min.x - job.Blocks[0].Max.x, 3);
            Assert.Equal(24f, job.Blocks[2].Min.y - job.Blocks[0].Max.y, 3);
            Assert.Equal(24f, job.Blocks[3].Min.x - job.Blocks[2].Max.x, 3);
            // centred on the scope centre
            Assert.Equal(scope.Center.x, (job.Blocks[0].Center.x + job.Blocks[3].Center.x) * 0.5f, 3);
            Assert.Equal(scope.Center.y, (job.Blocks[0].Center.y + job.Blocks[3].Center.y) * 0.5f, 3);
        }

        // ───────────── progress model ─────────────

        [Fact]
        public void ProgressTotalsStayConsistentAndMonotonic()
        {
            var p = new CityProgress(Job());
            Assert.Equal(CityJobStage.Idle, p.Stage);
            Assert.Equal(4, p.Total);
            Assert.Equal(4, p.Remaining);
            Assert.False(p.Active);
            AssertInvariant(p);

            p.Begin();
            Assert.Equal(CityJobStage.Preparing, p.Stage);
            Assert.True(p.Active);
            AssertInvariant(p);

            p.BeginPlan(0);
            p.PlanDone(0, 12);
            p.BeginPlan(1);
            p.PlanDone(1, 8);
            p.BeginPlan(2);
            p.PlanDone(2, 15);
            p.BeginPlan(3);
            p.PlanDone(3, 5);
            Assert.Equal(4, p.PlannedCount);
            Assert.Equal(40, p.Category("roads").Planned);
            Assert.Equal(0.0, p.Percent, 6);
            Assert.Equal(-1, p.CurrentIndex);
            AssertInvariant(p);

            double last = p.Percent;
            p.BeginBuild(0);
            Assert.Equal(CityJobStage.Building, p.Stage);
            p.UpdateBuildFraction(0.5);
            Assert.Equal(0.5, p.CurrentFraction, 3);
            p.BlockDone(0, 7, 10, 1.25);   // 2 items left out by the game
            Assert.Equal(1, p.Done);
            Assert.Equal(3, p.Remaining);
            Assert.Equal(0.25, p.Percent, 6);
            Assert.True(p.Percent >= last); last = p.Percent;
            Assert.Equal(7, p.Blocks[0].GroupId);
            Assert.Equal(10, p.Blocks[0].ItemsBuilt);
            Assert.Equal(CityBlockPhase.Done, p.Blocks[0].Phase);
            Assert.Equal(10, p.Category("roads").Built);
            Assert.Equal(30, p.Category("roads").Skipped);   // planned 40 - built 10 so far
            AssertInvariant(p);

            p.BeginBuild(1);
            p.BlockFailed(1, "Placemaker.Build.Failed", null, 0.4);
            Assert.Equal(1, p.Failed);
            Assert.Equal(2, p.Remaining);
            Assert.Equal(0.5, p.Percent, 6);
            Assert.True(p.Percent >= last); last = p.Percent;
            Assert.Equal(CityBlockPhase.Failed, p.Blocks[1].Phase);
            Assert.Equal("Placemaker.Build.Failed", p.Blocks[1].ErrorKey);
            Assert.Equal(30, p.Category("roads").Skipped);   // planned 40 - built 10 (block 1's 8, the 20 unbuilt, block 0's 2 left out)
            AssertInvariant(p);

            p.BeginBuild(2);
            p.BlockDone(2, 8, 15, 0.9);
            p.BeginBuild(3);
            p.BlockDone(3, 9, 5, 0.3);
            Assert.Equal(3, p.Done);
            Assert.Equal(1, p.Failed);
            Assert.Equal(0, p.Remaining);
            Assert.Equal(1.0, p.Percent, 6);
            Assert.True(p.Percent >= last);
            Assert.Equal(10, p.Category("roads").Skipped);   // 2 left out in A + 8 in the failed block B
            AssertInvariant(p);

            p.Finish();
            Assert.Equal(CityJobStage.Done, p.Stage);
            Assert.True(p.Finished);
            Assert.Equal(1.0, p.Percent, 6);
            AssertInvariant(p);
        }

        [Fact]
        public void PlanFailureCountsAsFailedOnceWithoutCategoryItems()
        {
            var p = new CityProgress(Job());
            p.Begin();
            p.BeginPlan(0);
            p.PlanFailed(0, "Placemaker.Issue.PlanFailed");
            Assert.Equal(1, p.Failed);
            Assert.Equal(3, p.Remaining);
            Assert.Equal(1, p.PlannedCount);
            Assert.Equal(0.25, p.Percent, 6);
            Assert.Equal(CityBlockPhase.Failed, p.Blocks[0].Phase);
            Assert.Equal(0, p.Category("roads").Planned);
            // a second event for the same block changes nothing
            p.PlanFailed(0, "other");
            p.BlockFailed(0, "other", null, 1.0);
            Assert.Equal(1, p.Failed);
            AssertInvariant(p);
        }

        [Fact]
        public void CancelMidBuildMarksBlockCancelledAndFreezesNumbers()
        {
            var p = new CityProgress(Job());
            p.Begin();
            for (int i = 0; i < 4; i++) { p.BeginPlan(i); p.PlanDone(i, 10); }
            p.BeginBuild(0);
            p.BlockDone(0, 3, 10, 1.0);
            p.BeginBuild(1);
            p.UpdateBuildFraction(0.6);
            p.CancelCurrent();
            Assert.Equal(CityJobStage.Cancelled, p.Stage);
            Assert.True(p.Finished);
            Assert.Equal(1, p.Done);
            Assert.Equal(0, p.Failed);
            Assert.Equal(3, p.Remaining);
            Assert.Equal(0.25, p.Percent, 6);
            Assert.Equal(CityBlockPhase.Cancelled, p.Blocks[1].Phase);
            Assert.Equal(CityBlockPhase.Ready, p.Blocks[2].Phase);
            Assert.Equal(-1, p.CurrentIndex);
            // late events after cancel are ignored
            p.BlockDone(1, 4, 10, 1.0);
            p.CancelCurrent();
            Assert.Equal(1, p.Done);
            Assert.Equal(CityJobStage.Cancelled, p.Stage);
            AssertInvariant(p);
        }

        [Fact]
        public void AllBlocksFailedEndsAsFailedWithMessage()
        {
            var p = new CityProgress(Job());
            p.Begin();
            for (int i = 0; i < 4; i++) { p.BeginPlan(i); p.PlanFailed(i, "Placemaker.Issue.PlanFailed"); }
            Assert.Equal(4, p.Failed);
            Assert.Equal(0, p.Remaining);
            Assert.Equal(1.0, p.Percent, 6);
            p.Finish();
            Assert.Equal(CityJobStage.Failed, p.Stage);
            Assert.Equal("Placemaker.City.Error.AllFailed", p.MessageKey);
            AssertInvariant(p);
        }

        [Fact]
        public void AbortEndsAsFailedWithReason()
        {
            var p = new CityProgress(Job());
            p.Begin();
            p.Abort("Placemaker.City.Error.NoRecipe", "roads");
            Assert.Equal(CityJobStage.Failed, p.Stage);
            Assert.Equal("Placemaker.City.Error.NoRecipe", p.MessageKey);
            Assert.Equal(new object[] { "roads" }, p.MessageArgs);
            p.Begin();
            Assert.Equal(CityJobStage.Failed, p.Stage);   // finished jobs never restart
        }

        [Fact]
        public void ElapsedCountsOnlyWhileActiveAndEtaUsesBuildTime()
        {
            var p = new CityProgress(Job());
            p.Tick(5.0);                        // idle: ignored
            Assert.Equal(0.0, p.ElapsedSeconds);
            p.Begin();
            p.Tick(2.0);                        // preparing
            Assert.Equal(2.0, p.ElapsedSeconds, 3);
            Assert.Equal(0.0, p.BuildElapsedSeconds, 3);
            Assert.Null(p.EtaSeconds);
            for (int i = 0; i < 4; i++) { p.BeginPlan(i); p.PlanDone(i, 10); }
            p.BeginBuild(0);
            p.Tick(4.0);
            Assert.Null(p.EtaSeconds);          // no finished block yet: no estimate
            p.BlockDone(0, 1, 10, 4.0);
            p.Tick(1.0);
            Assert.Equal(7.0, p.ElapsedSeconds, 3);
            Assert.Equal(5.0, p.BuildElapsedSeconds, 3);
            Assert.Equal(15.0, p.EtaSeconds.Value, 3);   // 5 s for 1 finished block × 3 remaining
            p.BeginBuild(1);
            p.BlockDone(1, 2, 10, 1.0);
            p.BeginBuild(2);
            p.BlockDone(2, 3, 10, 1.0);
            p.BeginBuild(3);
            p.BlockDone(3, 4, 10, 1.0);
            Assert.Equal(0.0, p.EtaSeconds.Value, 3);
            p.Finish();
            Assert.Null(p.EtaSeconds);
            p.Tick(3.0);                        // finished: ignored
            Assert.Equal(7.0, p.ElapsedSeconds, 3);
        }

        // ───────────── UI snapshot (contract.ts CityState) ─────────────

        [Fact]
        public void UiStateIsIdleBeforeAnyJob()
        {
            var j = CityUi.State(null, view: false, unlockAll: false, unlimitedMoney: false, unlockMapTiles: false, protocol: 24);
            Assert.Equal(24, j["protocol"].AsNumber());
            Assert.False(j["view"].AsBool());
            Assert.Equal("idle", j["stage"].AsString());
            Assert.Equal("tile", j["plan"]["kind"].AsString());
            Assert.Equal(600, j["plan"]["sizeM"].AsNumber());
            Assert.Equal(4, j["plan"]["blocks"].AsNumber());
            Assert.Equal(288, j["plan"]["blockSizeM"].AsNumber());
            Assert.Equal("roads", j["plan"]["recipeId"].AsString());
            Assert.False(j["plan"].Has("center"));
            Assert.Equal(0, j["total"].AsNumber());
            Assert.Equal(0, j["remaining"].AsNumber());
            Assert.Equal("roads", j["categories"].Items[0]["id"].AsString());
            Assert.Equal(0, j["blocks"].Count);
            Assert.False(j["sandbox"]["unlockAll"].AsBool());
            Assert.False(j.Has("current"));
            Assert.False(j.Has("etaSeconds"));
            Assert.False(j.Has("message"));
        }

        [Fact]
        public void UiStateRunningCarriesAllProgressFields()
        {
            var p = new CityProgress(Job());
            p.Begin();
            p.BeginPlan(0);
            p.PlanDone(0, 30);
            p.BeginPlan(1);
            p.PlanDone(1, 25);
            p.BeginBuild(0);
            p.UpdateBuildFraction(0.45);
            p.BlockDone(0, 12, 28, 1.5);
            p.BeginBuild(1);                    // current = block B (index 1)
            p.UpdateBuildFraction(0.4);
            p.Tick(3.25);

            var j = CityUi.State(p, view: true, unlockAll: true, unlimitedMoney: true, unlockMapTiles: true, protocol: 24);
            Assert.True(j["view"].AsBool());
            Assert.Equal("building", j["stage"].AsString());
            Assert.Equal("tile", j["plan"]["kind"].AsString());
            Assert.Equal(2, j["plan"]["center"].Count);
            Assert.Equal(100, j["plan"]["center"].Items[0].AsNumber());
            Assert.Equal(-50, j["plan"]["center"].Items[1].AsNumber());
            Assert.Equal(4, j["plan"]["blocks"].AsNumber());
            Assert.Equal(4, j["total"].AsNumber());
            Assert.Equal(1, j["done"].AsNumber());
            Assert.Equal(0, j["failed"].AsNumber());
            Assert.Equal(3, j["remaining"].AsNumber());
            Assert.Equal(25.0, j["percent"].AsNumber());
            Assert.Equal(2, j["planned"].AsNumber());
            Assert.Equal(1, j["current"]["index"].AsNumber());
            Assert.Equal("B", j["current"]["id"].AsString());
            Assert.Equal(0.4, j["current"]["progress"].AsNumber(), 3);
            Assert.Equal(3.3, j["elapsedSeconds"].AsNumber(), 3);
            Assert.Equal(9.8, j["etaSeconds"].AsNumber(), 3);   // 3.25 s for 1 finished block × 3 remaining = 9.75 -> 9.8
            var roads = j["categories"].Items[0];
            Assert.Equal("roads", roads["id"].AsString());
            Assert.Equal(55, roads["planned"].AsNumber());
            Assert.Equal(28, roads["built"].AsNumber());
            Assert.Equal(27, roads["skipped"].AsNumber());
            Assert.Equal(4, j["blocks"].Count);
            Assert.Equal("done", j["blocks"].Items[0]["phase"].AsString());
            Assert.Equal(12, j["blocks"].Items[0]["groupId"].AsNumber());
            Assert.Equal(1.5, j["blocks"].Items[0]["seconds"].AsNumber(), 3);
            Assert.Equal("building", j["blocks"].Items[1]["phase"].AsString());
            Assert.Equal("waiting", j["blocks"].Items[2]["phase"].AsString());
            Assert.True(j["sandbox"]["unlockAll"].AsBool());
            Assert.True(j["sandbox"]["unlimitedMoney"].AsBool());
            Assert.True(j["sandbox"]["unlockMapTiles"].AsBool());
            Assert.False(j.Has("message"));
        }

        [Fact]
        public void UiStateFinishedShowsFailuresAndMessages()
        {
            var p = new CityProgress(Job());
            p.Begin();
            p.BeginPlan(0); p.PlanFailed(0, "Placemaker.Issue.PlanFailed", new object[] { "Roads" });
            for (int i = 1; i < 4; i++) { p.BeginPlan(i); p.PlanDone(i, 10); }
            p.Finish();
            var j = CityUi.State(p, view: true, unlockAll: true, unlimitedMoney: true, unlockMapTiles: true, protocol: 24);
            Assert.Equal("failed", j["stage"].AsString());
            Assert.Equal("Placemaker.City.Error.AllFailed", j["message"]["key"].AsString());
            Assert.Equal("failed", j["blocks"].Items[0]["phase"].AsString());
            Assert.Equal("Placemaker.Issue.PlanFailed", j["blocks"].Items[0]["error"]["key"].AsString());
            Assert.Equal("Roads", j["blocks"].Items[0]["error"]["args"].Items[0].AsString());
            Assert.Equal(1, j["failed"].AsNumber());
            Assert.Equal(3, j["remaining"].AsNumber());
            Assert.False(j.Has("current"));
            Assert.False(j.Has("etaSeconds"));
        }
    }
}
