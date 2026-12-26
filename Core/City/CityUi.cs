// Placemaker — City mode: JSON snapshot for the UI (contract: UI/src/contract.ts, CityState, protocol 31).
//
// Pure: the director fills a CityUiInput (view, stage, selected scope, planning progress, plan
// summary, build progress, sandbox flags, message) and this turns it into the binding string.

using System;
using System.Collections.Generic;
using Placemaker.Core.Layers.Common;
using Placemaker.Core.Tool;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public sealed class CityUiInput
    {
        public bool View;
        /// <summary>idle | planning | planned | building | done | cancelled | failed</summary>
        public string Stage = "idle";
        public CityScopeKind ScopeKind = CityScopeKind.SingleTile;
        public float2 ScopeCenter;
        public bool HasScopeCenter;
        public double PlanningProgress;
        public double PlanningSeconds;
        /// <summary>layout | chunks</summary>
        public string PlanningPhase = "layout";
        public CityLayoutStats Plan;
        public int PlanChunks;
        public int PlanItems;
        public double PlanMs;
        public float2 PlanCenter;
        public CityProgress Progress;
        public bool UnlockAll, UnlimitedMoney, UnlockMapTiles;
        public string MessageKey = "";
        public object[] MessageArgs;
        /// <summary>(V7) selected plan options (density, style, seed, services, parks).</summary>
        public CityPlanOptions Options;
        /// <summary>(V7) options the reviewed plan was made with.</summary>
        public CityPlanOptions PlanOptions;
        public string PlanTheme = "";
        /// <summary>(V7) building chunk sub-step: roads | buildings | amenities (empty when idle).</summary>
        public string CurrentTask = "";
    }

    public static class CityUi
    {
        public static string StageId(CityJobStage stage)
        {
            switch (stage)
            {
                case CityJobStage.Building: return "building";
                case CityJobStage.Done: return "done";
                case CityJobStage.Cancelled: return "cancelled";
                case CityJobStage.Failed: return "failed";
                default: return "idle";
            }
        }

        public static string ChunkPhaseId(CityChunkPhase phase)
        {
            switch (phase)
            {
                case CityChunkPhase.Building: return "building";
                case CityChunkPhase.Done: return "done";
                case CityChunkPhase.Failed: return "failed";
                case CityChunkPhase.Cancelled: return "cancelled";
                default: return "waiting";
            }
        }

        private static double Round(double v, int digits) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

        private static JsonValue Center(float2 center)
        {
            var c = JsonValue.Arr();
            c.Add(JsonValue.Num(Round(center.x, 1)));
            c.Add(JsonValue.Num(Round(center.y, 1)));
            return c;
        }

        /// <summary>Rough build time for the review page: road batches per chunk plus the zoning pass and utility buildings (measured constants, tuned in the game runner).</summary>
        public static double EstimateBuildSeconds(int chunks, int items, int zoneCells, int waterItems = 0, int powerItems = 0, int serviceItems = 0, int amenityItems = 0) =>
            Math.Max(0.1, chunks * 0.65 + items * 0.001 + zoneCells * 0.00002 + (waterItems + powerItems + serviceItems) * 0.25 + amenityItems * 0.5);

        private static JsonValue PlanSummary(CityLayoutStats st, int chunks, int items, double ms, float2 center)
        {
            var mix = new int[6];
            foreach (var kv in st.ZoneKindCells)
            {
                int f = (int)LandUse.FamilyOfKind(kv.Key);
                if (f >= 1 && f < mix.Length) mix[f] += kv.Value;
            }
            var zoneMix = JsonValue.Arr();
            for (int f = 1; f < mix.Length; f++)
                if (mix[f] > 0)
                    zoneMix.Add(JsonValue.Obj().Set("kind", LandUse.FamilyId((CityBlockFamily)f)).Set("cells", mix[f]));
            var o = JsonValue.Obj()
                .Set("roadKm", Round(st.TotalKm, 2))
                .Set("highwayKm", Round(st.HighwayKm, 2))
                .Set("arterialKm", Round(st.ArterialKm, 2))
                .Set("collectorKm", Round(st.CollectorKm, 2))
                .Set("localKm", Round(st.LocalKm, 2))
                .Set("blocks", st.Blocks)
                .Set("reservedBlocks", st.ReservedBlocks)
                .Set("chunks", chunks)
                .Set("items", items)
                .Set("zoningCells", st.ZoningCells)
                .Set("zoningQuads", st.ZoningQuads)
                .Set("zoneMix", zoneMix)
                .Set("utilityWater", st.UtilityWater)
                .Set("utilitySewage", st.UtilitySewage)
                .Set("utilityPower", st.UtilityPower)
                .Set("utilityWaterCapacity", st.UtilityWaterCapacity)
                .Set("utilitySewageCapacity", st.UtilitySewageCapacity)
                .Set("utilityPowerCapacity", st.UtilityPowerCapacity)
                .Set("utilityWaterDemand", st.UtilityWaterDemand)
                .Set("utilityPowerDemand", st.UtilityPowerDemand)
                .Set("utilityUnmet", st.UtilityUnmet)
                .Set("externalLinks", st.ExternalLinks)
                .Set("servicesFire", st.ServiceFire)
                .Set("servicesPolice", st.ServicePolice)
                .Set("servicesHealth", st.ServiceHealth)
                .Set("servicesEducation", st.ServiceEducation)
                .Set("servicesGarbage", st.ServiceGarbage)
                .Set("servicesDeathcare", st.ServiceDeathcare)
                .Set("servicesPark", st.ServicePark)
                .Set("serviceUnmet", st.ServiceUnmet)
                .Set("serviceResidents", st.ServiceResidents)
                .Set("serviceJobs", st.ServiceJobs)
                .Set("amenities", st.AmenityBlocks)
                .Set("estimateSeconds", Round(EstimateBuildSeconds(chunks, items, st.ZoningCells, st.UtilityWater + st.UtilitySewage, st.UtilityPower,
                    st.ServiceFire + st.ServicePolice + st.ServiceHealth + st.ServiceEducation + st.ServiceGarbage + st.ServiceDeathcare + st.ServicePark,
                    st.AmenityBlocks), 1))
                .Set("junctions", st.Junctions)
                .Set("gates", st.Gates)
                .Set("gatesAttached", st.GatesAttached)
                .Set("connected", st.Connected)
                .Set("towns", st.Towns)
                .Set("connectors", st.Connectors)
                .Set("skippedRural", st.SkippedRural)
                .Set("edgeMarginM", Round(st.EdgeMarginM, 0))
                .Set("skippedMargin", st.SkippedMargin)
                .Set("railPresent", st.RailPresent)
                .Set("railLinked", st.RailLinked)
                .Set("railLinkM", Round(st.RailLinkM, 0))
                .Set("railStationX", Round(st.RailStationX, 0))
                .Set("railStationY", Round(st.RailStationY, 0))
                .Set("powerPresent", st.PowerPresent)
                .Set("powerLinked", st.PowerLinked)
                .Set("powerLinkM", Round(st.PowerLinkM, 0))
                .Set("powerStationX", Round(st.PowerStationX, 0))
                .Set("powerStationY", Round(st.PowerStationY, 0))
                .Set("externalBuildings", st.ExternalBuildings)
                .Set("externalNets", st.ExternalNets)
                .Set("validationOverlaps", st.ValidationOverlaps)
                .Set("validationInvalidShapes", st.ValidationInvalidShapes)
                .Set("tunnels", st.Tunnels)
                .Set("tunnelLengthM", Round(st.TunnelLengthM, 0))
                .Set("tunnelUnmet", st.TunnelUnmet)
                .Set("skippedWater", st.SkippedWater)
                .Set("skippedSteep", st.SkippedSteep)
                .Set("skippedObstacle", st.SkippedObstacle)
                .Set("skippedIsolated", st.SkippedIsolated)
                .Set("skippedHighway", st.SkippedHighway)
                .Set("skippedAreaM2", Round(st.SkippedAreaM2, 0))
                .Set("areaM2", Round(st.AreaM2, 0))
                .Set("cells", st.SkippedCells)
                .Set("ms", Round(ms, 0))
                .Set("center", Center(center));
            return o;
        }

        private static JsonValue Category(CityCategoryCount c)
            => JsonValue.Obj().Set("id", c.Id).Set("planned", c.Planned).Set("built", c.Built).Set("skipped", c.Skipped);

        private static JsonValue Chunk(CityChunkResult c)
        {
            var o = JsonValue.Obj()
                .Set("index", c.Index)
                .Set("id", c.Id ?? "")
                .Set("phase", ChunkPhaseId(c.Phase))
                .Set("itemsPlanned", c.ItemsPlanned)
                .Set("itemsBuilt", c.ItemsBuilt)
                .Set("zoneCellsPlanned", c.ZoneCellsPlanned)
                .Set("zoneCellsBuilt", c.ZoneCellsBuilt)
                .Set("waterItemsPlanned", c.WaterItemsPlanned)
                .Set("waterItemsBuilt", c.WaterItemsBuilt)
                .Set("powerItemsPlanned", c.PowerItemsPlanned)
                .Set("powerItemsBuilt", c.PowerItemsBuilt)
                .Set("serviceItemsPlanned", c.ServiceItemsPlanned)
                .Set("serviceItemsBuilt", c.ServiceItemsBuilt)
                .Set("amenityItemsPlanned", c.AmenityItemsPlanned)
                .Set("amenityItemsBuilt", c.AmenityItemsBuilt)
                .Set("externalItemsPlanned", c.ExternalItemsPlanned)
                .Set("externalItemsBuilt", c.ExternalItemsBuilt);
            if (c.GroupId > 0) o.Set("groupId", c.GroupId);
            if (c.Seconds > 0) o.Set("seconds", Round(c.Seconds, 2));
            if (!string.IsNullOrEmpty(c.ErrorKey)) o.Set("error", new LocText(c.ErrorKey, c.ErrorArgs).ToJson());
            return o;
        }

        public static JsonValue State(CityUiInput s, int protocol)
        {
            if (s == null) s = new CityUiInput();
            var o = JsonValue.Obj()
                .Set("protocol", protocol)
                .Set("view", s.View)
                .Set("stage", string.IsNullOrEmpty(s.Stage) ? "idle" : s.Stage);

            var scope = JsonValue.Obj()
                .Set("kind", CityScope.KindId(s.ScopeKind))
                .Set("sizeM", Round(CityScope.Of(s.ScopeKind, s.ScopeCenter).SizeMeters, 0));
            if (s.HasScopeCenter && s.ScopeKind != CityScopeKind.WholeMap) scope.Set("center", Center(s.ScopeCenter));
            o.Set("scope", scope);

            if (s.Stage == "planning")
            {
                o.Set("planning", JsonValue.Obj()
                    .Set("progress", Round(Math.Max(0, Math.Min(1, s.PlanningProgress)), 3))
                    .Set("elapsedSeconds", Round(s.PlanningSeconds, 1))
                    .Set("phase", string.IsNullOrEmpty(s.PlanningPhase) ? "layout" : s.PlanningPhase));
            }

            if (s.Plan != null)
            {
                var plan = PlanSummary(s.Plan, s.PlanChunks, s.PlanItems, s.PlanMs, s.PlanCenter);
                plan.Set("scopeKind", CityScope.KindId(s.ScopeKind));
                if (s.PlanOptions != null)
                {
                    plan.Set("density", CityPlanOptions.DensityId(s.PlanOptions.Density));
                    plan.Set("style", CityPlanOptions.StyleId(s.PlanOptions.Style));
                    plan.Set("seed", s.PlanOptions.Seed);
                    plan.Set("services", s.PlanOptions.Services);
                    plan.Set("parks", s.PlanOptions.Parks);
                    plan.Set("edgeMarginM", s.PlanOptions.EdgeMarginM);
                }
                if (!string.IsNullOrEmpty(s.PlanTheme)) plan.Set("theme", s.PlanTheme);
                o.Set("plan", plan);
            }

            var opt = s.Options ?? new CityPlanOptions();
            o.Set("options", JsonValue.Obj()
                .Set("density", CityPlanOptions.DensityId(opt.Density))
                .Set("style", CityPlanOptions.StyleId(opt.Style))
                .Set("seed", opt.Seed)
                .Set("services", opt.Services)
                .Set("parks", opt.Parks)
                .Set("edgeMarginM", opt.EdgeMarginM));

            if (s.Progress != null)
            {
                var p = s.Progress;
                var b = JsonValue.Obj()
                    .Set("total", p.Total)
                    .Set("done", p.Done)
                    .Set("failed", p.Failed)
                    .Set("remaining", p.Remaining)
                    .Set("percent", Round(p.Percent * 100.0, 1))
                    .Set("elapsedSeconds", Round(p.ElapsedSeconds, 1));
                var eta = p.EtaSeconds;
                if (eta.HasValue) b.Set("etaSeconds", Round(eta.Value, 1));
                if (p.Active && p.CurrentIndex >= 0)
                {
                    var cur = JsonValue.Obj().Set("index", p.CurrentIndex).Set("id", p.CurrentId).Set("progress", Round(p.CurrentFraction, 2));
                    if (!string.IsNullOrEmpty(s.CurrentTask)) cur.Set("task", s.CurrentTask);
                    b.Set("current", cur);
                }
                var cats = JsonValue.Arr();
                foreach (var c in p.Categories) cats.Add(Category(c));
                b.Set("categories", cats);
                var chunks = JsonValue.Arr();
                foreach (var c in p.Chunks) chunks.Add(Chunk(c));
                b.Set("chunks", chunks);
                var failures = JsonValue.Arr();
                foreach (var c in p.Failures)
                    failures.Add(JsonValue.Obj()
                        .Set("index", c.Index)
                        .Set("id", c.Id ?? "")
                        .Set("error", new LocText(c.ErrorKey, c.ErrorArgs).ToJson())
                        .Set("seconds", Round(c.Seconds, 2)));
                b.Set("failures", failures);
                o.Set("build", b);
            }

            string messageKey = !string.IsNullOrEmpty(s.MessageKey) ? s.MessageKey : s.Progress != null ? s.Progress.MessageKey : "";
            object[] messageArgs = !string.IsNullOrEmpty(s.MessageKey) ? s.MessageArgs : s.Progress != null ? s.Progress.MessageArgs : null;
            if (!string.IsNullOrEmpty(messageKey))
                o.Set("message", new LocText(messageKey, messageArgs).ToJson());
            o.Set("sandbox", JsonValue.Obj().Set("unlockAll", s.UnlockAll).Set("unlimitedMoney", s.UnlimitedMoney).Set("unlockMapTiles", s.UnlockMapTiles));
            return o;
        }
    }
}
