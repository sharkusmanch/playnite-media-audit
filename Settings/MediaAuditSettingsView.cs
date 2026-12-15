using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace MediaAudit
{
    public partial class MediaAuditSettingsView : UserControl
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private class MediaPreset
        {
            public string Name { get; set; }
            public double AspectRatio { get; set; }
            public double Tolerance { get; set; }
            public int MinWidth { get; set; }
            public int MinHeight { get; set; }
            public int MaxWidth { get; set; }
            public int MaxHeight { get; set; }

            public override string ToString() => Name.StartsWith("LOC_", StringComparison.Ordinal) ? Loc(Name) : Name;
        }

        private static readonly List<MediaPreset> IconPresets = new List<MediaPreset>
        {
            new MediaPreset { Name = "LOC_MediaAudit_Preset_SquareDefault", AspectRatio = 1.0, Tolerance = 0.1, MinWidth = 64,  MinHeight = 64,  MaxWidth = 512,  MaxHeight = 512 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_SquareLarge", AspectRatio = 1.0, Tolerance = 0.1, MinWidth = 128, MinHeight = 128, MaxWidth = 1024, MaxHeight = 1024 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_StandardIco", AspectRatio = 1.0, Tolerance = 0.1, MinWidth = 256, MinHeight = 256, MaxWidth = 256,  MaxHeight = 256 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_SquareAny", AspectRatio = 1.0, Tolerance = 0.1, MinWidth = 16,  MinHeight = 16,  MaxWidth = 0,    MaxHeight = 0 },
        };

        private static readonly List<MediaPreset> CoverPresets = new List<MediaPreset>
        {
            new MediaPreset { Name = "LOC_MediaAudit_UI_ExactSquare", AspectRatio = 1.0, Tolerance = 0, MinWidth = 300, MinHeight = 300 },
            new MediaPreset { Name = "Steam (2:3)",            AspectRatio = 0.667, Tolerance = 0.1,  MinWidth = 300, MinHeight = 450 },
            new MediaPreset { Name = "Epic Games (2:3 HD)",    AspectRatio = 0.667, Tolerance = 0.1,  MinWidth = 600, MinHeight = 900 },
            new MediaPreset { Name = "GOG (27:38)",            AspectRatio = 0.71,  Tolerance = 0.1,  MinWidth = 342, MinHeight = 482 },
            new MediaPreset { Name = "IGDB (3:4)",             AspectRatio = 0.75,  Tolerance = 0.1,  MinWidth = 264, MinHeight = 352 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_Portrait", AspectRatio = 0.75,  Tolerance = 0.1,  MinWidth = 300, MinHeight = 400 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_TallPortrait", AspectRatio = 0.5625, Tolerance = 0.1, MinWidth = 360, MinHeight = 640 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_AnyPortrait", AspectRatio = 0.7,   Tolerance = 0.2,  MinWidth = 200, MinHeight = 280 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_SteamHeader", AspectRatio = 2.19,  Tolerance = 0.15, MinWidth = 460, MinHeight = 215 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_Square", AspectRatio = 1.0,   Tolerance = 0.1,  MinWidth = 300, MinHeight = 300 },
        };

        private static readonly List<MediaPreset> LogoPresets = new List<MediaPreset>
        {
            new MediaPreset { Name = "LOC_MediaAudit_Preset_WideLogo", AspectRatio = 2.5, Tolerance = 1.5, MinWidth = 400, MinHeight = 150 },
            new MediaPreset { Name = "SteamGridDB",            AspectRatio = 2.5, Tolerance = 1.5, MinWidth = 500, MinHeight = 200 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_SteamLogo", AspectRatio = 2.5, Tolerance = 0.5, MinWidth = 600, MinHeight = 240 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_AnyLogo", AspectRatio = 2.5, Tolerance = 2.0, MinWidth = 200, MinHeight = 80 },
        };

        private static readonly List<MediaPreset> BackgroundPresets = new List<MediaPreset>
        {
            new MediaPreset { Name = "LOC_MediaAudit_UI_ExactWide", AspectRatio = 16d / 9, Tolerance = 0, MinWidth = 16, MinHeight = 9 },
            new MediaPreset { Name = "16:9 720p",              AspectRatio = 16d / 9, Tolerance = 0.15, MinWidth = 1280, MinHeight = 720 },
            new MediaPreset { Name = "16:9 1080p",             AspectRatio = 16d / 9, Tolerance = 0.15, MinWidth = 1920, MinHeight = 1080 },
            new MediaPreset { Name = "16:9 1440p",             AspectRatio = 16d / 9, Tolerance = 0.15, MinWidth = 2560, MinHeight = 1440 },
            new MediaPreset { Name = "16:9 4K",                AspectRatio = 16d / 9, Tolerance = 0.15, MinWidth = 3840, MinHeight = 2160 },
            new MediaPreset { Name = "16:10",                  AspectRatio = 1.6,   Tolerance = 0.15, MinWidth = 1920, MinHeight = 1200 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_Ultrawide", AspectRatio = 2.333, Tolerance = 0.15, MinWidth = 2560, MinHeight = 1080 },
            new MediaPreset { Name = "Steam Hero (32:15)",     AspectRatio = 2.133, Tolerance = 0.15, MinWidth = 3200, MinHeight = 1500 },
            new MediaPreset { Name = "LOC_MediaAudit_Preset_AnyLandscape", AspectRatio = 1.6,   Tolerance = 0.5,  MinWidth = 1280, MinHeight = 720 },
        };

        public MediaAuditSettingsView() : this(null) { }

        internal MediaAuditSettingsView(IGameDatabase database)
        {
            var tabs = new TabControl { Margin = new Thickness(4), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var games = AddTab(tabs, "Games");
            var audits = AddTab(tabs, "Audits");
            var repairs = AddTab(tabs, "Repairs");
            var artwork = AddTab(tabs, "Artwork");
            var tags = AddTab(tabs, "Tags");

            AddSection(games, Loc("LOC_MediaAudit_Filter_Title"), stack => AddFilterOptions(stack, database));

            AddSection(audits, Loc("LOC_MediaAudit_Section_General"), stack =>
            {
                var schedule = Check(stack, "BackgroundScanEnabled");
                DependsOn(Field(stack, "ScanInterval", "ScanIntervalMinutes"), schedule);
                Check(stack, "ReportMissing");
                Check(stack, "ShowScanNotification");
            });

            AddSection(audits, Loc("LOC_MediaAudit_Section_MediaTypes"), stack =>
            {
                Check(stack, "CheckCovers");
                Check(stack, "CheckBackgrounds");
                Check(stack, "CheckIcons");
                ExtraCheck(stack, "CheckLogos", "LogoInstalledOnly");
                ExtraCheck(stack, "CheckTrailers", "TrailerInstalledOnly");
                ExtraCheck(stack, "CheckMicrotrailers", "MicrotrailerInstalledOnly");
                ExtraCheck(stack, "CheckGameMusic", "GameMusicInstalledOnly");
                Hint(stack, Loc("LOC_MediaAudit_UI_AuditOnly"));
            });

            _repairHeader = AddSection(repairs, Loc("LOC_MediaAudit_Section_Repair"), stack =>
            {
                Check(stack, "AutoRepairInstalled", "AutoRepair");
                Check(stack, "PreferNewGames");
                Field(stack, "RetryLimit", "MaxRetriesPerWindow");
                Field(stack, "RetryWindow", "RetryWindowMinutes");
                Hint(stack, Loc("LOC_MediaAudit_Settings_RetryHint"));
            });

            AddSection(repairs, Loc("LOC_MediaAudit_UI_Downloads"), stack =>
            {
                var trailers = Check(stack, "RepairTrailers");
                DependsOn(Check(stack, "SearchYouTube"), trailers);
                Check(stack, "RepairLogos");
                var images = Check(stack, "RepairArtwork");
                DependsOn(Check(stack, "Prefer4KBackgrounds"), images);
                Check(stack, "ReplaceLowQualityArtwork", "ReplaceArtwork");
            });

            AddStandards(artwork, "Cover", "CoverStandards", CoverPresets);
            AddStandards(artwork, "Background", "BackgroundStandards", BackgroundPresets);
            AddStandards(artwork, "Icon", "IconStandards", IconPresets);
            AddStandards(artwork, "Logo", "Logo", LogoPresets);

            AddSection(tags, Loc("LOC_MediaAudit_UI_Tags"), stack =>
            {
                var enabled = Check(stack, "TagUndesiredMedia");
                var fields = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
                DependsOn(fields, enabled, false);
                stack.Children.Add(fields);
                foreach (var type in new[] { "Cover", "Background", "Icon", "Logo", "Trailer", "Microtrailer", "GameMusic" })
                    Field(fields, null, type + "TagName", Loc("LOC_MediaAudit_Media_" + type));
            });
            Content = tabs;
        }

        private static string Loc(string key) => ResourceProvider.GetString(key);

        private static StackPanel AddTab(TabControl tabs, string name)
        {
            var panel = new StackPanel { Margin = new Thickness(12, 10, 12, 4) };
            var label = Loc("LOC_MediaAudit_UI_" + name);
            var tab = new TabItem
            {
                Name = name,
                Header = new TextBlock { Text = label, Margin = new Thickness(3, 2, 3, 2) },
                Content = new ScrollViewer
                {
                    Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            };
            AutomationProperties.SetName(tab, label);
            tabs.Items.Add(tab);
            return panel;
        }

        private static TextBlock AddSection(StackPanel parent, string header, Action<StackPanel> populate)
        {
            var stack = new StackPanel();
            var title = new TextBlock { Text = header, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            populate(stack);
            parent.Children.Add(new GroupBox
            {
                Header = title, Content = stack, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(12, 6, 12, 12)
            });
            return title;
        }

        private static TextBlock Hint(StackPanel parent, string text)
        {
            var hint = new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, Margin = new Thickness(0, 8, 0, 0)
            };
            parent.Children.Add(hint);
            return hint;
        }

        private static CheckBox Check(StackPanel parent, string binding, string label = null)
        {
            var text = Loc("LOC_MediaAudit_Settings_" + (label ?? binding));
            return AddCheckbox(parent, text, binding);
        }

        private static CheckBox AddCheckbox(StackPanel parent, string label, string binding)
        {
            var box = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 7, 0, 0)
            };
            AutomationProperties.SetName(box, label);
            box.SetBinding(ToggleButton.IsCheckedProperty, new Binding(binding));
            parent.Children.Add(box);
            return box;
        }

        private static void DependsOn(FrameworkElement element, CheckBox parent, bool indent = true)
        {
            if (indent)
                element.Margin = new Thickness(24, 5, 0, 0);
            element.SetBinding(IsEnabledProperty, new Binding("IsChecked") { Source = parent });
        }

        private void ExtraCheck(StackPanel parent, string check, string restriction)
        {
            var enabled = Check(parent, check);
            var options = new StackPanel();
            DependsOn(options, enabled);
            parent.Children.Add(options);
            var installed = Check(options, restriction, "InstalledOnly");
            installed.Margin = new Thickness(0);
            _installedOnly.Add(options);
        }

        private static Grid LabeledRow(StackPanel parent, string label, FrameworkElement editor)
        {
            var row = new Grid { Margin = new Thickness(0, 7, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(55, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            AutomationProperties.SetName(editor, label);
            Grid.SetColumn(editor, 1);
            row.Children.Add(editor);
            parent.Children.Add(row);
            return row;
        }

        private sealed class AspectRatioConverter : IValueConverter
        {
            public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            {
                if (!(value is double number))
                    return DependencyProperty.UnsetValue;
                if (number == 1)
                    return "1:1";
                if (Math.Abs(number - 16d / 9) < 1e-12)
                    return "16:9";
                return number.ToString("R", culture);
            }

            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            {
                bool Parse(string text, out double number) =>
                    (double.TryParse(text, NumberStyles.Float, culture, out number) ||
                     double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) &&
                    number > 0 && !double.IsInfinity(number);

                var parts = (value as string ?? "").Split(':');
                if (parts.Length > 2 || !Parse(parts[0], out var numerator))
                    return DependencyProperty.UnsetValue;
                if (parts.Length == 1)
                    return numerator;
                if (!Parse(parts[1], out var denominator))
                    return DependencyProperty.UnsetValue;
                var ratio = numerator / denominator;
                if (ratio <= 0 || double.IsInfinity(ratio))
                    return DependencyProperty.UnsetValue;
                return ratio;
            }
        }

        private static Grid Field(StackPanel parent, string label, string property, string tagLabel = null)
        {
            var box = new TextBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            if (tagLabel == null)
            {
                box.MaxWidth = 168;
                box.HorizontalAlignment = HorizontalAlignment.Left;
                box.MinWidth = 105;
            }
            box.SetBinding(TextBox.TextProperty, new Binding(property)
            {
                Converter = label == "ExpectedAspectRatio" ? new AspectRatioConverter() : null,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            return LabeledRow(parent, tagLabel ?? Loc("LOC_MediaAudit_Settings_" + label), box);
        }

        private static void AddStandards(StackPanel parent, string field, string header, List<MediaPreset> presets)
        {
            AddSection(parent, Loc("LOC_MediaAudit_Section_" + header), stack =>
            {
                var custom = new MediaPreset { Name = "LOC_MediaAudit_UI_Custom" };
                var combo = new ComboBox
                {
                    ItemsSource = presets.Concat(new[] { custom }).ToList(),
                    Name = field + "Preset", HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                LabeledRow(stack, Loc("LOC_MediaAudit_Settings_Preset"), combo);
                var type = (MediaType)Enum.Parse(typeof(MediaType), field);
                if (type != MediaType.Icon)
                    Field(stack, "ExpectedAspectRatio", field + "AspectRatio");
                Field(stack, "AspectRatioTolerance", field + "AspectRatioTolerance");
                if (type == MediaType.Icon)
                {
                    Field(stack, "MinSize", "IconMinSize");
                    Field(stack, "MaxSize", "IconMaxSize");
                }
                else
                {
                    Field(stack, "MinWidth", field + "MinWidth");
                    Field(stack, "MinHeight", field + "MinHeight");
                }

                // Showing the currently matching preset must never rewrite custom settings.
                bool syncing = false;
                void Refresh()
                {
                    if (syncing || !(combo.DataContext is MediaAuditSettings settings))
                        return;
                    var rule = MediaScanner.GetStandards(type, settings);
                    syncing = true;
                    try
                    {
                        combo.SelectedItem = presets.FirstOrDefault(p =>
                            Math.Abs(p.AspectRatio - rule.ExpectedAspectRatio) < 1e-12 &&
                            p.Tolerance == rule.AspectRatioTolerance &&
                            p.MinWidth == rule.MinWidth && p.MinHeight == rule.MinHeight &&
                            p.MaxWidth == rule.MaxWidth && p.MaxHeight == rule.MaxHeight) ?? custom;
                    }
                    finally { syncing = false; }
                }

                void OnChange(object sender, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName?.StartsWith(field, StringComparison.Ordinal) == true)
                        Refresh();
                }

                combo.DataContextChanged += (s, e) =>
                {
                    if (e.OldValue is MediaAuditSettings old)
                        PropertyChangedEventManager.RemoveHandler(old, OnChange, "");
                    if (e.NewValue is MediaAuditSettings current)
                        PropertyChangedEventManager.AddHandler(current, OnChange, "");
                    Refresh();
                };
                combo.SelectionChanged += (s, e) =>
                {
                    if (syncing || !(combo.SelectedItem is MediaPreset p) || p == custom ||
                        !(combo.DataContext is MediaAuditSettings settings))
                        return;
                    syncing = true;
                    try { ApplyPreset(settings, type, p); }
                    finally { syncing = false; }
                };
            });
        }

        private static void ApplyPreset(MediaAuditSettings s, MediaType type, MediaPreset p)
        {
            switch (type)
            {
                case MediaType.Icon:
                    s.IconAspectRatioTolerance = p.Tolerance;
                    s.IconMinSize = p.MinWidth;
                    s.IconMaxSize = p.MaxWidth;
                    break;
                case MediaType.Cover:
                    s.CoverAspectRatio = p.AspectRatio;
                    s.CoverAspectRatioTolerance = p.Tolerance;
                    s.CoverMinWidth = p.MinWidth;
                    s.CoverMinHeight = p.MinHeight;
                    break;
                case MediaType.Background:
                    s.BackgroundAspectRatio = p.AspectRatio;
                    s.BackgroundAspectRatioTolerance = p.Tolerance;
                    s.BackgroundMinWidth = p.MinWidth;
                    s.BackgroundMinHeight = p.MinHeight;
                    break;
                case MediaType.Logo:
                    s.LogoAspectRatio = p.AspectRatio;
                    s.LogoAspectRatioTolerance = p.Tolerance;
                    s.LogoMinWidth = p.MinWidth;
                    s.LogoMinHeight = p.MinHeight;
                    break;
            }
        }
    }
}
