using QuickClip.Recording;

namespace QuickClip.Tests;

// The revocation fixture holds the process-wide camera fence used by Sources.
[Collection("WPF controls")]
public sealed class NativeCameraTests
{
    [Fact]
    public void Camera_lifetime_hotplug_and_timing_use_only_the_selected_source() => Check(0);

    [Fact]
    public void Camera_fit_crop_and_mirror_preserve_normalized_geometry() => Check(1);

    [Fact]
    public void Synthetic_D3D11_camera_composes_without_mutating_capture_and_hides_immediately() => Check(2);

    [Fact]
    public void Camera_revocation_fences_submission_and_open_with_bounded_worker_shutdown() => Check(3);

    [Fact]
    public void Camera_cannot_be_opened_or_previewed_without_a_recording_engine_session()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        var camera = new CameraOptions { Enabled = true, DeviceId = "synthetic-camera" };
        Assert.Equal(CaptureEngine.CameraConfiguration.Unsupported,
            CaptureEngine.ConfigureCamera(camera.DeviceId, true, true, camera.Layout));
        Assert.Equal(CameraStatus.Off, CaptureEngine.ReadCameraPreview(null, null).Status);
    }

    private static void Check(int fixture)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(1, CaptureEngine.TestCamera(fixture));
    }
}
