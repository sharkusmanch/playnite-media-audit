using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;

namespace MediaAudit
{
    internal sealed class ArtworkRepair
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly IPlayniteAPI _api;
        private readonly MediaScanner _scanner;
        private readonly HttpClient _client;
        private readonly CancellationToken _token;
        private readonly bool _prefer4KBackgrounds;
        private readonly Dictionary<string, Guid[]> _sources;

        private class SourceOrder
        {
            public bool Import { get; set; } = true;
            public Guid[] Sources { get; set; }
        }

        private class Config
        {
            public Dictionary<string, SourceOrder> MetadataSettings { get; set; }
        }

        public ArtworkRepair(IPlayniteAPI api, MediaAuditSettings settings, HttpClient client, CancellationToken token)
        {
            _api = api;
            _scanner = new MediaScanner(api, settings);
            _client = client;
            _token = token;
            _prefer4KBackgrounds = settings.Prefer4KBackgrounds;
            // The SDK exposes provider plugins, but not the user's per-field priority.
            var path = Path.Combine(api.Paths.ConfigurationPath, "config.json");
            try
            {
                _sources = ReadPriorities(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                logger.Warn($"Media repair: cannot read Playnite metadata preferences ({ex.GetType().Name}). Skipping artwork this pass.");
                _sources = new Dictionary<string, Guid[]>();
            }
        }

        internal static Dictionary<string, Guid[]> ReadPriorities(string json)
        {
            var fields = new JavaScriptSerializer().Deserialize<Config>(json)?.MetadataSettings;
            return (fields ?? new Dictionary<string, SourceOrder>())
                .Where(p => p.Value?.Import == true && p.Value.Sources?.Length > 0)
                .ToDictionary(p => p.Key, p => p.Value.Sources);
        }

        internal bool Enabled(MetadataField field) => _sources.ContainsKey(field.ToString());

        internal static string Reference(Game game, MetadataField field)
        {
            switch (field)
            {
                case MetadataField.CoverImage: return game.CoverImage;
                case MetadataField.BackgroundImage: return game.BackgroundImage;
                default: return game.Icon;
            }
        }

        internal static MediaType TypeFor(MetadataField field)
        {
            return field == MetadataField.Icon ? MediaType.Icon :
                field == MetadataField.CoverImage ? MediaType.Cover : MediaType.Background;
        }

        internal bool StillFails(Game game, MediaType type)
        {
            return MediaRepair.FailedQuality(_scanner.ScanGames(new[] { game }), game.Id, type);
        }

        internal bool Missing(string reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
                return true;
            if (Uri.TryCreate(reference, UriKind.Absolute, out var uri) && !uri.IsFile)
                return false;
            try
            {
                var path = _api.Database.GetFullFilePath(reference);
                if (string.IsNullOrWhiteSpace(path))
                    return false;
                File.GetAttributes(path);
                return false;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return !Path.IsPathRooted(reference); }
            catch (Exception ex)
            {
                logger.Warn($"Media repair: cannot confirm missing artwork ({ex.GetType().Name}).");
                return false;
            }
        }

        internal static bool Fits(int width, int height, MediaStandards standards)
        {
            return width >= standards.MinWidth && height >= standards.MinHeight &&
                !standards.TooLarge(width, height) && standards.AcceptsAspect(width, height);
        }

        private async Task<byte[]> Fetch(MetadataFile file)
        {
            if (file == null || file.Content?.Length > 16000000)
                return null;
            if (file.Content?.Length > 0)
                return file.Content;
            if (!Uri.TryCreate(file.Path, UriKind.Absolute, out var url))
                return null;
            if (url.IsFile && !url.IsUnc && !url.LocalPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                using (var input = new FileStream(url.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (input.Length <= 0 || input.Length > 16000000)
                        return null;
                    var bytes = new byte[(int)input.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        var read = await input.ReadAsync(bytes, offset, bytes.Length - offset, _token).ConfigureAwait(false);
                        if (read == 0)
                            return null;
                        offset += read;
                    }
                    return bytes;
                }
            }
            if (url.Scheme != Uri.UriSchemeHttps)
                return null;
            using (var response = await _client.GetAsync(url, _token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
        }

        internal async Task<string> Download(Game game, MetadataField field, string folder)
        {
            if (!_sources.TryGetValue(field.ToString(), out var order))
                return null;
            var standards = _scanner.GetStandards(TypeFor(field));
            string fallback = null;
            string fallbackSource = null;
            foreach (var id in order)
            {
                _token.ThrowIfCancellationRequested();
                string source = id.ToString();
                try
                {
                    byte[] bytes;
                    if (id == Guid.Empty)
                    {
                        // Playnite uses the zero GUID for Official Store.
                        if (game.PluginId == Guid.Empty)
                            continue;
                        var library = _api.Addons.Plugins.OfType<LibraryPlugin>().FirstOrDefault(p => p.Id == game.PluginId);
                        source = "Official Store";
                        using (var store = library?.GetMetadataDownloader())
                        {
                            var data = store?.GetMetadata(game);
                            if (data == null)
                                continue;
                            bytes = await Fetch(field == MetadataField.Icon ? data.Icon :
                                field == MetadataField.CoverImage ? data.CoverImage : data.BackgroundImage).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var plugin = _api.Addons.Plugins.OfType<MetadataPlugin>().FirstOrDefault(p => p.Id == id);
                        if (plugin == null || !plugin.SupportedFields.Contains(field))
                            continue;
                        source = plugin.Name;
                        using (var provider = plugin.GetMetadataProvider(new MetadataRequestOptions(game, true)))
                        {
                            if (provider == null || !provider.AvailableFields.Contains(field))
                                continue;
                            var args = new GetMetadataFieldArgs();
                            if (provider.AvailableFields.Contains(MetadataField.Name))
                            {
                                var name = provider.GetName(args);
                                if (!string.IsNullOrWhiteSpace(name) && !MediaMatch.SameTitle(name, game.Name))
                                    continue;
                            }
                            bytes = await Fetch(field == MetadataField.Icon ? provider.GetIcon(args) :
                                field == MetadataField.CoverImage ? provider.GetCoverImage(args) : provider.GetBackgroundImage(args))
                                .ConfigureAwait(false);
                        }
                    }
                    if (bytes == null)
                        continue;
                    var path = Path.Combine(folder, field + ".png");
                    using (var stream = new MemoryStream(bytes))
                    {
                        if (field == MetadataField.Icon && MediaScanner.TryGetIconDimensions(bytes, out _, out _))
                        {
                            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                            var frame = decoder.Frames.Where(f => Fits(f.PixelWidth, f.PixelHeight, standards))
                                .OrderByDescending(f => (long)f.PixelWidth * f.PixelHeight).FirstOrDefault();
                            if (frame == null)
                                continue;
                            var png = new PngBitmapEncoder();
                            png.Frames.Add(frame);
                            using (var output = File.Create(path))
                                png.Save(output);
                        }
                        else
                        {
                            using (var image = Image.FromStream(stream, false, true))
                            {
                                if (!Fits(image.Width, image.Height, standards))
                                    continue;
                                if (_prefer4KBackgrounds && field == MetadataField.BackgroundImage &&
                                    (image.Width < 3840 || image.Height < 2160))
                                {
                                    // Keep the first eligible provider's image safe while looking for UHD.
                                    if (fallback == null)
                                    {
                                        var candidate = Path.Combine(folder, field + ".fallback.png");
                                        image.Save(candidate, System.Drawing.Imaging.ImageFormat.Png);
                                        fallback = candidate;
                                        fallbackSource = source;
                                    }
                                    continue;
                                }
                                image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                            }
                        }
                        logger.Info($"Media repair: {source} supplied {field} for {game.Name}.");
                        return path;
                    }
                }
                catch (Exception ex) when (!_token.IsCancellationRequested)
                {
                    logger.Warn($"Media repair: {source} could not supply {field} for {game.Name} ({ex.GetType().Name}).");
                }
            }
            _token.ThrowIfCancellationRequested();
            if (fallback != null)
                logger.Info($"Media repair: {fallbackSource} supplied {field} for {game.Name} (below 4K).");
            return fallback;
        }
    }
}
