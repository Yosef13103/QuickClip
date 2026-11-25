using System.Windows;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Views;

public partial class GalleryView
{
    internal Func<IReadOnlyList<string>, Task<bool>>? PrepareReplayCombinationAsync { get; set; }
    internal string? ProjectPreviewPath => ProjectPane.CurrentClipPath;

    internal Task<bool> FlushAutomaticReplayAnnotationsAsync(Func<string?, bool> matches) =>
        matches(_rename?.Target.Path) || matches(GalleryDetailsEditor.AnnotationTarget?.Path)
            ? FlushAnnotationsAsync() : Task.FromResult(true);

    internal bool ReleaseAutomaticReplayPreviews(Func<string?, bool> matches)
    {
        bool project = matches(ProjectPane.CurrentClipPath);
        if (project && !ProjectPane.CanCloseForReplayCombination) return false;
        bool hover = matches(_hoverPreview.CurrentClipPath);
        if (hover) StopHoverPreview();
        if (project) CloseProject();
        if (project || hover) ShowReplayCombinationNotice("Closed the clip preview to combine overlapping saves.");
        return true;
    }

    internal void ShowReplayCombinationNotice(string message) => ShowStatus(message);

    private void OnAutomaticReplayCombined(string path) => Dispatcher.BeginInvoke(() =>
    {
        if (_released) return;
        QueueScopedReload(path);
        ShowReplayCombinationNotice("Clips combined. Use Undo combination in the combined clip menu to restore the previous Gallery cards.");
    });

    private void UpdateOverlapButtons()
    {
        FindOverlapsButton.Visibility =
            PersonalLibrary.Enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void FindOverlaps_Click(object sender, RoutedEventArgs e)
    {
        if (!PersonalLibrary.Enabled || _released || !FindOverlapsButton.IsEnabled) return;
        FindOverlapsButton.IsEnabled = false;
        var token = _lifetime.Token;
        try
        {
            if (!await FlushAnnotationsAsync()) return;
            StopHoverPreview();
            SuppressHoverPreview = true;
            var service = PersonalLibrary.Current.ReplayOverlaps;
            ShowStatus("Finding overlapping clips…");
            var groups = await service.FindAsync(_clips.Select(clip => clip.Path).ToArray(), token);
            if (_released) return;
            if (groups.Length == 0)
            {
                ShowStatus("No overlapping saves from the same recording source with verified packet proof. Save overlapping clips in one recording session and try again.");
                return;
            }
            var dialog = new ReplayOverlapWindow(groups, _clips, AppSettings.Current.ReplayCombinationLimitSeconds)
            {
                Owner = Window.GetWindow(this),
            };
            void Invalidate(IReadOnlyList<string> paths)
            {
                if (Dispatcher.CheckAccess()) dialog.Invalidate(paths);
                else _ = Dispatcher.InvokeAsync(() => dialog.Invalidate(paths));
            }
            ClipDeletion.Current.Releasing += Invalidate;
            try
            {
                if (dialog.ShowDialog() != true || dialog.Selection == null) return;
            }
            finally { ClipDeletion.Current.Releasing -= Invalidate; }
            CloseProject();
            if (PrepareReplayCombinationAsync != null &&
                !await PrepareReplayCombinationAsync(dialog.Selection.Clips.Select(clip => clip.Media.Path).ToArray()))
            {
                ShowStatus("Finish the open edits before combining clips.");
                return;
            }
            if (_released || !PersonalLibrary.Enabled) return;
            SuppressHoverPreview = true;
            using var activity = QuickClip.Shell.BackgroundActivity.Begin("Verifying and combining clips");
            ShowStatus("Verifying and combining clips…");
            var settings = AppSettings.Current;
            await service.CombineAsync(dialog.Selection, settings, dialog.LimitSeconds, token);
            if (settings.ReplayCombinationLimitSeconds != dialog.LimitSeconds)
            {
                int previous = settings.ReplayCombinationLimitSeconds;
                settings.ReplayCombinationLimitSeconds = dialog.LimitSeconds;
                if (!settings.TrySave()) settings.ReplayCombinationLimitSeconds = previous;
            }
            await ReloadAsync(rereadIndex: true);
            ShowStatus("Clips combined. Use Undo combination in the combined clip menu to restore the original Gallery cards.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Library, "Replay combination failed", ex);
            if (!_released)
            {
                string message = ex is InvalidDataException or ExportException or LibraryConflictException or SharedTimelinePlanner.SliceLimitException
                    ? ex.Message : "Could not combine clips. The original clips are still saved.";
                ShowStatus(message);
                ModalDialog.Show(Window.GetWindow(this), message, "Can't combine clips", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            SuppressHoverPreview = false;
            FindOverlapsButton.IsEnabled = true;
        }
    }

    private async void UndoCombine_Click(object sender, RoutedEventArgs e)
    {
        if (!PersonalLibrary.Enabled || _released || !FindOverlapsButton.IsEnabled ||
            ItemOf(sender) is not { IsCombined: true } item || item.Details.IndexId is not Guid resultId) return;
        FindOverlapsButton.IsEnabled = false;
        try
        {
            if (!await FlushAnnotationsAsync()) return;
            StopHoverPreview();
            if (PrepareReplayCombinationAsync != null && !await PrepareReplayCombinationAsync([item.Path])) return;
            if (_released || !PersonalLibrary.Enabled) return;
            if (!await PersonalLibrary.Current.UndoReplayUnionAsync(resultId, _lifetime.Token))
            {
                ShowStatus("This combination is no longer available to undo.");
                return;
            }
            await ReloadAsync(rereadIndex: true);
            ShowStatus("Previous Gallery cards restored.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Library, "Undo replay combination failed", ex);
            if (!_released)
            {
                string message = ex is LibraryConflictException && ex.Message.Contains("saved edit", StringComparison.Ordinal)
                    ? ex.Message : "Could not restore the original cards. Check that their files and footage are available.";
                ShowStatus(message);
                ModalDialog.Show(Window.GetWindow(this), message, "Can't undo combination", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally { FindOverlapsButton.IsEnabled = true; }
    }
}
