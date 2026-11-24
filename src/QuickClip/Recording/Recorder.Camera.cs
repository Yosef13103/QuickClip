namespace QuickClip.Recording;

internal sealed partial class Recorder
{
    private readonly object _cameraConsent = new();
    private CameraOptions? _appliedCamera;
    private bool _cameraConfigured;
    private bool _cameraRevocationPending;
    private int _cameraUpdateQueued;

    internal bool SaveCamera(CameraOptions options) => SaveCamera(options, RevokeCamera);

    internal bool SaveCamera(CameraOptions options, Func<bool> revoke)
    {
        bool saved;
        lock (_cameraConsent)
        {
            var settings = AppSettings.Current;
            var previous = settings.Camera;
            bool revoking = previous.PreferenceStatus == CameraStatus.Waiting &&
                (options.PreferenceStatus != CameraStatus.Waiting || previous.DeviceId != options.DeviceId);
            // Serialize with ApplyCamera without waiting for the recorder gate.
            // Keep admission closed if either native acknowledgement or persistence fails.
            if (revoking) _cameraRevocationPending = true;
            saved = (!revoking || revoke()) && settings.TrySave(camera: options);
            if (revoking && saved) _cameraRevocationPending = false;
        }
        UpdateCamera();
        return saved;
    }

    private static bool RevokeCamera()
    {
        try { return CaptureEngine.ConfigureCamera(null, false, false, default) == CaptureEngine.CameraConfiguration.Applied; }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            // An engine without camera exports cannot submit PiP.
            return true;
        }
    }

    internal void UpdateCamera()
    {
        if (Interlocked.Exchange(ref _cameraUpdateQueued, 1) != 0) return;
        _ = Task.Run(() =>
        {
            lock (_gate)
            {
                Interlocked.Exchange(ref _cameraUpdateQueued, 0);
                ApplyCamera();
            }
        });
    }

    // Called under the recorder gate after the existing source authorization.
    // No camera operation starts, switches or restarts a recording graph.
    private void ApplyCamera()
    {
        lock (_cameraConsent)
        {
            var settings = AppSettings.Current;
            var options = settings.Camera;
            var requested = !_cameraRevocationPending &&
                options.MayOpen(AppProfile.IsPersonal, settings.RecordingEnabled, CameraGraphAuthorized(settings))
                ? options : null;
            if (requested == _appliedCamera) return;
            try
            {
                var result = requested == null
                    ? CaptureEngine.ConfigureCamera(null, false, false, default)
                    : CaptureEngine.ConfigureCamera(requested.DeviceId, true, true, requested.Layout);
                if (result == CaptureEngine.CameraConfiguration.Busy) return;
                _cameraConfigured = requested != null && result == CaptureEngine.CameraConfiguration.Applied;
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
            {
                _cameraConfigured = false;
            }
            _appliedCamera = requested;
        }
    }

    internal CaptureEngine.CameraPreview ReadCamera(byte[]? pixels = null, int[]? info = null)
    {
        var status = AppSettings.Current.Camera.PreferenceStatus;
        if (status != CameraStatus.Waiting) return new(status);
        if (!Monitor.TryEnter(_gate)) return new(CameraStatus.Waiting);
        try
        {
            var settings = AppSettings.Current;
            status = settings.Camera.PreferenceStatus;
            if (status != CameraStatus.Waiting) return new(status);
            if (!CameraGraphAuthorized(settings) || _appliedCamera?.DeviceId != settings.Camera.DeviceId)
                return new(CameraStatus.Waiting);
            if (!_cameraConfigured) return new(CameraStatus.Unsupported);
            var preview = CaptureEngine.ReadCameraPreview(pixels, info);
            return preview.Status == CameraStatus.Off ? new(CameraStatus.Waiting) : preview;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            return new(CameraStatus.Unsupported);
        }
        finally { Monitor.Exit(_gate); }
    }

    private bool CameraGraphAuthorized(AppSettings settings) => settings.RecordingEnabled && IsRunning && (_discordActive
        ? settings.DiscordCaptureEnabled && settings.DiscordCaptureMode == _discordMode &&
            (_discordMode != Companion.DiscordCaptureMode.Manual || _discordManualRequested) &&
            _discordEvidence.IsCurrent(_discordEvidence.VerifiedAt)
        : MaySaveFromDisplay(settings, _lifecycle.Mode, _captureDisplayIdentity, ManualDesktopRequested));
}
