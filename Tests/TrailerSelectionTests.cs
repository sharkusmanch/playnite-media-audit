using Playnite.SDK.Models;
using System;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaAudit.Tests
{
    public class TrailerSelectionTests
    {
        [Theory]
        [InlineData("Developer Diary")]
        [InlineData("Micro Trailer")]
        [InlineData("Developer Commentary Trailer")]
        [InlineData("Launch Trailer - Behind The Scenes")]
        [InlineData("Teaser")]
        [InlineData("Teaser Trailer")]
        [InlineData("Soundtrack Trailer")]
        [InlineData("Trailer - Season 2")]
        [InlineData("DLC Launch Trailer")]
        [InlineData("Gameplay Walkthrough")]
        [InlineData("")]
        public void OnlyConfirmedFullTrailersQualify(string label)
        {
            var json = "{\"42\":{\"data\":{\"movies\":[{\"name\":\"" + label +
                "\",\"highlight\":true,\"hls_h264\":\"https://video.steamstatic.com/clip.m3u8\"}]}}}";
            Assert.Null(SteamMedia.TrailerUrl(json, "42"));
        }

        private sealed class Store : HttpMessageHandler
        {
            internal int Calls;
            internal bool Duplicate;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Calls++;
                string json = request.RequestUri.AbsolutePath.EndsWith("storesearch/")
                    ? @"{""items"":[{""id"":42,""type"":""app"",""name"":""Example""}" +
                        (Duplicate ? @",{""id"":43,""type"":""app"",""name"":""Example""}" : "") + "]}"
                    : @"{""42"":{""success"":true,""data"":{""name"":""Example"",""type"":""game"",""release_date"":{""date"":""Sep 4, 2025""}}}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
        }

        [Fact]
        public async Task NoTitleOnlyRequestWithoutReleaseYear()
        {
            var fixture = new Store();
            using (var client = new HttpClient(fixture))
            {
                var game = new Game { Name = "Example" };
                Assert.Null(await new SteamMedia(client, CancellationToken.None).FindApp(game));
                Assert.Equal(0, fixture.Calls);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ConflictingStoreMatchesBlockTitleOnlyFallback(bool links)
        {
            var game = new Game { Id = Guid.NewGuid(), Name = "Example", ReleaseDate = new ReleaseDate(2025) };
            if (links)
                game.Links = new ObservableCollection<Link> { new Link("one", "https://store.steampowered.com/app/42/"),
                    new Link("two", "https://store.steampowered.com/app/43/") };
            var fixture = new Store { Duplicate = true };
            using (var http = new HttpClient(fixture))
            {
                var steam = new SteamMedia(http, CancellationToken.None);
                Assert.Null(await steam.FindApp(game));
                Assert.True(steam.Ambiguous(game));
                Assert.Equal(links ? 0 : 1, fixture.Calls);
            }
        }

        [Theory]
        [InlineData("Example - Launch Trailer - PS5 Games", "Nintendo GameCube", 2002, 2025, false)]
        [InlineData("Example - Launch Trailer", "PC (Windows)", 2002, 2025, false)]
        [InlineData("Example - Launch Trailer", "PC (Windows)", 2025, 2025, true)]
        [InlineData("Example - Launch Trailer", "Nintendo GameCube", 2002, 2025, false)]
        [InlineData("Example - Nintendo GameCube - Nintendo Classics", "Nintendo GameCube", 2002, 2026, true)]
        [InlineData("Example - Launch Trailer (Nintendo 3DS)", "Nintendo Switch", 2016, 2016, false)]
        public void VideoMustFitRelease(string title, string platform, int year, int uploaded, bool valid)
        {
            Assert.Equal(valid, MediaMatch.CompatibleRelease(title, new[] { platform }, year, uploaded, false));
        }

        [Theory]
        [InlineData("10", true, false)]
        [InlineData("90", false, false)]
        [InlineData("120.010", true, true)]
        [InlineData("N/A", true, false)]
        [InlineData("990", true, false)]
        public void RequiresTrailerDurationAndBothStreams(string seconds, bool audio, bool accepted)
        {
            var json = "{\"format\":{\"duration\":\"" + seconds + "\"},\"streams\":[" +
                "{\"codec_type\":\"video\",\"codec_name\":\"h264\",\"height\":720}" +
                (audio ? ",{\"codec_type\":\"audio\",\"codec_name\":\"aac\"}" : "") + "]}";
            Assert.Equal(accepted, TrailerTools.ValidStreams(json));
        }

        [Theory]
        [InlineData(2002, false, null)]
        [InlineData(2025, true, null)]
        [InlineData(2025, false, "42")]
        public async Task TitleOnlySteamSearchRequiresMatchingReleaseAndNoEmulation(int year, bool emulator, string expected)
        {
            var game = new Game { Id = Guid.NewGuid(), Name = "Example", ReleaseDate = new ReleaseDate(year) };
            if (emulator)
                game.GameActions = new ObservableCollection<GameAction> { new GameAction { Type = GameActionType.Emulator } };
            using (var http = new HttpClient(new Store()))
            {
                var steam = new SteamMedia(http, CancellationToken.None);
                Assert.Equal(expected, await steam.FindApp(game));
            }
        }
    }
}
