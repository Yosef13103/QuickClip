using System.Runtime.InteropServices;

namespace QuickClip.Recording;

internal static partial class CaptureEngine
{
    internal readonly record struct CameraDevice(string Id, string Name);
    internal readonly record struct CameraPreview(CameraStatus Status, int Width = 0, int Height = 0,
        int CanvasWidth = 0, int CanvasHeight = 0);
    internal const int CameraPreviewCapacity = 320 * 320 * 4;
    internal enum CameraConfiguration { Busy = -1, Unsupported = 0, Applied = 1 }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct CameraLayout(float X, float Y, float Width, float Height, int Crop, int Mirror);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate void CameraDeviceCallback(string id, string name);

    internal static IReadOnlyList<CameraDevice>? ListCameras()
    {
        var devices = new List<CameraDevice>();
        int result = qc_enum_cameras((id, name) => devices.Add(new(id, name)));
        return result >= 0 ? devices : null;
    }

    // The caller owns consent and can only configure a running capture session.
    // Native shutdown forgets the selection regardless of the saved user preference.
    internal static CameraConfiguration ConfigureCamera(string? deviceId, bool enabled, bool visible, CameraLayout layout) =>
        (CameraConfiguration)qc_configure_camera(deviceId, enabled ? 1 : 0, visible ? 1 : 0, in layout);

    internal static CameraPreview ReadCameraPreview(byte[]? pixels, int[]? info)
    {
        var status = (CameraStatus)qc_read_camera_preview(pixels, pixels?.Length ?? 0, info);
        return status == CameraStatus.Live && info != null
            ? new(status, info[0], info[1], info[2], info[3]) : new(status);
    }

    internal static int TestCamera(int test) => qc_test_camera(test);

    [DllImport(Dll)] private static extern int qc_enum_cameras(CameraDeviceCallback callback);
    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int qc_configure_camera(string? device, int enabled, int visible, in CameraLayout layout);
    [DllImport(Dll)]
    private static extern int qc_read_camera_preview([Out] byte[]? pixels, int capacity, [Out] int[]? info);
    [DllImport(Dll)] private static extern int qc_test_camera(int test);
}
