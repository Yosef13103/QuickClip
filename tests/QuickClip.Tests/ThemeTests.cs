using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using QuickClip.Shell;
using QuickClip.Themes;

namespace QuickClip.Tests;

public sealed class ThemeTests
{
    [Theory]
    [InlineData("Dark")]
    [InlineData("Amoled")]
    [InlineData("Slate")]
    [InlineData("Light")]
    [InlineData("Broadcast")]
    public void Built_in_palettes_cover_all_tokens_and_pass_readability(string name)
    {
        var theme = ThemeResources.ThemeChoiceFrom(name);
        var palette = ThemePalette.Get(theme);
        Assert.Equal(ThemePalette.Colors.Length, palette.Count);
        Assert.Empty(ThemePalette.ReadabilityWarnings(palette));
        if (theme == ThemeChoice.Amoled) Assert.Equal("#08090B", ThemePalette.Hex(palette[ThemeColor.Background]));
    }

    [Fact]
    public void Versioned_palette_and_selected_theme_round_trip_through_settings()
    {
        string json = ExportedPalette();
        var settings = new AppSettings { Theme = "Custom", CustomThemeJson = json };
        var restored = AppSettings.Parse(settings.ToJson());
        Assert.Equal(ThemeChoice.Custom, ThemeResources.ThemeChoiceFrom(restored.Theme));
        var theme = Assert.IsType<ThemeDocument>(ThemeResources.ReadSaved(restored.CustomThemeJson));
        Assert.Equal("Custom sample", theme.Name);
        Assert.Equal(ThemePalette.Get(ThemeChoice.Slate), theme.Palette);
    }

    [Fact]
    public void Invalid_and_oversized_imports_are_rejected()
    {
        string valid = ExportedPalette();
        foreach (string json in new[]
        {
            valid.Replace("\"version\": 2", "\"version\": 3"),
            valid.Replace("\"version\": 2", "\"version\": 2, \"version\": 2"),
            valid.Replace("\"Background\"", "\"Background\": \"#000000\", \"Background\""),
            valid.Replace("\"Background\"", "\"RemoteXaml\""),
            valid.Replace(ThemePalette.Hex(ThemePalette.Get(ThemeChoice.Slate)[ThemeColor.Background]), "https://example.invalid/theme"),
            valid.Replace("Custom sample", new string('x', ThemeDocument.MaxNameLength + 1)),
            valid.Replace("Custom sample", " "),
            valid.Replace("Custom sample", @"\uD800"),
            valid + new string(' ', ThemeDocument.MaxBytes),
        })
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            Assert.Throws<InvalidDataException>(() => ThemeDocument.Read(stream));
        }
        Assert.Null(ThemeResources.ReadSaved("{"));
    }

    [Fact]
    public void Gradient_documents_round_trip_at_maximum_capacity()
    {
        var palette = ThemePalette.Get(ThemeChoice.Dark);
        var gradient = new ThemeGradient(359,
            [new(0, Colors.Black, 0), new(1, Colors.Black, 10), new(17, Colors.Black, 35),
             new(49, Colors.Black, 80), new(99, Colors.Black, 90), new(100, Colors.Black, 100)]);
        var theme = new ThemeDocument(new string('♥', ThemeDocument.MaxNameLength), palette)
        {
            Gradients = ThemePalette.Colors.Where(ThemeGradient.Supports).ToDictionary(role => role, _ => gradient),
        };
        string json = SavedThemes.Encode(theme);
        Assert.InRange(Encoding.UTF8.GetByteCount(json), 1, ThemeDocument.MaxBytes);
        var restored = Assert.IsType<ThemeDocument>(ThemeResources.ReadSaved(json));
        Assert.Equal(theme.Name, restored.Name);
        Assert.Equal(theme.Palette, restored.Palette);
        Assert.Equal(4, restored.Gradients.Count);
        foreach (var role in theme.Gradients.Keys)
        {
            Assert.Equal(gradient.Angle, restored.Gradients[role].Angle);
            Assert.Equal(gradient.Stops.AsEnumerable(), restored.Gradients[role].Stops.AsEnumerable());
        }
        Assert.Equal(json, SavedThemes.Encode(restored));
    }

    [Theory]
    [InlineData("PrimaryText", """{"angle":90,"stops":[{"position":0,"color":"#181A1F","opacity":100},{"position":100,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":360,"stops":[{"position":0,"color":"#181A1F","opacity":100},{"position":100,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":1e2,"stops":[{"position":0,"color":"#181A1F","opacity":100},{"position":100,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"angle":90,"stops":[]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":0,"color":"#181A1F","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{},{},{},{},{},{},{}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":100,"color":"#181A1F","opacity":100},{"position":100,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":70,"color":"#181A1F","opacity":100},{"position":60,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":-1,"color":"#181A1F","opacity":100},{"position":100,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":0,"color":"#181A1F","opacity":100},{"position":101,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":0,"color":"#181A1F","opacity":101},{"position":100,"color":"#202329","opacity":100}]}""")]
    [InlineData("Background", """{"angle":0,"stops":[{"position":0,"color":"#FF181A1F","opacity":100},{"position":100,"color":"#202329","opacity":100}]}""")]
    public void Version_two_rejects_invalid_gradients(string role, string gradient)
    {
        var json = JsonNode.Parse(ExportedPalette())!;
        json["gradients"]![role] = JsonNode.Parse(gradient);
        Assert.Null(ThemeResources.ReadSaved(json.ToJsonString()));
    }

    [Fact]
    public void Armed_warning_text_rejects_the_3342_contrast_gradient()
    {
        var palette = new Dictionary<ThemeColor, Color>(ThemePalette.Get(ThemeChoice.Dark))
        {
            [ThemeColor.Warning] = Color.FromRgb(128, 128, 128),
        };
        var stop = Color.FromRgb(48, 48, 48);
        var theme = new ThemeDocument("Unreadable Armed label", palette)
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient>
            {
                [ThemeColor.ElevatedSurface] = new(0, [new(0, stop, 100), new(100, stop, 100)]),
            },
        };

        Assert.Equal(3.342, ThemePalette.Contrast(palette[ThemeColor.Warning], stop), 3);
        Assert.Contains(theme.ReadabilityWarnings(), warning =>
            warning.StartsWith("Warning") && warning.Contains("4.5:1") && warning.Contains("ElevatedSurface gradient"));
        Assert.Throws<InvalidDataException>(() => SavedThemes.Put([], theme));
        Assert.Empty(SavedThemes.Normalize([SavedThemes.Encode(theme)], null));

        palette[ThemeColor.ElevatedSurface] = Colors.Black;
        var translucent = theme with
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient>
            {
                [ThemeColor.ElevatedSurface] = new(0, [new(0, Colors.White, 0), new(100, Colors.White, 0)]),
            },
        };
        Assert.DoesNotContain(translucent.ReadabilityWarnings(), warning => warning.Contains("ElevatedSurface"));

        palette[ThemeColor.OverlayBackground] = stop;
        Assert.Contains(translucent.ReadabilityWarnings(), warning => warning == "Warning on OverlayBackground is below 4.5:1.");
    }

    [Fact]
    public void Gray_custom_palette_preserves_recording_badge_colors()
    {
        var gray = Color.FromRgb(176, 176, 176);
        var palette = new Dictionary<ThemeColor, Color>(ThemePalette.Get(ThemeChoice.Dark))
        {
            [ThemeColor.Danger] = gray,
            [ThemeColor.Accent] = gray,
            [ThemeColor.Warning] = gray,
        };
        var theme = new ThemeDocument("Neutral", palette);
        Assert.Empty(theme.ReadabilityWarnings());
        var resources = new ResourceDictionary();
        var themes = new ThemeResources();
        themes.Apply(resources, ThemeChoice.Custom, palette);

        Assert.Equal(Color.FromRgb(239, 72, 85), BadgeColor(RecordingBadge.Game));
        Assert.Equal(Color.FromRgb(67, 169, 255), BadgeColor(RecordingBadge.Desktop));
        Assert.Equal(Color.FromRgb(250, 194, 70), BadgeColor(RecordingBadge.Standby));
        foreach (var role in new[] { ThemeColor.Danger, ThemeColor.Accent, ThemeColor.Warning })
            Assert.Equal(gray, Assert.IsType<SolidColorBrush>(resources[role + "Brush"]).Color);
        themes.ApplyPreview(resources, theme, highContrast: true);
        Assert.Equal(SystemColors.WindowTextColor, BadgeColor(RecordingBadge.Game));
        Assert.Equal(SystemColors.WindowTextColor, BadgeColor(RecordingBadge.Desktop));
        Assert.Equal(SystemColors.WindowTextColor, BadgeColor(RecordingBadge.Standby));

        Color BadgeColor(RecordingBadge badge) =>
            Assert.IsType<SolidColorBrush>(resources[RecordingStatusIcon.BrushKey(badge)]).Color;
    }

    [Fact]
    public void Rejected_white_surface_gradient_uses_dark_letterbox()
    {
        if (!AppProfile.IsPersonal || SystemParameters.HighContrast) return;
        var palette = new Dictionary<ThemeColor, Color>(ThemePalette.Get(ThemeChoice.Dark))
        {
            [ThemeColor.Surface] = Color.FromRgb(37, 48, 65),
        };
        var theme = new ThemeDocument("Invalid white gradient", palette)
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient>
            {
                [ThemeColor.Surface] = new(0, [new(0, Colors.White, 100), new(100, Colors.White, 100)]),
            },
        };
        var settings = new AppSettings { Theme = "Custom", CustomThemeJson = SavedThemes.Encode(theme) };
        Assert.Empty(ThemePalette.ReadabilityWarnings(palette));
        var (choice, custom) = ThemeResources.ResolveSavedTheme(settings);
        Assert.Equal(ThemeChoice.Dark, choice);
        Assert.Null(custom);
        var resources = new ResourceDictionary();
        new ThemeResources().Apply(resources, choice);
        var wpfSurface = Assert.IsType<SolidColorBrush>(resources["SurfaceBrush"]);
        Assert.Equal("#202329", ThemePalette.Hex(wpfSurface.Color));
        Assert.Equal(ThemePalette.Hex(wpfSurface.Color), Mpv.MpvPlayer.ThemeLetterboxColor(settings));

        settings.CustomThemeJson = SavedThemes.Encode(theme with { Gradients = new Dictionary<ThemeColor, ThemeGradient>
        {
            [ThemeColor.Surface] = new(0, [new(0, Colors.White, 0), new(100, Colors.White, 0)]),
        }});
        Assert.Equal(ThemeChoice.Custom, ThemeResources.ResolveSavedTheme(settings).Choice);
        Assert.Equal("#253041", Mpv.MpvPlayer.ThemeLetterboxColor(settings));
    }

    [Fact]
    public void Contrast_checks_opacity_and_the_range_between_stops()
    {
        var palette = new Dictionary<ThemeColor, Color>(ThemePalette.Get(ThemeChoice.Dark))
        {
            [ThemeColor.Background] = Colors.Black,
            [ThemeColor.PrimaryText] = Color.FromRgb(117, 117, 117),
        };
        Assert.True(ThemePalette.Contrast(palette[ThemeColor.PrimaryText], Colors.Black) >= 4.5);
        Assert.True(ThemePalette.Contrast(palette[ThemeColor.PrimaryText], Colors.White) >= 4.5);
        var theme = new ThemeDocument("Crossing", palette)
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient>
            {
                [ThemeColor.Background] = new(0, [new(0, Colors.Black, 100), new(100, Colors.White, 100)]),
            },
        };
        Assert.Contains(theme.ReadabilityWarnings(), warning => warning.StartsWith("PrimaryText") && warning.Contains("Background gradient"));
        Assert.Empty(SavedThemes.Normalize([SavedThemes.Encode(theme)], null));
        Assert.Throws<InvalidDataException>(() => SavedThemes.Put([], theme));

        var transparent = new ThemeDocument("Transparent", ThemePalette.Get(ThemeChoice.Dark))
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient>
            {
                [ThemeColor.Background] = new(0, [new(0, Colors.White, 0), new(100, Colors.White, 0)]),
            },
        };
        Assert.Empty(transparent.ReadabilityWarnings());
    }

    [Theory]
    [InlineData("Dark", 0, 0, .5, 1, .5)]
    [InlineData("Light", 90, .5, 0, .5, 1)]
    public void Gradients_keep_role_aliases_and_fall_back_to_system_colors_in_high_contrast(
        string name, int angle, double startX, double startY, double endX, double endY)
    {
        var choice = ThemeResources.ThemeChoiceFrom(name);
        var palette = ThemePalette.Get(choice);
        var shade = choice == ThemeChoice.Light ? Colors.White : Colors.Black;
        var gradient = new ThemeGradient(angle, [new(0, shade, 0), new(75, shade, 40)]);
        var theme = new ThemeDocument("Surface gradient", palette)
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient> { [ThemeColor.Surface] = gradient },
        };
        Assert.Empty(theme.ReadabilityWarnings());
        var resources = new ResourceDictionary();
        var themes = new ThemeResources();
        themes.Apply(resources, ThemeChoice.Custom, palette, gradients: theme.Gradients);
        var brush = Assert.IsType<LinearGradientBrush>(resources["SurfaceBrush"]);
        Assert.True(brush.IsFrozen);
        Assert.Equal(ColorInterpolationMode.ScRgbLinearInterpolation, brush.ColorInterpolationMode);
        Assert.Equal(startX, brush.StartPoint.X, 10);
        Assert.Equal(startY, brush.StartPoint.Y, 10);
        Assert.Equal(endX, brush.EndPoint.X, 10);
        Assert.Equal(endY, brush.EndPoint.Y, 10);
        Assert.Equal(palette[ThemeColor.Surface], brush.GradientStops[0].Color);
        Assert.Equal(.75, brush.GradientStops[1].Offset);
        var basis = palette[ThemeColor.Surface];
        byte Mix(byte channel, byte target) => (byte)Math.Round(channel * .6 + target * .4);
        Assert.Equal(Color.FromRgb(Mix(basis.R, shade.R), Mix(basis.G, shade.G), Mix(basis.B, shade.B)),
            brush.GradientStops[1].Color);
        Assert.Same(brush, resources["PanelBrush"]);
        Assert.Same(brush, resources["InternalSidebarBrush"]);
        Assert.Equal(basis, Assert.IsType<SolidColorBrush>(resources["TextBoxBackground"]).Color);
        Assert.Equal(palette[ThemeColor.Warning], Assert.IsType<SolidColorBrush>(resources["WarningBrush"]).Color);

        themes.ApplyPreview(resources, theme, highContrast: true);
        Assert.Equal(SystemColors.WindowColor, Assert.IsType<SolidColorBrush>(resources["SurfaceBrush"]).Color);
        Assert.Equal(SystemColors.WindowTextColor, Assert.IsType<SolidColorBrush>(resources["PrimaryTextBrush"]).Color);
    }

    [Fact]
    public void Low_contrast_is_detected_for_text_and_signals()
    {
        var palette = new Dictionary<ThemeColor, Color>(ThemePalette.Get(ThemeChoice.Dark));
        palette[ThemeColor.PrimaryText] = palette[ThemeColor.Surface];
        palette[ThemeColor.Accent] = palette[ThemeColor.Surface];
        Assert.Contains(ThemePalette.ReadabilityWarnings(palette), warning => warning.StartsWith("PrimaryText"));
        Assert.Contains(ThemePalette.ReadabilityWarnings(palette), warning => warning.StartsWith("Accent"));
    }

    [Fact]
    public async Task Repeated_theme_changes_reuse_built_in_brushes_and_release_replaced_custom_brushes()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var (resources, discarded) = SwitchThemes();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Assert.All(discarded, reference => Assert.False(reference.IsAlive));
                GC.KeepAlive(resources);
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ResourceDictionary, WeakReference[]) SwitchThemes()
    {
        var resources = new ResourceDictionary();
        var service = new ThemeResources();
        service.Apply(resources, ThemeChoice.Dark);
        var baseline = resources["BackgroundBrush"];
        var palette = ThemePalette.Get(ThemeChoice.Slate);
        var gradients = new Dictionary<ThemeColor, ThemeGradient>
        {
            [ThemeColor.Background] = new(0, [new(0, Colors.Black, 20), new(100, Colors.Black, 40)]),
        };
        var discarded = new WeakReference[256];
        for (int i = 0; i < discarded.Length; i++)
        {
            service.Apply(resources, ThemeChoice.Custom, palette, gradients: gradients);
            discarded[i] = new WeakReference(resources["BackgroundBrush"]);
            service.Apply(resources, ThemeChoice.Light);
            service.Apply(resources, ThemeChoice.Dark);
            Assert.Same(baseline, resources["BackgroundBrush"]);
        }
        return (resources, discarded);
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Amoled")]
    [InlineData("Slate")]
    [InlineData("Light")]
    [InlineData("Broadcast")]
    public void All_themes_expose_readable_save_clip_action_colors(string name)
    {
        var resources = new ResourceDictionary();
        new ThemeResources().Apply(resources, ThemeResources.ThemeChoiceFrom(name));
        foreach (string suffix in new[] { "", "Hover" })
        {
            var background = Assert.IsType<SolidColorBrush>(resources[suffix.Length == 0 ? "AccentBrush" : "AccentHoverBrush"]);
            var foreground = Assert.IsType<SolidColorBrush>(resources[suffix.Length == 0 ? "OnAccentBrush" : "OnAccentHoverBrush"]);
            Assert.True(ThemePalette.Contrast(background.Color, foreground.Color) >= 4.5,
                $"{name} {suffix} Save Clip colors are not readable.");
        }
        Assert.IsType<SolidColorBrush>(resources["DangerBrush"]);
        Assert.IsType<SolidColorBrush>(resources["OnDangerBrush"]);
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Amoled")]
    [InlineData("Slate")]
    [InlineData("Light")]
    [InlineData("Broadcast")]
    public void Semantic_controls_share_accessible_colors_without_per_theme_hardcoding(string name)
    {
        var resources = new ResourceDictionary();
        var choice = ThemeResources.ThemeChoiceFrom(name);
        new ThemeResources().Apply(resources, choice);
        Assert.Equal(ThemePalette.Get(choice)[ThemeColor.Surface],
            Assert.IsType<SolidColorBrush>(resources["SurfaceBrush"]).Color);
        Assert.Equal(ThemePalette.Get(choice)[ThemeColor.PrimaryText],
            Assert.IsType<SolidColorBrush>(resources["PrimaryTextBrush"]).Color);
        Assert.Equal(ThemePalette.Get(choice)[ThemeColor.Selection],
            Assert.IsType<SolidColorBrush>(resources["SelectionBrush"]).Color);
        if (choice != ThemeChoice.Dark)
        {
            Assert.Same(resources["AccentBrush"], resources["SliderThumbFill"]);
            Assert.Same(resources["AccentBrush"], resources["SliderTrackValueFill"]);
            Assert.Same(resources["SelectionBrush"], resources["ComboBoxItemBackgroundSelected"]);
            Assert.Same(resources["ElevatedSurfaceBrush"], resources["MenuFlyoutPresenterBackground"]);
        }
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Amoled")]
    [InlineData("Slate")]
    [InlineData("Light")]
    [InlineData("Broadcast")]
    public void Native_mpv_letterbox_uses_the_active_surface_palette(string name)
    {
        if (!AppProfile.IsPersonal || SystemParameters.HighContrast) return;
        var color = Mpv.MpvPlayer.ThemeLetterboxColor(new AppSettings { Theme = name });
        var palette = ThemePalette.Get(ThemeResources.ThemeChoiceFrom(name));
        Assert.Equal(ThemePalette.Hex(palette[ThemeColor.Surface]), color);
    }

    [Fact]
    public void Native_letterbox_falls_back_safely_for_invalid_custom_palettes()
    {
        if (!AppProfile.IsPersonal || SystemParameters.HighContrast) return;
        Assert.Equal(ThemePalette.Hex(ThemePalette.Get(ThemeChoice.Dark)[ThemeColor.Surface]),
            Mpv.MpvPlayer.ThemeLetterboxColor(new AppSettings { Theme = "Custom", CustomThemeJson = "invalid" }));
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Amoled")]
    [InlineData("Slate")]
    [InlineData("Light")]
    [InlineData("Broadcast")]
    [InlineData("Custom")]
    public void Switches_and_internal_navigation_have_consistent_semantic_colors(string name)
    {
        var resources = new ResourceDictionary();
        new ThemeResources().Apply(resources, ThemeResources.ThemeChoiceFrom(name),
            name == "Custom" ? ThemePalette.Get(ThemeChoice.Slate) : null);
        Color ColorFor(string key) => Assert.IsType<SolidColorBrush>(resources[key]).Color;
        Assert.Same(resources["SurfaceBrush"], resources["InternalSidebarBrush"]);
        Assert.True(ThemePalette.Contrast(ColorFor("SwitchOffThumbBrush"), ColorFor("SwitchOffBrush")) >= 3);
        Assert.True(ThemePalette.Contrast(ColorFor("SwitchThumbBrush"), ColorFor("AccentBrush")) >= 3);
        Assert.True(ThemePalette.Contrast(ColorFor("SwitchHoverThumbBrush"), ColorFor("AccentHoverBrush")) >= 3);
        Assert.True(ThemePalette.Contrast(ColorFor("OnDangerBrush"), ColorFor("DangerHoverBrush")) >= 4.5);
        Assert.True(ThemePalette.Contrast(ColorFor("OnDangerBrush"), ColorFor("DangerPressedBrush")) >= 4.5);
        Assert.Same(resources["PrimaryTextBrush"], resources["ButtonForegroundPointerOver"]);
    }

    [Theory]
    [InlineData("{\"MinimizeToTray\":true}", true)]
    [InlineData("{\"MinimizeToTray\":false}", false)]
    [InlineData("{\"MinimizeToTray\":true,\"StartInTray\":false}", false)]
    [InlineData("{\"CloseToTray\":false}", true)]
    public void Legacy_minimize_preference_migrates_only_to_startup(string json, bool expected)
    {
        var settings = AppSettings.Parse(json);
        Assert.Equal(expected, settings.StartInTray);
        Assert.DoesNotContain("MinimizeToTray", settings.ToJson());
        Assert.Equal(settings.CloseToTray, AppSettings.Parse(settings.ToJson()).CloseToTray);
    }

    private static string ExportedPalette()
    {
        using var stream = new MemoryStream();
        new ThemeDocument("Custom sample", ThemePalette.Get(ThemeChoice.Slate)).Write(stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public void Saved_custom_theme_library_migrates_legacy_and_round_trips_multiple_themes()
    {
        if (!AppProfile.IsPersonal) return;
        var v1 = JsonNode.Parse(ExportedPalette())!.AsObject();
        v1["version"] = 1;
        v1.Remove("gradients");
        string original = v1.ToJsonString();
        var legacy = AppSettings.Parse(new AppSettings { Theme = "Custom", CustomThemeJson = original,
            SavedCustomThemes = [original] }.ToJson());
        Assert.Single(legacy.SavedCustomThemes);
        Assert.Equal(legacy.CustomThemeJson, legacy.SavedCustomThemes[0]);
        Assert.Equal(2, JsonNode.Parse(legacy.CustomThemeJson!)!["version"]!.GetValue<int>());
        var migrated = Assert.IsType<ThemeDocument>(ThemeResources.ReadSaved(legacy.CustomThemeJson));
        Assert.Empty(migrated.Gradients);
        Assert.Equal(ThemePalette.Get(ThemeChoice.Slate), migrated.Palette);
        var pink = new ThemeDocument("Pink", ThemePalette.Get(ThemeChoice.Light));
        var purple = new ThemeDocument("Purple", ThemePalette.Get(ThemeChoice.Amoled))
        {
            Gradients = new Dictionary<ThemeColor, ThemeGradient> { [ThemeColor.Surface] =
                new(270, [new(0, Colors.Black, 20), new(100, Colors.Black, 40)]) },
        };
        legacy.SavedCustomThemes = SavedThemes.Put(SavedThemes.Put(legacy.SavedCustomThemes, pink), purple);
        legacy.CustomThemeJson = SavedThemes.Encode(pink);
        var restored = AppSettings.Parse(legacy.ToJson());
        Assert.Equal(3, restored.SavedCustomThemes.Length);
        Assert.Contains(SavedThemes.Encode(purple), restored.SavedCustomThemes);
        Assert.Equal("Pink", ThemeResources.ReadSaved(restored.CustomThemeJson)!.Name);
        restored.SavedCustomThemes = SavedThemes.Put(restored.SavedCustomThemes,
            new ThemeDocument("purple", ThemePalette.Get(ThemeChoice.Slate)));
        Assert.Equal(3, restored.SavedCustomThemes.Length);
        Assert.Single(restored.SavedCustomThemes, json => ThemeResources.ReadSaved(json)?.Name == "purple");
        Assert.Equal(3, SavedThemes.Normalize(restored.SavedCustomThemes.Append("invalid"), restored.CustomThemeJson).Length);
    }
    [Fact]
    public void Library_survives_builtin_selection_and_no_active_custom_palette()
    {
        if (!AppProfile.IsPersonal) return;
        var first = new ThemeDocument("First", ThemePalette.Get(ThemeChoice.Slate));
        var second = new ThemeDocument("Second", ThemePalette.Get(ThemeChoice.Amoled));
        var settings = new AppSettings
        {
            Theme = "Custom",
            CustomThemeJson = SavedThemes.Encode(first),
            SavedCustomThemes = SavedThemes.Put(SavedThemes.Put([], first), second),
        };
        settings.Theme = "Dark";
        settings.CustomThemeJson = null;
        var restored = AppSettings.Parse(settings.ToJson());
        Assert.Equal(2, restored.SavedCustomThemes.Length);
        Assert.Contains(restored.SavedCustomThemes, j => ThemeResources.ReadSaved(j)?.Name == "First");
        Assert.Contains(restored.SavedCustomThemes, j => ThemeResources.ReadSaved(j)?.Name == "Second");
    }
}
