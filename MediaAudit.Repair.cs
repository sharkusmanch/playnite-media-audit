using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaAudit
{
    public partial class MediaAuditPlugin
    {
        private readonly object _repairLock = new object();
        private readonly HashSet<Guid> _playing = new HashSet<Guid>();
        private RepairRequest _pendingRepair = new RepairRequest();
        private CancellationTokenSource _repairRun;
        private Timer _repairTimer;
        private bool _repairEnabled;

        internal void PauseRepairsForEdit()
        {
            lock (_repairLock)
                _repairRun?.Cancel();
        }

        internal void UpdateRepairSchedule()
        {
            lock (_repairLock)
            {
                _repairEnabled = Settings.AutoRepairInstalled;
                _repairRun?.Cancel();
                _repairTimer?.Dispose();
                _repairTimer = null;
            }
            QueueRepair();
        }

        public override void OnGameInstalled(OnGameInstalledEventArgs args) => QueueInstalls(new[] { args.Game.Id });

        private void QueueInstalls(IEnumerable<Guid> ids)
        {
            lock (_repairLock)
            {
                if (_stopped)
                    return;
                int count = _pendingRepair.Installs.Count;
                _pendingRepair.Installs.UnionWith(ids);
                if (count == _pendingRepair.Installs.Count || !_repairEnabled)
                    return;
            }
            QueueRepair();
        }

        private bool NewInstallsPending()
        {
            lock (_repairLock)
                return _pendingRepair.Installs.Count != 0;
        }

        public override void OnLibraryUpdated(OnLibraryUpdatedEventArgs args) => QueueRepair();

        public override void OnGameStarting(OnGameStartingEventArgs args)
        {
            lock (_repairLock)
            {
                _playing.Add(args.Game.Id);
                _repairRun?.Cancel();
            }
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args) => ResumeRepairs(args.Game.Id);
        public override void OnGameStartupCancelled(OnGameStartupCancelledEventArgs args) => ResumeRepairs(args.Game.Id);

        private void ResumeRepairs(Guid id)
        {
            lock (_repairLock)
                _playing.Remove(id);
            QueueRepair();
        }

        private void StopRepairs()
        {
            lock (_repairLock)
            {
                _repairTimer?.Dispose();
                _repairTimer = null;
                _repairRun?.Cancel();
            }
        }

        // Use an independent schedule so repair doesn't require a library-wide scan.
        private void QueueRepair(bool force = false)
        {
            lock (_repairLock)
            {
                _pendingRepair.Manual |= force;
                if (_stopped || (!_repairEnabled && !_pendingRepair.Manual) || _playing.Count != 0)
                    return;
                if (_repairTimer == null)
                    _repairTimer = new Timer(_ => Task.Run(RunRepairAsync), null, Timeout.Infinite, Timeout.Infinite);
                _repairTimer.Change(TimeSpan.FromSeconds(_pendingRepair.Manual ? 1 : 20), TimeSpan.FromHours(4));
            }
        }

        internal static TimeSpan? RetryDelay(DateTime? resume, DateTime now)
        {
            if (!resume.HasValue || resume.Value >= now.AddHours(4))
                return null;
            return TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((resume.Value - now).TotalSeconds)));
        }

        private async Task RunRepairAsync()
        {
            RepairRequest request;
            bool resume = false;
            CancellationTokenSource run;
            lock (_repairLock)
            {
                if (_stopped || _playing.Count > 0 || (!_repairEnabled && !_pendingRepair.Manual))
                    return;
                if (_repairRun != null || Settings.IsEditing)
                {
                    _repairTimer?.Change(TimeSpan.FromSeconds(30), TimeSpan.FromHours(4));
                    return;
                }
                request = _pendingRepair;
                _pendingRepair = new RepairRequest();
                _repairRun = run = new CancellationTokenSource();
            }

            try
            {
                run.Token.ThrowIfCancellationRequested();
                var scope = new GameScope(Settings, PlayniteApi.Database);
                var games = SelectGames(PlayniteApi.Database.Games, scope, true, request.Manual, run.Token)
                    .OrderBy(g => g.Hidden).ToList();
                if (games.Count == 0)
                    return;
                logger.Info($"Media repair: checking {games.Count} games ({(scope.UsesPresets ? "filter presets" : "installed")}).");
                // Reconcile old tags even when the file arrived outside Playnite.
                var result = ScanAndTag(games, run.Token, alreadySelected: true);
                run.Token.ThrowIfCancellationRequested();
                var repair = new MediaRepair(PlayniteApi, Settings, GetPluginUserDataPath(), run.Token,
                    () => !_stopped && !Settings.IsEditing && !run.IsCancellationRequested, scope: scope);
                var complete = await repair.Run(games, result, request, NewInstallsPending, game =>
                    !_stopped && !run.IsCancellationRequested && game != null
                        ? ScanAndTag(new List<Game> { game }, run.Token, alreadySelected: true) : null).ConfigureAwait(false);
                run.Token.ThrowIfCancellationRequested();
                if (!complete)
                {
                    if (repair.HistoryUnavailable)
                    {
                        lock (_repairLock)
                            _pendingRepair.Installs.UnionWith(request.Installs);
                        if (!_stopped)
                            PlayniteApi.Notifications.Add(new NotificationMessage("MediaAudit_Repair",
                                ResourceProvider.GetString("LOC_MediaAudit_RepairHistoryError"), NotificationType.Error));
                    }
                    else
                        resume = true;
                    return;
                }
                var delay = RetryDelay(repair.Budget.ResumeUtc, DateTime.UtcNow);
                lock (_repairLock)
                {
                    if (delay.HasValue && !_stopped && _repairEnabled && !_pendingRepair.Manual &&
                        _pendingRepair.Installs.Count == 0 && !run.IsCancellationRequested)
                        _repairTimer?.Change(delay.Value, TimeSpan.FromHours(4));
                }
                var deferred = repair.Budget.Deferred;
                logger.Info($"Media repair: finished. Global repair limit deferred {deferred} item(s).");
                if (request.Manual && !_stopped)
                    PlayniteApi.Notifications.Add(new NotificationMessage("MediaAudit_Repair",
                        deferred > 0 ? string.Format(ResourceProvider.GetString("LOC_MediaAudit_RepairDeferred"), deferred)
                            : ResourceProvider.GetString(scope.UsesPresets ? "LOC_MediaAudit_Filter_Done"
                                : "LOC_MediaAudit_RepairComplete"), NotificationType.Info));
            }
            catch (PresetUnavailableException ex)
            {
                NotifyPresetError(ex);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                resume = true;
                logger.Debug("Media repair interrupted.");
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Error during installed game media repair.");
            }
            finally
            {
                lock (_repairLock)
                {
                    if (resume && !_stopped)
                        _pendingRepair.MergeInterrupted(request);
                    _repairRun = null;
                    run.Dispose();
                }
                if (resume)
                    QueueRepair();
            }
        }
    }
}
