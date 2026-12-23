using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Placemaker.Core.Tool;
using Xunit;

namespace Placemaker.Tests
{
    /// <summary>
    /// Guards the Simplified Chinese UI: every en-US area file has a zh-HANS sibling with the same keys and the
    /// same placeholder set (the loader falls back to English for a missing key, so a gap would show as English).
    /// </summary>
    public class ZhHansLangTests
    {
        private static string LangDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Placemaker.csproj"))) dir = dir.Parent;
            return dir == null ? null : Path.Combine(dir.FullName, "Lang");
        }

        private static string Placeholders(string text)
        {
            var ms = Regex.Matches(text ?? "", @"\{[A-Za-z0-9_]+\}").Cast<Match>().Select(m => m.Value).ToList();
            ms.Sort(StringComparer.Ordinal);
            return string.Join(",", ms);
        }

        [Fact]
        public void EveryEnglishAreaHasAFullSimplifiedChineseFile()
        {
            string lang = LangDir();
            Assert.NotNull(lang);
            string[] enFiles = Directory.GetFiles(lang, "en-US.*.json");
            Assert.NotEmpty(enFiles);
            var problems = new List<string>();
            foreach (string enPath in enFiles.OrderBy(f => f, StringComparer.Ordinal))
            {
                string area = Path.GetFileName(enPath).Substring("en-US.".Length);
                string zhPath = Path.Combine(lang, "zh-HANS." + area);
                if (!File.Exists(zhPath)) { problems.Add(area + ": missing zh-HANS file"); continue; }
                var en = JsonValue.Parse(File.ReadAllText(enPath));
                var zh = JsonValue.Parse(File.ReadAllText(zhPath));
                var zhKeys = new HashSet<string>(zh.Properties.Select(p => p.Key));
                int enCount = 0;
                foreach (var p in en.Properties)
                {
                    enCount++;
                    if (!zhKeys.Contains(p.Key)) { problems.Add(area + ": missing key " + p.Key); continue; }
                    string a = Placeholders(p.Value.AsString());
                    string b = Placeholders(zh[p.Key].AsString());
                    if (a != b) problems.Add(area + ": placeholders differ for " + p.Key + " (" + a + " vs " + b + ")");
                }
                if (zh.Properties.Count() != enCount) problems.Add(area + ": extra keys in zh-HANS");
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems.Take(20)));
        }

        [Fact]
        public void CityKeysUsedByCodeExistInBothLanguages()
        {
            string lang = LangDir();
            Assert.NotNull(lang);
            var en = JsonValue.Parse(File.ReadAllText(Path.Combine(lang, "en-US.city.json")));
            var zh = JsonValue.Parse(File.ReadAllText(Path.Combine(lang, "zh-HANS.city.json")));
            foreach (string key in new[]
                     {
                         "Placemaker.City.Error.AllFailed", "Placemaker.City.Error.BuildInterrupted", "Placemaker.City.Error.BuildRefused",
                         "Placemaker.City.Error.BuildUnavailable", "Placemaker.City.Error.CatalogNotReady", "Placemaker.City.Error.Internal",
                         "Placemaker.City.Error.NoRecipe", "Placemaker.City.Error.PlanFailed", "Placemaker.City.Error.SiteCaptureFailed",
                     })
            {
                Assert.False(en[key].IsNull, "en-US.city.json misses " + key);
                Assert.False(zh[key].IsNull, "zh-HANS.city.json misses " + key);
                Assert.NotEqual("", zh[key].AsString());
            }
        }
    }
}
