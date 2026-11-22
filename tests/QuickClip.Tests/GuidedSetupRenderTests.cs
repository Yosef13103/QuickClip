using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickClip.Recording;
using QuickClip.Views;

namespace QuickClip.Tests;

[Collection("WPF controls")]
public sealed class GuidedSetupRenderTests
{
    [Fact]
    public async Task Render_synthetic_guided_display_cards_and_visual_feedback_without_screen_capture()
    {
        // Opt-in evidence only: run under QUICKCLIP_PERSONAL_DATA_DIR pointing to an
        // isolated fixture folder. Never render the user's real profile or desktop.
        var output = Environment.GetEnvironmentVariable("QUICKCLIP_UI_RENDER_OUTPUT");
        if (string.IsNullOrWhiteSpace(output)) return;
        Assert.False(AppProfile.UsesDefaultDataRoot);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var settings = AppSettings.Current;
                var app = new App();
                app.InitializeComponent();
                (settings.InterfaceScale ?? new()).Apply(app.Resources);
                app.Themes.Attach(app);
                app.Themes.Apply(app, settings);
                settings.GuidedSetupStep = 6;
                settings.AllowRecordingDisplaysByDefault = false;
                settings.AllowedRecordingDisplays = ["synthetic-a"];
                settings.ExcludedGameDisplays = [];
                settings.RecordMonitor = @"\\.\DISPLAY1";
                settings.RecordMonitorIdentity = "synthetic-a";
                settings.RecordingEnabled = false;
                var view = new SettingsView();
                view.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "PrimaryTextBrush");
                view.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "ApplicationBackgroundBrush");
                var field = typeof(SettingsView).GetField("_monitors",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;
                var render = typeof(SettingsView).GetMethod("RenderDisplayCards",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;
                var monitors = new[]
                {
                    new MonitorInfo(@"\\.\DISPLAY1", "Gaming ultrawide", 0, 0, 3440, 1440) { CaptureIdentity = "synthetic-a" },
                    new MonitorInfo(@"\\.\DISPLAY2", "Chat monitor", 3440, 0, 1920, 1080) { CaptureIdentity = "synthetic-b" }
                };
                field.SetValue(view, monitors);
                view.BeginGuidedSetup();
                render.Invoke(view, []);
                Directory.CreateDirectory(output);
                SaveFrame(view, Path.Combine(output, "two-monitors.png"));
                settings.GuidedSetupStep = 5;
                typeof(SettingsView).GetMethod("ShowGuideStep",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, []);
                SaveFrame(view, Path.Combine(output, "sources.png"));
                var sources = (GamesSettingsView)view.FindName("GamesPage")!;
                var catalog = (System.Windows.Controls.ListBox)sources.FindName("Games")!;
                var apps = (System.Windows.Controls.ItemsControl)sources.FindName("Applications")!;
                var appsRow = Assert.IsType<System.Windows.Controls.ListBoxItem>(catalog.Items[1]);
                var appsRoot = Assert.IsType<System.Windows.Controls.StackPanel>(appsRow.Content);
                Assert.Contains(apps, appsRoot.Children.Cast<UIElement>());
                var search = Assert.IsType<System.Windows.Controls.TextBox>(sources.FindName("Search"));
                var placeholder = Assert.IsType<System.Windows.Controls.ListBoxItem>(catalog.Items[3]);
                Assert.Same(placeholder, sources.FindName("SearchAnchorItem"));
                Assert.False(catalog.IsAncestorOf(search)); // Filtering cannot recycle the input.
                search.Text = "port";
                search.CaretIndex = search.Text.Length;
                search.Text += "al";
                search.CaretIndex = search.Text.Length;
                Assert.Same(search, sources.FindName("Search"));
                Assert.Equal("portal", search.Text);
                Assert.Equal(6, search.CaretIndex);
                Assert.Equal(120, GamesSettingsView.StickySearchTop(400, 280));
                Assert.Equal(0, GamesSettingsView.StickySearchTop(400, 460));
                search.Clear();
                typeof(GamesSettingsView).GetMethod("AttachStickySearch",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(sources, []);
                SaveFrame(view, Path.Combine(output, "sources-inline-search.png"));

                // Fixture rows make the list tall enough to scroll past the anchor,
                // without scanning installed games or touching the real profile.
                var collection = Assert.IsType<System.Windows.Data.CompositeCollection>(catalog.ItemsSource);
                var padding = Assert.IsType<System.Windows.Data.CollectionContainer>(
                    sources.FindName("SearchScrollPadding"));
                int insertAt = collection.IndexOf(padding);
                Assert.True(insertAt > 0);
                for (int i = 0; i < 24; i++)
                    collection.Insert(insertAt + i, new System.Windows.Controls.ListBoxItem
                    {
                        Content = $"Fixture game {i + 1} · Ready to record",
                        Focusable = false, Height = 60
                    });
                SaveFrame(view, Path.Combine(output, "sources-catalog-fixture.png"));
                var findScroller = typeof(GamesSettingsView).GetMethod("FindPageScrollViewer",
                    BindingFlags.NonPublic | BindingFlags.Static)!;
                var scroller = Assert.IsType<System.Windows.Controls.ScrollViewer>(
                    findScroller.Invoke(null, [catalog]));
                double anchorY = placeholder.TranslatePoint(new Point(0, 0), catalog).Y
                    + scroller.VerticalOffset;
                // VirtualizingStackPanel refines its scroll estimate as rows materialize.
                // Reapply the same target after layout, just as successive wheel ticks do.
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    scroller.ScrollToVerticalOffset(anchorY + 140);
                    view.UpdateLayout();
                }
                SaveFrame(view, Path.Combine(output, "sources-sticky-search.png"));
                var dock = Assert.IsType<System.Windows.Controls.Border>(sources.FindName("SearchDock"));
                var transform = Assert.IsType<TranslateTransform>(
                    sources.FindName("SearchDockTransform"));
                Assert.Equal(Visibility.Visible, dock.Visibility);
                Assert.True(transform.Y >= 0 && transform.Y <= 1,
                    $"Dock y={transform.Y:F1}; anchor document y={anchorY:F1}; scroller offset={scroller.VerticalOffset:F1}; " +
                    $"scrollable={scroller.ScrollableHeight:F1}; viewport={scroller.ViewportHeight:F1}; " +
                    $"current anchor y={placeholder.TranslatePoint(new Point(0, 0), catalog).Y:F1}");
                Assert.Same(search, sources.FindName("Search"));
                search.Text = "por";
                search.CaretIndex = search.Text.Length;
                search.Text += "tal";
                search.CaretIndex = search.Text.Length;
                Assert.Equal("portal", search.Text);
                Assert.Equal(6, search.CaretIndex);
                Assert.Same(search, sources.FindName("Search"));
                Assert.Equal(Visibility.Visible, dock.Visibility);
                // Emulate a narrow search removing 23/24 games, while reserving
                // noninteractive scroll range beneath the filtered results.
                Assert.NotNull(padding.Collection);
                Assert.True(padding.Collection.Cast<System.Windows.Controls.ListBoxItem>().Count() >= 16);
                Assert.True(System.Windows.Controls.VirtualizingPanel.GetIsVirtualizing(catalog));
                view.UpdateLayout();
                double beforeFilterOffset = scroller.VerticalOffset;
                for (int i = 23; i >= 1; i--) collection.RemoveAt(insertAt + i);
                view.UpdateLayout();
                Assert.True(scroller.ScrollableHeight >= anchorY - 2,
                    $"Search cannot remain sticky: max={scroller.ScrollableHeight:F1}, anchor={anchorY:F1}, " +
                    $"extent={scroller.ExtentHeight:F1}, viewport={scroller.ViewportHeight:F1}, " +
                    $"items={catalog.Items.Count}");
                // WPF may rebase its pixel offset when a virtualized item is removed;
                // the search's deferred restore must be able to reach its anchor.
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    scroller.ScrollToVerticalOffset(anchorY);
                    view.UpdateLayout();
                }
                Assert.InRange(scroller.VerticalOffset, anchorY - 2, anchorY + 8);
                Assert.InRange(transform.Y, 0, 1);
                Assert.Same(search, sources.FindName("Search"));
                Assert.Equal("portal", search.Text);
                Assert.Equal(6, search.CaretIndex);
                SaveFrame(view, Path.Combine(output, "sources-one-result-stable.png"));
                Assert.True(GamesSettingsView.SearchPaddingRows(600) >= 16);
                Assert.True(GamesSettingsView.SearchPaddingRows(1400) >= GamesSettingsView.SearchPaddingRows(600));

                settings.GuidedSetupStep = 6;
                typeof(SettingsView).GetMethod("ShowGuideStep",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, []);
                settings.RecordMonitor = @"\\.\DISPLAY2";
                settings.RecordMonitorIdentity = "disconnected-identity";
                field.SetValue(view, monitors);
                render.Invoke(view, []);
                SaveFrame(view, Path.Combine(output, "reordered-stale-target.png"));

                settings.RecordMonitor = "";
                settings.RecordMonitorIdentity = null;
                field.SetValue(view, monitors);
                render.Invoke(view, []);
                Assert.True(((System.Windows.Controls.RadioButton)view.FindName("NoManualDefaultButton")!).IsChecked);
                SaveFrame(view, Path.Combine(output, "two-monitors-no-default.png"));
                field.SetValue(view, monitors[..1]);
                render.Invoke(view, []);
                SaveFrame(view, Path.Combine(output, "one-monitor.png"));

                settings.GuidedSetupStep = 7;
                typeof(SettingsView).GetMethod("ShowGuideStep",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, []);
                SaveFrame(view, Path.Combine(output, "notification-feedback.png"));

                settings.GuidedSetupStep = 8;
                typeof(SettingsView).GetMethod("ShowGuideStep",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, []);
                SaveFrame(view, Path.Combine(output, "completion.png"));

                settings.Theme = "Light";
                app.Themes.Apply(app, settings);
                settings.GuidedSetupStep = 6;
                settings.RecordMonitor = @"\\.\DISPLAY1";
                settings.RecordMonitorIdentity = "synthetic-a";
                var lightView = new SettingsView();
                lightView.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "PrimaryTextBrush");
                lightView.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "ApplicationBackgroundBrush");
                field.SetValue(lightView, monitors);
                lightView.BeginGuidedSetup();
                render.Invoke(lightView, []);
                SaveFrame(lightView, Path.Combine(output, "two-monitors-light.png"));
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void SaveFrame(FrameworkElement view, string path)
    {
        const int width = 860, height = 930;
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
