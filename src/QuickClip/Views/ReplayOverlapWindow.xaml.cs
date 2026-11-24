using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Recording;

namespace QuickClip.Views;

internal partial class ReplayOverlapWindow : Window
{
    private sealed record GroupRow(ReplayOverlap.Group Group)
    {
        public string Label => $"{Group.Clips[0].Row.Details.CapturedAt.LocalDateTime:g}\n{Group.Clips.Length} clips · {Fmt.CompactDuration((Group.LastUs - Group.FirstUs) / 1_000_000d)}";
    }

    private sealed record ClipRow(ReplayOverlap.Candidate Candidate, ClipItem? Clip, ReplayOverlap.Group Group)
    {
        public string Title => Candidate.Title;
        public ImageSource? Thumbnail => Clip?.Thumbnail;
        public string Range => $"{Fmt.Time((Candidate.Manifest.FirstUs - Group.FirstUs) / 1_000_000d)} – {Fmt.Time((Candidate.Manifest.LastUs - Group.FirstUs) / 1_000_000d)}";
        public GridLength Before => new(Candidate.Manifest.FirstUs - Group.FirstUs, GridUnitType.Star);
        public GridLength Length => new(Candidate.Manifest.LastUs - Candidate.Manifest.FirstUs, GridUnitType.Star);
        public GridLength After => new(Group.LastUs - Candidate.Manifest.LastUs, GridUnitType.Star);
    }

    private readonly Dictionary<string, ClipItem> _gallery;
    private readonly HashSet<string> _invalidated = new(SavedRecordingFolders.Paths);
    internal ReplayOverlap.Group? Selection { get; private set; }
    internal int LimitSeconds { get; private set; }

    internal ReplayOverlapWindow(ReplayOverlap.Group[] groups, IEnumerable<ClipItem> clips, int limitSeconds)
    {
        _gallery = clips.DistinctBy(clip => clip.Path, SavedRecordingFolders.Paths)
            .ToDictionary(clip => clip.Path, SavedRecordingFolders.Paths);
        InitializeComponent();
        DurationCap.Text = Math.Clamp(limitSeconds, 30, 3600).ToString();
        Groups.ItemsSource = groups.Select(group => new GroupRow(group)).ToArray();
        Groups.SelectedIndex = 0;
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Groups.SelectedItem is not GroupRow row) return;
        Clips.ItemsSource = row.Group.Clips.Select(clip => new ClipRow(clip, _gallery.GetValueOrDefault(clip.Media.Path), row.Group)).ToArray();
        if (row.Group.Clips.Length <= ReplayOverlap.MaxClips) Clips.SelectAll();
        UpdateSelection();
    }

    private void SelectionChanged(object sender, RoutedEventArgs e) => UpdateSelection();

    internal void Invalidate(IReadOnlyList<string> paths)
    {
        _invalidated.UnionWith(paths);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (CombineButton == null || Clips == null) return;
        Selection = null;
        CombineButton.IsEnabled = false;
        if (!int.TryParse(DurationCap.Text, out int cap) || cap is < 30 or > 3600)
        {
            SelectionSummary.Text = "Enter a maximum between 30 and 3600 seconds.";
            return;
        }
        LimitSeconds = cap;
        try
        {
            var selected = Clips.SelectedItems.Cast<ClipRow>().Select(row => row.Candidate).ToArray();
            if (selected.Any(clip => _invalidated.Contains(clip.Media.Path)))
                throw new InvalidDataException("A selected clip was removed. Select the available clips or search again.");
            Selection = ReplayOverlap.Select(selected, cap);
            SelectionSummary.Text = $"Combined duration  {Fmt.CompactDuration((Selection.LastUs - Selection.FirstUs) / 1_000_000d)}" +
                $" · {Selection.Clips.Length} clips · {Selection.SourcePackets:N0} / {ReplayOverlap.MaxSourcePackets:N0} source packets";
            CombineButton.IsEnabled = true;
        }
        catch (InvalidDataException ex) { SelectionSummary.Text = ex.Message; }
    }

    private void Combine_Click(object sender, RoutedEventArgs e)
    {
        if (Selection != null) DialogResult = true;
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ClipRow { Clip: { } item } } ||
            _invalidated.Contains(item.Path)) return;
        var player = new PlayerView();
        player.SetReadOnlyPreview();
        var preview = new Window
        {
            Title = item.Title, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = player, Width = 760, Height = 490,
        };
        player.BackRequested += preview.Close;
        bool closing = false, closed = false;
        preview.Closing += async (_, args) =>
        {
            if (closed) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            try
            {
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                await player.CloseAsync();
            }
            finally { closed = true; preview.Close(); }
        };
        player.Play([item], 0);
        preview.ShowDialog();
    }
}
