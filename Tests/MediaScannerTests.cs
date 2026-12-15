using Playnite.SDK.Models;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace MediaAudit.Tests
{
    // Exercise the real scanner against a private directory. No Playnite profile,
    // network access or live library is needed.
    public class MediaScannerTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "MediaAuditTests-" + Guid.NewGuid().ToString("N"));
        private readonly Game _game = new Game { Id = Guid.NewGuid(), Name = "Test game", IsInstalled = true };
        private readonly MediaAuditSettings _settings = new MediaAuditSettings
        {
            CoverAspectRatio = 1,
            CoverAspectRatioTolerance = .1,
            CoverMinWidth = 300,
            CoverMinHeight = 300
        };

        private string Extra => Path.Combine(_root, "ExtraMetadata", "games", _game.Id.ToString());
        private string Music => Path.Combine(_root, "ExtraMetadata", "PlayniteSound", "games", _game.Id.ToString());

        public MediaScannerTests()
        {
            Directory.CreateDirectory(Extra);
            Directory.CreateDirectory(Music);
        }

        public void Dispose() => Directory.Delete(_root, true);

        private MediaScanner Scanner() => new MediaScanner(_root, reference => Path.Combine(_root, reference), _settings);
        private ScanResult Scan() => Scanner().ScanGames(new[] { _game });

        private string Png(string name, int width, int height)
        {
            using (var image = new Bitmap(width, height))
                image.Save(Path.Combine(_root, name), ImageFormat.Png);
            return name;
        }

        [Theory]
        [InlineData(300, 300, true)]
        [InlineData(330, 300, true)]
        [InlineData(360, 400, true)]
        [InlineData(331, 300, false)]
        [InlineData(359, 400, false)]
        [InlineData(299, 299, false)]
        public void ScanAndRepairAgreeOnInclusiveCoverThresholds(int width, int height, bool valid)
        {
            _game.CoverImage = Png("cover.png", width, height);
            var result = Scan();
            Assert.False(result.IsIndeterminate(_game.Id, MediaType.Cover));
            Assert.Equal(valid, result.Issues.Count == 0);
            Assert.Equal(valid, ArtworkRepair.Fits(width, height, Scanner().GetStandards(MediaType.Cover)));
        }

        [Fact]
        public void OneImageMayHaveTwoIssuesAndOneTag()
        {
            _game.CoverImage = Png("cover.png", 200, 400);
            var issues = Scan().Issues;
            Assert.Equal(new[] { IssueType.BadAspectRatio, IssueType.LowResolution }, issues.Select(i => i.IssueType));
            Assert.All(issues, i =>
            {
                Assert.Equal(200, i.Width);
                Assert.Equal(400, i.Height);
                Assert.Equal(_game.Id, i.GameId);
                Assert.Equal(MediaType.Cover, i.MediaType);
            });
            Assert.Single(issues.Select(i => i.MediaType).Distinct());
        }

        [Theory]
        [InlineData(32, true)]
        [InlineData(128, true)]
        [InlineData(129, false)]
        public void IconSizeLimitsAreInclusive(int size, bool valid)
        {
            _settings.IconMinSize = 32;
            _settings.IconMaxSize = 128;
            _game.Icon = Png("icon.png", size, size);
            var result = Scan();
            Assert.Equal(valid, result.Issues.Count == 0);
            if (!valid)
                Assert.Equal(IssueType.HighResolution, result.Issues.Single().IssueType);
            _settings.IconMaxSize = 0;
            Assert.Empty(Scan().Issues);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("missing.png")]
        public void AbsentAndDanglingImagesRespectReportMissingAndDisabledChecks(string reference)
        {
            _game.CoverImage = reference;
            _settings.CheckIcons = _settings.CheckBackgrounds = false;
            _settings.ReportMissing = true;
            Assert.Equal(IssueType.Missing, Scan().Issues.Single().IssueType);
            _settings.ReportMissing = false;
            Assert.Empty(Scan().Issues);
            _settings.ReportMissing = true;
            _settings.CheckCovers = false;
            Assert.Empty(Scan().Issues);
        }

        [Fact]
        public void InstallationAndImageChangesTriggerLocalAuditButTagChangesDoNot()
        {
            var before = new Game { IsInstalled = false };
            var after = new Game { IsInstalled = true };
            Assert.True(MediaScanner.ShouldScanUpdate(before, after));
            before.IsInstalled = true;
            after.TagIds = new System.Collections.Generic.List<Guid> { Guid.NewGuid() };
            Assert.False(MediaScanner.ShouldScanUpdate(before, after));
            after.BackgroundImage = "background.png";
            Assert.True(MediaScanner.ShouldScanUpdate(before, after));
            after.BackgroundImage = null;
            after.Icon = "icon.png";
            Assert.True(MediaScanner.ShouldScanUpdate(before, after));
            after.Icon = null;
            after.CoverImage = "cover.png";
            Assert.True(MediaScanner.ShouldScanUpdate(before, after));
        }

        [Fact]
        public void LockedArtworkPreservesTagsAndDoesNotMaskAMissingTrailer()
        {
            _game.BackgroundImage = Png("locked.png", 20, 20);
            _settings.CheckTrailers = true;
            using (File.Open(Path.Combine(_root, _game.BackgroundImage), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var result = Scan();
                Assert.True(result.IsIndeterminate(_game.Id, MediaType.Background));
                Assert.Equal(MediaType.Trailer, result.Issues.Single().MediaType);
                Assert.False(MediaRepair.FailedQuality(result, _game.Id, MediaType.Background));
            }
            Assert.True(MediaRepair.FailedQuality(Scan(), _game.Id, MediaType.Background));
        }

        [Fact]
        public void GameLaunchStopsTheScanBeforeReadingAnotherGame()
        {
            using (var cancel = new System.Threading.CancellationTokenSource())
            {
                int reads = 0;
                var scanner = new MediaScanner(_root, reference =>
                {
                    reads++;
                    cancel.Cancel();
                    return reference;
                }, _settings);
                _game.Icon = Png("one.png", 64, 64);
                var next = new Game { Id = Guid.NewGuid(), Icon = Png("two.png", 64, 64) };
                Assert.Throws<OperationCanceledException>(() => scanner.ScanGames(new[] { _game, next }, cancel.Token));
                Assert.Equal(1, reads);
            }
        }

        [Fact]
        public void AccessDeniedOnMusicDirectoryPreservesTagAndOtherFindings()
        {
            _settings.CheckGameMusic = _settings.CheckTrailers = true;
            var unreadable = Directory.GetAccessControl(Music);
            FileSystemAccessRule deny;
            using (var current = WindowsIdentity.GetCurrent())
                deny = new FileSystemAccessRule(current.User, FileSystemRights.ListDirectory, AccessControlType.Deny);
            unreadable.AddAccessRule(deny);
            try
            {
                Directory.SetAccessControl(Music, unreadable);
                var result = Scan();
                Assert.True(result.IsIndeterminate(_game.Id, MediaType.GameMusic));
                Assert.Equal(MediaType.Trailer, Assert.Single(result.Issues).MediaType);
            }
            finally
            {
                var restore = Directory.GetAccessControl(Music);
                restore.RemoveAccessRuleSpecific(deny);
                Directory.SetAccessControl(Music, restore);
            }
        }

        [Fact]
        public void UnusableFilePathKeepsTagAndDoesNotInventAMissingImage()
        {
            _settings.ReportMissing = true;
            _game.Icon = "local.png";
            var scanner = new MediaScanner(_root, _ => "unusable\0path", _settings);
            var result = scanner.ScanGames(new[] { _game });
            Assert.True(result.IsIndeterminate(_game.Id, MediaType.Icon));
            Assert.DoesNotContain(result.Issues, i => i.MediaType == MediaType.Icon);
        }

        [Fact]
        public void RemoteAndUnresolvedReferencesKeepTagsWhileOtherChecksContinue()
        {
            _game.CoverImage = "https://example.invalid/cover";
            _game.Icon = "unresolved";
            _settings.ReportMissing = true;
            var result = new MediaScanner(_root, reference => null, _settings).ScanGames(new[] { _game });
            Assert.True(result.IsIndeterminate(_game.Id, MediaType.Icon));
            Assert.True(result.IsIndeterminate(_game.Id, MediaType.Cover));
            Assert.Equal(MediaType.Background, result.Issues.Single().MediaType);
        }

        [Fact]
        public void LocalNameBeginningWithHttpIsStillScanned()
        {
            _game.CoverImage = Png("http-cover.png", 20, 20);
            Assert.Equal(IssueType.LowResolution, Scan().Issues.Single().IssueType);
        }

        [Fact]
        public void CorruptArtworkCannotAuthorizeReplacementOrBlockOtherGames()
        {
            _game.Icon = "corrupt.png";
            File.WriteAllText(Path.Combine(_root, _game.Icon), "invalid");
            var other = new Game { Id = Guid.NewGuid(), CoverImage = Png("small.png", 200, 200) };
            var result = Scanner().ScanGames(new[] { _game, other });
            Assert.True(result.IsIndeterminate(_game.Id, MediaType.Icon));
            Assert.False(MediaRepair.FailedQuality(result, _game.Id, MediaType.Icon));
            Assert.Equal(other.Id, result.Issues.Single().GameId);
        }

        [Fact]
        public void FilterMatchesOverrideInstalledOnlyForAllExtraMediaChecks()
        {
            _settings.UseFilterPresets = true;
            _game.IsInstalled = false;
            _settings.CheckLogos = _settings.CheckTrailers = _settings.CheckMicrotrailers = _settings.CheckGameMusic = true;
            Assert.Equal(new[] { MediaType.Logo, MediaType.Trailer, MediaType.Microtrailer, MediaType.GameMusic },
                Scan().Issues.Select(i => i.MediaType));
        }

        [Fact]
        public void InstalledOnlyAppliesSeparatelyToEveryExtraMediaType()
        {
            _settings.CheckLogos = _settings.CheckTrailers = _settings.CheckMicrotrailers = _settings.CheckGameMusic = true;
            _game.IsInstalled = false;
            var types = new[] { MediaType.Logo, MediaType.Trailer, MediaType.Microtrailer, MediaType.GameMusic };
            var skipped = Scan();
            Assert.Empty(skipped.Issues);
            Assert.All(types, t => Assert.True(skipped.IsIndeterminate(_game.Id, t)));
            _settings.MicrotrailerInstalledOnly = false;
            Assert.Equal(MediaType.Microtrailer, Scan().Issues.Single().MediaType);
            _game.IsInstalled = true;
            Assert.Equal(types, Scan().Issues.Select(i => i.MediaType));
        }

        [Theory]
        [InlineData("VideoTrailer.mp4", MediaType.Trailer)]
        [InlineData("VideoMicrotrailer.mp4", MediaType.Microtrailer)]
        [InlineData("theme.MP3", MediaType.GameMusic)]
        public void EmptyMediaCannotClearAMissingFileTag(string name, MediaType type)
        {
            _settings.CheckTrailers = type == MediaType.Trailer;
            _settings.CheckMicrotrailers = type == MediaType.Microtrailer;
            _settings.CheckGameMusic = type == MediaType.GameMusic;
            var path = Path.Combine(type == MediaType.GameMusic ? Music : Extra, name);
            File.WriteAllBytes(path, new byte[0]);
            Assert.Equal(type, Scan().Issues.Single().MediaType);
            File.WriteAllBytes(path, new byte[] { 1 });
            Assert.Empty(Scan().Issues);
        }

        [Theory]
        [InlineData("song.mp3")]
        [InlineData("theme.MP3")]
        [InlineData("theme.flac")]
        [InlineData("theme.ogg")]
        [InlineData("theme.spc")]
        public void UniPlaySongFilesCountForTheMatchingGame(string name)
        {
            _settings.CheckGameMusic = true;
            var root = Path.Combine(_root, "ExtraMetadata", "UniPlaySong", "Games");
            var dir = Directory.CreateDirectory(Path.Combine(root, _game.Id.ToString())).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString())).FullName;
            File.WriteAllText(Path.Combine(other, name), "another game");
            File.WriteAllText(Path.Combine(dir, "song.mp3.part"), "partial file");
            File.WriteAllText(Path.Combine(dir, "song.mp3part"), "partial file");
            File.WriteAllText(Path.Combine(dir, "metadata.txt"), "title");
            File.WriteAllText(Path.Combine(dir, name), "");
            Assert.Equal(MediaType.GameMusic, Scan().Issues.Single().MediaType);
            File.WriteAllText(Path.Combine(dir, name), "track");
            var result = Scan();
            Assert.Empty(result.Issues);
            Assert.False(result.IsIndeterminate(_game.Id, MediaType.GameMusic));
        }

        [Fact]
        public void PlayniteSoundStillCountsWhenUniPlaySongHasOnlyMetadata()
        {
            _settings.CheckGameMusic = true;
            var dir = Directory.CreateDirectory(Path.Combine(_root, "ExtraMetadata", "UniPlaySong", "Games", _game.Id.ToString()));
            File.WriteAllText(Path.Combine(dir.FullName, "title.txt"), "song title");
            File.WriteAllText(Path.Combine(Music, "title.mp3"), "track");
            Assert.Empty(Scan().Issues);
        }

        [Fact]
        public void MusicRequiresExactMp3ExtensionAndAcceptsAnyNonEmptyTrack()
        {
            _settings.CheckGameMusic = true;
            File.WriteAllText(Path.Combine(Music, "track.mp3part"), "partial");
            Assert.Equal(MediaType.GameMusic, Scan().Issues.Single().MediaType);
            File.WriteAllText(Path.Combine(Music, "intro.mp3"), "");
            File.WriteAllText(Path.Combine(Music, "theme.mp3"), "track");
            Assert.Empty(Scan().Issues);
        }

        [Fact]
        public void LogoMustBeUnderCorrectGameAndMeetItsOwnStandards()
        {
            _settings.CheckLogos = true;
            _settings.LogoAspectRatio = 2;
            _settings.LogoAspectRatioTolerance = .1;
            _settings.LogoMinWidth = 300;
            _settings.LogoMinHeight = 150;
            Png("Logo.png", 300, 150);
            Assert.Equal(IssueType.Missing, Scan().Issues.Single().IssueType);
            Png(Path.Combine(Extra, "Logo.png"), 300, 300);
            Assert.Equal(IssueType.BadAspectRatio, Scan().Issues.Single().IssueType);
            Png(Path.Combine(Extra, "Logo.png"), 300, 150);
            Assert.Empty(Scan().Issues);
        }
    }
}
