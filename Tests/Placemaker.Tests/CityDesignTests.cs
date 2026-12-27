using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core;
using Placemaker.Core.Common;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class CityDesignTests
    {
        [Fact]
        public void SanitizeClampsEveryValueIntoItsRange()
        {
            var d = new CityDesign
            {
                Seed = -5, EdgeMarginM = -20, Roads = 0, Density = 99,
                ResidentialLow = -1, ResidentialMedium = 500, ResidentialHigh = 101, Commercial = -20,
                Industrial = 999, Office = 300, Agriculture = 101, Forestry = 500, Ore = -2, Oil = 500,
                Education = -3, Healthcare = 9, Fire = 4, Police = -1, Garbage = 5, Deathcare = 12, Parks = 99,
                Water = 0, Power = 9,
            }.Sanitize();
            Assert.Equal(0, d.Seed);
            Assert.Equal(0, d.EdgeMarginM);
            Assert.Equal(1, d.Roads);
            Assert.Equal(3, d.Density);
            foreach (var id in CityElementIds.LandOrder)
            {
                int v = CityDesign.Get(d, id);
                Assert.InRange(v, 0, 100);
            }
            foreach (var id in CityElementIds.ServiceOrder) Assert.InRange(CityDesign.Get(d, id), 0, 3);
            Assert.InRange(d.Water, 1, 3);
            Assert.InRange(d.Power, 1, 3);
            Assert.Equal(0, CityDesign.Get(d, CityElementIds.ResidentialLow));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.ResidentialMedium));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.ResidentialHigh));
            Assert.Equal(0, CityDesign.Get(d, CityElementIds.Commercial));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.Industrial));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.Office));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.Agriculture));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.Forestry));
            Assert.Equal(0, CityDesign.Get(d, CityElementIds.Ore));
            Assert.Equal(100, CityDesign.Get(d, CityElementIds.Oil));
            Assert.Equal(0, d.Education);
            Assert.Equal(3, d.Healthcare);
            Assert.Equal(3, d.Fire);
            Assert.Equal(0, d.Police);
            Assert.Equal(3, d.Garbage);
            Assert.Equal(3, d.Deathcare);
            Assert.Equal(3, d.Parks);
            Assert.Equal(1, d.Water);
            Assert.Equal(3, d.Power);
        }

        [Fact]
        public void LandSharesNormalizeOverTheirSumAndFallBackToTheDefaultMix()
        {
            var d = new CityDesign
            {
                ResidentialLow = 50, ResidentialMedium = 0, ResidentialHigh = 0, Commercial = 30,
                Industrial = 20, Office = 0, Agriculture = 0, Forestry = 0, Ore = 0, Oil = 0,
            };
            Assert.Equal(0.5, d.LandShare(CityElementIds.ResidentialLow), 6);
            Assert.Equal(0.3, d.LandShare(CityElementIds.Commercial), 6);
            Assert.Equal(0.2, d.LandShare(CityElementIds.Industrial), 6);
            Assert.Equal(0.0, d.LandShare(CityElementIds.Office), 6);
            var zero = new CityDesign
            {
                ResidentialLow = 0, ResidentialMedium = 0, ResidentialHigh = 0, Commercial = 0,
                Industrial = 0, Office = 0, Agriculture = 0, Forestry = 0, Ore = 0, Oil = 0,
            };
            Assert.Equal(0, zero.LandWeightTotal);
            Assert.True(zero.LandShare(CityElementIds.ResidentialMedium) > 0);
            Assert.Equal(1.0, CityElementIds.LandOrder.Sum(id => zero.LandShare(id)), 6);
        }

        [Fact]
        public void ElementLevelsMapToDemandScaleAndUtilityMargin()
        {
            Assert.Equal(0f, CityDesign.ServiceScale(0));
            Assert.Equal(1.0f, CityDesign.ServiceScale(1));
            Assert.Equal(1.25f, CityDesign.ServiceScale(2));
            Assert.Equal(1.6f, CityDesign.ServiceScale(3));
            Assert.Equal(1.0f, CityDesign.UtilityMargin(1));
            Assert.Equal(1.25f, CityDesign.UtilityMargin(2));
            Assert.Equal(1.5f, CityDesign.UtilityMargin(3));
            var d = new CityDesign();
            Assert.Equal(1.25f, d.ServiceScale(CityElementIds.Education));
            Assert.Equal(1.25f, d.ServiceScale(CityElementIds.Parks));
            Assert.Equal(0f, d.ServiceScale(CityElementIds.ResidentialLow));
        }

        [Fact]
        public void JsonRoundTripKeepsAllDesignFieldsAndIgnoresTemplateMetadata()
        {
            var d = CityTemplates.BuiltIn().First(x => x.Id == CityTemplates.AgriXinyang).Design.Clone();
            var json = d.ToJson().Set("templateId", "agri-xinyang").Set("name", "ignored").Set("modified", true).Write(false);
            Assert.True(CityDesign.TryParse(json, out var parsed, out string err), err);
            Assert.Equal(d.ToJson().Write(false), parsed.ToJson().Write(false));
            Assert.True(CityDesign.TryParse("{\"seed\":42,\"education\":0,\"water\":3}", out var patch, out _));
            Assert.Equal(42, patch.Seed);
            Assert.Equal(0, patch.Education);
            Assert.Equal(3, patch.Water);
            Assert.Equal(2, patch.Healthcare); // missing fields keep defaults (not zero)
            Assert.False(CityDesign.TryParse("not json", out _, out _));
        }

        [Fact]
        public void SevenBuiltInCityTemplatesAreCompleteDistinctAndPlannable()
        {
            var all = CityTemplates.BuiltIn();
            Assert.Equal(7, all.Count);
            Assert.Equal(7, all.Select(x => x.Id).Distinct().Count());
            Assert.Contains(all, x => x.Id == CityTemplates.TechShenzhen);
            Assert.Contains(all, x => x.Id == CityTemplates.IndustrySuzhou);
            Assert.Contains(all, x => x.Id == CityTemplates.TourismSanya);
            Assert.Contains(all, x => x.Id == CityTemplates.AgriXinyang);
            Assert.Contains(all, x => x.Id == CityTemplates.TransitZhengzhou);
            Assert.Contains(all, x => x.Id == CityTemplates.WaterWuhan);
            Assert.Contains(all, x => x.Id == CityTemplates.PortShanghai);
            foreach (var t in all)
            {
                Assert.True(t.BuiltIn);
                Assert.False(string.IsNullOrEmpty(t.Name));
                Assert.False(string.IsNullOrEmpty(t.Desc));
                Assert.Equal("Placemaker.UI.Template." + t.Id + ".Name", t.NameKey);
                Assert.Equal("Placemaker.UI.Template." + t.Id + ".Desc", t.DescKey);
                var d = t.Design.Sanitize();
                Assert.True(CityDesign.Get(d, CityElementIds.Office) >= 0);
                Assert.True(d.LandWeightTotal > 0);
                // every built-in keeps the city playable: all public services set (>= Basic), utilities >= Standard
                foreach (var id in CityElementIds.ServiceOrder) Assert.True(CityDesign.Get(d, id) >= 1, $"{t.Id} {id}");
                Assert.True(d.Water >= 2 && d.Power >= 2, t.Id);
                Assert.InRange(d.Roads, 1, 3);
                Assert.InRange(d.Density, 1, 3);
            }
            // the templates must really differ around their city's traits
            var tech = CityTemplates.Find(CityTemplates.TechShenzhen).Design;
            var industry = CityTemplates.Find(CityTemplates.IndustrySuzhou).Design;
            var tourism = CityTemplates.Find(CityTemplates.TourismSanya).Design;
            var agri = CityTemplates.Find(CityTemplates.AgriXinyang).Design;
            var transit = CityTemplates.Find(CityTemplates.TransitZhengzhou).Design;
            var water = CityTemplates.Find(CityTemplates.WaterWuhan).Design;
            var port = CityTemplates.Find(CityTemplates.PortShanghai).Design;
            Assert.True(tech.Office > industry.Office && tech.Education >= 3);
            Assert.True(industry.Industrial >= 30, "industry " + industry.Industrial);
            Assert.True(tourism.Parks == 3 && tourism.Commercial >= 28);
            Assert.True(agri.Agriculture >= 30 && agri.Forestry >= 20 && agri.Density == 1);
            Assert.True(transit.Roads == 3 && transit.Commercial >= 24 && transit.Police >= 3);
            Assert.True(water.Water == 3 && water.Density <= 2);
            Assert.True(port.Office >= 18 && port.Commercial >= 26 && port.Roads == 3);
        }

        [Fact]
        public void CustomTemplatesRoundTripAndMalformedEntriesAreTolerated()
        {
            var a = CityTemplates.MakeCustom(CityTemplates.NewCustomId(), "  My   Riverside  ", new CityDesign { Commercial = 33, Parks = 3 });
            var b = CityTemplates.MakeCustom(CityTemplates.NewCustomId(), "Farm Test", new CityDesign { Agriculture = 40 });
            Assert.StartsWith(CityTemplates.CustomPrefix, a.Id);
            Assert.Equal("My Riverside", a.Name);
            Assert.False(a.BuiltIn);
            Assert.Equal("", a.NameKey);
            var json = CityTemplates.CustomToJson(new[] { a, b });
            var back = CityTemplates.ParseCustom(json);
            Assert.Equal(2, back.Count);
            Assert.Equal(a.Id, back[0].Id);
            Assert.Equal("My Riverside", back[0].Name);
            Assert.Equal(33, back[0].Design.Commercial);
            Assert.Equal(3, back[0].Design.Parks);
            Assert.Equal(b.Id, back[1].Id);

            var junk = JsonValue.Parse("{\"version\":1,\"templates\":[{\"id\":\"x\",\"name\":\"   \",\"design\":{}},{\"id\":\"bad-id\",\"name\":\"NoPrefix\",\"design\":{\"seed\":7}},{\"id\":\"custom-dupe\",\"name\":\"One\",\"design\":{}},{\"id\":\"custom-dupe\",\"name\":\"Two\",\"design\":{}}]}");
            var parsed = CityTemplates.ParseCustom(junk);
            Assert.Equal(3, parsed.Count);
            Assert.All(parsed, t => Assert.StartsWith(CityTemplates.CustomPrefix, t.Id));
            Assert.Equal(3, parsed.Select(t => t.Id).Distinct().Count());
            Assert.Equal(7, parsed[0].Design.Seed);
            Assert.Equal(0, CityTemplates.ParseCustom(null).Count);
        }
    }
}
