using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using QuickClip.Themes;

namespace QuickClip.Views;

public partial class CustomThemeEditor : UserControl
{
    private Dictionary<ThemeColor, Color> _draft = new(ThemePalette.Get(ThemeChoice.Dark));
    private Dictionary<ThemeColor, ThemeGradient> _gradients = [];
    private readonly Dictionary<ThemeColor, ThemeGradient> _disabledGradients = [];
    private readonly ThemeResources _previewResources = new();
    private static readonly string[] StopNames = Enumerable.Range(1, ThemeGradient.MaxStops).Select(i => $"Stop {i}").ToArray();
    private readonly int[] _customSwatches = new int[16];
    private bool _updating;
    private bool _initialized;
    internal event Action? Saved;

    public CustomThemeEditor()
    {
        InitializeComponent();
        Loaded += Editor_Loaded;
        Unloaded += Editor_Unloaded;
    }

    private void Editor_Loaded(object sender, RoutedEventArgs e)
    {
        if (!AppProfile.IsPersonal || Application.Current is not App) return;
        if (!_initialized)
        {
            ColorPicker.ItemsSource = ThemePalette.Colors;
            ColorPicker.SelectedIndex = 0;
            _initialized = true;
            LoadDraft(ThemeResources.ReadSaved(AppSettings.Current.CustomThemeJson) ?? DefaultTheme());
        }
        else UpdatePreview();
        SystemParameters.StaticPropertyChanged += SystemParameters_Changed;
    }

    private void Editor_Unloaded(object sender, RoutedEventArgs e) =>
        SystemParameters.StaticPropertyChanged -= SystemParameters_Changed;

    private void SystemParameters_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast)) return;
        if (Dispatcher.CheckAccess()) UpdatePreview();
        else Dispatcher.InvokeAsync(() => { if (IsLoaded) UpdatePreview(); });
    }

    private static ThemeDocument DefaultTheme() => new("Custom", ThemePalette.Get(ThemeChoice.Dark));
    private ThemeDocument Draft => new(NameBox.Text, _draft) { Gradients = _gradients };

    internal void LoadDraft(ThemeDocument theme)
    {
        if (!_initialized) return;
        _updating = true;
        try
        {
            _draft = new(theme.Palette);
            _gradients = new(theme.Gradients);
            _disabledGradients.Clear();
            NameBox.Text = theme.Name;
        }
        finally { _updating = false; }
        RefreshRole();
    }

    private void Color_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized && !_updating && ReferenceEquals(e.OriginalSource, ColorPicker)) RefreshRole();
    }

    private void Name_Changed(object sender, TextChangedEventArgs e)
    {
        if (_initialized && !_updating) UpdateFeedback(ReadInputs(out _, out _));
    }

    private void DraftInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_initialized || _updating || ColorPicker.SelectedItem is not ThemeColor role) return;
        if (ReadInputs(out var color, out var gradient) is { } error)
        {
            UpdateFeedback(error);
            return;
        }
        _draft[role] = color;
        if (gradient != null) _gradients[role] = gradient;
        UpdatePreview();
    }

    private string? ReadInputs(out Color color, out ThemeGradient? gradient)
    {
        gradient = null;
        color = default;
        if (ColorPicker.SelectedItem is not ThemeColor role) return "Select a theme role.";
        if (!ThemePalette.TryParseColor(HexBox.Text, out color)) return "Enter a solid color in #RRGGBB format.";
        if (!_gradients.TryGetValue(role, out var current)) return null;

        int index = StopPicker.SelectedIndex;
        if (index < 0 || index >= current.Stops.Length) return "Select a gradient stop.";
        var stops = current.Stops;
        int min = index == 0 ? 0 : stops[index - 1].Position + 1;
        int max = index == stops.Length - 1 ? 100 : stops[index + 1].Position - 1;
        if (!TryNumber(AngleBox, 0, ThemeGradient.MaxAngle, out int angle)) return "Enter a whole angle from 0 to 359°.";
        if (!TryNumber(PositionBox, min, max, out int position)) return $"Enter a whole stop position from {min} to {max}%.";
        if (!TryNumber(OpacityBox, 0, 100, out int opacity)) return "Enter a whole stop opacity from 0 to 100%.";
        if (!ThemePalette.TryParseColor(StopHexBox.Text, out var stopColor)) return "Enter a stop color in #RRGGBB format.";
        gradient = new ThemeGradient(angle, stops.SetItem(index, new(position, stopColor, opacity)));
        return null;
    }

    private static bool TryNumber(TextBox box, int min, int max, out int value) =>
        int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private void RefreshRole(int stopIndex = 0)
    {
        if (ColorPicker.SelectedItem is not ThemeColor role) return;
        _updating = true;
        try
        {
            HexBox.Text = ThemePalette.Hex(_draft[role]);
            bool hasGradient = _gradients.TryGetValue(role, out var gradient);
            GradientToggle.Visibility = ThemeGradient.Supports(role) ? Visibility.Visible : Visibility.Collapsed;
            GradientToggle.IsChecked = hasGradient;
            GradientEditor.Visibility = hasGradient ? Visibility.Visible : Visibility.Collapsed;
            if (gradient != null)
            {
                AngleBox.Text = gradient.Angle.ToString(CultureInfo.InvariantCulture);
                if (StopPicker.Items.Count != gradient.Stops.Length)
                    StopPicker.ItemsSource = StopNames[..gradient.Stops.Length];
                StopPicker.SelectedIndex = stopIndex;
                ShowStop(gradient.Stops[stopIndex]);
            }
        }
        finally { _updating = false; }
        UpdatePreview();
    }

    private void ShowStop(ThemeGradientStop stop)
    {
        PositionBox.Text = stop.Position.ToString(CultureInfo.InvariantCulture);
        OpacityBox.Text = stop.Opacity.ToString(CultureInfo.InvariantCulture);
        StopHexBox.Text = ThemePalette.Hex(stop.Color);
    }

    private void Stop_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || !ReferenceEquals(e.OriginalSource, StopPicker) || ColorPicker.SelectedItem is not ThemeColor role ||
            !_gradients.TryGetValue(role, out var gradient) || StopPicker.SelectedIndex < 0) return;
        _updating = true;
        try { ShowStop(gradient.Stops[StopPicker.SelectedIndex]); }
        finally { _updating = false; }
        UpdateFeedback(ReadInputs(out _, out _));
    }

    private void UpdatePreview()
    {
        if (ColorPicker.SelectedItem is not ThemeColor role) return;
        bool highContrast = SystemParameters.HighContrast;
        Swatch.Background = ThemeResources.Frozen(_draft[role]);
        _previewResources.ApplyPreview(Preview.Resources, Draft, highContrast);
        HighContrastNotice.Visibility = highContrast ? Visibility.Visible : Visibility.Collapsed;
        UpdateFeedback(ReadInputs(out _, out _));
    }

    private void UpdateFeedback(string? invalid)
    {
        bool validInputs = invalid == null;
        invalid = ValidateDraft(invalid);
        var warnings = Draft.ReadabilityWarnings().Take(3).ToArray();
        Feedback.Text = invalid ?? string.Join(" ", warnings);
        SaveButton.IsEnabled = invalid == null && warnings.Length == 0;
        ExportButton.IsEnabled = invalid == null;
        if (ColorPicker.SelectedItem is ThemeColor role && _gradients.TryGetValue(role, out var gradient))
        {
            AddStopButton.IsEnabled = validInputs && gradient.Stops.Length < ThemeGradient.MaxStops;
            RemoveStopButton.IsEnabled = validInputs && gradient.Stops.Length > ThemeGradient.MinStops;
        }
    }

    private string? ValidateDraft(string? invalid)
    {
        if (invalid != null) return invalid;
        try { Draft.Validate(); return null; }
        catch (InvalidDataException ex) { return ex.Message; }
    }

    private void GradientToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ColorPicker.SelectedItem is not ThemeColor role || !ThemeGradient.Supports(role)) return;
        if (GradientToggle.IsChecked == true)
        {
            Color shade = _draft[role == ThemeColor.ElevatedSurface ? ThemeColor.Surface : ThemeColor.ElevatedSurface];
            if (!_disabledGradients.Remove(role, out var gradient))
                gradient = new ThemeGradient(90, [new(0, _draft[role], 100), new(100, shade, 35)]);
            _gradients[role] = gradient;
        }
        else if (_gradients.Remove(role, out var gradient)) _disabledGradients[role] = gradient;
        RefreshRole();
    }

    private void AddStop_Click(object sender, RoutedEventArgs e)
    {
        if (!AddStopButton.IsEnabled || ColorPicker.SelectedItem is not ThemeColor role) return;
        var gradient = _gradients[role];
        var stops = gradient.Stops;
        int largestGap = 1, insertion = 0, position = 0;
        for (int i = 0; i <= stops.Length; i++)
        {
            int left = i == 0 ? -1 : stops[i - 1].Position;
            int right = i == stops.Length ? 101 : stops[i].Position;
            if (right - left <= largestGap) continue;
            largestGap = right - left;
            insertion = i;
            position = left + largestGap / 2;
        }
        var adjacent = stops[Math.Max(0, insertion - 1)];
        _gradients[role] = gradient with { Stops = stops.Insert(insertion, adjacent with { Position = position }) };
        RefreshRole(insertion);
        StopPicker.Focus();
    }

    private void RemoveStop_Click(object sender, RoutedEventArgs e)
    {
        if (!RemoveStopButton.IsEnabled || ColorPicker.SelectedItem is not ThemeColor role || StopPicker.SelectedIndex < 0) return;
        var gradient = _gradients[role];
        var stops = gradient.Stops.RemoveAt(StopPicker.SelectedIndex);
        _gradients[role] = gradient with { Stops = stops };
        RefreshRole(Math.Min(StopPicker.SelectedIndex, stops.Length - 1));
        StopPicker.Focus();
    }

    private void ResetColor_Click(object sender, RoutedEventArgs e)
    {
        if (ColorPicker.SelectedItem is not ThemeColor role) return;
        _draft[role] = ThemePalette.Get(ThemeChoice.Dark)[role];
        _gradients.Remove(role);
        _disabledGradients.Remove(role);
        RefreshRole();
    }

    private void Restore_Click(object sender, RoutedEventArgs e) => LoadDraft(DefaultTheme());

    private void PickColor_Click(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window == null || ColorPicker.SelectedItem is not ThemeColor role) return;
        bool stop = ReferenceEquals(sender, PickStopColorButton);
        var value = stop ? _gradients[role].Stops[StopPicker.SelectedIndex].Color : _draft[role];
        var pin = GCHandle.Alloc(_customSwatches, GCHandleType.Pinned);
        try
        {
            var picker = new ChooseColor
            {
                Size = Marshal.SizeOf<ChooseColor>(), Owner = new WindowInteropHelper(window).Handle,
                RgbResult = value.R | value.G << 8 | value.B << 16, CustomColors = pin.AddrOfPinnedObject(),
                Flags = 3, // CC_RGBINIT | CC_FULLOPEN
            };
            if (ChooseColorDialog(ref picker))
                (stop ? StopHexBox : HexBox).Text = ThemePalette.Hex(Color.FromRgb((byte)picker.RgbResult, (byte)(picker.RgbResult >> 8), (byte)(picker.RgbResult >> 16)));
        }
        finally { pin.Free(); }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled || Application.Current is not App) return;
        SaveTheme(Draft);
    }

    private void SaveTheme(ThemeDocument theme, bool imported = false)
    {
        if (theme.ReadabilityWarnings().FirstOrDefault() is { } warning)
        {
            Feedback.Text = $"Theme could not be saved. {warning}";
            return;
        }
        var settings = AppSettings.Current;
        var library = SavedThemes.Normalize(settings.SavedCustomThemes, settings.CustomThemeJson);
        string json = SavedThemes.Encode(theme);
        var existing = library.FirstOrDefault(item => string.Equals(ThemeResources.ReadSaved(item)?.Name,
            theme.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing != null && existing != json &&
            !ModalDialog.AskConfirmation(Window.GetWindow(this), $"Replace the existing saved theme named {theme.Name.Trim()}?",
                "Replace saved theme", "Replace")) return;
        string[] updated;
        try { updated = SavedThemes.Put(library, theme with { Name = theme.Name.Trim() }); }
        catch (InvalidDataException ex) { Feedback.Text = ex.Message; return; }
        string? previous = settings.CustomThemeJson, previousChoice = settings.Theme;
        var previousLibrary = settings.SavedCustomThemes;
        settings.SavedCustomThemes = updated;
        settings.CustomThemeJson = json;
        settings.Theme = nameof(ThemeChoice.Custom);
        using var operation = Log.Begin(DiagnosticCategory.Settings, "Custom theme persistence");
        if (!settings.TrySave())
        {
            settings.SavedCustomThemes = previousLibrary;
            settings.CustomThemeJson = previous;
            settings.Theme = previousChoice;
            Feedback.Text = "QuickClip could not save the theme.";
            return;
        }
        // The owning AppearanceSettings applies and refreshes under its selection
        // guard. A theme switch may recreate the ComboBox's template.
        operation?.Complete();
        Saved?.Invoke();
        if (imported) LoadDraft(theme);
        Feedback.Text = "Theme stored in your QuickClip library.";
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "QuickClip theme (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        ImportTheme(dialog.FileName);
    }

    internal void ImportTheme(string path)
    {
        if (!_initialized || Application.Current is not App) return;
        try
        {
            ThemeDocument theme;
            using (var stream = File.OpenRead(path)) theme = ThemeDocument.Read(stream);
            SaveTheme(theme, imported: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "QuickClip theme (*.json)|*.json", DefaultExt = ".json", OverwritePrompt = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        ExportTheme(dialog.FileName);
    }

    internal void ExportTheme(string path)
    {
        if (ValidateDraft(ReadInputs(out _, out _)) is { } invalid)
        {
            Feedback.Text = invalid;
            return;
        }
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
        {
            Feedback.Text = "Choose a .json file for the theme.";
            return;
        }
        string? staged = null;
        try
        {
            path = Path.GetFullPath(path);
            string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                staged = temporary;
                Draft.Write(stream);
            }
            File.Move(staged, path, overwrite: true);
            staged = null;
            Feedback.Text = "Theme exported.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
        finally
        {
            if (staged != null)
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChooseColor
    {
        public int Size;
        public IntPtr Owner, Instance;
        public int RgbResult;
        public IntPtr CustomColors;
        public int Flags;
        public IntPtr CustomData, Hook, Template;
    }

    [DllImport("comdlg32.dll", EntryPoint = "ChooseColorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChooseColorDialog(ref ChooseColor color);
}
