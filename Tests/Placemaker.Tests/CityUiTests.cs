using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Placemaker.Core.Common;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class CityUiTests
    {
        private static CityLayout SmallPlan()
        {
            var site = CitySite.Create(new float2(-360f), new float2(360f), 8f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetHeight(i, j, 100f);
            var s = CityLayoutSettings.ForDesign(new CityDesign());
            s.LocalCells = 12;
            s.ChunkCells = 6;
            s.Inset = 0f;
            s.EdgeMarginM = 20f;
            return CityLayout.Plan(site, CityScope.Tile(float2.zero), s);
        }

        private static JsonValue StateJson(CityUiInput input) => JsonValue.Parse(CityUi.StateJson(input));

        [Fact]
        public void DesignStateCarriesTemplatesDesignAndPlanningProgress()
        {
            var templates = CityTemplates.BuiltIn();
            var custom = CityTemplates.MakeCustom(CityTemplates.NewCustomId(), "My Town", new CityDesign { Agriculture = 40 });
            templates.Add(custom);
            var design = CityTemplates.Find(CityTemplates.TourismSanya).Design.Clone();
            design.Commercial = 37;
            var input = new CityUiInput
            {
                View = true,
                Stage = "preview",
                Templates = templates,
                TemplateId = custom.Id,
                TemplateName = custom.Name,
                TemplateDesc = "",
                Modified = true,
                Design = design,
                PlanningProgress = 0.426,
                PlanningElapsed = 1.26,
            };
            var root = StateJson(input);
            Assert.Equal(CityUi.Protocol, root["protocol"].AsNumber());
            Assert.True(root["view"].AsBool());
            Assert.Equal("preview", root["stage"].AsString());
            var ts = root["templates"].Items;
            Assert.Equal(8, ts.Count);
            Assert.Equal(CityTemplates.TechShenzhen, ts[0]["id"].AsString());
            Assert.Equal("Placemaker.UI.Template.tech-shenzhen.Name", ts[0]["nameKey"].AsString());
            Assert.True(ts[0]["builtin"].AsBool());
            Assert.Equal("My Town", ts[7]["name"].AsString());
            Assert.False(ts[7]["builtin"].AsBool());
            Assert.Equal("", ts[7]["nameKey"].AsString());
            var d = root["design"];
            Assert.Equal(custom.Id, d["templateId"].AsString());
            Assert.Equal("My Town", d["name"].AsString());
            Assert.True(d["modified"].AsBool());
            Assert.Equal(37, d["commercial"].AsNumber());
            Assert.Equal(design.ResidentialLow, (int)d["residentialLow"].AsNumber());
            Assert.Equal(design.Water, (int)d["water"].AsNumber());
            Assert.Equal(design.Roads, (int)d["roads"].AsNumber());
            Assert.Equal(0.426, root["planning"]["progress"].AsNumber(), 3);
            Assert.Equal(1.26, root["planning"]["elapsedSeconds"].AsNumber(), 2);
            Assert.True(root["plan"].IsNull);
            Assert.True(root["build"].IsNull);
            Assert.True(root["error"].IsNull);
        }

        [Fact]
        public void PlanStateListsLandServicesUtilitiesSummaryAndWarnings()
        {
            var layout = SmallPlan();
            Assert.True(layout.Stats.ZoningCells > 0);
            var design = layout.Settings.Design;
            var input = new CityUiInput
            {
                View = true,
                Stage = "preview",
                Templates = CityTemplates.BuiltIn(),
                TemplateId = CityTemplates.TechShenzhen,
                TemplateName = "Tech city · Shenzhen",
                TemplateNameKey = "Placemaker.UI.Template.tech-shenzhen.Name",
                Design = design,
                Plan = layout,
                PlanSeconds = 0.75,
            };
            var root = StateJson(input);
            var plan = root["plan"];
            Assert.NotNull(plan);
            Assert.False(plan.IsNull);
            Assert.Equal(0.75, plan["seconds"].AsNumber(), 2);
            var summary = plan["summary"];
            Assert.Equal(layout.Stats.ZoningCells, summary["zoneCells"].AsNumber());
            Assert.Equal(layout.Stats.Blocks, summary["blocks"].AsNumber());
            Assert.Equal(layout.Stats.ZoningQuads, summary["zoningQuads"].AsNumber());
            Assert.Equal(layout.Stats.ReservedBlocks, summary["reservedBlocks"].AsNumber());
            Assert.Equal(layout.Stats.UndevelopedBlocks, summary["undevelopedBlocks"].AsNumber());
            Assert.Equal(layout.Stats.EdgeMarginM, summary["marginM"].AsNumber(), 2);
            Assert.True(summary["roadKm"].AsNumber() >= 0);
            Assert.Equal(layout.Stats.Tunnels, summary["tunnels"].AsNumber());

            var land = plan["land"].Items;
            Assert.Equal(10, land.Count);
            Assert.Equal(CityElementIds.LandOrder, land.Select(l => l["id"].AsString()).ToArray());
            Assert.Equal(layout.Stats.ZoningCells, (int)land.Sum(l => l["cells"].AsNumber()));
            Assert.Equal(layout.Stats.ZoningCells, (int)land.Sum(l => l["cells"].AsNumber()));
            var agri = land.First(l => l["id"].AsString() == CityElementIds.Agriculture);
            Assert.Equal(CityDesign.Get(design, CityElementIds.Agriculture), agri["weight"].AsNumber());

            var services = plan["services"].Items;
            Assert.Equal(CityElementIds.ServiceOrder.Length, services.Count);
            Assert.Equal(CityElementIds.ServiceOrder, services.Select(s => s["id"].AsString()).ToArray());
            foreach (var svc in services)
            {
                Assert.True(svc["level"].AsNumber() >= 0);
                Assert.True(svc["count"].AsNumber() >= 0);
                Assert.True(svc["demand"].AsNumber() >= svc["covered"].AsNumber() - 1);
                Assert.True(svc["parts"].IsArray);
                foreach (var part in svc["parts"].Items)
                {
                    Assert.False(string.IsNullOrEmpty(part["prefab"].AsString()));
                    Assert.True(part["count"].AsNumber() >= 0);
                    Assert.True(part["capacity"].AsNumber() >= 0);
                }
            }
            foreach (var key in new[] { "water", "sewage", "power" })
            {
                var u = plan["utilities"][key];
                Assert.True(u["level"].AsNumber() >= 1);
                Assert.True(u["count"].AsNumber() >= 0);
                Assert.True(u["capacity"].AsNumber() >= 0);
                Assert.True(u["demand"].AsNumber() >= 0);
            }
            Assert.True(plan["warnings"].IsArray);
        }

        [Fact]
        public void BuildStateShowsTotalBuiltRemainingAndOrderedStages()
        {
            var plan = SmallPlan();
            var progress = new CityProgress(new Dictionary<string, int>
            {
                ["roads"] = 10, ["water"] = 2, ["zoning"] = 100, ["education"] = 3, ["parks"] = 4,
            });
            progress.BeginBuild();
            progress.Tick(1.25);
            progress.StageDone(progress.IndexOf("roads"), 8, 1, 1);
            progress.StageDone(progress.IndexOf("water"), 2);
            var input = new CityUiInput
            {
                View = true,
                Stage = "build",
                Templates = CityTemplates.BuiltIn(),
                TemplateId = CityTemplates.TourismSanya,
                Design = plan.Settings.Design,
                Plan = plan,
                PlanSeconds = 0.5,
                Build = progress,
            };
            var root = StateJson(input);
            Assert.Equal("build", root["stage"].AsString());
            var b = root["build"];
            Assert.NotNull(b);
            Assert.Equal(119, b["total"].AsNumber());
            Assert.Equal(10, b["done"].AsNumber());
            Assert.Equal(1, b["failed"].AsNumber());
            Assert.Equal(1, b["skipped"].AsNumber());
            Assert.Equal(107, b["remaining"].AsNumber());
            Assert.Equal(119, b["done"].AsNumber() + b["failed"].AsNumber() + b["skipped"].AsNumber() + b["remaining"].AsNumber());
            Assert.Equal("", b["outcome"].AsString());
            Assert.Equal("zoning", b["currentId"].AsString());
            var stages = b["stages"].Items;
            Assert.Equal(CityBuildOrder.StageIds.Length, stages.Count);
            var zoning = stages.First(s => s["id"].AsString() == "zoning");
            Assert.Equal("running", zoning["status"].AsString());
            Assert.Equal(100, zoning["planned"].AsNumber());
            var roads = stages.First(s => s["id"].AsString() == "roads");
            Assert.Equal("done", roads["status"].AsString());
            Assert.Equal(8, roads["built"].AsNumber());
            Assert.Equal(1, roads["failed"].AsNumber());
            Assert.Equal(1, roads["skipped"].AsNumber());
            var parks = stages.First(s => s["id"].AsString() == "parks");
            Assert.Equal("pending", parks["status"].AsString());
            Assert.Equal(4, parks["planned"].AsNumber());

            while (progress.Active && progress.CurrentIndex >= 0)
            {
                int i = progress.CurrentIndex;
                var s = progress.Stages[i];
                Assert.Equal(CityStageStatus.Running, s.Status);
                progress.StageDone(i, s.Planned);
            }
            Assert.True(progress.Active);
            Assert.Equal(-1, progress.CurrentIndex);
            progress.Finish();
            root = StateJson(input);
            b = root["build"];
            Assert.Equal("done", b["outcome"].AsString());
            Assert.Equal(0, b["remaining"].AsNumber());
            Assert.Equal(117, b["done"].AsNumber());
            Assert.Equal(1.0, b["percent"].AsNumber(), 4);
        }

        [Fact]
        public void ErrorStateCarriesLocalisableKeyAndArguments()
        {
            var input = new CityUiInput
            {
                View = true,
                Stage = "preview",
                Templates = CityTemplates.BuiltIn(),
                Design = new CityDesign(),
                ErrorKey = "Placemaker.City.Error.PlanFailed",
                ErrorArgs = new object[] { "boom" },
            };
            var root = StateJson(input);
            Assert.Equal("Placemaker.City.Error.PlanFailed", root["error"]["key"].AsString());
            Assert.Equal("boom", root["error"]["args"].Items[0].AsString());
            Assert.True(root["plan"].IsNull);
        }
    }
}
