using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Reflection;
using QuickClip.Recording;
using QuickClip.Shell;
using QuickClip.Views;

namespace QuickClip.Tests;

[Collection("WPF controls")]
public sealed class CameraSettingsTests
{
    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task Hide_requires_native_acknowledgement_even_while_recorder_gate_is_held()
    {
        var recorder = Recorder.Instance;
        var gate = typeof(Recorder).GetField("_gate", InstancePrivate)!.GetValue(recorder)!;
        var settings = AppSettings.Current;
        var before = settings.Camera;
        var visible = new CameraOptions { Enabled = true, DeviceId = "synthetic-camera" };
        var hidden = visible with { Visible = false };
        var timeout = TimeSpan.FromSeconds(5);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseGate = new ManualResetEventSlim();
        using var acknowledge = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                entered.SetResult();
                releaseGate.Wait(timeout);
            }
        });
        try
        {
            await entered.Task.WaitAsync(timeout);
            settings.Camera = visible;
            Assert.False(await Task.Run(() => recorder.SaveCamera(hidden, () => false)).WaitAsync(timeout));
            Assert.Equal(visible, settings.Camera);
            Assert.Equal(CameraStatus.Waiting, recorder.ReadCamera().Status);

            var save = Task.Run(() => recorder.SaveCamera(hidden, () =>
            {
                revoked.SetResult();
                return acknowledge.Wait(timeout);
            }));
            await revoked.Task.WaitAsync(timeout);
            Assert.Equal(visible, settings.Camera);
            Assert.False(save.IsCompleted);
            acknowledge.Set();
            Assert.True(await save.WaitAsync(timeout));
            Assert.False(holder.IsCompleted);
            Assert.Equal(CameraStatus.Hidden, recorder.ReadCamera().Status);
        }
        finally
        {
            acknowledge.Set();
            releaseGate.Set();
            await holder.WaitAsync(timeout);
            recorder.SaveCamera(hidden, () => true);
            settings.Camera = before;
        }
    }

    [Fact]
    public void Camera_and_hud_opt_ins_are_independent_and_camera_preferences_survive_reload()
    {
        var legacy = AppSettings.Parse("{}");
        Assert.Equal(CameraStatus.Off, legacy.Camera.PreferenceStatus);
        Assert.False(RecordingIndicator.IsEnabled(legacy));
        var camera = new CameraOptions
        {
            Enabled = true, DeviceId = "fixture-camera", DeviceName = "Fixture camera", Visible = false,
            X = .25, Y = .3, Width = .4, Height = .25, Crop = true, Mirror = true,
        };
        legacy.Camera = camera;
        legacy.CameraVisibilityHotkey = new Hotkey(Hotkey.Control, 0x77);
        var restored = AppSettings.Parse(legacy.ToJson());
        Assert.Equal(camera, restored.Camera);
        Assert.Equal(CameraStatus.Hidden, restored.Camera.PreferenceStatus);
        Assert.False(RecordingIndicator.IsEnabled(restored));
        Assert.Equal(legacy.CameraVisibilityHotkey, RecordingHotkeys.Read(restored, RecordingCommand.ToggleCameraVisibility));
        Assert.Equal(new CaptureEngine.CameraLayout(.25f, .3f, .4f, .25f, 1, 1), restored.Camera.Layout);
    }

    [Fact]
    public void Camera_requires_consent_exact_device_and_authorized_graph()
    {
        var camera = new CameraOptions { Enabled = true, DeviceId = "exact" };
        Assert.True(camera.MayOpen(true, true, true));
        Assert.False(camera.MayOpen(false, true, true));
        Assert.False(camera.MayOpen(true, false, true));
        Assert.False(camera.MayOpen(true, true, false));
        foreach (var denied in new[]
        {
            camera with { Enabled = false },
            camera with { Visible = false },
            camera with { DeviceId = null },
            camera with { DeviceId = "exact\0alternate" },
        })
            Assert.False(denied.MayOpen(true, true, true));

        var settings = new AppSettings { Camera = camera, CameraVisibilityHotkey = new(Hotkey.Alt, 0x79) };
        var results = RecordingHotkeys.Register(settings, true, (_, _) => true);
        Assert.Equal(HotkeyRegistration.Duplicate, results[RecordingCommand.ToggleCameraVisibility]);
        Assert.True(RecordingHotkeys.CanDispatch(RecordingCommand.ToggleCameraVisibility, settings, true, true));
        settings.Camera = camera with { Enabled = false };
        Assert.False(RecordingHotkeys.CanDispatch(RecordingCommand.ToggleCameraVisibility, settings, true, true));
    }

    [Fact]
    public void Missing_selection_survives_refresh_and_never_selects_a_different_device_with_the_same_name()
    {
        var saved = new CameraOptions { Enabled = true, DeviceId = "original", DeviceName = "Camera" };
        var other = new CaptureEngine.CameraDevice("other", "Camera");
        var missing = Assert.Single(SettingsView.CameraChoices(saved, [other]), choice => choice.Missing);
        Assert.Equal("original", missing.Id);
        Assert.Contains("disconnected", missing.Label);
        var disabled = Assert.Single(SettingsView.CameraChoices(saved with { Enabled = false }, [other]),
            choice => choice.Id == "original");
        Assert.False(disabled.Missing);
        Assert.Equal("Camera", disabled.Label);
        Assert.False(Assert.Single(SettingsView.CameraChoices(saved, null), item => item.Id == "original").Missing);
        var original = new CaptureEngine.CameraDevice("original", "Camera");
        Assert.False(Assert.Single(SettingsView.CameraChoices(saved, [other, original]), item => item.Id == "original").Missing);
        Assert.Equal("Webcam unavailable", ClipNotificationOverlay.WebcamLabel(CameraStatus.Unavailable));
        Assert.Equal("Webcam off", ClipNotificationOverlay.WebcamLabel(CameraStatus.Off));
        Assert.Equal("Webcam live", ClipNotificationOverlay.WebcamLabel(CameraStatus.Live));
    }

    [Fact]
    public void Layout_clamps_malformed_preferences_and_drag_deltas()
    {
        var camera = AppSettings.Parse("""{"Camera":{"X":-2,"Y":4,"Width":5,"Height":0.1}}""").Camera;
        Assert.Equal(0, camera.X);
        Assert.Equal(1, camera.Width);
        Assert.Equal(.9, camera.Y);
        var moved = camera.Adjust(1, -2, resize: false);
        Assert.Equal(0, moved.X);
        Assert.Equal(0, moved.Y);
        var resized = moved.Adjust(-3, 5, resize: true);
        Assert.Equal(CameraOptions.MinimumSize, resized.Width);
        Assert.Equal(1, resized.Height);
    }

    [Fact]
    public async Task Basic_sources_cards_stack_at_narrow_width_and_support_keyboard_geometry()
    {
        if (!AppProfile.IsPersonal) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var settings = AppSettings.Current;
            var before = (settings.BasicSettings, settings.Camera);
            try
            {
                settings.BasicSettings = true;
                settings.Camera = new CameraOptions();
                var view = new SettingsView(() => []);
                view.AudioSection.IsChecked = true;
                Assert.Equal("Sources (Audio & Camera)", view.SectionTitle.Text);
                Assert.Equal(Visibility.Visible, view.AudioCard.Visibility);
                Assert.Equal(Visibility.Visible, view.CameraCard.Visibility);
                Assert.True(view.CameraMove.IsTabStop);
                Assert.True(view.CameraResize.IsTabStop);
                using var presentation = new HwndSource(new HwndSourceParameters("Camera fixtures")
                    { Width = 1250, Height = 680, PositionX = -16000, PositionY = -16000, WindowStyle = unchecked((int)0x80000000) });
                presentation.RootVisual = view;
                Layout(1250);
                Assert.True(CameraCardOffset(view).X > 0);
                Layout(620);
                var narrow = CameraCardOffset(view);
                Assert.Equal(0, narrow.X);
                Assert.True(narrow.Y > 0);
                Assert.True(view.CameraCard.ActualWidth <= view.SourcesCards.ActualWidth);

                Press(view.CameraMove, Key.Left);
                Press(view.CameraResize, Key.Down);
                Assert.Equal(.70, settings.Camera.X, 8);
                Assert.Equal(.27, settings.Camera.Height, 8);
                Assert.False(settings.Camera.Enabled);
                Assert.Equal(settings.Camera, AppSettings.Parse(settings.ToJson()).Camera);
                view.CameraCrop.IsChecked = true;
                view.CameraCrop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.CameraMirror.IsChecked = true;
                view.CameraMirror.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.Measure(new Size(620, 680));
                view.Arrange(new Rect(0, 0, 620, 680));
                Assert.True(settings.Camera.Crop);
                Assert.True(settings.Camera.Mirror);
                settings.Camera = settings.Camera with { Width = CameraOptions.MinimumSize, Height = CameraOptions.MinimumSize };
                Layout(618);
                Assert.True(view.CameraResize.Width > 0 && view.CameraResize.Width < view.CameraPreviewBox.Width);
                Assert.True(view.CameraResize.Height > 0 && view.CameraResize.Height < view.CameraPreviewBox.Height);

                // Complete the offscreen Loaded event before checking live control text.
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(view.IsLoaded);
                settings.Camera = settings.Camera with { DeviceId = "missing", DeviceName = "Fixture camera" };
                typeof(SettingsView).GetField("_cameras", InstancePrivate)!
                    .SetValue(view, Array.Empty<CaptureEngine.CameraDevice>());
                RenderCameraStatus();
                Assert.Equal("Camera off.", view.CameraStatusText.Text);
                Assert.Equal("Fixture camera", Assert.IsType<SettingsView.CameraChoice>(view.CameraPicker.SelectedItem).Label);
                view.CameraEnable.IsChecked = true;
                view.CameraEnable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.StartsWith("Camera disconnected.", view.CameraStatusText.Text);
                view.CameraEnable.IsChecked = false;
                view.CameraEnable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("Camera off.", view.CameraStatusText.Text);
                Assert.Equal("Fixture camera", Assert.IsType<SettingsView.CameraChoice>(view.CameraPicker.SelectedItem).Label);
                completion.SetResult();

                void RenderCameraStatus()
                {
                    typeof(SettingsView).GetMethod("SetCameraPicker", InstancePrivate)!.Invoke(view, null);
                    typeof(SettingsView).GetMethod("RefreshCameraPreview", InstancePrivate)!.Invoke(view, null);
                }

                void Layout(int width)
                {
                    view.Measure(new Size(width, 680));
                    view.Arrange(new Rect(0, 0, width, 680));
                }

                void Press(UIElement element, Key key)
                {
                    var input = new KeyEventArgs(Keyboard.PrimaryDevice, presentation, Environment.TickCount, key)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    element.RaiseEvent(input);
                    Assert.True(input.Handled);
                }
            }
            catch (Exception ex) { completion.SetException(ex); }
            finally { (settings.BasicSettings, settings.Camera) = before; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static Point CameraCardOffset(SettingsView view) => view.CameraCard.TranslatePoint(new Point(), view.AudioCard);
}
