using Xunit;

namespace QuickClip.Tests;

// Source-level guards for the Gallery loading cover. Runtime behavior is covered by the
// DEBUG render smokes; these keep the keyboard/retry contract from regressing silently.
public sealed class GalleryOpenLoadingContractTests
{
    private static string Source()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "QuickClip", "QuickClip.csproj"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "QuickClip", "MainWindow.GalleryOpen.cs"));
    }

    [Fact]
    public void LoadingCoverOwnsAndRestoresKeyboardFocus()
    {
        string s = Source();
        Assert.Contains("_cancel.Focus()", s);
        Assert.Contains("_returnFocus", s);
        Assert.Contains("IsKeyboardFocusWithin", s);
    }

    [Fact]
    public void FailureFocusesRetryAndRetryRerunsThroughSerializedOpen()
    {
        string s = Source();
        Assert.Contains("_retry.Focus()", s);
        Assert.Contains("OpenGalleryCardAsync(path, null)", s);
    }

    [Fact]
    public void LoadingCoverNeverUsesCardBitmapOrFixedDelay()
    {
        string s = Source();
        Assert.DoesNotContain("RenderTargetBitmap", s);
        Assert.DoesNotContain("Task.Delay", s);
    }
}
