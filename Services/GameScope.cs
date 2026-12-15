using Playnite.SDK;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MediaAudit
{
    internal sealed class PresetUnavailableException : Exception
    {
        internal PresetUnavailableException(Guid id, Exception inner)
            : base($"Cannot evaluate Playnite filter preset {id}.", inner) { }
    }

    // Snapshot the selected IDs for one pass. Ask Playnite for current membership,
    // including when a long download finishes and the game may have changed.
    internal sealed class GameScope
    {
        private readonly Guid[] _include, _exclude;
        private readonly Func<Guid, Game, bool> _matches;
        internal bool UsesPresets => _include != null;

        internal GameScope(MediaAuditSettings settings, IGameDatabase database)
            : this(settings, (id, game) =>
            {
                var filter = database.FilterPresets.Get(id)?.Settings;
                if (filter == null)
                    throw new InvalidOperationException("Missing filter preset.");
                return database.GetGameMatchesFilter(game, filter);
            }) { }

        internal GameScope(MediaAuditSettings settings, Func<Guid, Game, bool> matches)
        {
            if (!settings.UseFilterPresets)
                return;
            _include = settings.IncludedFilterPresetIds.Distinct().ToArray();
            _exclude = settings.ExcludedFilterPresetIds.Distinct().ToArray();
            _matches = matches;
        }

        private bool Matches(Guid id, Game game)
        {
            try { return _matches(id, game); }
            catch (Exception ex) { throw new PresetUnavailableException(id, ex); }
        }

        internal bool Allows(Game game, bool repair)
        {
            if (game == null)
                return false;
            if (!UsesPresets)
                return !repair || game.IsInstalled;
            if (_include.Length == 0)
                return false;

            // Resolve every selected filter. A broken exclusion must never
            // silently expand the set of games eligible for a write.
            bool included = false, excluded = false;
            foreach (var id in _include)
                included |= Matches(id, game);
            foreach (var id in _exclude)
                excluded |= Matches(id, game);
            return included && !excluded;
        }

        internal List<Game> Select(IEnumerable<Game> candidates, bool repair, CancellationToken token = default)
        {
            var games = new List<Game>();
            foreach (var game in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (Allows(game, repair))
                    games.Add(game);
            }
            return games;
        }
    }
}
