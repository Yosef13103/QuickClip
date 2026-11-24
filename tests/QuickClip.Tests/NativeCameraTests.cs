using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class NativeCameraTests
{
    [Fact]
    public void Camera_lifetime_hotplug_and_timing_use_only_the_selected_source() => Check(0);

    [Fact]
    public void Camera_fit_crop_and_mirror_preserve_normalized_geometry() => Check(1);

    [Fact]
    public void Synthetic_D3D11_camera_composes_without_mutating_capture_and_hides_immediately() => Check(2);

    private static void Check(int fixture)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(1, CaptureEngine.TestCamera(fixture));
    }
}
