using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickClip.Recording;

namespace QuickClip.Views;

public partial class SettingsView
{
    internal sealed record CameraChoice(string? Id, string Label, bool Missing = false);
    private readonly Func<IReadOnlyList<CaptureEngine.CameraDevice>?> _listCameras;
    private DispatcherTimer? _cameraTimer;
    private IReadOnlyList<CaptureEngine.CameraDevice>? _cameras;
    private bool _cameraRefreshing;
    private bool _cameraPickerUpdating;
    private bool _cameraSaveFailed;
    private long _nextCameraRefresh;
    private byte[]? _cameraPixels;
    private int[]? _cameraInfo;
    private WriteableBitmap? _cameraBitmap;
    private double _cameraCanvasAspect = 16d / 9;
    private Point _cameraDragStart;
    private CameraOptions? _cameraDragOptions;

    private void InitializeCamera()
    {
        if (!AppProfile.IsPersonal) return;
        _cameraTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(125),
        };
        _cameraTimer.Tick += (_, _) => RefreshCameraPreview();
        CameraCard.IsVisibleChanged += (_, _) => UpdateCameraPreviewTimer();
        Loaded += (_, _) => UpdateCameraPreviewTimer();
        Unloaded += (_, _) => StopCameraPreview();
        foreach (Thumb handle in new[] { CameraMove, CameraResize })
        {
            handle.DragStarted += (_, _) =>
            {
                handle.Focus();
                _cameraDragStart = Mouse.GetPosition(CameraCanvas);
                _cameraDragOptions = AppSettings.Current.Camera;
            };
            handle.DragDelta += (_, _) => DragCameraLayout(handle == CameraResize);
            handle.DragCompleted += (_, e) => CompleteCameraLayout(e.Canceled);
            handle.PreviewKeyDown += (_, e) => CameraLayoutKey(handle == CameraResize, e);
        }
    }

    private void UpdateCameraPreviewTimer()
    {
        if (!IsLoaded || !CameraCard.IsVisible)
        {
            StopCameraPreview();
            return;
        }
        _cameraTimer?.Start();
        SetCameraPicker();
        RefreshCameraPreview();
        _ = RefreshCamerasAsync();
    }

    private void StopCameraPreview()
    {
        _cameraTimer?.Stop();
        if (_cameraDragOptions != null) CompleteCameraLayout(cancel: true);
        CameraPreviewImage.Source = null;
        _cameraBitmap = null;
        _cameraPixels = null;
        _cameraInfo = null;
    }

    private async void CameraRefresh_Click(object sender, RoutedEventArgs e) => await RefreshCamerasAsync();

    private async Task RefreshCamerasAsync()
    {
        if (_cameraRefreshing) return;
        _cameraRefreshing = true;
        _nextCameraRefresh = Environment.TickCount64 + 2000;
        CameraRefresh.IsEnabled = false;
        try
        {
            var devices = await Task.Run(_listCameras);
            if (!CameraCard.IsVisible) return;
            if ((_cameras == null) != (devices == null) ||
                (devices != null && !devices.SequenceEqual(_cameras ?? [])))
            {
                _cameras = devices;
                SetCameraPicker();
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            _cameras = null;
            SetCameraPicker();
        }
        finally
        {
            _cameraRefreshing = false;
            CameraRefresh.IsEnabled = true;
        }
    }

    internal static CameraChoice[] CameraChoices(CameraOptions options, IReadOnlyList<CaptureEngine.CameraDevice>? devices)
    {
        var choices = new List<CameraChoice> { new(null, "Choose a camera") };
        if (devices != null)
        {
            var names = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var device in devices.DistinctBy(device => device.Id))
            {
                int number = names.GetValueOrDefault(device.Name) + 1;
                names[device.Name] = number;
                choices.Add(new(device.Id, number == 1 ? device.Name : $"{device.Name} ({number})"));
            }
        }
        if (options.DeviceId is { Length: > 0 } id && !choices.Any(choice => choice.Id == id))
        {
            string name = options.DeviceName ?? "Selected camera";
            bool missing = options.Enabled && devices != null;
            choices.Add(new(id, missing ? $"{name} (disconnected)" : name, missing));
        }
        return [.. choices];
    }

    private void SetCameraPicker()
    {
        var options = AppSettings.Current.Camera;
        var choices = CameraChoices(options, _cameras);
        _cameraPickerUpdating = true;
        try
        {
            CameraPicker.ItemsSource = choices;
            CameraPicker.SelectedItem = choices.First(choice => choice.Id == (options.DeviceId is "" ? null : options.DeviceId));
        }
        finally { _cameraPickerUpdating = false; }
    }

    private void CameraPicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_cameraPickerUpdating || CameraPicker.SelectedItem is not CameraChoice choice) return;
        var options = AppSettings.Current.Camera;
        if (choice.Id == options.DeviceId) return;
        if (!SaveCamera(options with { DeviceId = choice.Id, DeviceName = choice.Id == null ? null : choice.Label }))
            SetCameraPicker();
    }

    private void CameraOptions_Click(object sender, RoutedEventArgs e)
    {
        var options = AppSettings.Current.Camera;
        if (sender == CameraEnable) SaveCamera(options with { Enabled = CameraEnable.IsChecked == true });
        else if (sender == CameraVisibleCheck) SaveCamera(options with { Visible = CameraVisibleCheck.IsChecked == true });
        else if (sender == CameraCrop) SaveCamera(options with { Crop = CameraCrop.IsChecked == true });
        else if (sender == CameraMirror) SaveCamera(options with { Mirror = CameraMirror.IsChecked == true });
    }

    private bool SaveCamera(CameraOptions options)
    {
        bool wasEnabled = AppSettings.Current.Camera.Enabled;
        _cameraSaveFailed = !Recorder.Instance.SaveCamera(options);
        if (!_cameraSaveFailed && wasEnabled != options.Enabled) SetCameraPicker();
        RefreshCameraPreview();
        App.Host?.RefreshRecordingIndicator();
        return !_cameraSaveFailed;
    }

    private void CameraHotkey_Click(object sender, RoutedEventArgs e)
    {
        HotkeysSection.IsChecked = true;
        _hotkeyRows.FirstOrDefault(row => row.Command == Shell.RecordingCommand.ToggleCameraVisibility)?.Assign.Focus();
    }

    private void RefreshCameraPreview()
    {
        if (!IsLoaded || !CameraCard.IsVisible) return;
        var options = AppSettings.Current.Camera;
        CameraEnable.IsChecked = options.Enabled;
        CameraVisibleCheck.IsChecked = options.Visible;
        CameraVisibleCheck.IsEnabled = options.ToggleAllowed;
        CameraCrop.IsChecked = options.Crop;
        CameraMirror.IsChecked = options.Mirror;
        if (options.DeviceId is { Length: > 0 } && Environment.TickCount64 >= _nextCameraRefresh &&
            !CameraPicker.IsDropDownOpen)
            _ = RefreshCamerasAsync();

        bool missing = options.PreferenceStatus == CameraStatus.Waiting &&
            CameraPicker.SelectedItem is CameraChoice { Missing: true };
        if (options.PreferenceStatus == CameraStatus.Waiting && !missing && Recorder.Instance.IsRunning)
        {
            _cameraPixels ??= new byte[CaptureEngine.CameraPreviewCapacity];
            _cameraInfo ??= new int[4];
        }
        else
        {
            _cameraPixels = null;
            _cameraInfo = null;
        }
        var preview = missing ? new CaptureEngine.CameraPreview(CameraStatus.Unavailable) :
            Recorder.Instance.ReadCamera(_cameraPixels, _cameraInfo);
        bool live = preview.Status == CameraStatus.Live && preview.Width > 0 && preview.Height > 0;
        if (live)
        {
            if (_cameraBitmap == null || _cameraBitmap.PixelWidth != preview.Width || _cameraBitmap.PixelHeight != preview.Height)
                _cameraBitmap = new WriteableBitmap(preview.Width, preview.Height, 96, 96, PixelFormats.Bgr32, null);
            _cameraBitmap.WritePixels(new Int32Rect(0, 0, preview.Width, preview.Height), _cameraPixels!, preview.Width * 4, 0);
            if (_cameraDragOptions == null) _cameraCanvasAspect = (double)preview.CanvasWidth / preview.CanvasHeight;
        }
        else _cameraBitmap = null;
        CameraPreviewImage.Source = _cameraBitmap;
        CameraPreviewLabel.Text = live ? "Live PiP preview" : "PiP layout guide · live preview during recording";
        string message = _cameraSaveFailed ? "Could not apply camera settings." :
            missing ? "Camera disconnected. Reconnect the selected camera or choose another device." :
            preview.Status switch
            {
                CameraStatus.Off => "Camera off.",
                CameraStatus.Hidden => "Camera hidden.",
                CameraStatus.ChooseDevice => "Choose a camera to use with recording.",
                CameraStatus.Unavailable => "Camera unavailable. Check the device connection and Windows camera access.",
                CameraStatus.Unsupported => "Camera picture-in-picture is unavailable with this recording encoder or engine.",
                CameraStatus.Live => "Camera live in recording.",
                _ => "Waiting for an authorized recording with camera video.",
            };
        if (CameraStatusText.Text != message)
        {
            CameraStatusText.Text = message;
            CameraStatusText.SetResourceReference(TextBlock.ForegroundProperty,
                _cameraSaveFailed || preview.Status is CameraStatus.Unavailable or CameraStatus.Unsupported
                    ? "DangerBrush" : "SubtleText");
        }
        RenderCameraLayout(options);
    }

    private void CameraPreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        RenderCameraLayout(AppSettings.Current.Camera);

    private void RenderCameraLayout(CameraOptions options)
    {
        double width = Math.Min(CameraPreviewHost.ActualWidth, 200 * _cameraCanvasAspect);
        double height = width / _cameraCanvasAspect;
        CameraCanvas.Width = width;
        CameraCanvas.Height = height;
        CameraPreviewBox.Width = width * options.Width;
        CameraPreviewBox.Height = height * options.Height;
        CameraResize.Width = Math.Min(16, CameraPreviewBox.Width / 2);
        CameraResize.Height = Math.Min(16, CameraPreviewBox.Height / 2);
        Canvas.SetLeft(CameraPreviewBox, width * options.X);
        Canvas.SetTop(CameraPreviewBox, height * options.Y);
        CameraPreviewImage.Stretch = options.Crop ? Stretch.UniformToFill : Stretch.Uniform;
        if (CameraPreviewImage.RenderTransform is not ScaleTransform mirror || mirror.ScaleX != (options.Mirror ? -1 : 1))
            CameraPreviewImage.RenderTransform = new ScaleTransform(options.Mirror ? -1 : 1, 1);
    }

    private void DragCameraLayout(bool resize)
    {
        if (_cameraDragOptions is not { } before || CameraCanvas.Width <= 0 || CameraCanvas.Height <= 0) return;
        var delta = Mouse.GetPosition(CameraCanvas) - _cameraDragStart;
        var next = before.Adjust(delta.X / CameraCanvas.Width, delta.Y / CameraCanvas.Height, resize);
        ApplyCameraLayout(next);
    }

    private void ApplyCameraLayout(CameraOptions layout)
    {
        var settings = AppSettings.Current;
        settings.Camera = WithCameraGeometry(settings.Camera, layout);
        RenderCameraLayout(settings.Camera);
        Recorder.Instance.UpdateCamera();
    }

    private void CompleteCameraLayout(bool cancel)
    {
        if (_cameraDragOptions is not { } before) return;
        _cameraDragOptions = null;
        if (cancel || !SaveCamera(AppSettings.Current.Camera)) ApplyCameraLayout(before);
    }

    private void CameraLayoutKey(bool resize, KeyEventArgs e)
    {
        var (dx, dy) = e.Key switch
        {
            Key.Left => (-1, 0),
            Key.Right => (1, 0),
            Key.Up => (0, -1),
            Key.Down => (0, 1),
            _ => (0, 0),
        };
        if ((dx, dy) == (0, 0)) return;
        e.Handled = true;
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .05 : .01;
        SaveCamera(AppSettings.Current.Camera.Adjust(dx * step, dy * step, resize));
    }

    private static CameraOptions WithCameraGeometry(CameraOptions options, CameraOptions geometry) =>
        options with { X = geometry.X, Y = geometry.Y, Width = geometry.Width, Height = geometry.Height };
}
