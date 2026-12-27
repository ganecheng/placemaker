using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Placemaker.Core.Common;
using Xunit;

namespace Placemaker.Tests
{
    /// <summary>
    /// Guards the Simplified Chinese UI: en-US.ui.json (generated from the code) and zh-HANS.ui.json
    /// must have the same keys and the same placeholder set; an empty translation is a gap.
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
        public void EnglishAndChineseUiHaveIdenticalKeysAndPlaceholders()
        {
            string lang = LangDir();
            Assert.NotNull(lang);
            string enPath = Path.Combine(lang, "en-US.ui.json");
            string zhPath = Path.Combine(lang, "zh-HANS.ui.json");
            Assert.True(File.Exists(enPath));
            Assert.True(File.Exists(zhPath));
            var en = JsonValue.Parse(File.ReadAllText(enPath));
            var zh = JsonValue.Parse(File.ReadAllText(zhPath));
            Assert.True(en.IsObject);
            Assert.True(zh.IsObject);
            var enKeys = new HashSet<string>(en.Properties.Select(p => p.Key));
            var zhKeys = new HashSet<string>(zh.Properties.Select(p => p.Key));
            Assert.True(enKeys.SetEquals(zhKeys),
                "key mismatch — only en: " + string.Join(", ", enKeys.Except(zhKeys).OrderBy(x => x)) +
                "; only zh: " + string.Join(", ", zhKeys.Except(enKeys).OrderBy(x => x)));
            foreach (var p in en.Properties)
            {
                string e = p.Value.AsString("");
                string z = zh[p.Key].AsString("");
                Assert.False(string.IsNullOrWhiteSpace(e), p.Key + " empty in en");
                Assert.False(string.IsNullOrWhiteSpace(z), p.Key + " empty in zh");
                Assert.Equal(Placeholders(e), Placeholders(z));
            }
            Assert.True(enKeys.Count >= 100, "UI strings " + enKeys.Count);
            // no leftover layer/area strings in the simplified UI
            Assert.DoesNotContain(enKeys, k => k.StartsWith("Placemaker.Park.", StringComparison.Ordinal));
            Assert.DoesNotContain(enKeys, k => k.StartsWith("Placemaker.UI.Markers.", StringComparison.Ordinal));
        }

        [Fact]
        public void EveryBuiltInTemplateNameAndDescriptionIsTranslated()
        {
            string lang = LangDir();
            var zh = JsonValue.Parse(File.ReadAllText(Path.Combine(lang, "zh-HANS.ui.json")));
            foreach (var id in new[]
            {
                "tech-shenzhen", "industry-suzhou", "tourism-sanya", "agri-xinyang",
                "transit-zhengzhou", "water-wuhan", "port-shanghai",
            })
            {
                string name = zh["Placemaker.UI.Template." + id + ".Name"].AsString("");
                string desc = zh["Placemaker.UI.Template." + id + ".Desc"].AsString("");
                Assert.False(string.IsNullOrWhiteSpace(name), id + " name");
                Assert.False(string.IsNullOrWhiteSpace(desc), id + " desc");
                Assert.Contains("·", name); // e.g. 科技城市 · 深圳
            }
        }
    }
}
