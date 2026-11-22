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
                var appsRow = Assert.IsType<System.Windows.Controls.ListBoxItem>(catalog.Items[0]);
                var appsRoot = Assert.IsType<System.Windows.Controls.StackPanel>(appsRow.Content);
                Assert.Contains(apps, appsRoot.Children.Cast<UIElement>());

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
