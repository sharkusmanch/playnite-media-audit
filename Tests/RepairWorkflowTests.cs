using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaAudit.Tests
{
    public sealed class RepairWorkflowTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "Audit-" + Guid.NewGuid().ToString("N"));
        private readonly Game _game = new Game { Id = Guid.NewGuid(), IsInstalled = true, Name = "Local fixture" };
        private readonly MediaAuditSettings _settings = new MediaAuditSettings
        {
            RepairTrailers = false,
            RepairLogos = false,
            RepairArtwork = true,
            ReplaceLowQualityArtwork = true,
            MaxRetriesPerWindow = 5,
            CoverMinWidth = 300,
            CoverMinHeight = 300,
            CoverAspectRatio = 1
        };
        private string State => Path.Combine(_root, "repair-retries.json");
        private string ImagePath => Path.Combine(_root, "cover.png");
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly IPlayniteAPI _api;
        private Action _provider;
        private Action _onRead;
        private readonly List<Plugin> _plugins = new List<Plugin>();

        // Stand in only for Playnite's host services. The worker runs real scans,
        // field selection, backoff, file operations and budget accounting.
        private sealed class Host : RealProxy
        {
            private readonly RepairWorkflowTests _fixture;
            internal Host(RepairWorkflowTests fixture, Type type) : base(type) { _fixture = fixture; }
            public override IMessage Invoke(IMessage message)
            {
                var call = (IMethodCallMessage)message;
                var type = ((MethodInfo)call.MethodBase).ReturnType;
                object answer;
                switch (call.MethodName)
                {
                    case "get_Database":
                    case "get_Paths":
                    case "get_Games":
                    case "get_Addons":
                        answer = new Host(_fixture, type).GetTransparentProxy();
                        break;
                    case "get_ConfigurationPath":
                    case "get_ExtensionsDataPath": answer = _fixture._root; break;
                    case "GetFullFilePath": answer = call.Args[0]; break;
                    case "Get":
                        _fixture._onRead?.Invoke();
                        answer = _fixture._game;
                        break;
                    case "get_Plugins":
                        _fixture._provider?.Invoke();
                        answer = _fixture._plugins;
                        break;
                    default: throw new InvalidOperationException(call.MethodName);
                }
                return new ReturnMessage(answer, null, 0, call.LogicalCallContext, call);
            }
        }

        public RepairWorkflowTests()
        {
            Directory.CreateDirectory(_root);
            _api = (IPlayniteAPI)new Host(this, typeof(IPlayniteAPI)).GetTransparentProxy();
            const string source = @"{""Sources"":[""11111111-1111-1111-1111-111111111111""]}";
            File.WriteAllText(Path.Combine(_root, "config.json"), "{\"MetadataSettings\":{\"Icon\":" +
                source + ",\"CoverImage\":" + source + "}}");
            _game.Icon = Path.Combine(_root, "icon.png");
            using (var icon = new Bitmap(128, 128)) icon.Save(_game.Icon);
        }

        public void Dispose()
        {
            _cancel.Dispose();
            Directory.Delete(_root, true);
        }

        private async Task<bool> Run(bool manual = false, TrailerTools tools = null)
        {
            var scan = new MediaScanner(_api, _settings);
            var worker = new MediaRepair(_api, _settings, _root, _cancel.Token, () => !_settings.IsEditing, tools);
            var games = new[] { _game };
            return await worker.Run(games, scan.ScanGames(games), new RepairRequest { Manual = manual }, () => false,
                g => scan.ScanGames(new[] { g }));
        }

        private void PriorMiss()
        {
            var backoff = new RepairBackoff(State);
            backoff.Miss(_game.Id, MediaType.Cover, DateTime.UtcNow.AddDays(-2));
            backoff.Save();
        }

        [Theory]
        [InlineData("locked")]
        [InlineData("disabled")]
        [InlineData("replacement-off")]
        public async Task UnknownQualityDoesNotResetPausedRetries(string reason)
        {
            _settings.MaxRetriesPerWindow = 0;
            _game.CoverImage = ImagePath;
            using (var image = new Bitmap(100, 100)) image.Save(ImagePath);
            PriorMiss();
            var original = File.ReadAllBytes(State);
            _settings.CheckCovers = reason != "disabled";
            _settings.ReplaceLowQualityArtwork = reason != "replacement-off";
            using (reason == "locked" ? File.Open(ImagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                await Run();
            _settings.CheckCovers = _settings.ReplaceLowQualityArtwork = true;
            int requests = 0;
            _provider = () => requests++;
            await Run(true);
            Assert.Equal(0, requests);
            Assert.Equal(original, File.ReadAllBytes(State));
        }

        [Theory]
        [InlineData("{")]
        [InlineData("null")]
        [InlineData("{} trailing")]
        [InlineData(@"{""bad"":null}")]
        public async Task DamagedHistoryPreservedAndBlocksOutboundAttempts(string damaged)
        {
            File.WriteAllText(State, damaged);
            int requests = 0;
            _provider = () => requests++;
            await Run(true);
            Assert.Equal(0, requests);
            Assert.Equal(damaged, File.ReadAllText(State));
        }

        [Fact]
        public void ConcurrentLogoSurvivesDuringReplacementAndPreviousLogoHasBackup()
        {
            var target = Path.Combine(_root, "Logo.png");
            File.WriteAllText(target, "failed-original");
            File.WriteAllText(ImagePath, "candidate");
            var saved = MediaRepair.ReplaceLogo(_root, _game.Id, ImagePath, target, captured =>
            {
                Assert.Equal("failed-original", File.ReadAllText(captured));
                File.WriteAllText(target, "new-curated");
                return true;
            });
            Assert.False(saved);
            Assert.Equal("new-curated", File.ReadAllText(target));
            Assert.Equal("failed-original", File.ReadAllText(Assert.Single(
                Directory.GetFiles(_root, "original.png", SearchOption.AllDirectories))));
        }

        [Fact]
        public void FailedPublishRestoresCapturedLogoAndNewGoodLogoIsNeverReplaced()
        {
            var target = Path.Combine(_root, "Logo.png");
            File.WriteAllText(target, "good");
            Assert.False(MediaRepair.ReplaceLogo(_root, _game.Id, ImagePath, target, captured => false));
            Assert.Equal("good", File.ReadAllText(target));
            Assert.Throws<FileNotFoundException>(() =>
                MediaRepair.ReplaceLogo(_root, _game.Id, ImagePath, target, captured => true));
            Assert.Equal("good", File.ReadAllText(target));
        }

        [Fact]
        public async Task UninstalledMatchCanRepairButExcludedGameCannotSpendARetry()
        {
            _game.IsInstalled = false;
            _settings.UseFilterPresets = true;
            _settings.IncludedFilterPresetIds.Add(Guid.NewGuid());
            _settings.MaxRetriesPerWindow = 2;
            bool included = true;
            var scope = new GameScope(_settings, (id, game) => included);
            var repair = new MediaRepair(_api, _settings, _root, _cancel.Token, () => true, scope: scope);
            var games = new[] { _game };
            Assert.True(await repair.Run(games, new ScanResult(), new RepairRequest(), () => false, g => null));
            Assert.True(File.Exists(State));
            var original = File.ReadAllText(State);
            var charged = File.ReadAllText(BudgetFile);
            included = false;
            Assert.True(await repair.Run(games, new ScanResult(), new RepairRequest { Manual = true }, () => false, g => null));
            Assert.Equal(original, File.ReadAllText(State));
            Assert.Equal(charged, File.ReadAllText(BudgetFile));
        }

        private string BudgetFile => Path.Combine(_root, "repair-retry-history.json");

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GlobalLimitCoversInitialFieldsRetriesOtherGamesAndManualRuns(bool manualFirst)
        {
            _settings.MaxRetriesPerWindow = 1;
            _game.Icon = null;
            int requests = 0;
            _provider = () => requests++;
            await Run(manualFirst);
            Assert.Equal(1, requests);
            Assert.True(new RepairBackoff(State).IsRetry(_game.Id, MediaType.Icon));
            Assert.False(new RepairBackoff(State).IsRetry(_game.Id, MediaType.Cover));
            var budget = File.ReadAllText(BudgetFile);
            var misses = File.ReadAllText(State);
            await Run(true);
            _game.Id = Guid.NewGuid();
            await Run(!manualFirst);
            Assert.Equal(1, requests);
            Assert.Equal(budget, File.ReadAllText(BudgetFile));
            Assert.Equal(misses, File.ReadAllText(State));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ZeroStopsFirstAttemptsWithoutCreatingFailureHistory(bool manual)
        {
            _settings.MaxRetriesPerWindow = 0;
            int requests = 0;
            _provider = () => requests++;
            await Run(manual);
            Assert.Equal(0, requests);
            Assert.False(File.Exists(State));
            Assert.False(File.Exists(BudgetFile));
        }

        [Fact]
        public async Task UnreadableLimitHistoryBlocksNewItemsAndStaysIntact()
        {
            File.WriteAllText(BudgetFile, "damaged");
            int requests = 0;
            _provider = () => requests++;
            await Run(true);
            Assert.Equal(0, requests);
            Assert.Equal("damaged", File.ReadAllText(BudgetFile));
            Assert.False(File.Exists(State));
        }

        [Fact]
        public async Task IneligibleLogoLookupLeavesTheSlotForArtwork()
        {
            _settings.RepairLogos = true;
            _settings.MaxRetriesPerWindow = 1;
            int requests = 0;
            _provider = () => requests++;
            await Run();
            Assert.Equal(1, requests);
            Assert.False(new RepairBackoff(State).IsRetry(_game.Id, MediaType.Logo));
            Assert.True(new RepairBackoff(State).IsRetry(_game.Id, MediaType.Cover));
        }

        [Fact]
        public async Task LeavingPresetDuringProviderLookupDoesNotRecordAMissOrRescan()
        {
            _settings.UseFilterPresets = true;
            _settings.IncludedFilterPresetIds.Add(Guid.NewGuid());
            bool included = true;
            _provider = () => included = false;
            var scope = new GameScope(_settings, (id, game) => included);
            var worker = new MediaRepair(_api, _settings, _root, _cancel.Token, () => true, scope: scope);
            bool rescanned = false;
            Assert.True(await worker.Run(new[] { _game }, new ScanResult(), new RepairRequest(), () => false,
                game => { rescanned = true; return null; }));
            Assert.False(included);
            Assert.False(rescanned);
            Assert.False(File.Exists(State));
        }

        [Fact]
        public async Task LocalProviderPngWinsOverLowerPriorityProvider()
        {
            using (var image = new Bitmap(96, 96)) image.Save(ImagePath, ImageFormat.Png);
            await CheckProviderIcon(new MetadataFile(ImagePath), 96);
        }

        [Theory]
        [InlineData(false, 1280, 3840, 1280, 0)]
        [InlineData(true, 3840, 1920, 3840, 0)]
        [InlineData(true, 1280, 3840, 3840, 1)]
        [InlineData(true, 640, 1920, 640, 1)]
        [InlineData(true, 1920, 4032, 1920, 1)]
        public async Task BackgroundPreferenceRespectsShapeAndProviderOrder(
            bool prefer4K, int firstWidth, int secondWidth, int expectedWidth, int secondCalls)
        {
            Assert.False(_settings.Prefer4KBackgrounds);
            _settings.Prefer4KBackgrounds = prefer4K;
            _settings.BackgroundAspectRatio = 16.0 / 9;
            _settings.BackgroundAspectRatioTolerance = 0;
            _settings.BackgroundMinWidth = 16;
            _settings.BackgroundMinHeight = 9;
            var saved = new MediaAuditSettings(_settings, key => key);
            var first = BackgroundProvider(firstWidth);
            var next = BackgroundProvider(secondWidth);
            File.WriteAllText(Path.Combine(_root, "config.json"),
                "{\"MetadataSettings\":{\"BackgroundImage\":{\"Sources\":[\"" + first.Id + "\",\"" + next.Id + "\"]}}}");
            using (var client = new HttpClient())
            {
                var art = new ArtworkRepair(_api, saved, client, _cancel.Token);
                var path = await art.Download(_game, MetadataField.BackgroundImage, _root);
                Assert.Equal(1, first.Calls);
                Assert.Equal(secondCalls, next.Calls);
                using (var image = Image.FromFile(path))
                    Assert.Equal(expectedWidth, image.Width);
            }
        }

        private ImagePlugin BackgroundProvider(int width)
        {
            var path = Path.Combine(_root, Guid.NewGuid() + ".png");
            using (var image = new Bitmap(width, width == 4032 ? 3024 : width * 9 / 16))
                image.Save(path, ImageFormat.Png);
            var plugin = new ImagePlugin(_api, Guid.NewGuid(), new MetadataFile(path));
            _plugins.Add(plugin);
            return plugin;
        }

        private sealed class ImagePlugin : MetadataPlugin
        {
            private readonly MetadataFile _file;
            internal int Calls;
            internal ImagePlugin(IPlayniteAPI api, Guid id, MetadataFile file) : base(api) { Id = id; _file = file; }
            public override string Name => "Test provider";
            public override Guid Id { get; }
            public override List<MetadataField> SupportedFields => new List<MetadataField> { MetadataField.Icon, MetadataField.BackgroundImage };
            public override OnDemandMetadataProvider GetMetadataProvider(MetadataRequestOptions options)
            {
                Calls++;
                return new Provider(_file);
            }

            private sealed class Provider : OnDemandMetadataProvider
            {
                private readonly MetadataFile _file;
                internal Provider(MetadataFile file) { _file = file; }
                public override List<MetadataField> AvailableFields => new List<MetadataField> { MetadataField.Icon, MetadataField.BackgroundImage };
                public override MetadataFile GetIcon(GetMetadataFieldArgs args) => _file;
                public override MetadataFile GetBackgroundImage(GetMetadataFieldArgs args) => _file;
            }
        }

        private async Task CheckProviderIcon(MetadataFile file, int size)
        {
            var first = new ImagePlugin(_api, Guid.NewGuid(), file);
            var next = new ImagePlugin(_api, Guid.NewGuid(), null);
            _plugins.Add(first);
            _plugins.Add(next);
            File.WriteAllText(Path.Combine(_root, "config.json"),
                "{\"MetadataSettings\":{\"Icon\":{\"Sources\":[\"" + first.Id + "\",\"" + next.Id + "\"]}}}");
            using (var client = new HttpClient())
            {
                var art = new ArtworkRepair(_api, _settings, client, _cancel.Token);
                var path = await art.Download(_game, MetadataField.Icon, _root);
                Assert.Equal(1, first.Calls);
                Assert.Equal(0, next.Calls);
                Assert.NotNull(path);
                using (var image = Image.FromFile(path))
                    Assert.Equal(size, image.Width);
            }
        }

        [Theory]
        [InlineData(false, 256)]
        [InlineData(true, 256)]
        [InlineData(false, 128)]
        [InlineData(true, 128)]
        public async Task ProviderIconDecodesLargestEligibleFrameAndPublishesPng(bool dib, int maximum)
        {
            _settings.IconMaxSize = maximum;
            var frames = new List<byte[]>();
            foreach (int size in new[] { 16, 128, 256 })
            {
                using (var image = new Bitmap(size, size))
                using (var frame = new MemoryStream())
                {
                    if (dib)
                    {
                        var output = new BinaryWriter(frame);
                        output.Write(40);
                        output.Write(size);
                        output.Write(size * 2);
                        output.Write((short)1);
                        output.Write((short)32);
                        output.Write(new byte[24 + size * size * 4 + (size + 31) / 32 * 4 * size]);
                    }
                    else image.Save(frame, ImageFormat.Png);
                    frames.Add(frame.ToArray());
                }
            }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(new byte[] { 0, 0, 1, 0, 3, 0 });
                int offset = 6 + 3 * 16;
                int i = 0;
                foreach (byte size in new byte[] { 16, 128, 0 })
                {
                    writer.Write(new byte[] { size, size, 0, 0, 1, 0, 32, 0 });
                    writer.Write(frames[i].Length);
                    writer.Write(offset);
                    offset += frames[i++].Length;
                }
                foreach (var bytes in frames) writer.Write(bytes);
                await CheckProviderIcon(new MetadataFile("multi.ico", stream.ToArray()), maximum);
            }
        }

        [Fact]
        public async Task FirstUseOfMissingToolsDoesNotCreateBackoffOrBlockOtherFields()
        {
            _settings.RepairTrailers = true;
            int requests = 0;
            _provider = () => requests++;
            await Run(false, new TrailerTools(null, null, null, _cancel.Token));
            var saved = new RepairBackoff(State);
            Assert.Equal(1, requests);
            Assert.True(saved.IsRetry(_game.Id, MediaType.Cover));
            Assert.False(saved.IsRetry(_game.Id, MediaType.Trailer));
        }

        [Fact]
        public async Task MissingProbeLeavesTrailerRetryAndBudgetIntact()
        {
            _settings.RepairArtwork = false;
            _settings.RepairTrailers = true;
            _settings.MaxRetriesPerWindow = 1;
            var retries = new RepairBackoff(State);
            retries.Miss(_game.Id, MediaType.Trailer, DateTime.UtcNow.AddDays(-2));
            retries.Save();
            var before = File.ReadAllBytes(State);
            await Run(true, new TrailerTools(typeof(object).Assembly.Location, null, null, _cancel.Token));
            Assert.Equal(before, File.ReadAllBytes(State));
            Assert.False(File.Exists(Path.Combine(_root, "repair-retry-history.json")));
        }

        [Fact]
        public async Task LockedHistoryDefersOutboundWorkUntilReadable()
        {
            PriorMiss();
            var original = File.ReadAllBytes(State);
            int requests = 0;
            _provider = () => requests++;
            using (File.Open(State, FileMode.Open, FileAccess.Read, FileShare.None))
                await Run(true);
            Assert.Equal(0, requests);
            Assert.Equal(original, File.ReadAllBytes(State));
        }

        [Fact]
        public async Task ASettingsEditDuringLastItemCannotReportManualSuccess()
        {
            File.WriteAllText(Path.Combine(_root, "config.json"),
                @"{""MetadataSettings"":{""BackgroundImage"":{""Sources"":[""11111111-1111-1111-1111-111111111111""]}}}");
            _provider = () => _settings.IsEditing = true;
            Assert.False(await Run(true));
        }

        [Fact]
        public async Task InterruptedManualRequestKeepsPriorityAndDoesNotRetryFinishedFields()
        {
            var pending = new RepairRequest();
            pending.Installs.Add(_game.Id);
            pending.Manual = true;
            int requests = 0;
            _settings.MaxRetriesPerWindow = 5;
            _provider = () => { requests++; _settings.IsEditing = true; };
            var scanner = new MediaScanner(_api, _settings);
            var worker = new MediaRepair(_api, _settings, _root, _cancel.Token, () => !_settings.IsEditing);
            var games = new[] { _game };
            Assert.False(await worker.Run(games, scanner.ScanGames(games), pending, () => false, g => scanner.ScanGames(games)));
            var queued = new RepairRequest();
            var later = Guid.NewGuid();
            queued.Installs.Add(later);
            queued.MergeInterrupted(pending);
            Assert.True(queued.Manual);
            Assert.Contains(later, queued.Installs);
            Assert.Contains(_game.Id, queued.Installs);
            _settings.IsEditing = false;
            Assert.True(await worker.Run(games, scanner.ScanGames(games), queued, () => false, g => scanner.ScanGames(games)));
            Assert.Equal(1, requests);
        }

        [Fact]
        public async Task CompletedFirstMissSurvivesCancellationDuringNextField()
        {
            _game.Icon = null;
            int calls = 0;
            _provider = () => { if (++calls == 2) _cancel.Cancel(); };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run());
            var history = new RepairBackoff(State);
            Assert.True(history.IsRetry(_game.Id, MediaType.Icon));
            Assert.False(history.IsRetry(_game.Id, MediaType.Cover));
        }

        [Fact]
        public async Task FreshArtworkWinsBeforeRetryIsCharged()
        {
            PriorMiss();
            _settings.MaxRetriesPerWindow = 1;
            using (var image = new Bitmap(320, 320)) image.Save(ImagePath);
            _onRead = () => _game.CoverImage = ImagePath;
            int requests = 0;
            _provider = () => requests++;
            await Run();
            Assert.Equal(0, requests);
            Assert.False(File.Exists(Path.Combine(_root, "repair-retry-history.json")));
            Assert.False(new RepairBackoff(State).IsRetry(_game.Id, MediaType.Cover));
        }
    }
}
