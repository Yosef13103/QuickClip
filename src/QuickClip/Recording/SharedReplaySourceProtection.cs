using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>Protects pool files and their NTFS aliases independently of settings, the catalog and active readers.</summary>
internal static class SharedReplaySourceProtection
{
    internal const string Message = "Shared replay source files are read-only. Export a separate copy to edit it.";

    internal static bool CanMutate(string path)
    {
        try { RequireMutable(path); return true; }
        catch (Exception ex) when (ex is ExportException || LibraryFiles.IsAccessError(ex)) { return false; }
    }

    /// <summary>
    /// Destructive shell/file operations reopen paths after authorization. Refuse
    /// remappable DOS drive aliases and network roots instead of risking a different
    /// physical target at execution time. Ordinary local volume letters remain supported.
    /// </summary>
    internal static void RequireStableDestructivePath(string path)
    {
        if (Directory.Exists(path)) RequireMovableTree(path);
        else RequireMutable(path);
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? throw new ExportException(Message);
        if (root.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return;
        if (root.Length < 2 || !char.IsLetter(root[0]) || root[1] != ':')
            throw new ExportException("Destructive edits require a stable local disk path.");
        var name = new StringBuilder(4096);
        uint written = QueryDosDeviceW(root[..2], name, (uint)name.Capacity);
        if (written == 0 || !IsPhysicalDiskDevice(name.ToString()))
            throw new ExportException("This drive mapping can change during an edit. Export a copy instead.");
    }

    internal static bool IsPhysicalDiskDevice(string device) =>
        device.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase);

    internal static void RequireMutable(string path)
    {
        path = Path.GetFullPath(path);
        RequireOutsidePool(path);
        string directory = Path.GetDirectoryName(path)!;
        MediaProcessing.RequireSafeDirectory(directory);
        switch (LibraryFiles.InspectPath(path, directory: false))
        {
            case ClipAvailability.Available:
                using (var handle = LibraryFiles.OpenMedia(path))
                {
                    string actual = FinalPath(handle);
                    RequireOutsidePool(actual);
                    if (!GetFileInformationByHandleEx(handle, 1, out var info, 24))
                        throw new IOException("The media file's link count could not be verified.");
                    if (info.Links > 1) RequireNoPoolLink(actual);
                }
                break;
            case ClipAvailability.Missing:
                RequireMutableDirectory(directory);
                break;
            default:
                throw new ExportException("Choose an available media file without symbolic links or junctions.");
        }
    }

    internal static void RequireMutableDirectory(string directory)
    {
        directory = Path.GetFullPath(directory);
        RequireOutsidePool(directory);
        MediaProcessing.RequireSafeDirectory(directory);
        while (!Directory.Exists(directory)) directory = Path.GetDirectoryName(directory)!;
        using var handle = CreateFileW(directory, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        RequireOutsidePool(FinalPath(handle));
    }

    internal static void RequireMovableTree(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out string? current))
        {
            // Do not descend into protected archives, pool directories or reparse points.
            RequireMutableDirectory(current);
            foreach (string child in Directory.EnumerateDirectories(current)) pending.Push(child);
        }
    }

    private static void RequireOutsidePool(string path)
    {
        if (ClipLibrary.IsSourcePoolPath(path)) throw new ExportException(Message);
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("The media path could not be verified.");
        return buffer.ToString();
    }

    private static void RequireNoPoolLink(string path)
    {
        // Windows enumerates names of this same file identity, including links outside configured roots.
        var name = new StringBuilder(32768);
        uint length = (uint)name.Capacity;
        IntPtr search = FindFirstFileNameW(path, 0, ref length, name);
        if (search == new IntPtr(-1)) throw new IOException("The media file's hard links could not be verified.");
        try
        {
            while (true)
            {
                RequireOutsidePool(name.ToString());
                length = (uint)name.Capacity;
                if (FindNextFileNameW(search, ref length, name)) continue;
                if (Marshal.GetLastWin32Error() == 38) return; // ERROR_HANDLE_EOF
                throw new IOException("The media file's hard links could not be verified.");
            }
        }
        finally { FindClose(search); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        internal long AllocationSize, EndOfFile;
        internal uint Links;
        internal byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out FileStandardInfo info, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, StringBuilder target, uint capacity);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileNameW(string path, uint flags, ref uint length, StringBuilder name);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileNameW(IntPtr search, ref uint length, StringBuilder name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr search);
}
