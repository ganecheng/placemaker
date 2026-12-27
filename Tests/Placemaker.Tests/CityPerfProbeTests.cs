using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    // Regression guard: a whole-map plan with the largest template on a 12.7 km flat site with a river band
    // must finish quickly (services used to degrade quadratically once the reserved blocks were full).
    public class CityPerfProbeTests
    {
        [Fact]
        public void WholeMapTechTemplateCompletesAndReportsPhaseTimes()
        {
            var site = CitySite.Create(new float2(-7168f), new float2(7168f), 14f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                {
                    site.SetHeight(i, j, 100f);
                    float x = site.Min.x + i * site.Cell;
                    if (x > 600f && x < 680f) site.SetWater(i, j, 6f);
                }
            var tpl = CityTemplates.BuiltIn().First(t => t.Id == "tech-shenzhen");
            var settings = CityLayoutSettings.ForDesign(tpl.Design);
            var sw = Stopwatch.StartNew();
            var layout = CityLayout.Plan(site, CityScope.WholeMap(), settings);
            sw.Stop();
            var msgs = $"total {sw.Elapsed.TotalMilliseconds:F0} ms; {layout.Stats.PhaseMs}; tunnels {layout.Stats.Tunnels}/{layout.Stats.TunnelExtended}/{layout.Stats.TunnelSkipped} unmet {layout.Stats.TunnelUnmet} len {layout.Stats.TunnelLengthM:F0} m; connected {layout.Stats.Connected} comps {layout.Stats.ComponentCount} kept {layout.Stats.ComponentsKept} ramps {layout.Stats.HighwayRamps} gates {layout.Stats.GatesAttached}/{layout.Stats.Gates}; valid {layout.Stats.ValidationOverlaps}/{layout.Stats.ValidationInvalidShapes} {layout.Stats.ValidationNote}; campuses {layout.Campuses.Count}; services {layout.Stats.ServiceNote}";
            try { File.WriteAllText(@"D:\GitHub\placemaker\.qwen\tmp\perf.txt", msgs); } catch (Exception) { }
            Assert.True(sw.Elapsed.TotalSeconds < 60, msgs);
            Assert.True(layout.Stats.ValidationOverlaps == 0 || layout.Stats.ValidationOverlaps < 25, msgs);
        }
    }
}
