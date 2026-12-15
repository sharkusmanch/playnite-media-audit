using System;
using System.IO;
using System.Linq;
using Playnite.SDK.Models;
using Xunit;

namespace MediaAudit.Tests
{
    public class RepairTests
    {
        [Fact]
        public void RetryWakeupRunsAtFirstFreeSlotOrKeepsEarlierScheduledPass()
        {
            var now = new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Utc);
            Assert.Null(MediaAuditPlugin.RetryDelay(null, now));
            Assert.Null(MediaAuditPlugin.RetryDelay(now.AddHours(4), now));
            Assert.Equal(TimeSpan.FromSeconds(1), MediaAuditPlugin.RetryDelay(now.AddSeconds(-3), now));
            Assert.Equal(TimeSpan.FromSeconds(61), MediaAuditPlugin.RetryDelay(now.AddMilliseconds(60100), now));
        }

        [Fact]
        public void ExistingProfilesGetBoundedRepairsAndPriorityByDefault()
        {
            var settings = new MediaAuditSettings();
            Assert.True(settings.PreferNewGames);
            Assert.Equal(5, settings.MaxRetriesPerWindow);
            Assert.Equal(60, settings.RetryWindowMinutes);
            Assert.True(settings.VerifySettings(out var errors));
            Assert.Empty(errors);
            settings.MaxRetriesPerWindow = 0;
            settings.RetryWindowMinutes = 1;
            Assert.True(settings.VerifySettings(out errors));
        }

        [Fact]
        public void SettingChangesLeaveExistingBackoffHistoryIntactWhenThrottled()
        {
            var gameId = Guid.NewGuid();
            var now = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
            try
            {
                var backoff = new RepairBackoff(path);
                backoff.Miss(gameId, MediaType.Trailer, now);
                backoff.Save();
                var before = File.ReadAllBytes(path);
                Assert.True(backoff.Due(gameId, MediaType.Trailer, now.AddDays(1), false));
                var paused = new RepairBudget(path + ".history", 0, 60);
                Assert.False(paused.TryStart(now.AddDays(1)));
                Assert.Equal(1, paused.Deferred);
                backoff.Save();
                Assert.Equal(before, File.ReadAllBytes(path));
                Assert.False(File.Exists(path + ".history"));
            }
            finally
            {
                File.Delete(path);
                File.Delete(path + ".history");
            }
        }

        [Fact]
        public void GlobalRepairLimitRollsAcrossPassesRestartsAndSettingChanges()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
            var now = new DateTime(2026, 1, 1, 10, 45, 0, DateTimeKind.Utc);
            try
            {
                var limit = new RepairBudget(path, 2, 60);
                Assert.True(limit.TryStart(now));
                Assert.True(limit.TryStart(now.AddMinutes(20)));
                limit = new RepairBudget(path, 2, 60);
                Assert.False(limit.TryStart(now.AddMinutes(59)));
                Assert.Equal(now.AddHours(1), limit.ResumeUtc);
                Assert.True(limit.TryStart(now.AddHours(1)));
                Assert.Equal(now.AddMinutes(80), limit.ResumeUtc);
                Assert.False(new RepairBudget(path, 2, 60).TryStart(now.AddMinutes(79)));
                Assert.True(new RepairBudget(path, 2, 60).TryStart(now.AddMinutes(80)));
                Assert.False(new RepairBudget(path, 1, 120).TryStart(now.AddMinutes(90)));
                Assert.True(new RepairBudget(path, 1, 10).TryStart(now.AddMinutes(90)));
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void FailedReservationWriteStopsWorkWithoutOverwritingHistory()
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
            try
            {
                File.WriteAllText(path, "[]");
                var budget = new RepairBudget(path, 5, 60);
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.False(budget.TryStart(DateTime.UtcNow));
                Assert.True(budget.HistoryUnavailable);
                Assert.False(budget.TryStart(DateTime.UtcNow));
                Assert.Equal("[]", File.ReadAllText(path));
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void ClockRollbackAndRestartCannotReturnExtraRepairSlots()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
            var now = DateTime.UtcNow;
            try
            {
                var budget = new RepairBudget(path, 2, 60);
                Assert.True(budget.TryStart(now));
                Assert.True(budget.TryStart(now.AddMinutes(-10)));
                Assert.False(budget.TryStart(now.AddMinutes(49)));
                Assert.Equal(now.AddMinutes(50), budget.ResumeUtc);
                Assert.False(new RepairBudget(path, 2, 60).TryStart(now.AddMinutes(49)));
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void PreferNewCanBeDisabledToPreserveVisibleGamesFirst()
        {
            var visible = new Game { Id = Guid.NewGuid(), Hidden = false };
            var hidden = new Game { Id = Guid.NewGuid(), Added = DateTime.Now, Hidden = true };
            var backoff = new RepairBackoff(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
            var priority = new System.Collections.Generic.HashSet<Guid> { hidden.Id };
            var games = new[] { hidden, visible };
            Assert.Equal(visible.Id, RepairBatch.Order(games, backoff, priority, false).First().Game.Id);
            Assert.Equal(hidden.Id, RepairBatch.Order(games, backoff, priority, true).First().Game.Id);
        }

        [Fact]
        public void ZeroPausesAllRepairs()
        {
            var limit = new RepairBudget(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"), 0, 60);
            Assert.False(limit.TryStart(DateTime.UtcNow));
            Assert.False(limit.TryStart(DateTime.UtcNow));
            Assert.Equal(2, limit.Deferred);
            Assert.Null(limit.ResumeUtc);
        }

        [Fact]
        public void NewInstallAndLatestAdditionGoFirstAndMixedGamesKeepTheirFreshFields()
        {
            var old = new Game { Id = Guid.NewGuid(), Added = new DateTime(2018, 1, 1) };
            var recent = new Game { Id = Guid.NewGuid(), Added = new DateTime(2026, 1, 1) };
            var installed = new Game { Id = Guid.NewGuid(), Added = null };
            var backoff = new RepairBackoff(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
            backoff.Miss(recent.Id, MediaType.Trailer, DateTime.UtcNow);
            var games = new[] { old, recent, installed };
            var priority = new System.Collections.Generic.HashSet<Guid> { installed.Id };
            var work = RepairBatch.Order(games, backoff, priority, true).ToList();
            Assert.Equal(new[] { installed.Id, recent.Id, old.Id, recent.Id }, work.Select(w => w.Game.Id));
            Assert.False(work[1].IsRetry);
            Assert.Contains(MediaType.Cover, work[1].Types);
            Assert.DoesNotContain(MediaType.Trailer, work[1].Types);
            Assert.True(work[3].IsRetry);
            Assert.Equal(new[] { MediaType.Trailer }, work[3].Types);
            Assert.Equal(old.Id, RepairBatch.Order(games, backoff, priority, false).First().Game.Id);
        }

        [Fact]
        public void ReadsSavedFieldOrderIncludingOfficialStoreAndRespectsDisabledImports()
        {
            var first = Guid.NewGuid();
            var last = Guid.NewGuid();
            var json = "{\"MetadataSettings\":{\"Icon\":{\"Import\":false,\"Sources\":[\"" + first +
                "\"]},\"CoverImage\":{\"Import\":true,\"Sources\":[\"" + first + "\",\"" + Guid.Empty +
                "\",\"" + last + "\"]},\"BackgroundImage\":{\"Sources\":[\"" + last + "\"]}}}";
            var orders = ArtworkRepair.ReadPriorities(json);
            Assert.Equal(new[] { first, Guid.Empty, last }, orders["CoverImage"]);
            Assert.Equal(new[] { last }, orders["BackgroundImage"]);
            Assert.False(orders.ContainsKey("Icon"));
        }

        [Fact]
        public void BackoffIsPerItemAndSurvivesRestarts()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
            var id = Guid.NewGuid();
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                var retries = new RepairBackoff(path);
                foreach (var days in new[] { 1, 3, 7, 14, 30, 30 })
                {
                    Assert.True(retries.Due(id, MediaType.Trailer, now, false));
                    Assert.Equal(days, retries.Miss(id, MediaType.Trailer, now));
                    retries.Save();
                    retries = new RepairBackoff(path);
                    Assert.True(retries.Due(id, MediaType.Cover, now, false));
                    Assert.True(retries.Due(Guid.NewGuid(), MediaType.Trailer, now, false));
                    Assert.True(retries.Due(id, MediaType.Trailer, now, true));
                    now = now.AddDays(days);
                    Assert.False(retries.Due(id, MediaType.Trailer, now.AddSeconds(-1), false));
                }
                retries.Clear(id, MediaType.Trailer);
                retries.Save();
                retries = new RepairBackoff(path);
                Assert.True(retries.Due(id, MediaType.Trailer, now.AddDays(-1), false));
                Assert.Equal(1, retries.Miss(id, MediaType.Trailer, now));
            }
            finally { File.Delete(path); }
        }

        [Theory]
        [InlineData("Pokémon Sun", "Pokémon Sun & Pokémon Moon - Launch Trailer (Nintendo 3DS)", true)]
        [InlineData("Pokémon Moon", "Pokémon Sun & Pokémon Moon - Launch Trailer (Nintendo 3DS)", true)]
        [InlineData("Pokémon Sun", "Pokémon Ultra Sun & Pokémon Ultra Moon - Launch Trailer (Nintendo 3DS)", false)]
        [InlineData("Pokémon Sun", "Pokémon Sun & Pokémon Moon - Legendaries Trailer (Nintendo 3DS)", false)]
        [InlineData("Super Mario Sunshine", "Super Mario Sunshine™ – Nintendo GameCube – Nintendo Classics", true)]
        [InlineData("Super Mario Sunshine", "Super Mario Sunshine Anniversary Edition – Nintendo GameCube – Nintendo Classics", false)]
        public void NintendoReleaseTrailersRequireExactGameAndPublisher(string game, string title, bool expected)
        {
            Assert.Equal(expected, MediaMatch.OfficialTrailer(game, title, "Nintendo of America", true, "UCGIY_O-8vW4rfX98KlMkvRg"));
            Assert.False(MediaMatch.OfficialTrailer(game, title, "Nintendo of America", true, "OtherChannel"));
            Assert.False(MediaMatch.OfficialTrailer(game, title, "Nintendo of America", false, "UCGIY_O-8vW4rfX98KlMkvRg"));
        }

        [Fact]
        public void ExistingUsersMustOptIn()
        {
            Assert.False(new MediaAuditSettings().AutoRepairInstalled);
            Assert.False(new MediaAuditSettings().ReplaceLowQualityArtwork);
        }

        [Theory]
        [InlineData("Esoteric Ebb - Official Launch Trailer", "Esoteric Ebb", true, true)]
        [InlineData("Esoteric Ebb II - Official Trailer", "Esoteric Ebb", true, false)]
        [InlineData("Esoteric Ebb - Official Trailer", "Trailer Compilations", true, false)]
        [InlineData("Esoteric Ebb - Official Trailer", "Esoteric Ebb", false, false)]
        [InlineData("Esoteric Ebb - Official Trailer Reaction", "Xbox", true, false)]
        public void RequiresMatchingTitleAndPublisher(string title, string channel, bool verified, bool accepted)
        {
            Assert.Equal(accepted, MediaMatch.OfficialTrailer("Esoteric Ebb", title, channel, verified));
        }

        [Fact]
        public void SteamPrefersLaunchAndRejectsUntrustedOrDlcVideos()
        {
            var data = @"{""42"":{""data"":{""movies"":[
                {""name"":""Launch Trailer"",""hls_h264"":""https://steamstatic.com.example/video""},
                {""name"":""DLC Launch Trailer"",""dash_h264"":""https://video.steamstatic.com/dlc""},
                {""name"":""Teaser"",""mp4"":{""max"":""https://video.steamstatic.com/teaser""}},
                {""name"":""Launch Trailer"",""hls_h264"":""https://video.steamstatic.com/master.m3u8""}
            ]}}}";
            Assert.Equal("https://video.steamstatic.com/master.m3u8", SteamMedia.TrailerUrl(data, "42"));
            Assert.Null(SteamMedia.TrailerUrl(data, "777"));
            Assert.Null(SteamMedia.TrailerUrl(@"{""42"":{""success"":false}}", "42"));
        }

        [Fact]
        public void UnknownOrMissingMediaDoesNotQualifyAsABadImage()
        {
            var id = Guid.NewGuid();
            var scan = new ScanResult();
            scan.Issues.Add(new MediaIssue { GameId = id, MediaType = MediaType.Cover, IssueType = IssueType.Missing });
            Assert.False(MediaRepair.FailedQuality(scan, id, MediaType.Cover));
            scan.Issues.Add(new MediaIssue { GameId = id, MediaType = MediaType.Cover, IssueType = IssueType.LowResolution });
            Assert.True(MediaRepair.FailedQuality(scan, id, MediaType.Cover));
            Assert.False(MediaRepair.FailedQuality(scan, Guid.NewGuid(), MediaType.Cover));
            scan.MarkIndeterminate(id, MediaType.Cover);
            Assert.False(MediaRepair.FailedQuality(scan, id, MediaType.Cover));
        }

        [Theory]
        [InlineData(300, 300, true)]
        [InlineData(299, 299, false)]
        [InlineData(600, 900, false)]
        [InlineData(1000, 1000, false)]
        public void RejectArtworkThatWouldFailTheAudit(int w, int h, bool ok)
        {
            var limits = new MediaStandards
            {
                ExpectedAspectRatio = 1,
                AspectRatioTolerance = .1,
                MinWidth = 300,
                MinHeight = 300,
                MaxWidth = 900,
                MaxHeight = 900
            };
            Assert.Equal(ok, ArtworkRepair.Fits(w, h, limits));
        }

        [Fact]
        public void BackupStoresOriginalAndReferenceBeforeReplacement()
        {
            var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(folder);
            try
            {
                string file = Path.Combine(folder, "cover.png");
                File.WriteAllText(file, "custom image");
                var path = MediaRepair.Backup(folder, Guid.NewGuid(), "CoverImage", file, "game/cover.png");
                File.WriteAllText(file, "new file");
                Assert.Equal("custom image", File.ReadAllText(path));
                Assert.Equal("game/cover.png", File.ReadAllText(Path.Combine(Path.GetDirectoryName(path), "reference.txt")));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [Theory]
        [InlineData("Pokémon Sun", "Pokemon Sun", true)]
        [InlineData("Mafia: The Old Country", "Mafia™: The Old Country", true)]
        [InlineData("Ebb", "Esoteric Ebb", false)]
        [InlineData("Mafia", "Mafia II", false)]
        [InlineData("Game", "Game Demo", false)]
        [InlineData("Game", "Game - Definitive Edition", false)]
        public void TitleMatchIsExact(string name, string candidate, bool matches)
        {
            Assert.Equal(matches, MediaMatch.SameTitle(name, candidate));
        }

        [Theory]
        [InlineData("https://store.steampowered.com/app/1234/My_Game/", "1234")]
        [InlineData("https://store.steampowered.com.evil.example/app/1234/", null)]
        [InlineData("https://store.steampowered.com/app/123x", null)]
        [InlineData("https://store.steampowered.com/sub/123/", null)]
        public void OnlySteamAppLinksSupplyIds(string url, string expected)
        {
            Assert.Equal(expected, MediaMatch.AppId(url));
        }

        [Fact]
        public void InstallChangesScheduleRepairWithoutArtworkUpdates()
        {
            Assert.True(MediaRepair.NeedsCheck(false, true));
            Assert.False(MediaRepair.NeedsCheck(true, false));
            Assert.False(MediaRepair.NeedsCheck(true, true));
        }

        [Fact]
        public void FileThatArrivesDuringDownloadWins()
        {
            var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, "VideoTrailer.mp4");
            var staged = Path.Combine(folder, "download.mp4");
            try
            {
                File.WriteAllText(staged, "new");
                File.WriteAllText(target, "curated");
                Assert.False(MediaRepair.Publish(staged, target));
                Assert.Equal("curated", File.ReadAllText(target));
                File.Delete(target);
                Assert.True(MediaRepair.Publish(staged, target));
                Assert.Equal("new", File.ReadAllText(target));
            }
            finally
            {
                File.Delete(target);
                File.Delete(staged);
                Directory.Delete(folder);
            }
        }
    }
}
