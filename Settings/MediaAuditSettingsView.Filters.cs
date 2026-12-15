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
        private readonly List<CheckBox> _installedOnly = new List<CheckBox>();
        private readonly TextBlock _repairHeader;

        private void AddFilterOptions(StackPanel parent, IGameDatabase database)
        {
            var enabled = AddCheckbox(parent, Loc("LOC_MediaAudit_Filter_Enable"), "UseFilterPresets");
            var panel = new StackPanel { Visibility = Visibility.Collapsed };
            parent.Children.Add(panel);
            panel.Children.Add(new TextBlock
            {
                Text = Loc("LOC_MediaAudit_Filter_Hint"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 8)
            });
            var rows = new StackPanel();
            var list = new ScrollViewer
            {
                Content = rows, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            panel.Children.Add(list);
            var preview = new Button
            {
                Content = Loc("LOC_MediaAudit_Filter_Preview"), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(8, 3, 8, 3)
            };
            panel.Children.Add(preview);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            panel.Children.Add(status);
            int revision = 0;

            void UpdateStatus()
            {
                revision++;
                var settings = DataContext as MediaAuditSettings;
                preview.IsEnabled = database != null && settings?.IncludedFilterPresetIds.Count > 0;
                status.Text = preview.IsEnabled ? "" : Loc("LOC_MediaAudit_Filter_Choose");
            }

            void Refresh()
            {
                bool active = enabled.IsChecked == true;
                if (_repairHeader != null)
                    _repairHeader.Text = Loc(active ? "LOC_MediaAudit_Filter_Repair" : "LOC_MediaAudit_Section_Repair");
                foreach (var option in _installedOnly)
                    option.IsEnabled = !active;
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

        private static DockPanel FilterRow(MediaAuditSettings settings, Guid id, string name, Action changed)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 6, 3) };
            CheckBox Choice(string key, List<Guid> ids)
            {
                var label = Loc(key);
                var box = new CheckBox
                {
                    Content = label, IsChecked = ids.Contains(id),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
                };
                AutomationProperties.SetName(box, label + " " + name);
                DockPanel.SetDock(box, Dock.Right);
                row.Children.Add(box);
                return box;
            }

            var exclude = Choice("LOC_MediaAudit_Filter_Exclude", settings.ExcludedFilterPresetIds);
            var include = Choice("LOC_MediaAudit_Filter_Include", settings.IncludedFilterPresetIds);
            row.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });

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
                changed();
            }

            include.Click += (s, e) => Save(include, exclude);
            exclude.Click += (s, e) => Save(exclude, include);
            return row;
        }
    }
}
