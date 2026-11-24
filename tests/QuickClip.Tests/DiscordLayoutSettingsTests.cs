using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using QuickClip.Recording;
using QuickClip.Recording.Companion;
using QuickClip.Views;
using Xunit.Abstractions;

namespace QuickClip.Tests;

[Collection("WPF controls")]
public sealed class DiscordLayoutSettingsTests(ITestOutputHelper output)
{
    [Fact]
    public void Defaults_are_additive_and_legacy_opt_in_and_mode_are_preserved()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.DiscordCaptureEnabled);
        Assert.Equal(DiscordCaptureMode.DuringCalls, defaults.DiscordCaptureMode);
        CheckLayoutDefaults(defaults);
        CheckLayoutDefaults(AppSettings.Parse("{}"));

        var legacy = AppSettings.Parse("""{"DiscordCaptureEnabled":true,"DiscordCaptureMode":"Manual","DiscordCloakedMirror":true}""");
        Assert.True(legacy.DiscordCaptureEnabled);
        Assert.Equal(DiscordCaptureMode.Manual, legacy.DiscordCaptureMode);
        Assert.True(legacy.DiscordCloakedMirror);
        CheckLayoutDefaults(legacy);

        static void CheckLayoutDefaults(AppSettings settings)
        {
            Assert.True(settings.DiscordIncludeMainWindow);
            Assert.True(settings.DiscordIncludePopouts);
            Assert.Equal(75, settings.DiscordMainWindowWidthPercent);
            Assert.Equal("21:9", settings.DiscordMaxLayoutAspectRatio);
            Assert.Equal("Message", settings.DiscordPlaceholderMode);
            Assert.Equal("Discord is minimized", settings.DiscordPlaceholderText);
            Assert.Empty(settings.DiscordPlaceholderImagePath);
        }
    }

    [Theory]
    [InlineData(-1, 60)]
    [InlineData(60, 60)]
    [InlineData(61, 61)]
    [InlineData(85, 85)]
    [InlineData(101, 85)]
    public void Width_is_clamped_on_load_and_assignment(int input, int expected)
    {
        Assert.Equal(expected, AppSettings.Parse($$"""{"DiscordMainWindowWidthPercent":{{input}}}""").DiscordMainWindowWidthPercent);
        Assert.Equal(expected, new AppSettings { DiscordMainWindowWidthPercent = input }.DiscordMainWindowWidthPercent);
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("4:3", "Video", "  ", "https://example.invalid/status.png")]
    [InlineData("", "", "", "file:///C:/scratch/status.jpg")]
    [InlineData("32:9", "image", "", @"\example.invalidsharestatus.webp")]
    [InlineData("32:9", "image", "", @"C:scratchstatus.exe")]
    [InlineData("32:9", "image", "", @"C:scratchstatus.png:other.jpg")]
    [InlineData("32:9", "image", "", @"status.jpg")]
    public void Invalid_fields_fall_back_without_losing_other_settings(string? ratio, string? mode, string? text, string? path)
    {
        var settings = AppSettings.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            DiscordCaptureEnabled = true,
            DiscordMaxLayoutAspectRatio = ratio,
            DiscordPlaceholderMode = mode,
            DiscordPlaceholderText = text,
            DiscordPlaceholderImagePath = path
        }));
        Assert.True(settings.DiscordCaptureEnabled);
        Assert.Equal("21:9", settings.DiscordMaxLayoutAspectRatio);
        Assert.Equal("Message", settings.DiscordPlaceholderMode);
        Assert.Equal("Discord is minimized", settings.DiscordPlaceholderText);
        Assert.Empty(settings.DiscordPlaceholderImagePath);
    }

    [Fact]
    public void Layout_round_trips_and_retains_a_missing_local_image_path()
    {
        var source = new AppSettings
        {
            DiscordIncludeMainWindow = false,
            DiscordIncludePopouts = false,
            DiscordMainWindowWidthPercent = 72,
            DiscordMaxLayoutAspectRatio = "16:9",
            DiscordPlaceholderMode = "CustomImage",
            DiscordPlaceholderText = "  Be right back  ",
            DiscordPlaceholderImagePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.WebP")
        };
        var settings = AppSettings.Parse(source.ToJson());
        Assert.False(settings.DiscordCaptureEnabled);
        Assert.False(settings.DiscordIncludeMainWindow);
        Assert.False(settings.DiscordIncludePopouts);
        Assert.Equal(72, settings.DiscordMainWindowWidthPercent);
        Assert.Equal("16:9", settings.DiscordMaxLayoutAspectRatio);
        Assert.Equal("CustomImage", settings.DiscordPlaceholderMode);
        Assert.Equal("Be right back", settings.DiscordPlaceholderText);
        Assert.Equal(source.DiscordPlaceholderImagePath, settings.DiscordPlaceholderImagePath);
        Assert.Null(DiscordPlaceholderImage.TryLoad(settings.DiscordPlaceholderImagePath));
    }

    [Fact]
    public Task Image_validation_accepts_supported_stills_and_bounds_decode() => OnSta(() =>
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1") Assert.True(CaptureEngine.IsAvailable);
        bool nativeAvailable = CaptureEngine.IsAvailable;
        if (nativeAvailable) CaptureEngine.Initialize();
        var scratch = Directory.CreateTempSubdirectory("quickclip-discord-image-");
        try
        {
            var png = Path.Combine(scratch.FullName, "status.png");
            var jpeg = Path.Combine(scratch.FullName, "status.jpeg");
            var corrupt = Path.Combine(scratch.FullName, "corrupt.png");
            var tooWide = Path.Combine(scratch.FullName, "too-wide.png");
            var tooTall = Path.Combine(scratch.FullName, "too-tall.png");
            var tooLarge = Path.Combine(scratch.FullName, "too-large.jpg");
            var disguised = Path.Combine(scratch.FullName, "disguised.webp");
            WriteImage(png, new PngBitmapEncoder(), 12, 8);
            WriteImage(jpeg, new JpegBitmapEncoder(), 8, 12);
            WriteImage(tooWide, new PngBitmapEncoder(), DiscordPlaceholderImage.MaxDimension + 1, 1);
            WriteImage(tooTall, new PngBitmapEncoder(), 1, DiscordPlaceholderImage.MaxDimension + 1);
            File.WriteAllText(corrupt, "invalid image");
            File.Copy(png, disguised);
            File.Copy(jpeg, tooLarge);
            using (var file = File.OpenWrite(tooLarge))
                file.SetLength(DiscordPlaceholderImage.MaxFileBytes + 1);

            var image = Assert.IsAssignableFrom<BitmapSource>(DiscordPlaceholderImage.TryLoad(png));
            Assert.True(image.IsFrozen);
            Assert.Equal((12, 8), (image.PixelWidth, image.PixelHeight));
            var moved = Path.Combine(scratch.FullName, "moved.png");
            File.Move(png, moved);
            image.CopyPixels(new byte[12 * 8 * 4], 12 * 4, 0);
            Assert.Equal(8, DiscordPlaceholderImage.TryLoad(jpeg)?.PixelWidth);

            foreach (string invalid in new[] { png, corrupt, tooWide, tooTall, tooLarge, disguised })
            {
                Assert.Null(DiscordPlaceholderImage.TryLoad(invalid));
                if (nativeAvailable)
                    Assert.Equal(0, qc_test_discord_placeholder(invalid, out _, out _));
            }

            if (nativeAvailable)
            {
                Assert.Equal(1, qc_test_discord_placeholder(moved, out int width, out int height));
                Assert.Equal((12, 8), (width, height));
                Assert.Equal(1, qc_test_discord_placeholder(jpeg, out width, out height));
                Assert.Equal((8, 12), (width, height));
            }
        }
        finally { scratch.Delete(recursive: true); }
    });

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int qc_test_discord_placeholder(string path, out int width, out int height);

    [Fact]
    public Task WebP_uses_the_available_windows_decoder_or_falls_back() => OnSta(() =>
    {
        var scratch = Directory.CreateTempSubdirectory("quickclip-discord-webp-");
        try
        {
            // A generated 12 × 8 solid-color lossless WebP.
            byte[] bytes = Convert.FromBase64String("UklGRhwAAABXRUJQVlA4TA8AAAAvC8ABAAcQ0f/+ByKi/wEA");
            var path = Path.Combine(scratch.FullName, "status.webp");
            File.WriteAllBytes(path, bytes);
            bool canDecode;
            try
            {
                using var stream = new MemoryStream(bytes);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                canDecode = decoder.Frames.Count == 1;
            }
            catch (Exception ex) when (ex is NotSupportedException or FormatException or COMException)
            {
                canDecode = false;
            }

            var image = DiscordPlaceholderImage.TryLoad(path);
            output.WriteLine(canDecode ? "Windows decoded the WebP fixture." : "No Windows WebP decoder for this fixture. Verified message fallback.");
            if (canDecode)
            {
                Assert.NotNull(image);
                Assert.Equal((12, 8), (image.PixelWidth, image.PixelHeight));
            }
            else Assert.Null(image);
        }
        finally { scratch.Delete(recursive: true); }
    });

    [Fact]
    public Task Discord_view_disables_layout_until_opt_in_and_saves_through_controls() => OnSta(() =>
    {
        Assert.True(AppProfile.IsPersonal);
        var settings = AppSettings.Current;
        var original = (settings.RecordingEnabled, settings.DiscordCaptureEnabled, settings.DiscordCaptureMode,
            settings.DiscordIncludeMainWindow, settings.DiscordIncludePopouts, settings.DiscordMainWindowWidthPercent,
            settings.DiscordMaxLayoutAspectRatio, settings.DiscordPlaceholderMode, settings.DiscordPlaceholderText,
            settings.DiscordPlaceholderImagePath);
        var scratch = Directory.CreateTempSubdirectory("quickclip-discord-view-");
        try
        {
            settings.RecordingEnabled = false;
            settings.DiscordCaptureEnabled = false;
            settings.DiscordCaptureMode = DiscordCaptureMode.DuringCalls;
            settings.DiscordIncludeMainWindow = true;
            settings.DiscordIncludePopouts = true;
            settings.DiscordMainWindowWidthPercent = 68;
            settings.DiscordMaxLayoutAspectRatio = "21:9";
            settings.DiscordPlaceholderMode = "Message";
            settings.DiscordPlaceholderText = "Old custom message";
            settings.DiscordPlaceholderImagePath = "";
            var view = new SettingsView();
            Assert.False(view.DiscordLayoutPanel.IsEnabled);
            Assert.False(view.DiscordMainWindowCheck.IsEnabled);
            Assert.False(view.DiscordPopoutsCheck.IsEnabled);
            Assert.Equal(68, view.DiscordMainWidthSlider.Value);
            Assert.Equal("68%", view.DiscordMainWidthValue.Text);
            Assert.Equal("21:9", view.DiscordLayoutAspectCombo.SelectedValue);
            Assert.Equal("Discord is Minimized", view.DiscordPlaceholderPreviewMessage.Text);
            Assert.Equal(Visibility.Collapsed, view.DiscordPlaceholderImageOptions.Visibility);

            view.DiscordEnableCheck.IsChecked = true;
            view.DiscordEnableCheck.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Assert.True(settings.DiscordCaptureEnabled);
            Assert.True(view.DiscordLayoutPanel.IsEnabled);
            if (CaptureEngine.IsAvailable)
            {
                Assert.Equal(2, view.DiscordPreviewTiles.Children.Count);
                Assert.Equal(2560, view.DiscordLayoutCanvas.Width);
                double originalDivider = Canvas.GetLeft(view.DiscordPreviewDivider);
                view.DiscordMainWidthSlider.Value = 75;
                Assert.True(Canvas.GetLeft(view.DiscordPreviewDivider) > originalDivider);
                view.DiscordLayoutScenario.SelectedIndex = 0;
                Assert.Single(view.DiscordPreviewTiles.Children);
                Assert.Equal(Visibility.Collapsed, view.DiscordPreviewDivider.Visibility);
                Assert.Equal(Visibility.Visible, view.DiscordPreviewMainAspect.Visibility);
                foreach (double width in new[] { 1920d, 2095.5, 2280d, 2560d })
                {
                    view.DiscordPreviewMainAspect.Value = width / 1080;
                    var sample = Assert.IsType<Border>(Assert.Single(view.DiscordPreviewTiles.Children));
                    Assert.Equal(2560, view.DiscordLayoutCanvas.Width);
                    Assert.Equal(1080, view.DiscordLayoutCanvas.Height);
                    Assert.Equal(1080, sample.Height, 7);
                    Assert.Equal(width, sample.Width, 7);
                    Assert.Equal((2560 - width) / 2, Canvas.GetLeft(sample), 7);
                    Assert.Equal(0, Canvas.GetTop(sample), 7);
                }
                view.DiscordLayoutScenario.SelectedIndex = 2;
                Assert.Equal(4, view.DiscordPreviewTiles.Children.Count);
                Assert.Equal(Visibility.Visible, view.DiscordPreviewDivider.Visibility);
                view.DiscordLayoutScenario.SelectedIndex = 3;
                Assert.Equal(4, view.DiscordPreviewTiles.Children.Count);
                Assert.Equal(Visibility.Collapsed, view.DiscordPreviewDivider.Visibility);
                view.DiscordLayoutAspectCombo.SelectedValue = "16:9";
                Assert.Equal(1920, view.DiscordLayoutCanvas.Width);
                view.DiscordLayoutAspectCombo.SelectedValue = "21:9";
            }
            view.DiscordMainWindowCheck.IsChecked = false;
            view.DiscordMainWindowCheck.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            view.DiscordPopoutsCheck.IsChecked = false;
            view.DiscordPopoutsCheck.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            view.DiscordMainWidthSlider.Value = 75;
            Assert.Equal("75%", view.DiscordMainWidthValue.Text);
            view.DiscordLayoutAspectCombo.SelectedValue = "16:9";
            Assert.False(settings.DiscordIncludeMainWindow);
            Assert.False(settings.DiscordIncludePopouts);
            Assert.Equal(75, settings.DiscordMainWindowWidthPercent);
            Assert.Equal("16:9", settings.DiscordMaxLayoutAspectRatio);
            Assert.Equal("Discord is Minimized", view.DiscordPlaceholderPreviewMessage.Text);
            Assert.Equal("Old custom message", settings.DiscordPlaceholderText);

            view.DiscordPlaceholderModeCombo.SelectedValue = "CustomImage";
            Assert.Equal(Visibility.Visible, view.DiscordPlaceholderImageOptions.Visibility);
            Assert.Equal(Visibility.Visible, view.DiscordPlaceholderPreviewGraphic.Visibility);
            Assert.Equal(Visibility.Collapsed, view.DiscordPlaceholderPreviewImage.Visibility);
            var path = Path.Combine(scratch.FullName, "status.png");
            WriteImage(path, new PngBitmapEncoder(), 12, 8);
            byte[] before = File.ReadAllBytes(path);
            view.SelectDiscordPlaceholderImage(path);
            Assert.Equal(path, settings.DiscordPlaceholderImagePath);
            Assert.Equal(Visibility.Visible, view.DiscordPlaceholderPreviewImage.Visibility);
            Assert.Equal(Stretch.Uniform, view.DiscordPlaceholderPreviewImage.Stretch);
            Assert.Equal(before, File.ReadAllBytes(path));

            var corrupt = Path.Combine(scratch.FullName, "corrupt.jpg");
            File.WriteAllText(corrupt, "invalid image");
            view.SelectDiscordPlaceholderImage(corrupt);
            Assert.Equal(path, settings.DiscordPlaceholderImagePath);
            Assert.Equal(Visibility.Visible, view.DiscordPlaceholderPreviewImage.Visibility);

            File.Delete(path);
            view.DiscordMainWindowCheck.IsChecked = true;
            view.DiscordMainWindowCheck.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Assert.Equal(Visibility.Visible, view.DiscordPlaceholderPreviewImage.Visibility);
            view.DiscordPlaceholderModeCombo.SelectedValue = "Message";
            view.DiscordPlaceholderModeCombo.SelectedValue = "CustomImage";
            Assert.Equal(Visibility.Collapsed, view.DiscordPlaceholderPreviewImage.Visibility);
            Assert.Equal("Discord is Minimized", view.DiscordPlaceholderPreviewMessage.Text);
            Assert.Equal(Visibility.Visible, view.DiscordPlaceholderPreviewGraphic.Visibility);
            view.DiscordRemoveImageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(settings.DiscordPlaceholderImagePath);
            Assert.False(settings.RecordingEnabled);
            Assert.True(settings.DiscordCaptureEnabled);
            Assert.Equal(DiscordCaptureMode.DuringCalls, settings.DiscordCaptureMode);
        }
        finally
        {
            (settings.RecordingEnabled, settings.DiscordCaptureEnabled, settings.DiscordCaptureMode,
                settings.DiscordIncludeMainWindow, settings.DiscordIncludePopouts, settings.DiscordMainWindowWidthPercent,
                settings.DiscordMaxLayoutAspectRatio, settings.DiscordPlaceholderMode, settings.DiscordPlaceholderText,
                settings.DiscordPlaceholderImagePath) = original;
            scratch.Delete(recursive: true);
        }
    });

    private static void WriteImage(string path, BitmapEncoder encoder, int width, int height)
    {
        int stride = width * 4;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[stride * height], stride);
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static async Task OnSta(Action test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { test(); completion.SetResult(); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
