using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace MediaAudit
{
    internal static class MediaMatch
    {
        private static string Normalize(string title)
        {
            var text = Regex.Replace(title ?? "", "[™®©]", "").Normalize(NormalizationForm.FormD);
            text = new string(text.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
            return Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+", " ").Trim();
        }

        internal static bool SameTitle(string name, string title)
        {
            var key = Normalize(name);
            return key.Length > 0 && key == Normalize(title);
        }

        internal static string AppId(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Host != "store.steampowered.com" || (uri.Scheme != "https" && uri.Scheme != "http"))
                return null;
            var m = Regex.Match(uri.AbsolutePath, @"^/app/([0-9]+)(?:/|$)");
            return m.Success ? m.Groups[1].Value : null;
        }

        internal static string SteamId(Game game, out bool ambiguous)
        {
            ambiguous = false;
            if (game.PluginId == BuiltinExtensions.GetIdFromExtension(BuiltinExtension.SteamLibrary)
                && Regex.IsMatch(game.GameId ?? "", @"^[0-9]+$"))
                return game.GameId;

            var ids = game.Links?.Select(x => AppId(x.Url)).Where(id => id != null).Distinct().ToList();
            ambiguous = ids != null && ids.Count > 1;
            return ambiguous ? null : ids?.FirstOrDefault();
        }

        internal static bool Emulated(Game game) =>
            game.GameActions?.Any(a => a.Type == GameActionType.Emulator || a.EmulatorId != Guid.Empty) == true;

        internal static string[] Platforms(Game game)
        {
            if (game.PlatformIds == null || game.PlatformIds.Count == 0)
                return Array.Empty<string>();
            return game.Platforms?.Select(p => p.Name).ToArray() ?? new[] { "Unknown" };
        }

        internal static bool Computer(string platform) => Regex.IsMatch(Normalize(platform),
            @"^(pc( windows)?|windows|microsoft windows|linux|mac|macos|mac os)$");

        internal static bool CompatibleRelease(string title, string[] platforms, int? year, int? uploaded, bool emulated)
        {
            var text = Normalize(title);
            var suffix = Regex.Match(text, @" (nintendo gamecube nintendo classics|nintendo 3ds|nintendo switch 2|nintendo switch|ps[45] games)$");
            if (suffix.Success)
            {
                var label = suffix.Groups[1].Value.Replace(" nintendo classics", "").Replace(" games", "");
                return platforms.Any(p =>
                {
                    var actual = Normalize(p).Replace("sony playstation ", "ps").Replace("playstation ", "ps");
                    return actual == label || actual == label.Replace("nintendo ", "");
                });
            }
            // A bare title cannot disambiguate an emulated game and its modern remake.
            return !emulated && year.HasValue && year == uploaded &&
                (platforms.Length == 0 || platforms.Any(Computer));
        }

        internal static bool OfficialTrailer(string name, string title, string channel, bool verified, string channelId = null)
        {
            if (!verified || string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(name))
                return false;

            var key = Normalize(name);
            if (key.Length < 4)
                return false;
            var candidate = Normalize(title);
            // Nintendo publishes individual GameCube release videos and paired
            // Pokémon launch trailers. Restrict these formats to Nintendo itself.
            if (channelId == "UCGIY_O-8vW4rfX98KlMkvRg" || channelId == "UCEG4fd9DERXPzziMo3WgYMA")
            {
                if (candidate == key + " nintendo gamecube nintendo classics")
                    return true;
                var pair = Regex.Match(title ?? "", @"^(Pokémon [\p{L}]+) (?:&|and) (Pokémon [\p{L}]+) [–-] Launch Trailer \((Nintendo 3DS|Nintendo Switch)\)$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (pair.Success && (SameTitle(name, pair.Groups[1].Value) || SameTitle(name, pair.Groups[2].Value)))
                    return true;
            }
            if (!candidate.StartsWith(key + " ", StringComparison.Ordinal))
                return false;
            var suffix = candidate.Substring(key.Length + 1);
            if (!Regex.IsMatch(suffix, @"^(official )?(launch |reveal |announcement |release date |gameplay |story |cinematic )?trailer( hd| 4k| nintendo 3ds| nintendo switch( 2)?| ps[45] games)?$"))
                return false;
            // A verified reviewer or compilation channel is not a publisher.
            return SameTitle(name, channel) || Regex.IsMatch(Normalize(channel),
                @"^(nintendo( of america| uk)?|xbox|playstation|pokemon|the official pokemon youtube channel|square enix( na)?|sega|atlus( west)?|capcom( usa)?|ubisoft|2k|mafia game|bandai namco entertainment( america| europe)?|bethesda softworks|electronic arts|ea games|devolver digital|konami|rockstar games|xbox game studios)$");
        }
    }
}
