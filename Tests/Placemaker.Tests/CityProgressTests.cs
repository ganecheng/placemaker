using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Xunit;

namespace Placemaker.Tests
{
    public class CityProgressTests
    {
        private static Dictionary<string, int> Planned() => new Dictionary<string, int>
        {
            ["roads"] = 5, ["water"] = 2, ["sewage"] = 1, ["power"] = 2, ["zoning"] = 100,
            ["education"] = 3, ["healthcare"] = 2, ["fire"] = 1, ["police"] = 1,
            ["garbage"] = 1, ["deathcare"] = 1, ["parks"] = 4,
        };

        private static void AssertInvariant(CityProgress p)
        {
            Assert.Equal(p.Total, p.Done + p.Failed + p.Skipped + p.Remaining);
            int sumPlanned = p.Stages.Sum(s => s.Planned);
            Assert.Equal(sumPlanned, p.Total);
            Assert.Equal(p.Stages.Sum(s => s.Built), p.Done);
            Assert.Equal(p.Stages.Sum(s => s.Failed), p.Failed);
            Assert.Equal(p.Stages.Sum(s => s.Skipped), p.Skipped);
            Assert.True(p.Remaining >= 0);
            Assert.InRange(p.Percent, 0.0, 1.0);
        }

        [Fact]
        public void StagesExistInElementOrderAndZeroPlansAreSkipped()
        {
            var planned = new Dictionary<string, int> { ["roads"] = 3, ["zoning"] = 20 };
            var p = new CityProgress(planned);
            Assert.Equal(CityBuildOrder.StageIds, p.Stages.Select(s => s.Id).ToArray());
            Assert.Equal(15, p.Stages.Count);
            Assert.Equal(15, CityBuildOrder.StageIds.Length);
            Assert.Equal(23, p.Total);
            Assert.Equal(0, p.Done);
            Assert.Equal(23, p.Remaining);
            var water = p.StageOf("water");
            Assert.NotNull(water);
            Assert.Equal(CityStageStatus.Skipped, water.Status);
            Assert.Equal(CityStageStatus.Pending, p.StageOf("roads").Status);
            // unknown/negative plans are ignored
            var p2 = new CityProgress(new Dictionary<string, int> { ["roads"] = -5, ["nope"] = 9 });
            Assert.Equal(0, p2.Total);
            Assert.Equal(0, p2.Stages.Count(s => s.Planned != 0));
        }

        [Fact]
        public void BuildEventsKeepCountsMonotonicAndReachDone()
        {
            var p = new CityProgress(Planned());
            p.BeginBuild();
            Assert.Equal(CityJobStage.Building, p.Stage);
            Assert.Equal("roads", p.CurrentId);
            Assert.True(p.Active);
            double lastPct = p.Percent;
            int lastProcessed = 0;

            void Process(string id, int built, int failed = 0, int skipped = 0)
            {
                int i = p.IndexOf(id);
                Assert.True(i >= 0, id);
                if (p.CurrentId != id) p.BeginStage(i);
                p.Tick(1.5);
                p.StageDone(i, built, failed, skipped);
                AssertInvariant(p);
                Assert.True(p.Percent >= lastPct - 1e-9, $"percent went down at {id}: {lastPct} -> {p.Percent}");
                Assert.True(p.Done + p.Failed + p.Skipped >= lastProcessed);
                lastPct = p.Percent;
                lastProcessed = p.Done + p.Failed + p.Skipped;
                var s = p.Stages[i];
                Assert.True(s.Built <= s.Planned && s.Failed <= s.Planned && s.Skipped <= s.Planned);
                Assert.Equal(s.Remaining, s.Planned - s.Built - s.Failed - s.Skipped);
            }

            Process("roads", 4, 1);
            Assert.Equal(4, p.Done);
            Assert.Equal(1, p.Failed);
            Assert.Equal(p.Total - 5, p.Remaining);
            Process("water", 2);
            Process("sewage", 1);
            Process("power", 2);
            Process("zoning", 90, 0, 10);
            Assert.Equal(10, p.Skipped);
            Process("education", 3);
            Process("healthcare", 2);
            Process("fire", 1);
            Process("police", 1);
            Process("garbage", 1);
            Process("deathcare", 1);
            Process("parks", 4);
            p.Finish();
            Assert.Equal(CityJobStage.Done, p.Stage);
            Assert.Equal("done", p.Outcome);
            Assert.Equal(0, p.Remaining);
            Assert.Equal(1.0, p.Percent, 6);
            Assert.Equal(112, p.Done);
            Assert.Equal(1, p.Failed);
            Assert.Equal(10, p.Skipped);
            AssertInvariant(p);
            Assert.Null(p.EtaSeconds);
        }

        [Fact]
        public void StageDoneClampsOverCountsAndStageFailureCountsTheRestAsFailed()
        {
            var p = new CityProgress(new Dictionary<string, int> { ["roads"] = 4, ["zoning"] = 10 });
            p.BeginBuild();
            p.StageDone(p.IndexOf("roads"), 99, 99, 99);
            var roads = p.StageOf("roads");
            Assert.Equal(4, roads.Built);
            Assert.Equal(0, roads.Failed);
            Assert.Equal(0, roads.Skipped);
            Assert.Equal(CityStageStatus.Done, roads.Status);
            Assert.Equal("zoning", p.CurrentId);
            p.StageFailed(p.IndexOf("zoning"), "Placemaker.Build.Failed");
            var zoning = p.StageOf("zoning");
            Assert.Equal(CityStageStatus.Failed, zoning.Status);
            Assert.Equal(10, zoning.Failed);
            Assert.Equal(10, p.Failed);
            Assert.Equal(0, p.Remaining);
            p.Finish();
            Assert.Equal(CityJobStage.Done, p.Stage);
            Assert.Equal(p.Total, p.Done + p.Failed + p.Skipped);
            AssertInvariant(p);
        }

        [Fact]
        public void CancelKeepsBuiltCountsAndEtaOnlyExistsWhileBuilding()
        {
            var p = new CityProgress(Planned());
            p.BeginBuild();
            Assert.NotNull(p.EtaSeconds);
            Assert.True(p.EtaSeconds > 0, "weighted estimate available from the start");
            p.Tick(5);
            p.StageDone(p.IndexOf("roads"), 5);
            p.Tick(2);
            Assert.NotNull(p.EtaSeconds);
            Assert.True(p.EtaSeconds > 0);
            int doneBefore = p.Done;
            p.Cancel();
            Assert.Equal(CityJobStage.Cancelled, p.Stage);
            Assert.Equal("cancelled", p.Outcome);
            Assert.False(p.Active);
            Assert.Equal(doneBefore, p.Done);
            Assert.True(p.Remaining > 0);
            Assert.Null(p.EtaSeconds);
            AssertInvariant(p);
            // events after finishing are ignored
            p.StageDone(p.IndexOf("water"), 2);
            Assert.Equal(doneBefore, p.Done);
        }

        [Fact]
        public void AbortMarksFailureWithMessageAndAllFailedOutcomeIsFailed()
        {
            var p = new CityProgress(Planned());
            p.BeginBuild();
            p.Abort("Placemaker.City.Error.Internal");
            Assert.Equal(CityJobStage.Failed, p.Stage);
            Assert.Equal("failed", p.Outcome);
            Assert.Equal("Placemaker.City.Error.Internal", p.MessageKey);
            p.Tick(10);
            p.Finish();
            Assert.Equal(CityJobStage.Failed, p.Stage);

            var q = new CityProgress(new Dictionary<string, int> { ["roads"] = 2 });
            q.BeginBuild();
            q.StageDone(q.IndexOf("roads"), 0, 2);
            q.Finish();
            Assert.Equal(CityJobStage.Failed, q.Stage);
            Assert.Equal(2, q.Failed);
            Assert.Equal(0, q.Done);
            AssertInvariant(q);
        }
    }
}
