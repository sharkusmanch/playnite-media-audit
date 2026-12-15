using Playnite.SDK;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MediaAudit
{
    internal sealed class SteamMedia
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly HttpClient _client;
        private readonly CancellationToken _token;
        private readonly HashSet<Guid> _ambiguous = new HashSet<Guid>();
        private readonly Dictionary<string, string> _confirmed = new Dictionary<string, string>();
        internal bool Ambiguous(Game game) => _ambiguous.Contains(game.Id);
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 8000000 };

        internal SteamMedia(HttpClient client, CancellationToken token)
        {
            _client = client;
            _token = token;
        }

        private async Task<T> Get<T>(string url)
        {
            using (var response = await _client.GetAsync(url, _token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return _json.Deserialize<T>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }
        }

        private class SearchResult
        {
            public class Item
            {
                public int id { get; set; }
                public string name { get; set; }
                public string type { get; set; }
            }
            public Item[] items { get; set; }
        }

        internal static bool CanLookup(Game game, out bool ambiguous)
        {
            var id = MediaMatch.SteamId(game, out ambiguous);
            return id != null || (!ambiguous && CanSearch(game));
        }

        private static bool CanSearch(Game game)
        {
            if (string.IsNullOrWhiteSpace(game.Name) || MediaMatch.Emulated(game) || !game.ReleaseYear.HasValue)
                return false;
            var platforms = MediaMatch.Platforms(game);
            return platforms.Length == 0 || platforms.Any(MediaMatch.Computer);
        }

        internal async Task<string> FindApp(Game game)
        {
            var id = MediaMatch.SteamId(game, out bool ambiguous);
            if (ambiguous)
                _ambiguous.Add(game.Id);
            if (ambiguous || id != null || !CanSearch(game))
                return id;

            var results = await Get<SearchResult>("https://store.steampowered.com/api/storesearch/?l=english&cc=us&term=" +
                Uri.EscapeDataString(game.Name)).ConfigureAwait(false);
            var matches = results?.items?.Where(x => x.type == "app" && x.id > 0 && MediaMatch.SameTitle(game.Name, x.name))
                .Select(x => x.id).Distinct().ToList();
            if (matches?.Count > 1)
                _ambiguous.Add(game.Id);
            if (matches?.Count != 1)
                return null;
            id = matches[0].ToString();
            var json = await LoadDetails(id).ConfigureAwait(false);
            var data = _json.Deserialize<Dictionary<string, Details>>(json);
            if (data == null || !data.TryGetValue(id, out var entry) || entry?.data?.type != "game" ||
                !MediaMatch.SameTitle(entry.data.name, game.Name) ||
                !Regex.IsMatch(entry.data.release_date?.date ?? "", @"\b" + game.ReleaseYear.Value + @"\b"))
                return null;
            _confirmed[id] = json;
            return id;
        }

        private class Details
        {
            public class Data
            {
                public class Release { public string date { get; set; } }
                public string name { get; set; }
                public string type { get; set; }
                public Release release_date { get; set; }
                public class Movie
                {
                    public bool highlight { get; set; }
                    public string name { get; set; }
                    public string hls_h264 { get; set; }
                    public string dash_h264 { get; set; }
                    public Dictionary<string, string> mp4 { get; set; }
                }
                public Movie[] movies { get; set; }
            }
            public Data data { get; set; }
        }

        internal static string TrailerUrl(string json, string id)
        {
            var details = new JavaScriptSerializer { MaxJsonLength = 8000000 }.Deserialize<Dictionary<string, Details>>(json);
            if (details == null || !details.TryGetValue(id, out var result) || result?.data?.movies == null)
                return null;
            foreach (var movie in result.data.movies
                .Where(x => x != null && Regex.IsMatch(x.name ?? "", @"\btrailer\b", RegexOptions.IgnoreCase) &&
                    !Regex.IsMatch(x.name, @"\b(DLC|soundtrack|expansion|season|teaser|shorts?|micro|microtrailer|walkthrough|diary|devlog|commentary|update|behind the scenes)\b",
                        RegexOptions.IgnoreCase))
                .OrderByDescending(x => Regex.IsMatch(x.name ?? "", "launch trailer", RegexOptions.IgnoreCase))
                .ThenByDescending(x => x.highlight))
            {
                foreach (var url in new[] { movie.hls_h264, movie.dash_h264,
                    movie.mp4?.FirstOrDefault(k => k.Key == "max").Value, movie.mp4?.FirstOrDefault(k => k.Key == "480").Value })
                {
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https"
                        && (uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
                            || uri.Host == "steamcdn-a.akamaihd.net")
                        && !url.Contains("\"") && !url.Contains("\\") && !url.Any(char.IsControl))
                        return url;
                }
            }
            return null;
        }

        private async Task<string> LoadDetails(string id)
        {
            using (var response = await _client.GetAsync("https://store.steampowered.com/api/appdetails?cc=us&l=english&appids=" + id, _token)
                .ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        internal async Task<string> Trailer(string id)
        {
            if (!_confirmed.TryGetValue(id, out var json))
                json = await LoadDetails(id).ConfigureAwait(false);
            return TrailerUrl(json, id);
        }

        internal async Task<string> LogoUrl(string id)
        {
            // Steam stores newer logos under content-hashed paths. Only the numeric
            // app ID is sent to SteamCMD, and the image always comes from Steam.
            string path = "logo.png";
            try
            {
                object value = await Get<Dictionary<string, object>>("https://api.steamcmd.net/v1/info/" + id).ConfigureAwait(false);
                foreach (var key in new[] { "data", id, "common", "library_assets_full", "library_logo", "image", "english" })
                {
                    if (!(value is Dictionary<string, object> dict) || !dict.TryGetValue(key, out value))
                        break;
                }
                if (value is string file && Regex.IsMatch(file, @"^[a-f0-9]{40}/logo\.png$"))
                    path = file;
            }
            catch (Exception ex) when (!_token.IsCancellationRequested)
            {
                logger.Warn(ex, $"Using legacy Steam logo path for app {id}.");
            }
            return "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/" + id + "/" + path;
        }
    }
}
