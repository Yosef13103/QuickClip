using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QuickClip.Views;

namespace QuickClip.Tests;

[Collection("WPF controls")]
public sealed class ModalDialogTests
{
    [Fact]
    public async Task Cancel_and_confirm_return_distinct_results_and_remove_the_overlay()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var host = new Grid();
                var owner = new Window
                {
                    Content = host, Width = 640, Height = 480, ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                };
                owner.Show();
                try
                {
                    foreach (bool accept in new[] { false, true })
                    {
                        owner.Dispatcher.BeginInvoke(() =>
                        {
                            var overlay = (Grid)host.Children[0];
                            var panel = (Grid)((Border)overlay.Children[0]).Child;
                            var buttons = (StackPanel)panel.Children[^1];
                            Assert.Equal("Keep clips", ((Button)buttons.Children[0]).Content);
                            Assert.Equal("Move to Recycle Bin", ((Button)buttons.Children[1]).Content);
                            ((Button)buttons.Children[accept ? 1 : 0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }, DispatcherPriority.Input);
                        Assert.Equal(accept, ModalDialog.ConfirmDelete(owner, "Delete test", "fixture.mp4"));
                        Assert.Empty(host.Children);
                    }
                }
                finally { owner.Close(); }
                result.SetResult();
            }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Discord_dialog_footer_stays_inside_a_short_owner_with_scrollable_content()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var host = new Grid();
                var owner = new Window
                {
                    Content = host, Width = 530, Height = 335, ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                };
                owner.Show();
                try
                {
                    Exception? failure = null;
                    owner.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            owner.UpdateLayout();
                            var overlay = Assert.IsType<Grid>(Assert.Single(host.Children));
                            var box = Assert.IsType<Border>(Assert.Single(overlay.Children));
                            var body = Assert.IsType<Grid>(box.Child);
                            var scroll = Assert.IsType<ScrollViewer>(body.Children[1]);
                            var buttons = Assert.IsType<StackPanel>(body.Children[2]);
                            var done = Assert.IsType<Button>(Assert.Single(buttons.Children));
                            Assert.Equal("Done", done.Content);
                            Assert.True(scroll.ScrollableHeight > 0);
                            var bounds = done.TransformToAncestor(host).TransformBounds(new Rect(done.RenderSize));
                            var dpi = VisualTreeHelper.GetDpi(host);
                            Assert.InRange(bounds.Bottom * dpi.DpiScaleY, 1, host.ActualHeight * dpi.DpiScaleY);
                            Assert.InRange(bounds.Right * dpi.DpiScaleX, 1, host.ActualWidth * dpi.DpiScaleX);
                            done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        catch (Exception ex) { failure = ex; owner.Close(); }
                    }, DispatcherPriority.Input);
                    bool accepted = ModalDialog.Run(owner, "Discord recording", new Border { Height = 1400 },
                        "Done", null, wide: true, preferredWidth: 760);
                    if (failure != null) throw failure;
                    Assert.True(accepted);
                }
                finally { if (owner.IsVisible) owner.Close(); }
                result.SetResult();
            }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
