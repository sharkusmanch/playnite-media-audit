using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaAudit
{
    internal sealed class RepairRequest
    {
        internal bool Manual;
        internal readonly HashSet<Guid> Installs = new HashSet<Guid>();
        internal readonly HashSet<string> Completed = new HashSet<string>();

        internal void MergeInterrupted(RepairRequest interrupted)
        {
            Installs.UnionWith(interrupted.Installs);
            Manual |= interrupted.Manual;
            if (interrupted.Manual)
                Completed.UnionWith(interrupted.Completed);
        }
    }

    internal sealed class RepairBatch
    {
        private static readonly MediaType[] TypesToRepair =
            { MediaType.Trailer, MediaType.Logo, MediaType.Icon, MediaType.Cover, MediaType.Background };
        internal Game Game { get; private set; }
        internal bool IsRetry { get; private set; }
        internal List<MediaType> Types { get; private set; }

        internal static IEnumerable<RepairBatch> Order(IEnumerable<Game> games, RepairBackoff backoff,
            ISet<Guid> installed, bool preferNew)
        {
            // Snapshot the split before any downloads. A fresh miss must never
            // become a second attempt in the same pass, even for a manual run.
            var batches = games.SelectMany(game => TypesToRepair
                .GroupBy(type => backoff.IsRetry(game.Id, type))
                .Select(group => new RepairBatch { Game = game, IsRetry = group.Key, Types = group.ToList() }));
            if (!preferNew)
                return batches.OrderBy(batch => batch.Game.Hidden).ToList();

            return batches.OrderBy(batch => batch.IsRetry)
                .ThenByDescending(batch => installed.Contains(batch.Game.Id))
                .ThenByDescending(batch => batch.Game.Added)
                .ThenBy(batch => batch.Game.Hidden).ToList();
        }
    }
}
