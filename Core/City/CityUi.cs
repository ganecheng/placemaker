// Placemaker — City mode: JSON snapshot of a city job for the UI (contract: UI/src/contract.ts, CityState).
//
// Built from the pure CityProgress, so the exact field names are unit-tested on net9 without the
// game; PlacemakerUISystem only gathers the live flags (view, sandbox) and pushes the string.

using System;
using Placemaker.Core.Tool;

namespace Placemaker.Core.City
{
    public static class CityUi
    {
        public static string StageId(CityJobStage stage)
        {
            switch (stage)
            {
                case CityJobStage.Preparing: return "preparing";
                case CityJobStage.Building: return "building";
                case CityJobStage.Done: return "done";
                case CityJobStage.Cancelled: return "cancelled";
                case CityJobStage.Failed: return "failed";
                default: return "idle";
            }
        }

        public static string BlockPhaseId(CityBlockPhase phase)
        {
            switch (phase)
            {
                case CityBlockPhase.Planning: return "planning";
                case CityBlockPhase.Ready: return "ready";
                case CityBlockPhase.Building: return "building";
                case CityBlockPhase.Done: return "done";
                case CityBlockPhase.Failed: return "failed";
                case CityBlockPhase.Cancelled: return "cancelled";
                default: return "waiting";
            }
        }

        private static double Round(double v, int digits) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

        private static JsonValue Plan(CityScope scope, bool withCenter, string recipeId, int blocks, float blockSizeM)
        {
            var plan = JsonValue.Obj()
                .Set("kind", scope != null && scope.Kind == CityScopeKind.WholeMap ? "map" : scope != null && scope.Kind == CityScopeKind.Region ? "region" : "tile")
                .Set("sizeM", Round(scope != null ? scope.SizeMeters : CityScope.TileSizeMeters, 0))
                .Set("blocks", blocks)
                .Set("blockSizeM", Round(blockSizeM, 0))
                .Set("recipeId", recipeId ?? "");
            if (withCenter && scope != null)
            {
                var c = JsonValue.Arr();
                c.Add(JsonValue.Num(Round(scope.Center.x, 1)));
                c.Add(JsonValue.Num(Round(scope.Center.y, 1)));
                plan.Set("center", c);
            }
            return plan;
        }

        private static JsonValue Sandbox(bool unlockAll, bool unlimitedMoney, bool unlockMapTiles)
            => JsonValue.Obj()
                .Set("unlockAll", unlockAll)
                .Set("unlimitedMoney", unlimitedMoney)
                .Set("unlockMapTiles", unlockMapTiles);

        private static JsonValue Category(CityCategoryCount c)
            => JsonValue.Obj()
                .Set("id", c.Id)
                .Set("planned", c.Planned)
                .Set("built", c.Built)
                .Set("skipped", c.Skipped);

        private static JsonValue Block(CityBlockResult b)
        {
            var o = JsonValue.Obj()
                .Set("index", b.Index)
                .Set("id", b.Id ?? "")
                .Set("phase", BlockPhaseId(b.Phase))
                .Set("itemsPlanned", b.ItemsPlanned)
                .Set("itemsBuilt", b.ItemsBuilt);
            if (b.GroupId > 0) o.Set("groupId", b.GroupId);
            if (b.Seconds > 0) o.Set("seconds", Round(b.Seconds, 2));
            if (!string.IsNullOrEmpty(b.ErrorKey))
                o.Set("error", new LocText(b.ErrorKey, b.ErrorArgs).ToJson());
            return o;
        }

        /// <summary>
        /// Full snapshot. <paramref name="progress"/> null = no job has been started yet (setup page).
        /// </summary>
        public static JsonValue State(CityProgress progress, bool view, bool unlockAll, bool unlimitedMoney, bool unlockMapTiles, int protocol)
        {
            if (progress == null)
            {
                var idle = JsonValue.Obj()
                    .Set("protocol", protocol)
                    .Set("view", view)
                    .Set("stage", "idle")
                    .Set("plan", Plan(CityScope.Tile(default), false, CityJob.DemoRecipeId, CityJob.DemoBlockCount, CityJob.DemoBlockSizeMeters))
                    .Set("total", 0)
                    .Set("done", 0)
                    .Set("failed", 0)
                    .Set("remaining", 0)
                    .Set("percent", 0)
                    .Set("planned", 0)
                    .Set("elapsedSeconds", 0);
                var idleCats = JsonValue.Arr();
                idleCats.Add(Category(new CityCategoryCount { Id = CityJob.DemoCategoryId }));
                idle.Set("categories", idleCats);
                idle.Set("blocks", JsonValue.Arr());
                idle.Set("sandbox", Sandbox(unlockAll, unlimitedMoney, unlockMapTiles));
                return idle;
            }

            var job = progress.Job;
            string recipeId = job.Blocks.Count > 0 ? job.Blocks[0].RecipeId : "";
            float blockSize = job.Blocks.Count > 0 ? job.Blocks[0].Size.x : CityJob.DemoBlockSizeMeters;
            var o = JsonValue.Obj()
                .Set("protocol", protocol)
                .Set("view", view)
                .Set("stage", StageId(progress.Stage))
                .Set("plan", Plan(job.Scope, progress.Stage != CityJobStage.Idle, recipeId, job.Total, blockSize))
                .Set("total", progress.Total)
                .Set("done", progress.Done)
                .Set("failed", progress.Failed)
                .Set("remaining", progress.Remaining)
                .Set("percent", Round(progress.Percent * 100.0, 1))
                .Set("planned", progress.PlannedCount)
                .Set("elapsedSeconds", Round(progress.ElapsedSeconds, 1));
            if (progress.Active && progress.CurrentIndex >= 0)
            {
                o.Set("current", JsonValue.Obj()
                    .Set("index", progress.CurrentIndex)
                    .Set("id", progress.CurrentId)
                    .Set("progress", Round(progress.CurrentFraction, 2)));
            }
            var eta = progress.EtaSeconds;
            if (eta.HasValue) o.Set("etaSeconds", Round(eta.Value, 1));
            var cats = JsonValue.Arr();
            foreach (var c in progress.Categories) cats.Add(Category(c));
            o.Set("categories", cats);
            var blocks = JsonValue.Arr();
            foreach (var b in progress.Blocks) blocks.Add(Block(b));
            o.Set("blocks", blocks);
            if (!string.IsNullOrEmpty(progress.MessageKey))
                o.Set("message", new LocText(progress.MessageKey, progress.MessageArgs).ToJson());
            o.Set("sandbox", Sandbox(unlockAll, unlimitedMoney, unlockMapTiles));
            return o;
        }
    }
}
