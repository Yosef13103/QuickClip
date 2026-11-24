using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickClip.Discovery;
using QuickClip.Library;

namespace QuickClip;

internal static class DiscordPlaceholderImage
{
    internal const int MaxFileBytes = 8 * 1024 * 1024;
    internal const int MaxDimension = 4096;

    // Settings deserialization uses lexical checks. Decoding happens on demand.
    internal static string? LocalImagePath(string? path) =>
        CatalogPaths.LocalPath(path) is { } local &&
        Path.GetExtension(local).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" ? local : null;

    // Resolve once per selection or session and reuse the frozen bitmap. A null
    // result means the caller should display the default minimized graphic.
    internal static BitmapSource? TryLoad(string? path)
    {
        if (LocalImagePath(path) is not { } local) return null;

        try
        {
            if (new DriveInfo(Path.GetPathRoot(local)!).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                LibraryFiles.InspectPath(local, directory: false) != ClipAvailability.Available) return null;
            using var file = File.OpenRead(local);
            long length = file.Length;
            if (length is < 1 or > MaxFileBytes) return null;
            var data = new byte[(int)length];
            file.ReadExactly(data);
            using var stream = new MemoryStream(data, writable: false);
            const BitmapCreateOptions options = BitmapCreateOptions.DelayCreation;
            BitmapDecoder decoder = Path.GetExtension(local).ToLowerInvariant() switch
            {
                ".png" => new PngBitmapDecoder(stream, options, BitmapCacheOption.None),
                ".jpg" or ".jpeg" => new JpegBitmapDecoder(stream, options, BitmapCacheOption.None),
                ".webp" when data.Length >= 12 && data.AsSpan().StartsWith("RIFF"u8) &&
                    data.AsSpan(8, 4).SequenceEqual("WEBP"u8) => BitmapDecoder.Create(stream, options, BitmapCacheOption.None),
                _ => throw new NotSupportedException()
            };
            if (decoder.Frames.Count != 1) return null;
            var frame = decoder.Frames[0];
            int width = frame.PixelWidth;
            int height = frame.PixelHeight;
            if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension) return null;

            // Force decoding within the bounded dimensions and detach from the file.
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int stride = width * 4;
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or FormatException or InvalidOperationException or OverflowException or COMException)
        {
            return null;
        }
    }
}
