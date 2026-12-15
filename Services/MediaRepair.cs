using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MediaAudit
{
    internal sealed class MediaRepair
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly IPlayniteAPI _api;
        private readonly MediaAuditSettings _settings;
        private readonly string _retryFile;
        private readonly CancellationToken _token;
        private readonly Func<bool> _canWrite;
        private readonly TrailerTools _tools;
        private readonly GameScope _scope;
        internal RepairBudget Budget { get; }

        internal MediaRepair(IPlayniteAPI api, MediaAuditSettings settings, string dataPath,
            CancellationToken token, Func<bool> canWrite, TrailerTools tools = null, GameScope scope = null)
        {
            _api = api;
            _scope = scope ?? new GameScope(settings, api.Database);
            _settings = settings;
            _retryFile = Path.Combine(dataPath, "repair-retries.json");
            Budget = new RepairBudget(Path.Combine(dataPath, "repair-retry-history.json"),
                settings.MaxRetriesPerWindow, settings.RetryWindowMinutes);
            _token = token;
            _canWrite = canWrite;
            _tools = tools ?? new TrailerTools(api.Paths.ExtensionsDataPath, token);
        }

        internal static bool NeedsCheck(bool previouslyInstalled, bool installed) => installed && !previouslyInstalled;

        // Stage in the destination directory so the final rename is atomic even on
        // portable installs on another volume. Never replace a file another tool won.
        internal static bool Publish(string source, string target)
        {
            if (File.Exists(target))
                return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var pending = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, pending);
                File.Move(pending, target);
                return true;
            }
            catch (IOException ex) when (File.Exists(target))
            {
                logger.Debug($"Skipping concurrent media download: {ex.Message}");
                return false;
            }
            finally
            {
                if (File.Exists(pending))
                    File.Delete(pending);
            }
        }

        internal static bool FailedQuality(ScanResult result, Guid id, MediaType type)
        {
            return !result.IsIndeterminate(id, type) &&
                result.Issues.Any(i => i.GameId == id && i.MediaType == type && i.IssueType != IssueType.Missing);
        }

        internal static string Backup(string dataPath, Guid gameId, string field, string path, string reference)
        {
            var folder = Path.Combine(dataPath, "ArtworkBackups", gameId.ToString(),
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + field);
            Directory.CreateDirectory(folder);
            var backup = Path.Combine(folder, "original" + Path.GetExtension(path));
            File.Copy(path, backup);
            File.WriteAllText(Path.Combine(folder, "reference.txt"), reference);
            return backup;
        }

        private enum Condition { Unknown, Healthy, Missing, Poor }

        // Re-read the current reference and file immediately before spending a slot.
        // A skipped or unreadable check is not evidence of a local fix.
        private Condition Inspect(Game game, MediaType type, string target, bool checkQuality)
        {
            var path = target;
            if (type != MediaType.Logo && type != MediaType.Trailer)
            {
                var reference = ArtworkRepair.Reference(game, FieldFor(type));
                if (string.IsNullOrWhiteSpace(reference))
                    return Condition.Missing;
                if (Uri.TryCreate(reference, UriKind.Absolute, out var uri) && !uri.IsFile)
                    return Condition.Unknown;
                path = _api.Database.GetFullFilePath(reference);
                if (string.IsNullOrWhiteSpace(path))
                    return Condition.Unknown;
                if (Path.IsPathRooted(reference) && MediaScanner.Present(Path.GetDirectoryName(path), true) != true)
                    return Condition.Unknown;
            }
            var present = MediaScanner.Present(path);
            if (!present.HasValue)
                return Condition.Unknown;
            if (!present.Value)
                return Condition.Missing;
            if (type == MediaType.Trailer)
                return new FileInfo(path).Length > 0 ? Condition.Healthy : Condition.Unknown;
            if (!checkQuality || !_settings.EnabledMediaTypes().Contains(type))
                return Condition.Unknown;

            var scan = new ScanResult();
            new MediaScanner(_api, _settings).CheckImageFile(game, path, type, scan);
            if (scan.IsIndeterminate(game.Id, type))
                return Condition.Unknown;
            return FailedQuality(scan, game.Id, type) ? Condition.Poor : Condition.Healthy;
        }

        private static MetadataField FieldFor(MediaType type) =>
            type == MediaType.Icon ? MetadataField.Icon :
            type == MediaType.Cover ? MetadataField.CoverImage : MetadataField.BackgroundImage;

        private static void RecordResult(RepairBackoff retries, Game game, MediaType type, Condition state)
        {
            if (state == Condition.Healthy)
                retries.Clear(game.Id, type);
            else if (state != Condition.Unknown)
            {
                var days = retries.Miss(game.Id, type, DateTime.UtcNow);
                logger.Info($"Media repair: {type} unresolved for {game.Name}. Next attempt in {days} day(s).");
            }
            retries.Save();
        }

        internal bool HistoryUnavailable { get; private set; }

        internal async Task<bool> Run(IList<Game> games, ScanResult result, RepairRequest request,
            Func<bool> newInstallsPending, Func<Game, ScanResult> rescan)
        {
            bool force = request.Manual;
            var retries = new RepairBackoff(_retryFile);
            if (!retries.Available || Budget.HistoryUnavailable)
            {
                HistoryUnavailable = true;
                return false;
            }
            var steamIds = new Dictionary<Guid, string>();
            var preferNew = _settings.PreferNewGames;
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 16000000 })
            {
                var steam = new SteamMedia(client, _token);
                var tools = _tools;
                if (_settings.RepairTrailers && !tools.Ready)
                    logger.Warn("Trailer repair paused. Configure FFmpeg and FFprobe in Extra Metadata Loader.");
                var art = _settings.RepairArtwork ? new ArtworkRepair(_api, _settings, client, _token) : null;
                foreach (var batch in RepairBatch.Order(games, retries, request.Installs, preferNew))
                {
                    string folder = null;
                    try
                    {
                        foreach (var type in batch.Types)
                        {
                            _token.ThrowIfCancellationRequested();
                            if (!_canWrite() || (!force && preferNew && newInstallsPending()))
                                return false;
                            var key = batch.Game.Id + "/" + type;
                            if (request.Completed.Contains(key))
                                continue;
                            bool trailer = type == MediaType.Trailer;
                            bool logo = type == MediaType.Logo;
                            if (trailer ? !_settings.RepairTrailers || !tools.Ready : logo ? !_settings.RepairLogos :
                                art == null || !art.Enabled(FieldFor(type)))
                                continue;
                            var game = _api.Database.Games.Get(batch.Game.Id);
                            if (!_scope.Allows(game, true))
                                break;
                            var target = Path.Combine(_api.Paths.ConfigurationPath, "ExtraMetadata", "Games",
                                game.Id.ToString(), trailer ? "VideoTrailer.mp4" : "Logo.png");
                            var state = Inspect(game, type, target, batch.IsRetry || FailedQuality(result, game.Id, type));
                            if (state == Condition.Healthy && batch.IsRetry)
                                RecordResult(retries, game, type, state);
                            if (state != Condition.Missing && (state != Condition.Poor || !_settings.ReplaceLowQualityArtwork))
                                continue;
                            if (!retries.Due(game.Id, type, DateTime.UtcNow, force))
                                continue;
                            // Don't reserve a slot when no eligible downloader can run.
                            if (trailer || logo)
                            {
                                bool ambiguous = steam.Ambiguous(game);
                                bool canUseSteam = steamIds.TryGetValue(game.Id, out var cached)
                                    ? cached != null : SteamMedia.CanLookup(game, out ambiguous);
                                if (!canUseSteam && (!trailer || ambiguous || !_settings.SearchYouTube || tools.YouTubeQuery(game) == null))
                                    continue;
                            }
                            if (!CanPublish(game))
                                continue;
                            if (!Budget.TryStart(DateTime.UtcNow))
                            {
                                if (Budget.HistoryUnavailable)
                                {
                                    HistoryUnavailable = true;
                                    return false;
                                }
                                continue;
                            }

                            if (folder == null)
                            {
                                folder = Path.Combine(Path.GetTempPath(), "MediaAudit-" + Guid.NewGuid().ToString("N"));
                                Directory.CreateDirectory(folder);
                            }
                            if (trailer || logo)
                            {
                                if (!steamIds.TryGetValue(game.Id, out var id))
                                {
                                    try { id = await steam.FindApp(game).ConfigureAwait(false); }
                                    catch (Exception ex) when (!_token.IsCancellationRequested && !(ex is PresetUnavailableException))
                                    {
                                        logger.Warn(ex, $"Steam search failed for {game.Name}.");
                                    }
                                    steamIds[game.Id] = id;
                                }
                                if (trailer)
                                    await RepairTrailer(game, id, steam, tools, folder, target).ConfigureAwait(false);
                                else if (id != null && CanPublish(game))
                                    await RepairLogo(game, id, steam, client, folder, target).ConfigureAwait(false);
                            }
                            else
                            {
                                var field = FieldFor(type);
                                string original = ArtworkRepair.Reference(game, field);
                                try
                                {
                                    var path = await art.Download(game, field, folder).ConfigureAwait(false);
                                    if (path != null)
                                        SaveArtwork(game, art, field, original, path);
                                }
                                catch (Exception ex) when (!_token.IsCancellationRequested && !(ex is PresetUnavailableException))
                                {
                                    logger.Warn(ex, $"Unable to save {field} for {game.Name}.");
                                }
                            }
                            _token.ThrowIfCancellationRequested();
                            var current = _api.Database.Games.Get(game.Id);
                            if (_scope.Allows(current, true))
                            {
                                RecordResult(retries, current, type, Inspect(current, type, target, true));
                                request.Completed.Add(key);
                            }
                        }
                        if (!_canWrite())
                            return false;
                        if (folder != null && CanPublish(batch.Game))
                            rescan(_api.Database.Games.Get(batch.Game.Id));
                    }
                    catch (Exception ex) when (!_token.IsCancellationRequested && !(ex is PresetUnavailableException))
                    {
                        logger.Warn(ex, $"Media repair failed for {batch.Game.Name}.");
                    }
                    finally
                    {
                        if (folder != null)
                        {
                            try { Directory.Delete(folder, true); }
                            catch (Exception ex) { logger.Warn(ex, "Could not remove temporary Media Audit downloads."); }
                        }
                    }
                    if (folder != null)
                        await Task.Delay(800, _token).ConfigureAwait(false);
                }
            }
            return _canWrite();
        }

        private bool CanPublish(Game game)
        {
            _token.ThrowIfCancellationRequested();
            return _canWrite() && _scope.Allows(_api.Database.Games.Get(game.Id), true);
        }

        private async Task RepairTrailer(Game game, string id, SteamMedia steam, TrailerTools tools, string folder, string target)
        {
            try
            {
                if (id != null)
                {
                    var url = await steam.Trailer(id).ConfigureAwait(false);
                    var path = Path.Combine(folder, "steam.mp4");
                    if (url != null && tools.FromSteam(url, path) && CanPublish(game))
                    {
                        if (Publish(path, target))
                            logger.Info($"Media repair: saved Steam trailer for {game.Name}.");
                        return;
                    }
                }
            }
            catch (Exception ex) when (!_token.IsCancellationRequested && !(ex is PresetUnavailableException))
            {
                logger.Warn(ex, $"Steam trailer unavailable for {game.Name}.");
            }

            if (!_settings.SearchYouTube || steam.Ambiguous(game) || !CanPublish(game) || File.Exists(target))
                return;
            try
            {
                var path = Path.Combine(folder, "youtube.mp4");
                if (tools.FromYouTube(game, path) && CanPublish(game) && Publish(path, target))
                    logger.Info($"Media repair: saved YouTube trailer for {game.Name}.");
            }
            catch (Exception ex) when (!_token.IsCancellationRequested && !(ex is PresetUnavailableException))
            {
                logger.Warn(ex, $"YouTube trailer unavailable for {game.Name}.");
            }
        }

        internal static bool ReplaceLogo(string data, Guid id, string source, string target, Func<string, bool> qualifies)
        {
            // Claim one concrete file on the same volume. Revalidate those exact
            // bytes, back them up, and let any concurrent arrival win publication.
            var captured = target + "." + Guid.NewGuid().ToString("N") + ".png";
            File.Move(target, captured);
            bool backedUp = false;
            try
            {
                if (!qualifies(captured))
                    return false;
                Backup(data, id, "Logo", captured, target);
                backedUp = true;
                return Publish(source, target);
            }
            finally
            {
                if (!File.Exists(target))
                    File.Move(captured, target);
                else if (backedUp)
                    File.Delete(captured);
                else
                    logger.Warn($"Concurrent logo saved. Previous file retained at {captured}.");
            }
        }

        private async Task RepairLogo(Game game, string id, SteamMedia steam, HttpClient client, string folder, string target)
        {
            try
            {
                var url = await steam.LogoUrl(id).ConfigureAwait(false);
                using (var response = await client.GetAsync(url, _token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var path = Path.Combine(folder, "logo.png");
                    File.WriteAllBytes(path, await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                    using (var image = System.Drawing.Image.FromFile(path))
                    {
                        if (image.RawFormat.Guid != System.Drawing.Imaging.ImageFormat.Png.Guid ||
                            (_settings.CheckLogos && !ArtworkRepair.Fits(image.Width, image.Height,
                                new MediaScanner(_api, _settings).GetStandards(MediaType.Logo))))
                            return;
                    }
                    if (!CanPublish(game))
                        return;
                    if (_settings.ReplaceLowQualityArtwork && _settings.CheckLogos &&
                        Inspect(game, MediaType.Logo, target, true) == Condition.Poor)
                    {
                        if (ReplaceLogo(Path.GetDirectoryName(_retryFile), game.Id, path, target, captured =>
                            CanPublish(game) && Inspect(game, MediaType.Logo, captured, true) == Condition.Poor))
                            logger.Info($"Media repair: replaced logo for {game.Name}.");
                    }
                    else if (Publish(path, target))
                        logger.Info($"Media repair: saved Steam logo for {game.Name}.");
                }
            }
            catch (Exception ex) when (!_token.IsCancellationRequested && !(ex is PresetUnavailableException))
            {
                logger.Warn(ex, $"Steam logo unavailable for {game.Name}.");
            }
        }

        private void SaveArtwork(Game game, ArtworkRepair art, MetadataField field, string original, string path)
        {
            _token.ThrowIfCancellationRequested();
            _api.MainView.UIDispatcher.Invoke(() =>
            {
                if (!CanPublish(game))
                    return;
                var current = _api.Database.Games.Get(game.Id);
                if (ArtworkRepair.Reference(current, field) != original)
                    return;
                if (!art.Missing(original))
                {
                    if (!_settings.ReplaceLowQualityArtwork || !art.StillFails(current, ArtworkRepair.TypeFor(field)))
                        return;
                    Backup(Path.GetDirectoryName(_retryFile), game.Id, field.ToString(),
                        _api.Database.GetFullFilePath(original), original);
                }
                var reference = _api.Database.AddFile(path, current.Id);
                if (string.IsNullOrWhiteSpace(reference))
                    return;
                switch (field)
                {
                    case MetadataField.Icon: current.Icon = reference; break;
                    case MetadataField.CoverImage: current.CoverImage = reference; break;
                    case MetadataField.BackgroundImage: current.BackgroundImage = reference; break;
                }
                _api.Database.Games.Update(current);
                logger.Info($"Media repair: saved {field} for {game.Name}.");
            });
        }
    }
}
