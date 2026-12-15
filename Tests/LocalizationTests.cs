using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using Xunit;

namespace MediaAudit.Tests
{
    public class LocalizationTests
    {
        private static readonly string Folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Localization");

        private static Dictionary<string, string> Read(string locale)
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.Load(Path.Combine(Folder, locale + ".xaml"));
            var strings = new Dictionary<string, string>();
            foreach (var item in doc.DocumentElement.ChildNodes.OfType<XmlElement>())
            {
                var key = item.GetAttribute("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
                Assert.False(string.IsNullOrWhiteSpace(key), locale);
                Assert.False(string.IsNullOrWhiteSpace(item.InnerText), locale + " " + key);
                strings.Add(key, item.InnerText);
            }
            return strings;
        }

        public static IEnumerable<object[]> Locales()
        {
            return Directory.EnumerateFiles(Folder, "*.xaml")
                .Select(Path.GetFileNameWithoutExtension).Where(locale => locale != "en_US")
                .Select(locale => new object[] { locale });
        }

        private static string[] Placeholders(string text) =>
            Regex.Matches(text, @"\{\d+\}").Cast<Match>().Select(m => m.Value).OrderBy(s => s).ToArray();

        [Theory]
        [MemberData(nameof(Locales))]
        public void AllLanguagesIncludeEveryLabelAndKeepFormatArguments(string locale)
        {
            var english = Read("en_US");
            var translated = Read(locale);
            Assert.Equal(english.Keys.OrderBy(k => k), translated.Keys.OrderBy(k => k));
            foreach (var entry in english)
            {
                var text = translated[entry.Key];
                Assert.Equal(Placeholders(entry.Value), Placeholders(text));
                if (entry.Value.Contains("{0}"))
                    string.Format(CultureInfo.InvariantCulture, text, 5, "details");
                if (entry.Key.Contains("Repair") || entry.Key.Contains("Retry") || entry.Key.Contains("_Filter_") ||
                    entry.Key.EndsWith("_SearchYouTube"))
                    Assert.NotEqual(entry.Value, text);
            }
            Assert.Contains("repair-retries.json", translated["LOC_MediaAudit_RepairHistoryError"]);
            Assert.Contains("repair-retry-history.json", translated["LOC_MediaAudit_RepairHistoryError"]);
            Assert.Contains("0", translated["LOC_MediaAudit_Settings_RetryHint"]);
        }

        [Fact]
        public void SummaryUsesLocalizedMediaNamesAndCounts()
        {
            var strings = Read("es_ES");
            var scan = new ScanResult();
            scan.Issues.Add(new MediaIssue { MediaType = MediaType.Cover });
            scan.Issues.Add(new MediaIssue { MediaType = MediaType.Cover });
            scan.Issues.Add(new MediaIssue { MediaType = MediaType.GameMusic });
            Assert.Equal("Carátulas × 2, Música del juego × 1", MediaAuditPlugin.IssueSummary(scan, key => strings[key]));
        }

        [Fact]
        public void OnlyNewProfilesReceiveLocalizedTagDefaults()
        {
            var strings = Read("es_ES");
            var fresh = new MediaAuditSettings(null, key => strings[key]);
            Assert.Equal("Falta el tráiler", fresh.TrailerTagName);
            var saved = new MediaAuditSettings { CoverTagName = "My custom cover tag" };
            var upgraded = new MediaAuditSettings(saved, key => strings[key]);
            Assert.Equal("My custom cover tag", upgraded.CoverTagName);
            Assert.Equal(saved.TrailerTagName, upgraded.TrailerTagName);
        }

        [Fact]
        public void EveryMediaTypeHasASummaryLabelAndDistinctDefaultTag()
        {
            var keys = Read("en_US");
            foreach (var type in Enum.GetNames(typeof(MediaType)))
            {
                Assert.True(keys.ContainsKey("LOC_MediaAudit_Media_" + type), type);
                Assert.True(keys.ContainsKey("LOC_MediaAudit_Tag_" + type), type);
            }
            foreach (var locale in Locales())
            {
                var entries = Read((string)locale[0]);
                var tags = Enum.GetNames(typeof(MediaType)).Select(t => entries["LOC_MediaAudit_Tag_" + t]).ToList();
                Assert.Equal(tags.Count, tags.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            }
        }
    }
}
