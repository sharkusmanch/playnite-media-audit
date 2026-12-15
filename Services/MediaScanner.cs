using Playnite.SDK;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;

namespace MediaAudit
{
    public class MediaScanner
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly Func<string, string> _resolvePath;
        private readonly MediaAuditSettings _settings;
        private readonly string _extraMetadataPath;
        private readonly string _playniteSoundPath;
        private readonly string _uniPlaySongPath;
        // UniPlaySong 1.9.7, Constants.SupportedAudioExtensions. Companion
        // metadata, folders for other games and partial downloads don't qualify.
        private static readonly HashSet<string> UniPlaySongFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".ogg", ".flac", ".wma", ".aif", ".m4a", ".aac", ".mid",
            ".vgm", ".vgz", ".spc", ".nsf", ".nsfe", ".gbs", ".gym", ".hes", ".kss",
            ".sap", ".ay", ".psf", ".minipsf"
        };

        public MediaScanner(IPlayniteAPI api, MediaAuditSettings settings)
            : this(api.Paths.ConfigurationPath, reference => api.Database.GetFullFilePath(reference), settings) { }

        internal MediaScanner(string configurationPath, Func<string, string> resolvePath, MediaAuditSettings settings)
        {
            _resolvePath = resolvePath;
            _settings = settings;
            _extraMetadataPath = Path.Combine(configurationPath, "ExtraMetadata", "games");
            _playniteSoundPath = Path.Combine(configurationPath, "ExtraMetadata", "PlayniteSound", "games");
            _uniPlaySongPath = Path.Combine(configurationPath, "ExtraMetadata", "UniPlaySong", "Games");
        }

        public ScanResult ScanGames(IEnumerable<Game> games) => ScanGames(games, CancellationToken.None);

        internal ScanResult ScanGames(IEnumerable<Game> games, CancellationToken token)
        {
            var result = new ScanResult();
            foreach (var game in games)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (_settings.CheckIcons)
                        CheckMedia(game, game.Icon, MediaType.Icon, result);
                    if (_settings.CheckCovers)
                        CheckMedia(game, game.CoverImage, MediaType.Cover, result);
                    if (_settings.CheckBackgrounds)
                        CheckMedia(game, game.BackgroundImage, MediaType.Background, result);
                    // "Installed only" narrows what gets looked at, not what is known to
                    // be fine. Skipping an uninstalled game leaves its media unevaluated,
                    // so its tags must survive rather than churn on every install cycle.
                    if (_settings.CheckLogos)
                    {
                        if (_settings.UseFilterPresets || ShouldCheckExtra(game, _settings.LogoInstalledOnly))
                            CheckExtraImage(game, "Logo.png", MediaType.Logo, result);
                        else
                            result.MarkIndeterminate(game.Id, MediaType.Logo);
                    }
                    if (_settings.CheckTrailers)
                    {
                        if (_settings.UseFilterPresets || ShouldCheckExtra(game, _settings.TrailerInstalledOnly))
                            CheckExtraFileExists(game, "VideoTrailer.mp4", MediaType.Trailer, result);
                        else
                            result.MarkIndeterminate(game.Id, MediaType.Trailer);
                    }
                    if (_settings.CheckMicrotrailers)
                    {
                        if (_settings.UseFilterPresets || ShouldCheckExtra(game, _settings.MicrotrailerInstalledOnly))
                            CheckExtraFileExists(game, "VideoMicrotrailer.mp4", MediaType.Microtrailer, result);
                        else
                            result.MarkIndeterminate(game.Id, MediaType.Microtrailer);
                    }
                    if (_settings.CheckGameMusic)
                    {
                        if (_settings.UseFilterPresets || ShouldCheckExtra(game, _settings.GameMusicInstalledOnly))
                            CheckGameMusicExists(game, result);
                        else
                            result.MarkIndeterminate(game.Id, MediaType.GameMusic);
                    }
                }
                catch (Exception ex)
                {
                    // One unscannable game must not abort the batch. Nothing it would
                    // have reported is known, so leave all of its tags alone.
                    logger.Error(ex, $"Failed to scan media for '{game.Name}'.");
                    foreach (var mediaType in _settings.EnabledMediaTypes())
                        result.MarkIndeterminate(game.Id, mediaType);
                }
            }
            token.ThrowIfCancellationRequested();
            return result;
        }

        internal static bool ShouldScanUpdate(Game before, Game after)
        {
            return (!before.IsInstalled && after.IsInstalled) || before.Icon != after.Icon ||
                before.CoverImage != after.CoverImage || before.BackgroundImage != after.BackgroundImage;
        }

        private static bool ShouldCheckExtra(Game game, bool installedOnly)
        {
            return !installedOnly || game.IsInstalled;
        }

        // Exists masks access failures as missing. Only a confirmed absence is actionable.
        internal static bool? Present(string path, bool directory = false)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                return ((attributes & FileAttributes.Directory) != 0) == directory ? true : (bool?)null;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception ex)
            {
                logger.Warn($"Media path cannot be inspected ({ex.GetType().Name}).");
                return null;
            }
        }

        private static bool? Probe(string path, Game game, MediaType type, ScanResult result, bool directory = false)
        {
            var present = Present(path, directory);
            if (!present.HasValue)
                result.MarkIndeterminate(game.Id, type);
            return present;
        }

        private static bool? HasTrack(string root, Guid id, Func<string, bool> supported)
        {
            var musicDir = new DirectoryInfo(Path.Combine(root, id.ToString()));
            try
            {
                var present = Present(musicDir.FullName, true);
                if (present != true)
                    return present;
                return musicDir.EnumerateFiles().Any(file => supported(file.Extension) && file.Length > 0);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                logger.Warn(ex, $"Cannot inspect game music for {id}.");
                return null;
            }
        }

        private void CheckGameMusicExists(Game game, ScanResult result)
        {
            var ups = HasTrack(_uniPlaySongPath, game.Id, UniPlaySongFormats.Contains);
            if (ups == true)
                return;
            var sound = HasTrack(_playniteSoundPath, game.Id, ext => ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase));
            if (sound == true)
                return;
            if (!ups.HasValue || !sound.HasValue)
            {
                result.MarkIndeterminate(game.Id, MediaType.GameMusic);
                return;
            }
            result.Issues.Add(new MediaIssue
            {
                GameId = game.Id,
                GameName = game.Name,
                MediaType = MediaType.GameMusic,
                IssueType = IssueType.Missing,
                Description = "No non-empty game music file found"
            });
        }

        private string GetExtraMetadataFilePath(Game game, string fileName)
        {
            return Path.Combine(_extraMetadataPath, game.Id.ToString(), fileName);
        }

        private void CheckExtraFileExists(Game game, string fileName, MediaType mediaType, ScanResult result)
        {
            var file = new FileInfo(GetExtraMetadataFilePath(game, fileName));
            try
            {
                var present = Probe(file.FullName, game, mediaType, result);
                if (!present.HasValue || (present.Value && file.Length > 0))
                    return;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                logger.Warn(ex, $"Cannot inspect {mediaType} for '{game.Name}'.");
                result.MarkIndeterminate(game.Id, mediaType);
                return;
            }
            result.Issues.Add(new MediaIssue
            {
                GameId = game.Id,
                GameName = game.Name,
                MediaType = mediaType,
                IssueType = IssueType.Missing,
                Description = $"No non-empty {mediaType.ToString().ToLowerInvariant()} found"
            });
        }

        private void CheckExtraImage(Game game, string fileName, MediaType mediaType, ScanResult result)
        {
            var filePath = GetExtraMetadataFilePath(game, fileName);
            var present = Probe(filePath, game, mediaType, result);
            if (!present.HasValue)
                return;
            if (!present.Value)
            {
                result.Issues.Add(new MediaIssue
                {
                    GameId = game.Id,
                    GameName = game.Name,
                    MediaType = mediaType,
                    IssueType = IssueType.Missing,
                    Description = $"No {mediaType.ToString().ToLower()} found"
                });
                return;
            }

            CheckImageFile(game, filePath, mediaType, result);
        }

        private void CheckMedia(Game game, string mediaRef, MediaType mediaType, ScanResult result)
        {
            if (string.IsNullOrWhiteSpace(mediaRef))
            {
                if (_settings.ReportMissing)
                {
                    result.Issues.Add(new MediaIssue
                    {
                        GameId = game.Id,
                        GameName = game.Name,
                        MediaType = mediaType,
                        IssueType = IssueType.Missing,
                        Description = $"No {mediaType.ToString().ToLower()} set"
                    });
                }
                return;
            }

            if (Uri.TryCreate(mediaRef, UriKind.Absolute, out var uri) && !uri.IsFile)
            {
                // Nothing local to measure yet, which is not the same as conforming.
                result.MarkIndeterminate(game.Id, mediaType);
                return;
            }

            string filePath;
            try
            {
                filePath = _resolvePath(mediaRef);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"Failed to resolve file path for media ref '{mediaRef}' on game '{game.Name}'.");
                result.MarkIndeterminate(game.Id, mediaType);
                return;
            }

            if (string.IsNullOrEmpty(filePath))
            {
                logger.Warn($"Playnite resolved no path for media ref '{mediaRef}' on game '{game.Name}'.");
                result.MarkIndeterminate(game.Id, mediaType);
                return;
            }

            var present = Probe(filePath, game, mediaType, result);
            if (!present.HasValue)
                return;
            if (!present.Value)
            {
                // A reference pointing at a file that is gone was previously skipped in
                // silence, which then drove tag removal. It is reported now, but under
                // ReportMissing: it is still a missing-media report, and gating it means
                // upgrading users don't find new tags they never opted into.
                if (_settings.ReportMissing)
                {
                    result.Issues.Add(new MediaIssue
                    {
                        GameId = game.Id,
                        GameName = game.Name,
                        MediaType = mediaType,
                        IssueType = IssueType.Missing,
                        Description = $"{mediaType} file is referenced but missing: {filePath}"
                    });
                }

                return;
            }

            CheckImageFile(game, filePath, mediaType, result);
        }

        // An .ico holds several frames. GDI+ surfaces the smallest of them (16x16 on a
        // typical 8-frame icon) regardless of frame order, which reads a well-formed
        // 64x64 icon as undersized. The ICONDIR header lists every frame, so use it.
        // internal rather than private so the tests can call it directly.
        internal static bool TryGetIconDimensions(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;

            // ICONDIR: reserved (0), type (1 = icon), frame count — all little-endian.
            if (bytes.Length < 6 || bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 1 || bytes[3] != 0)
                return false;

            int count = BitConverter.ToUInt16(bytes, 4);
            if (count == 0 || bytes.Length < 6 + (count * 16))
                return false;

            for (int i = 0; i < count; i++)
            {
                int entry = 6 + (i * 16);

                // Every frame's pixel data must actually be present. A truncated icon
                // with an intact directory would otherwise report a confident size for
                // bytes that aren't there; bail out and let GDI+ fail it into
                // "indeterminate" instead of inventing a verdict.
                long imageOffset = BitConverter.ToUInt32(bytes, entry + 12);
                long bytesInRes = BitConverter.ToUInt32(bytes, entry + 8);
                if (imageOffset < 6 + (count * 16) || bytesInRes <= 0 || imageOffset + bytesInRes > bytes.Length)
                {
                    width = 0;
                    height = 0;
                    return false;
                }

                // Dimensions are one byte each, where 0 encodes 256.
                int frameWidth = bytes[entry] == 0 ? 256 : bytes[entry];
                int frameHeight = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
                if ((long)frameWidth * frameHeight > (long)width * height)
                {
                    width = frameWidth;
                    height = frameHeight;
                }
            }

            return width > 0 && height > 0;
        }

        internal void CheckImageFile(Game game, string filePath, MediaType mediaType, ScanResult result)
        {
            int width, height;
            try
            {
                var bytes = File.ReadAllBytes(filePath);
                if (!TryGetIconDimensions(bytes, out width, out height))
                {
                    using (var ms = new MemoryStream(bytes))
                    using (var img = Image.FromStream(ms, false, false))
                    {
                        width = img.Width;
                        height = img.Height;
                    }
                }
            }
            catch (Exception ex)
            {
                // Conformance is unknown, not confirmed. Recording that stops ApplyTags
                // from reading "no issue" as "conforming" and removing the tag.
                logger.Warn(ex, $"Failed to check {mediaType} for '{game.Name}'.");
                result.MarkIndeterminate(game.Id, mediaType);
                return;
            }

            if (width <= 0 || height <= 0)
            {
                logger.Warn($"{mediaType} for '{game.Name}' reported unusable dimensions {width}x{height}.");
                result.MarkIndeterminate(game.Id, mediaType);
                return;
            }

            var standards = GetStandards(mediaType);
            double aspectRatio = (double)width / height;

            if (!standards.AcceptsAspect(width, height))
            {
                result.Issues.Add(new MediaIssue
                {
                    GameId = game.Id,
                    GameName = game.Name,
                    MediaType = mediaType,
                    IssueType = IssueType.BadAspectRatio,
                    Width = width,
                    Height = height,
                    Description = $"Aspect ratio {aspectRatio:F2} (expected ~{standards.ExpectedAspectRatio:F2}), {width}x{height}"
                });
            }

            if (width < standards.MinWidth || height < standards.MinHeight)
            {
                result.Issues.Add(new MediaIssue
                {
                    GameId = game.Id,
                    GameName = game.Name,
                    MediaType = mediaType,
                    IssueType = IssueType.LowResolution,
                    Width = width,
                    Height = height,
                    Description = $"Too low: {width}x{height} (min {standards.MinWidth}x{standards.MinHeight})"
                });
            }

            if (standards.TooLarge(width, height))
            {
                result.Issues.Add(new MediaIssue
                {
                    GameId = game.Id,
                    GameName = game.Name,
                    MediaType = mediaType,
                    IssueType = IssueType.HighResolution,
                    Width = width,
                    Height = height,
                    Description = $"Too high: {width}x{height} (max {standards.MaxWidth}x{standards.MaxHeight})"
                });
            }
        }

        internal MediaStandards GetStandards(MediaType type) => GetStandards(type, _settings);

        internal static MediaStandards GetStandards(MediaType type, MediaAuditSettings settings)
        {
            switch (type)
            {
                case MediaType.Icon:
                    return new MediaStandards
                    {
                        ExpectedAspectRatio = 1.0,
                        AspectRatioTolerance = settings.IconAspectRatioTolerance,
                        MinWidth = settings.IconMinSize,
                        MinHeight = settings.IconMinSize,
                        MaxWidth = settings.IconMaxSize,
                        MaxHeight = settings.IconMaxSize
                    };
                case MediaType.Cover:
                    return new MediaStandards
                    {
                        ExpectedAspectRatio = settings.CoverAspectRatio,
                        AspectRatioTolerance = settings.CoverAspectRatioTolerance,
                        MinWidth = settings.CoverMinWidth,
                        MinHeight = settings.CoverMinHeight
                    };
                case MediaType.Background:
                    return new MediaStandards
                    {
                        ExpectedAspectRatio = settings.BackgroundAspectRatio,
                        AspectRatioTolerance = settings.BackgroundAspectRatioTolerance,
                        MinWidth = settings.BackgroundMinWidth,
                        MinHeight = settings.BackgroundMinHeight
                    };
                case MediaType.Logo:
                    return new MediaStandards
                    {
                        ExpectedAspectRatio = settings.LogoAspectRatio,
                        AspectRatioTolerance = settings.LogoAspectRatioTolerance,
                        MinWidth = settings.LogoMinWidth,
                        MinHeight = settings.LogoMinHeight
                    };
                default:
                    throw new ArgumentOutOfRangeException(nameof(type));
            }
        }
    }
}
