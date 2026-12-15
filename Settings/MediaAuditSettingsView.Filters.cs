using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MediaAudit
{
    public partial class MediaAuditSettingsView
    {
        private readonly List<FrameworkElement> _installedOnly = new List<FrameworkElement>();
        private readonly TextBlock _repairHeader;

        private void AddFilterOptions(StackPanel parent, IGameDatabase database)
        {
            var enabled = AddCheckbox(parent, Loc("LOC_MediaAudit_Filter_Enable"), "UseFilterPresets");
            var defaultScope = Hint(parent, Loc("LOC_MediaAudit_UI_DefaultScope"));
            var panel = new StackPanel { Visibility = Visibility.Collapsed };
            parent.Children.Add(panel);
            Hint(panel, Loc("LOC_MediaAudit_Filter_Hint"));

            var tools = new DockPanel { Margin = new Thickness(0, 12, 0, 10) };
            var preview = new Button
            {
                Content = Loc("LOC_MediaAudit_Filter_Preview"), Padding = new Thickness(8, 4, 8, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            tools.Children.Add(preview);
            var status = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            tools.Children.Add(status);
            panel.Children.Add(tools);

            var header = RowGrid();
            var includeCount = ColumnTitle(header, 1);
            var excludeCount = ColumnTitle(header, 2);
            panel.Children.Add(header);
            var rows = new StackPanel();
            panel.Children.Add(rows);
            int revision = 0;

            void UpdateStatus()
            {
                revision++;
                var settings = DataContext as MediaAuditSettings;
                includeCount.Text = Loc("LOC_MediaAudit_Filter_Include") + $" ({settings?.IncludedFilterPresetIds.Count ?? 0})";
                excludeCount.Text = Loc("LOC_MediaAudit_Filter_Exclude") + $" ({settings?.ExcludedFilterPresetIds.Count ?? 0})";
                preview.IsEnabled = database != null && settings?.IncludedFilterPresetIds.Count > 0;
                status.Text = preview.IsEnabled ? "" : Loc("LOC_MediaAudit_Filter_Choose");
            }

            void Refresh()
            {
                bool active = enabled.IsChecked == true;
                if (_repairHeader != null)
                    _repairHeader.Text = Loc(active ? "LOC_MediaAudit_Filter_Repair" : "LOC_MediaAudit_Section_Repair");
                foreach (var option in _installedOnly)
                    option.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
                defaultScope.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
                panel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                rows.Children.Clear();
                UpdateStatus();
                if (!active || !(DataContext is MediaAuditSettings settings) || database == null)
                    return;
                try
                {
                    var names = database.FilterPresets.ToDictionary(p => p.Id, p => p.Name);
                    // Keep a deleted selection visible until the user clears it.
                    foreach (var id in settings.IncludedFilterPresetIds.Concat(settings.ExcludedFilterPresetIds))
                        if (!names.ContainsKey(id))
                            names[id] = string.Format(Loc("LOC_MediaAudit_Filter_Missing"), id.ToString("N").Substring(0, 8));
                    foreach (var pair in names.OrderBy(p => p.Value, StringComparer.CurrentCultureIgnoreCase))
                        rows.Children.Add(FilterRow(settings, pair.Key, pair.Value, UpdateStatus));
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "Could not list filter presets.");
                    preview.IsEnabled = false;
                    status.Text = Loc("LOC_MediaAudit_Filter_Error");
                }
            }

            enabled.Checked += (s, e) => Refresh();
            enabled.Unchecked += (s, e) => Refresh();
            DataContextChanged += (s, e) => Refresh();
            Loaded += (s, e) => Refresh();
            Unloaded += (s, e) => revision++;
            preview.Click += async (s, e) =>
            {
                if (!(DataContext is MediaAuditSettings settings) || !settings.UseFilterPresets || database == null)
                    return;
                var scope = new GameScope(settings, database);
                int requested = ++revision;
                preview.IsEnabled = false;
                status.Text = "…";
                try
                {
                    var games = await Task.Run(() => scope.Select(database.Games, true));
                    if (requested == revision)
                        status.Text = string.Format(Loc("LOC_MediaAudit_Filter_Count"),
                            games.Count, games.Count(g => !g.IsInstalled));
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "Could not preview filter presets.");
                    if (requested == revision)
                        status.Text = Loc("LOC_MediaAudit_Filter_Error");
                }
                finally
                {
                    if (requested == revision)
                        preview.IsEnabled = true;
                }
            };
        }

        private static Grid RowGrid()
        {
            var grid = new Grid { MinHeight = 32 };
            foreach (var width in new[] { 54, 23, 23 })
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            return grid;
        }

        private static TextBlock ColumnTitle(Grid header, int column)
        {
            var title = new TextBlock
            {
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(title, column);
            header.Children.Add(title);
            return title;
        }

        private static Grid FilterRow(MediaAuditSettings settings, Guid id, string name, Action changed)
        {
            var row = RowGrid();
            var caption = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(caption);
            CheckBox Choice(int column, string key, List<Guid> ids)
            {
                var label = Loc(key);
                var box = new CheckBox
                {
                    ToolTip = label + " · " + name, IsChecked = ids.Contains(id),
                    VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
                };
                AutomationProperties.SetName(box, label + " " + name);
                Grid.SetColumn(box, column);
                row.Children.Add(box);
                return box;
            }

            var include = Choice(1, "LOC_MediaAudit_Filter_Include", settings.IncludedFilterPresetIds);
            var exclude = Choice(2, "LOC_MediaAudit_Filter_Exclude", settings.ExcludedFilterPresetIds);
            void Highlight() => caption.FontWeight = include.IsChecked == true || exclude.IsChecked == true
                ? FontWeights.SemiBold : FontWeights.Normal;
            Highlight();

            void Save(CheckBox selected, CheckBox other)
            {
                if (selected.IsChecked == true)
                    other.IsChecked = false;
                // Replace complete lists so a worker entering a pass never enumerates a mutating list.
                List<Guid> Updated(List<Guid> previous, CheckBox box)
                {
                    var ids = previous.Where(item => item != id).ToList();
                    if (box.IsChecked == true)
                        ids.Add(id);
                    return ids;
                }
                settings.IncludedFilterPresetIds = Updated(settings.IncludedFilterPresetIds, include);
                settings.ExcludedFilterPresetIds = Updated(settings.ExcludedFilterPresetIds, exclude);
                Highlight();
                changed();
            }

            include.Click += (s, e) => Save(include, exclude);
            exclude.Click += (s, e) => Save(exclude, include);
            return row;
        }
    }
}
