using Playnite.SDK;
using Playnite.SDK.Data;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MediaAudit
{
    public class MediaAuditSettings : ISettings, INotifyPropertyChanged
    {
        private readonly MediaAuditPlugin _plugin;
        private MediaAuditSettings _previousSettings;

        // Guards TagIds against a scan writing new tag GUIDs on the timer thread while
        // the UI thread serializes this object. Plain fields aren't serialized, so
        // neither of these ends up in the settings JSON.
        internal readonly object TagIdsLock = new object();

        // True between BeginEdit and End/CancelEdit. A scan that finishes in that window
        // must not persist settings, or it would commit edits the user may still cancel.
        internal volatile bool IsEditing;
        internal int EditVersion;

        public event PropertyChangedEventHandler PropertyChanged;

        private void NotifyPropertyChanged([CallerMemberName] string name = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        // General
        public bool UseFilterPresets { get; set; }
        public List<Guid> IncludedFilterPresetIds { get; set; } = new List<Guid>();
        public List<Guid> ExcludedFilterPresetIds { get; set; } = new List<Guid>();
        public bool AutoRepairInstalled { get; set; }
        // Keep the persisted keys so upgrades retain the existing limit and interval.
        public int MaxRetriesPerWindow { get; set; } = 5;
        public int RetryWindowMinutes { get; set; } = 60;
        public bool PreferNewGames { get; set; } = true;
        public bool RepairArtwork { get; set; } = true;
        public bool Prefer4KBackgrounds { get; set; }
        public bool ReplaceLowQualityArtwork { get; set; }
        public bool RepairLogos { get; set; } = true;
        public bool RepairTrailers { get; set; } = true;
        public bool SearchYouTube { get; set; }

        private bool _backgroundScanEnabled = true;
        public bool BackgroundScanEnabled
        {
            get => _backgroundScanEnabled;
            set { _backgroundScanEnabled = value; NotifyPropertyChanged(); }
        }

        private int _scanIntervalMinutes = 60;
        public int ScanIntervalMinutes
        {
            get => _scanIntervalMinutes;
            set { _scanIntervalMinutes = value; NotifyPropertyChanged(); }
        }

        private bool _reportMissing = false;
        public bool ReportMissing
        {
            get => _reportMissing;
            set { _reportMissing = value; NotifyPropertyChanged(); }
        }

        private bool _showScanNotification = true;
        public bool ShowScanNotification
        {
            get => _showScanNotification;
            set { _showScanNotification = value; NotifyPropertyChanged(); }
        }

        private bool _tagUndesiredMedia = true;
        public bool TagUndesiredMedia
        {
            get => _tagUndesiredMedia;
            set { _tagUndesiredMedia = value; NotifyPropertyChanged(); }
        }

        // GUIDs of the tags this plugin owns, keyed by media type. Tags are managed by
        // ID rather than by name so that renaming one in settings renames the existing
        // tag instead of orphaning it and adopting a second one.
        private Dictionary<MediaType, Guid> _tagIds = new Dictionary<MediaType, Guid>();
        public Dictionary<MediaType, Guid> TagIds
        {
            get => _tagIds;
            set { _tagIds = value ?? new Dictionary<MediaType, Guid>(); NotifyPropertyChanged(); }
        }

        private string _iconTagName = "Undesired Icon";
        public string IconTagName
        {
            get => _iconTagName;
            set { _iconTagName = value; NotifyPropertyChanged(); }
        }

        private string _coverTagName = "Undesired Cover";
        public string CoverTagName
        {
            get => _coverTagName;
            set { _coverTagName = value; NotifyPropertyChanged(); }
        }

        private string _backgroundTagName = "Undesired Background";
        public string BackgroundTagName
        {
            get => _backgroundTagName;
            set { _backgroundTagName = value; NotifyPropertyChanged(); }
        }

        // What to check
        private bool _checkIcons = true;
        public bool CheckIcons
        {
            get => _checkIcons;
            set { _checkIcons = value; NotifyPropertyChanged(); }
        }

        private bool _checkCovers = true;
        public bool CheckCovers
        {
            get => _checkCovers;
            set { _checkCovers = value; NotifyPropertyChanged(); }
        }

        private bool _checkBackgrounds = true;
        public bool CheckBackgrounds
        {
            get => _checkBackgrounds;
            set { _checkBackgrounds = value; NotifyPropertyChanged(); }
        }

        // Icon standards (square, 1:1)
        private int _iconMinSize = 64;
        public int IconMinSize
        {
            get => _iconMinSize;
            set { _iconMinSize = value; NotifyPropertyChanged(); }
        }

        private int _iconMaxSize = 512;
        public int IconMaxSize
        {
            get => _iconMaxSize;
            set { _iconMaxSize = value; NotifyPropertyChanged(); }
        }

        private double _iconAspectRatioTolerance = 0.1;
        public double IconAspectRatioTolerance
        {
            get => _iconAspectRatioTolerance;
            set { _iconAspectRatioTolerance = value; NotifyPropertyChanged(); }
        }

        // Cover standards (portrait, ~2:3)
        private double _coverAspectRatio = 0.667;
        public double CoverAspectRatio
        {
            get => _coverAspectRatio;
            set { _coverAspectRatio = value; NotifyPropertyChanged(); }
        }

        private double _coverAspectRatioTolerance = 0.15;
        public double CoverAspectRatioTolerance
        {
            get => _coverAspectRatioTolerance;
            set { _coverAspectRatioTolerance = value; NotifyPropertyChanged(); }
        }

        private int _coverMinWidth = 300;
        public int CoverMinWidth
        {
            get => _coverMinWidth;
            set { _coverMinWidth = value; NotifyPropertyChanged(); }
        }

        private int _coverMinHeight = 400;
        public int CoverMinHeight
        {
            get => _coverMinHeight;
            set { _coverMinHeight = value; NotifyPropertyChanged(); }
        }

        // Extra Metadata - Logo
        private bool _checkLogos = false;
        public bool CheckLogos
        {
            get => _checkLogos;
            set { _checkLogos = value; NotifyPropertyChanged(); }
        }

        private bool _logoInstalledOnly = true;
        public bool LogoInstalledOnly
        {
            get => _logoInstalledOnly;
            set { _logoInstalledOnly = value; NotifyPropertyChanged(); }
        }

        private string _logoTagName = "Undesired Logo";
        public string LogoTagName
        {
            get => _logoTagName;
            set { _logoTagName = value; NotifyPropertyChanged(); }
        }

        private double _logoAspectRatio = 2.5;
        public double LogoAspectRatio
        {
            get => _logoAspectRatio;
            set { _logoAspectRatio = value; NotifyPropertyChanged(); }
        }

        private double _logoAspectRatioTolerance = 1.5;
        public double LogoAspectRatioTolerance
        {
            get => _logoAspectRatioTolerance;
            set { _logoAspectRatioTolerance = value; NotifyPropertyChanged(); }
        }

        private int _logoMinWidth = 400;
        public int LogoMinWidth
        {
            get => _logoMinWidth;
            set { _logoMinWidth = value; NotifyPropertyChanged(); }
        }

        private int _logoMinHeight = 150;
        public int LogoMinHeight
        {
            get => _logoMinHeight;
            set { _logoMinHeight = value; NotifyPropertyChanged(); }
        }

        // Extra Metadata - Videos
        private bool _checkTrailers = false;
        public bool CheckTrailers
        {
            get => _checkTrailers;
            set { _checkTrailers = value; NotifyPropertyChanged(); }
        }

        private bool _trailerInstalledOnly = true;
        public bool TrailerInstalledOnly
        {
            get => _trailerInstalledOnly;
            set { _trailerInstalledOnly = value; NotifyPropertyChanged(); }
        }

        private string _trailerTagName = "Missing Trailer";
        public string TrailerTagName
        {
            get => _trailerTagName;
            set { _trailerTagName = value; NotifyPropertyChanged(); }
        }

        private bool _checkMicrotrailers = false;
        public bool CheckMicrotrailers
        {
            get => _checkMicrotrailers;
            set { _checkMicrotrailers = value; NotifyPropertyChanged(); }
        }

        private bool _microtrailerInstalledOnly = true;
        public bool MicrotrailerInstalledOnly
        {
            get => _microtrailerInstalledOnly;
            set { _microtrailerInstalledOnly = value; NotifyPropertyChanged(); }
        }

        private string _microtrailerTagName = "Missing Microtrailer";
        public string MicrotrailerTagName
        {
            get => _microtrailerTagName;
            set { _microtrailerTagName = value; NotifyPropertyChanged(); }
        }

        // Extra Metadata - Game Music (PlayniteSound)
        private bool _checkGameMusic = false;
        public bool CheckGameMusic
        {
            get => _checkGameMusic;
            set { _checkGameMusic = value; NotifyPropertyChanged(); }
        }

        private bool _gameMusicInstalledOnly = true;
        public bool GameMusicInstalledOnly
        {
            get => _gameMusicInstalledOnly;
            set { _gameMusicInstalledOnly = value; NotifyPropertyChanged(); }
        }

        private string _gameMusicTagName = "Missing Game Music";
        public string GameMusicTagName
        {
            get => _gameMusicTagName;
            set { _gameMusicTagName = value; NotifyPropertyChanged(); }
        }

        // Background standards (landscape, ~16:9)
        private double _backgroundAspectRatio = 1.778;
        public double BackgroundAspectRatio
        {
            get => _backgroundAspectRatio;
            set { _backgroundAspectRatio = value; NotifyPropertyChanged(); }
        }

        private double _backgroundAspectRatioTolerance = 0.3;
        public double BackgroundAspectRatioTolerance
        {
            get => _backgroundAspectRatioTolerance;
            set { _backgroundAspectRatioTolerance = value; NotifyPropertyChanged(); }
        }

        private int _backgroundMinWidth = 1280;
        public int BackgroundMinWidth
        {
            get => _backgroundMinWidth;
            set { _backgroundMinWidth = value; NotifyPropertyChanged(); }
        }

        private int _backgroundMinHeight = 720;
        public int BackgroundMinHeight
        {
            get => _backgroundMinHeight;
            set { _backgroundMinHeight = value; NotifyPropertyChanged(); }
        }

        public MediaAuditSettings() { }

        public MediaAuditSettings(MediaAuditPlugin plugin)
            : this(plugin.LoadPluginSettings<MediaAuditSettings>(), key => ResourceProvider.GetString(key))
        {
            _plugin = plugin;
        }

        internal MediaAuditSettings(MediaAuditSettings saved, Func<string, string> localize)
        {
            // Saved names identify library tags and may be used in filters.
            // Apply the current language only when creating a new profile.
            if (saved != null)
            {
                CopyFrom(saved);
                return;
            }
            IconTagName = localize("LOC_MediaAudit_Tag_Icon") ?? IconTagName;
            CoverTagName = localize("LOC_MediaAudit_Tag_Cover") ?? CoverTagName;
            BackgroundTagName = localize("LOC_MediaAudit_Tag_Background") ?? BackgroundTagName;
            LogoTagName = localize("LOC_MediaAudit_Tag_Logo") ?? LogoTagName;
            TrailerTagName = localize("LOC_MediaAudit_Tag_Trailer") ?? TrailerTagName;
            MicrotrailerTagName = localize("LOC_MediaAudit_Tag_Microtrailer") ?? MicrotrailerTagName;
            GameMusicTagName = localize("LOC_MediaAudit_Tag_GameMusic") ?? GameMusicTagName;
        }

        // Media types the current settings actually audit. Tag handling keys off this,
        // so a disabled check neither creates its tag nor strips it from games.
        internal IEnumerable<MediaType> EnabledMediaTypes()
        {
            if (CheckIcons) yield return MediaType.Icon;
            if (CheckCovers) yield return MediaType.Cover;
            if (CheckBackgrounds) yield return MediaType.Background;
            if (CheckLogos) yield return MediaType.Logo;
            if (CheckTrailers) yield return MediaType.Trailer;
            if (CheckMicrotrailers) yield return MediaType.Microtrailer;
            if (CheckGameMusic) yield return MediaType.GameMusic;
        }

        internal string TagNameFor(MediaType mediaType)
        {
            switch (mediaType)
            {
                case MediaType.Icon: return IconTagName;
                case MediaType.Cover: return CoverTagName;
                case MediaType.Background: return BackgroundTagName;
                case MediaType.Logo: return LogoTagName;
                case MediaType.Trailer: return TrailerTagName;
                case MediaType.Microtrailer: return MicrotrailerTagName;
                case MediaType.GameMusic: return GameMusicTagName;
                default: return null;
            }
        }

        private void CopyFrom(MediaAuditSettings source)
        {
            UseFilterPresets = source.UseFilterPresets;
            IncludedFilterPresetIds = new List<Guid>(source.IncludedFilterPresetIds ?? new List<Guid>());
            ExcludedFilterPresetIds = new List<Guid>(source.ExcludedFilterPresetIds ?? new List<Guid>());
            BackgroundScanEnabled = source.BackgroundScanEnabled;
            AutoRepairInstalled = source.AutoRepairInstalled;
            MaxRetriesPerWindow = source.MaxRetriesPerWindow;
            RetryWindowMinutes = source.RetryWindowMinutes;
            PreferNewGames = source.PreferNewGames;
            RepairArtwork = source.RepairArtwork;
            Prefer4KBackgrounds = source.Prefer4KBackgrounds;
            ReplaceLowQualityArtwork = source.ReplaceLowQualityArtwork;
            RepairLogos = source.RepairLogos;
            RepairTrailers = source.RepairTrailers;
            SearchYouTube = source.SearchYouTube;
            ScanIntervalMinutes = source.ScanIntervalMinutes;
            ReportMissing = source.ReportMissing;
            ShowScanNotification = source.ShowScanNotification;
            TagUndesiredMedia = source.TagUndesiredMedia;
            TagIds = source.TagIds == null
                ? new Dictionary<MediaType, Guid>()
                : new Dictionary<MediaType, Guid>(source.TagIds);
            IconTagName = source.IconTagName;
            CoverTagName = source.CoverTagName;
            BackgroundTagName = source.BackgroundTagName;
            CheckIcons = source.CheckIcons;
            CheckCovers = source.CheckCovers;
            CheckBackgrounds = source.CheckBackgrounds;
            IconMinSize = source.IconMinSize;
            IconMaxSize = source.IconMaxSize;
            IconAspectRatioTolerance = source.IconAspectRatioTolerance;
            CoverAspectRatio = source.CoverAspectRatio;
            CoverAspectRatioTolerance = source.CoverAspectRatioTolerance;
            CoverMinWidth = source.CoverMinWidth;
            CoverMinHeight = source.CoverMinHeight;
            BackgroundAspectRatio = source.BackgroundAspectRatio;
            BackgroundAspectRatioTolerance = source.BackgroundAspectRatioTolerance;
            BackgroundMinWidth = source.BackgroundMinWidth;
            BackgroundMinHeight = source.BackgroundMinHeight;
            CheckLogos = source.CheckLogos;
            LogoInstalledOnly = source.LogoInstalledOnly;
            LogoTagName = source.LogoTagName;
            LogoAspectRatio = source.LogoAspectRatio;
            LogoAspectRatioTolerance = source.LogoAspectRatioTolerance;
            LogoMinWidth = source.LogoMinWidth;
            LogoMinHeight = source.LogoMinHeight;
            CheckTrailers = source.CheckTrailers;
            TrailerInstalledOnly = source.TrailerInstalledOnly;
            TrailerTagName = source.TrailerTagName;
            CheckMicrotrailers = source.CheckMicrotrailers;
            MicrotrailerInstalledOnly = source.MicrotrailerInstalledOnly;
            MicrotrailerTagName = source.MicrotrailerTagName;
            CheckGameMusic = source.CheckGameMusic;
            GameMusicInstalledOnly = source.GameMusicInstalledOnly;
            GameMusicTagName = source.GameMusicTagName;
        }

        public void BeginEdit()
        {
            IsEditing = true;
            System.Threading.Interlocked.Increment(ref EditVersion);
            _plugin?.PauseRepairsForEdit();
            lock (TagIdsLock)
            {
                // GetClone serializes this object, which enumerates TagIds. A scan on the
                // timer thread writes to that same dictionary, so the clone has to take
                // the lock or opening settings mid-scan can throw.
                _previousSettings = Serialization.GetClone(this);
            }
        }

        public void CancelEdit()
        {
            lock (TagIdsLock)
            {
                // Tag ownership isn't part of the edit transaction. A scan may have created
                // tags and applied them to games while the dialog was open; reverting those
                // GUIDs would orphan exactly the tags this plugin just started managing.
                // The swap has to be atomic against a scan: CopyFrom installs a dictionary
                // from the stale snapshot, and a GUID written into it before the restore
                // below would be thrown away with it.
                var ownedTagIds = TagIds;
                CopyFrom(_previousSettings);
                TagIds = ownedTagIds;
            }
            IsEditing = false;
        }

        public void EndEdit()
        {
            IsEditing = false;
            lock (TagIdsLock)
            {
                _plugin.SavePluginSettings(this);
            }
            // Pick up a changed interval or a toggled-off background scan now, rather
            // than leaving the old schedule running until Playnite restarts.
            _plugin.ApplyScanSchedule();
            _plugin.UpdateRepairSchedule();
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            if (UseFilterPresets && IncludedFilterPresetIds.Count == 0)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Filter_Choose"));
            if (BackgroundScanEnabled && ScanIntervalMinutes < 1)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Validation_ScanInterval"));
            if (MaxRetriesPerWindow < 0 || MaxRetriesPerWindow > RepairBudget.MaxLimit)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Validation_RetryLimit"));
            if (RetryWindowMinutes < 1 || RetryWindowMinutes > RepairBudget.MaxMinutes)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Validation_RetryWindow"));
            if (IconMinSize < 1)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Validation_IconMinSize"));
            if (CoverMinWidth < 1 || CoverMinHeight < 1)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Validation_CoverMinDimensions"));
            if (BackgroundMinWidth < 1 || BackgroundMinHeight < 1)
                errors.Add(ResourceProvider.GetString("LOC_MediaAudit_Validation_BackgroundMinDimensions"));
            return errors.Count == 0;
        }
    }
}
