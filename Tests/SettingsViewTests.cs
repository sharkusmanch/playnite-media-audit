using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Xunit;

namespace MediaAudit.Tests
{
    public class SettingsViewTests
    {
        private static void InView(Action<TabControl, MediaAuditSettings> check)
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var settings = new MediaAuditSettings();
                    var view = new MediaAuditSettingsView { DataContext = settings };
                    var tabs = Assert.IsType<TabControl>(view.Content);
                    foreach (TabItem tab in tabs.Items)
                    {
                        tabs.SelectedItem = tab;
                        view.Measure(new Size(520, 480));
                        view.Arrange(new Rect(0, 0, 520, 480));
                        Flush();
                        Assert.IsType<ScrollViewer>(tab.Content);
                    }
                    check(tabs, settings);
                }
                catch (Exception ex) { error = ex; }
                finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null)
                ExceptionDispatchInfo.Capture(error).Throw();
        }

        private static void Flush() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

        private static IEnumerable<FrameworkElement> Children(DependencyObject node)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<FrameworkElement>())
            {
                yield return child;
                foreach (var item in Children(child))
                    yield return item;
            }
        }

        [Fact]
        public void TabsKeepAllControlsAndEverySettingHasOneEditor()
        {
            InView((tabs, settings) =>
            {
                Assert.Equal(new[] { "Games", "Audits", "Repairs", "Artwork", "Tags" },
                    tabs.Items.Cast<TabItem>().Select(t => t.Name));
                var paths = tabs.Items.Cast<TabItem>().SelectMany(tab => Children(tab))
                    .Select(c => c is CheckBox ? c.GetBindingExpression(ToggleButton.IsCheckedProperty) :
                        c is TextBox ? c.GetBindingExpression(TextBox.TextProperty) : null)
                    .Where(b => b != null).Select(b => b.ParentBinding.Path.Path).OrderBy(n => n);
                var expected = typeof(MediaAuditSettings).GetProperties()
                    .Where(p => p.CanWrite && (p.PropertyType.IsPrimitive || p.PropertyType == typeof(string)))
                    .Select(p => p.Name).OrderBy(n => n);
                Assert.Equal(expected, paths);
            });
        }

        [Fact]
        public void DisablingTrailerDownloadsKeepsTheSavedSearchPreference()
        {
            InView((tabs, settings) =>
            {
                tabs.SelectedIndex = 2;
                Flush();
                var controls = Children((TabItem)tabs.SelectedItem).OfType<CheckBox>()
                    .ToDictionary(c => c.GetBindingExpression(ToggleButton.IsCheckedProperty).ParentBinding.Path.Path);
                controls["SearchYouTube"].IsChecked = true;
                controls["RepairTrailers"].IsChecked = false;
                Flush();
                Assert.False(controls["SearchYouTube"].IsEnabled);
                Assert.True(settings.SearchYouTube);
                controls["RepairTrailers"].IsChecked = true;
                Flush();
                Assert.True(controls["SearchYouTube"].IsEnabled);
            });
        }

        [Fact]
        public void EditableRatiosShowTheExactShapeAndSurviveTabChanges()
        {
            InView((tabs, settings) =>
            {
                tabs.SelectedIndex = 3;
                Flush();
                var page = (TabItem)tabs.SelectedItem;
                var preset = Children(page).OfType<ComboBox>().Single(c => c.Name == "BackgroundPreset");
                preset.SelectedIndex = 0;
                Flush();
                var ratio = Children(page).OfType<TextBox>().Single(c =>
                    c.GetBindingExpression(TextBox.TextProperty).ParentBinding.Path.Path == "BackgroundAspectRatio");
                Assert.Equal("16:9", ratio.Text);
                ratio.Text = "4:3";
                Flush();
                Assert.Equal(4d / 3, settings.BackgroundAspectRatio);
                Assert.Equal(preset.Items.Count - 1, preset.SelectedIndex);
                tabs.SelectedIndex = 1;
                Flush();
                tabs.SelectedIndex = 3;
                Flush();
                Assert.Equal(4d / 3, settings.BackgroundAspectRatio);
                ratio.Text = "1.25";
                Flush();
                Assert.Equal(1.25, settings.BackgroundAspectRatio);
            });
        }

        [Fact]
        public void ExactPresetsDoNotImposeA4KMinimumOrRoundSixteenByNine()
        {
            InView((tabs, settings) =>
            {
                tabs.SelectedIndex = 3;
                Flush();
                var controls = Children((TabItem)tabs.SelectedItem).OfType<ComboBox>().ToDictionary(c => c.Name);
                controls["CoverPreset"].SelectedIndex = 0;
                controls["BackgroundPreset"].SelectedIndex = 0;
                Assert.Equal(1, settings.CoverAspectRatio);
                Assert.Equal(0, settings.CoverAspectRatioTolerance);
                Assert.Equal(0, settings.BackgroundAspectRatioTolerance);
                Assert.Equal(16, settings.BackgroundMinWidth);
                Assert.Equal(9, settings.BackgroundMinHeight);
                for (int i = 0; i < 5; i++)
                {
                    controls["BackgroundPreset"].SelectedIndex = i;
                    Assert.Equal(16d / 9, settings.BackgroundAspectRatio);
                }
            });
        }
    }
}
