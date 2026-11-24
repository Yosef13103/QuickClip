using System.Runtime.InteropServices;

namespace QuickClip.Recording;

internal static partial class CaptureEngine
{
    internal readonly record struct CameraDevice(string Id, string Name);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct CameraLayout(float X, float Y, float Width, float Height, int Crop, int Mirror);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate void CameraDeviceCallback(string id, string name);

    internal static IReadOnlyList<CameraDevice> ListCameras()
    {
        var devices = new List<CameraDevice>();
        int result = qc_enum_cameras((id, name) => devices.Add(new(id, name)));
        return result >= 0 ? devices : [];
    }

    // The caller owns consent and can only configure a running capture session.
    // Native shutdown forgets the selection regardless of the saved user preference.
    internal static bool ConfigureCamera(string? deviceId, bool enabled, bool visible, CameraLayout layout) =>
        qc_configure_camera(deviceId, enabled ? 1 : 0, visible ? 1 : 0, in layout) != 0;

    internal static int TestCamera(int test) => qc_test_camera(test);

    [DllImport(Dll)] private static extern int qc_enum_cameras(CameraDeviceCallback callback);
    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int qc_configure_camera(string? device, int enabled, int visible, in CameraLayout layout);
    [DllImport(Dll)] private static extern int qc_test_camera(int test);
}
