using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Xunit;

namespace MediaAudit.Tests
{
    public class GameScopeTests
    {
        private readonly Guid _one = Guid.NewGuid(), _two = Guid.NewGuid(), _exclude = Guid.NewGuid();
        private readonly Game _installed = new Game { Id = Guid.NewGuid(), IsInstalled = true };
        private readonly Game _remote = new Game { Id = Guid.NewGuid(), Hidden = true };
        private readonly Game _other = new Game { Id = Guid.NewGuid(), IsInstalled = true };
        private readonly MediaAuditSettings _settings = new MediaAuditSettings();
        private Game[] Games => new[] { _installed, _remote, _other };

        private bool Match(Guid id, Game game)
        {
            if (id == _one) return game == _installed;
            if (id == _two) return game != _other;
            if (id == _exclude) return game == _installed;
            throw new InvalidOperationException();
        }

        [Fact]
        public void ExistingProfileScansEverythingAndRepairsInstalledGamesWithoutResolvingPresets()
        {
            var scope = new GameScope(_settings, (id, game) => throw new Exception());
            Assert.Equal(Games, scope.Select(Games, false));
            Assert.Equal(new[] { _installed, _other }, scope.Select(Games, true));
            _installed.IsInstalled = false;
            Assert.False(scope.Allows(_installed, true));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OverlappingIncludesDeduplicateAndExclusionsWinEvenForInstalledGames(bool repair)
        {
            _settings.UseFilterPresets = true;
            _settings.IncludedFilterPresetIds.AddRange(new[] { _one, _two });
            var scope = new GameScope(_settings, Match);
            Assert.Equal(new[] { _installed, _remote }, scope.Select(Games, repair));
            _settings.ExcludedFilterPresetIds.Add(_exclude);
            var restricted = new GameScope(_settings, Match);
            Assert.Equal(new[] { _remote }, restricted.Select(Games, repair));
            Assert.Empty(restricted.Select(new[] { _installed, _other }, repair));
            Assert.True(scope.Allows(_installed, repair));
            Assert.False(restricted.Allows(null, repair));
        }

        [Fact]
        public void EnabledButEmptyNeverDefaultsToTheLibrary()
        {
            _settings.UseFilterPresets = true;
            var scope = new GameScope(_settings, Match);
            Assert.Empty(scope.Select(Games, true));
            Assert.Empty(scope.Select(Games, false));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void FailedPresetDoesNotProduceAPartialSelection(bool exclusion)
        {
            _settings.UseFilterPresets = true;
            _settings.IncludedFilterPresetIds.Add(_one);
            (exclusion ? _settings.ExcludedFilterPresetIds : _settings.IncludedFilterPresetIds).Add(Guid.NewGuid());
            var scope = new GameScope(_settings, Match);
            Assert.Throws<PresetUnavailableException>(() => scope.Select(Games, true));
        }

        [Fact]
        public void PresetEditsAreReevaluatedAndCancelledWorkDoesNotScan()
        {
            _settings.UseFilterPresets = true;
            _settings.IncludedFilterPresetIds.Add(_two);
            bool match = true;
            var scope = new GameScope(_settings, (id, game) => match);
            Assert.True(scope.Allows(_remote, true));
            match = false;
            Assert.False(scope.Allows(_remote, true));
            Assert.Throws<OperationCanceledException>(() => scope.Select(Games, true, new CancellationToken(true)));
        }

        [Fact]
        public void SettingsKeepIdsWithoutSharingMutableLists()
        {
            _settings.UseFilterPresets = true;
            _settings.IncludedFilterPresetIds.Add(_one);
            _settings.ExcludedFilterPresetIds.Add(_two);
            var copy = new MediaAuditSettings(_settings, key => key);
            _settings.IncludedFilterPresetIds.Clear();
            _settings.ExcludedFilterPresetIds.Clear();
            Assert.True(copy.UseFilterPresets);
            Assert.Equal(_one, copy.IncludedFilterPresetIds.Single());
            Assert.Equal(_two, copy.ExcludedFilterPresetIds.Single());
        }
    }
}
