using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace MediaAudit
{
    public partial class MediaAuditPlugin : GenericPlugin
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        public override Guid Id { get; } = Guid.Parse("2e6b5e8a-c42d-4e5b-9f1a-3d7c8e4a6b2f");

        private MediaAuditSettings Settings { get; set; }
        // System.Threading.Timer rejects intervals beyond UInt32.MaxValue milliseconds.
        // Settings validation only enforces a lower bound, so cap here rather than let
        // a mistyped interval throw out of the settings dialog and again at startup.
        private const int MaxScanIntervalMinutes = 44640; // 31 days

        private Timer _scanTimer;
        private Timer _debounceTimer;
        private readonly object _scanLock = new object();
        private readonly object _timerLock = new object();
        private bool _scheduledEnabled;
        private int _scheduledIntervalMinutes;
        private volatile bool _stopped;
        private readonly HashSet<Guid> _pendingGameIds = new HashSet<Guid>();
        private readonly object _pendingLock = new object();

        public MediaAuditPlugin(IPlayniteAPI api) : base(api)
        {
            Settings = new MediaAuditSettings(this);
            Properties = new GenericPluginProperties { HasSettings = true };
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            ApplyScanSchedule();
            PlayniteApi.Database.Games.ItemUpdated += OnGamesUpdated;
            PlayniteApi.Database.Games.ItemCollectionChanged += OnGamesChanged;
            UpdateRepairSchedule();
        }

        // Rebuilds the background scan timer from current settings. Called at startup
        // and whenever settings are saved, so toggling the scan off actually stops it.
        internal void ApplyScanSchedule()
        {
            lock (_timerLock)
            {
                if (_stopped)
                    return;

                var minutes = Settings.ScanIntervalMinutes;
                if (minutes > MaxScanIntervalMinutes)
                {
                    logger.Warn($"Scan interval {minutes} exceeds the {MaxScanIntervalMinutes} minute maximum; capping.");
                    minutes = MaxScanIntervalMinutes;
                }

                var enabled = Settings.BackgroundScanEnabled && minutes >= 1;

                // Playnite raises EndEdit on OK whether or not anything changed. Rebuilding
                // unconditionally would push the next scan a minute out every time the
                // settings dialog is opened and closed.
                if (enabled == _scheduledEnabled && minutes == _scheduledIntervalMinutes)
                    return;

                _scanTimer?.Dispose();
                _scanTimer = null;
                _scheduledEnabled = enabled;
                _scheduledIntervalMinutes = minutes;

                if (!enabled)
                    return;

                _scanTimer = new Timer(_ => RunBackgroundScan(), null,
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(minutes));
            }
        }

        private void OnGamesChanged(object sender, ItemCollectionChangedEventArgs<Game> args)
        {
            if (args.AddedItems == null)
                return;
            var installed = args.AddedItems.Where(game => game.IsInstalled).Select(game => game.Id).ToList();
            QueueInstalls(installed);
            if (Settings.UseFilterPresets)
            {
                QueueScan(args.AddedItems.Select(game => game.Id));
                if (args.AddedItems.Any(game => !game.IsInstalled))
                    QueueRepair();
            }
            else
                QueueScan(installed);
        }

        private void OnGamesUpdated(object sender, ItemUpdatedEventArgs<Game> args)
        {
            QueueInstalls(args.UpdatedItems.Where(u => MediaRepair.NeedsCheck(u.OldData.IsInstalled, u.NewData.IsInstalled))
                .Select(u => u.NewData.Id));
            QueueScan(args.UpdatedItems.Where(u => MediaScanner.ShouldScanUpdate(u.OldData, u.NewData))
                .Select(u => u.NewData.Id));
        }

        private void QueueScan(IEnumerable<Guid> mediaChanged)
        {
            lock (_pendingLock)
            {
                int count = _pendingGameIds.Count;
                _pendingGameIds.UnionWith(mediaChanged);
                if (count == _pendingGameIds.Count)
                    return;
            }

            lock (_timerLock)
            {
                if (_stopped)
                    return;

                _debounceTimer?.Dispose();
                _debounceTimer = new Timer(_ => FlushPendingGames(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            }
        }

        private void FlushPendingGames()
        {
            if (_stopped)
                return;

            List<Guid> ids;
            lock (_pendingLock)
            {
                if (_pendingGameIds.Count == 0)
                    return;

                ids = _pendingGameIds.ToList();
                _pendingGameIds.Clear();
            }

            try
            {
                var games = ids.Select(id => PlayniteApi.Database.Games.Get(id)).Where(g => g != null).ToList();
                if (games.Count > 0)
                    ScanAndTag(games);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Error during item update media scan.");
            }
        }

        private List<Game> SelectGames(IEnumerable<Game> candidates, GameScope scope, bool repair, bool manual,
            CancellationToken token = default)
        {
            try
            {
                var games = scope.Select(candidates, repair, token);
                if (manual && scope.UsesPresets && games.Count == 0)
                    PlayniteApi.Notifications.Add(new NotificationMessage("MediaAudit_Filter",
                        ResourceProvider.GetString("LOC_MediaAudit_Filter_Empty"), NotificationType.Info));
                return games;
            }
            catch (PresetUnavailableException ex)
            {
                NotifyPresetError(ex);
                return new List<Game>();
            }
        }

        private void NotifyPresetError(PresetUnavailableException ex)
        {
            logger.Warn(ex, "Media Audit could not evaluate the selected filter presets.");
            if (!_stopped)
                PlayniteApi.Notifications.Add(new NotificationMessage("MediaAudit_Filter",
                    ResourceProvider.GetString("LOC_MediaAudit_Filter_Error"), NotificationType.Error));
        }

        private ScanResult ScanAndTag(List<Game> games, CancellationToken token = default, bool alreadySelected = false)
        {
            while (!Monitor.TryEnter(_scanLock, 100))
                token.ThrowIfCancellationRequested();
            try
            {
                token.ThrowIfCancellationRequested();
                int version = Volatile.Read(ref Settings.EditVersion);
                if (_stopped || Settings.IsEditing)
                    return new ScanResult();

                if (!alreadySelected)
                    games = SelectGames(games, new GameScope(Settings, PlayniteApi.Database), false, false, token);
                if (games.Count == 0)
                    return new ScanResult();
                var scanner = new MediaScanner(PlayniteApi, Settings);
                var result = scanner.ScanGames(games, token);
                var scannedGameIds = games.Select(g => g.Id).ToHashSet();
                token.ThrowIfCancellationRequested();
                ApplyTags(result, scannedGameIds, version, token);
                logger.Info($"Media scan (item update): {games.Count} games checked, {result.Issues.Count} issues.");
                return result;
            }
            finally { Monitor.Exit(_scanLock); }
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            ShutDown();
        }

        public override void Dispose()
        {
            ShutDown();
            base.Dispose();
        }

        // Stops the timers and blocks any scan that hasn't started yet. A scan already
        // running is left to finish: Timer.Dispose() doesn't wait for an in-flight
        // callback, and the _stopped checks keep later stages from touching a database
        // that is being torn down.
        private void ShutDown()
        {
            if (_stopped)
                return;

            _stopped = true;
            PlayniteApi.Database.Games.ItemUpdated -= OnGamesUpdated;
            PlayniteApi.Database.Games.ItemCollectionChanged -= OnGamesChanged;
            StopRepairs();

            lock (_timerLock)
            {
                _scanTimer?.Dispose();
                _scanTimer = null;
                _debounceTimer?.Dispose();
                _debounceTimer = null;
            }
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            var menuSection = "@" + ResourceProvider.GetString("LOC_MediaAudit_MenuSection");

            yield return new MainMenuItem
            {
                Description = ResourceProvider.GetString(Settings.UseFilterPresets
                    ? "LOC_MediaAudit_Filter_Repair" : "LOC_MediaAudit_Menu_Repair"),
                MenuSection = menuSection,
                Action = _ => QueueRepair(true)
            };

            yield return new MainMenuItem
            {
                Description = ResourceProvider.GetString(Settings.UseFilterPresets
                    ? "LOC_MediaAudit_Filter_Scan" : "LOC_MediaAudit_Menu_ScanAll"),
                MenuSection = menuSection,
                Action = _ => Task.Run(() => RunManualScan(PlayniteApi.Database.Games.ToList()))
            };
            yield return new MainMenuItem
            {
                Description = ResourceProvider.GetString("LOC_MediaAudit_Menu_ScanSelected"),
                MenuSection = menuSection,
                Action = _ =>
                {
                    var selected = PlayniteApi.MainView.SelectedGames?.ToList();
                    if (selected == null || selected.Count == 0)
                    {
                        PlayniteApi.Notifications.Add(new NotificationMessage(
                            "MediaAudit_NoSelection",
                            ResourceProvider.GetString("LOC_MediaAudit_Notification_NoSelection"),
                            NotificationType.Info));
                        return;
                    }
                    Task.Run(() => RunManualScan(selected));
                }
            };
        }

        internal static string IssueSummary(ScanResult result, Func<string, string> localize)
        {
            return string.Join(", ", result.Issues.GroupBy(i => i.MediaType)
                .Select(group => $"{localize("LOC_MediaAudit_Media_" + group.Key)} × {group.Count()}"));
        }

        private void RunBackgroundScan()
        {
            if (!Monitor.TryEnter(_scanLock))
                return;

            try
            {
                if (_stopped)
                    return;

                logger.Info("Starting background media scan...");
                int version = Volatile.Read(ref Settings.EditVersion);
                if (Settings.IsEditing)
                    return;
                var scanner = new MediaScanner(PlayniteApi, Settings);

                // One snapshot for both, so a game added mid-scan can't land in
                // scannedGameIds unscanned and get read as having nothing wrong with it.
                var games = SelectGames(PlayniteApi.Database.Games, new GameScope(Settings, PlayniteApi.Database), false, false);
                if (games.Count == 0)
                    return;
                var result = scanner.ScanGames(games);

                var scannedGameIds = games.Select(g => g.Id).ToHashSet();
                ApplyTags(result, scannedGameIds, version);

                if (result.Issues.Count > 0 && Settings.ShowScanNotification)
                {
                    var summary = IssueSummary(result, key => ResourceProvider.GetString(key));

                    Application.Current.Dispatcher.Invoke(() =>
                        PlayniteApi.Notifications.Add(new NotificationMessage(
                            "MediaAudit_BackgroundScan",
                            string.Format(ResourceProvider.GetString("LOC_MediaAudit_Notification_IssuesFound"),
                                result.Issues.Count, summary),
                            NotificationType.Info)));
                }

                logger.Info($"Background media scan complete. {result.Issues.Count} issues found.");
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Error during background media scan.");
            }
            finally
            {
                Monitor.Exit(_scanLock);
            }
        }

        private void RunManualScan(List<Game> games)
        {
            try
            {
                RunManualScanCore(games);
            }
            catch (Exception ex)
            {
                // Runs on a Task.Run thread, where an escaping exception is unobserved.
                logger.Error(ex, "Error during manual media scan.");
            }
        }

        private void RunManualScanCore(List<Game> games)
        {
            lock (_scanLock)
            {
                int version = Volatile.Read(ref Settings.EditVersion);
                if (_stopped || Settings.IsEditing)
                    return;

                games = SelectGames(games, new GameScope(Settings, PlayniteApi.Database), false, true);
                if (games.Count == 0)
                    return;
                var scanner = new MediaScanner(PlayniteApi, Settings);
                var result = scanner.ScanGames(games);
                var scannedGameIds = games.Select(g => g.Id).ToHashSet();
                ApplyTags(result, scannedGameIds, version);

                if (result.Issues.Count == 0)
                {
                    Application.Current.Dispatcher.Invoke(() =>
                        PlayniteApi.Notifications.Add(new NotificationMessage(
                            "MediaAudit_ManualScan",
                            ResourceProvider.GetString("LOC_MediaAudit_Notification_NoIssues"),
                            NotificationType.Info)));
                }
                else
                {
                    var summary = IssueSummary(result, key => ResourceProvider.GetString(key));

                    Application.Current.Dispatcher.Invoke(() =>
                        PlayniteApi.Notifications.Add(new NotificationMessage(
                            "MediaAudit_ManualScan",
                            string.Format(ResourceProvider.GetString("LOC_MediaAudit_Notification_IssuesFoundDetail"),
                                result.Issues.Count, summary),
                            NotificationType.Info)));
                }
            }
        }

        // Resolves the tag this plugin owns for each enabled media type, keyed by the
        // GUID stored in settings. A type is omitted when it has no tag yet and no game
        // needs one, so disabled or clean checks don't litter the tag list.
        private Dictionary<MediaType, Tag> ResolveTags(HashSet<MediaType> typesWithIssues, Func<bool> canWrite)
        {
            // Work from a snapshot so TagIdsLock is never held across a Playnite database
            // call. Tags.Add/Update raise events Playnite's own UI subscribes to; holding
            // the lock through them would deadlock against the UI thread waiting on it in
            // BeginEdit or CancelEdit.
            Dictionary<MediaType, Guid> storedIds;
            lock (Settings.TagIdsLock)
            {
                storedIds = new Dictionary<MediaType, Guid>(Settings.TagIds);
            }

            var resolvedIds = new Dictionary<MediaType, Guid>();
            var tagMap = ResolveTagsCore(typesWithIssues, storedIds, resolvedIds, canWrite);

            bool storedIdsChanged = false;
            lock (Settings.TagIdsLock)
            {
                foreach (var kvp in resolvedIds)
                {
                    if (!Settings.TagIds.TryGetValue(kvp.Key, out var knownId) || knownId != kvp.Value)
                    {
                        Settings.TagIds[kvp.Key] = kvp.Value;
                        storedIdsChanged = true;
                    }
                }

                // Never persist mid-edit: SavePluginSettings writes the whole live settings
                // object, which the open dialog is binding into on every keystroke, so this
                // would commit changes the user can still cancel. The GUIDs stay in memory
                // and are written by EndEdit, or by the next scan once the dialog is closed.
                if (storedIdsChanged && canWrite())
                    SavePluginSettings(Settings);
            }

            return tagMap;
        }

        private Dictionary<MediaType, Tag> ResolveTagsCore(
            HashSet<MediaType> typesWithIssues,
            Dictionary<MediaType, Guid> storedIds,
            Dictionary<MediaType, Guid> resolvedIds, Func<bool> canWrite)
        {
            var tagMap = new Dictionary<MediaType, Tag>();

            foreach (var mediaType in Settings.EnabledMediaTypes())
            {
                var name = Settings.TagNameFor(mediaType);
                if (!canWrite())
                    break;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                Tag tag = null;
                if (storedIds.TryGetValue(mediaType, out var storedId) && storedId != Guid.Empty)
                {
                    tag = PlayniteApi.Database.Tags.Get(storedId);
                    if (tag != null && tag.Name != name)
                    {
                        // Renaming in settings renames the tag we already own, rather
                        // than abandoning it and starting a second one.
                        if (!canWrite())
                            break;
                        tag.Name = name;
                        PlayniteApi.Database.Tags.Update(tag);
                    }
                }

                if (tag == null)
                {
                    // Nothing on record. Adopt a same-named tag once, so installs that
                    // predate ID ownership keep the tags already on their games. After
                    // this the ID is stored and lookups no longer go by name.
                    tag = PlayniteApi.Database.Tags.FirstOrDefault(t => t.Name == name);
                }

                if (tag == null)
                {
                    if (!typesWithIssues.Contains(mediaType))
                        continue;

                    if (!canWrite())
                        break;
                    tag = new Tag(name);
                    PlayniteApi.Database.Tags.Add(tag);
                }

                resolvedIds[mediaType] = tag.Id;
                tagMap[mediaType] = tag;
            }

            return tagMap;
        }

        private void ApplyTags(ScanResult result, HashSet<Guid> scannedGameIds, int version, CancellationToken token = default)
        {
            bool CanWrite() => !_stopped && !token.IsCancellationRequested && !Settings.IsEditing &&
                Volatile.Read(ref Settings.EditVersion) == version;
            if (!CanWrite() || !Settings.TagUndesiredMedia)
                return;

            try
            {
                var typesWithIssues = result.Issues.Select(i => i.MediaType).ToHashSet();
                var tagMap = ResolveTags(typesWithIssues, CanWrite);
                if (tagMap.Count == 0 || !CanWrite())
                    return;

                // Several media types can be configured with the same tag name and so
                // share one Tag. Decide per tag rather than per type, otherwise one type
                // adds the tag and the next removes it again in the same pass.
                var tagGroups = tagMap
                    .GroupBy(kvp => kvp.Value.Id)
                    .Select(g => new { Tag = g.First().Value, Types = g.Select(kvp => kvp.Key).ToList() })
                    .ToList();

                var issuesByGame = result.Issues
                    .GroupBy(i => i.GameId)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.MediaType).ToHashSet());

                // A game can leave a filter while a long scan is reading the rest of the library.
                var scope = new GameScope(Settings, PlayniteApi.Database);
                using (PlayniteApi.Database.BufferedUpdate())
                {
                    foreach (var gameId in scannedGameIds)
                    {
                        if (!CanWrite())
                            return;
                        try
                        {
                            var game = PlayniteApi.Database.Games.Get(gameId);
                            if (!scope.Allows(game, false) || !CanWrite()) continue;

                            bool changed = false;
                            issuesByGame.TryGetValue(gameId, out var gameIssueTypes);

                            foreach (var group in tagGroups)
                            {
                                var tag = group.Tag;
                                bool hasTag = game.TagIds?.Contains(tag.Id) == true;
                                bool shouldTag = gameIssueTypes != null
                                    && group.Types.Any(t => gameIssueTypes.Contains(t));
                                bool indeterminate = group.Types.Any(t => result.IsIndeterminate(gameId, t));

                                switch (TagDecision.For(hasTag, shouldTag, indeterminate))
                                {
                                    case TagAction.Add:
                                        if (game.TagIds == null)
                                            game.TagIds = new List<Guid>();
                                        game.TagIds.Add(tag.Id);
                                        changed = true;
                                        break;

                                    case TagAction.Remove:
                                        game.TagIds.Remove(tag.Id);
                                        changed = true;
                                        break;
                                }
                            }

                            if (changed)
                                PlayniteApi.Database.Games.Update(game);
                        }
                        catch (PresetUnavailableException ex)
                        {
                            NotifyPresetError(ex);
                            return;
                        }
                        catch (Exception ex)
                        {
                            // Per game, so one bad entry can't abort tagging for the rest.
                            logger.Error(ex, $"Failed to apply media tags for game {gameId}.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to apply media tags.");
            }
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return Settings;
        }

        public override UserControl GetSettingsView(bool firstRunSettings)
        {
            return new MediaAuditSettingsView(PlayniteApi.Database);
        }
    }
}
