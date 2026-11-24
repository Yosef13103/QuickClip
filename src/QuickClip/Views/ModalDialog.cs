using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace QuickClip.Views;

internal static class ModalDialog
{
    internal static MessageBoxResult Show(Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        if (owner is not { IsVisible: true, Content: Panel })
            return MessageBox.Show(message, title, buttons, image, defaultResult);
        bool confirm = buttons != MessageBoxButton.OK;
        bool ok = Run(owner, title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel ? "Yes" : "OK",
            confirm ? buttons == MessageBoxButton.YesNo ? "No" : "Cancel" : null,
            safeDefault: confirm && defaultResult is not (MessageBoxResult.Yes or MessageBoxResult.OK));
        return buttons switch
        {
            MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel => ok ? MessageBoxResult.Yes : MessageBoxResult.No,
            MessageBoxButton.OKCancel => ok ? MessageBoxResult.OK : MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK,
        };
    }

    internal static bool ConfirmDelete(Window? owner, string title, string paths)
        => ConfirmAction(owner, paths, title, "Move to Recycle Bin", "Keep clips", destructive: true);

    internal static bool ConfirmAction(Window? owner, string message, string title, string accept, string cancel, bool destructive, bool warning = false)
    {
        if (owner is not { IsVisible: true, Content: Panel })
            return MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        if (warning) text.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        return Run(owner, title, text, accept, cancel, safeDefault: true, destructive: destructive);
    }

    internal static bool AskConfirmation(Window? owner, string message, string title, string action)
    {
        if (owner is not { IsVisible: true, Content: Panel })
            return MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) == MessageBoxResult.OK;
        return Run(owner, title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            action, "Cancel", safeDefault: true);
    }

    internal static string? Ask(Window? owner, string prompt, string initial, string action, bool allowEmpty)
    {
        if (owner is not { IsVisible: true, Content: Panel }) return null;
        var input = new TextBox { Text = initial, MinWidth = 240, Padding = new Thickness(8) };
        AutomationProperties.SetName(input, prompt);
        input.SelectAll();
        bool ok = Run(owner, prompt, input, action, "Cancel", initialFocus: input);
        string text = input.Text.Trim();
        return ok && (allowEmpty || text.Length > 0) ? text : null;
    }

    internal static bool Run(Window owner, string title, FrameworkElement content, string accept, string? cancel,
        bool safeDefault = false, bool destructive = false, IInputElement? initialFocus = null, Button? dismissOnClick = null,
        bool accent = false, bool wide = false, Func<bool>? validate = null, bool handleTextKeys = false, Func<bool>? canClose = null, double? preferredWidth = null)
    {
        var host = (Panel)owner.Content;
        var overlay = new Grid { Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)) };
        if (owner.TryFindResource("ModalScrimBrush") is Brush)
            overlay.SetResourceReference(Panel.BackgroundProperty, "ModalScrimBrush");
        Panel.SetZIndex(overlay, int.MaxValue);
        if (host is Grid grid)
        {
            Grid.SetColumnSpan(overlay, Math.Max(1, grid.ColumnDefinitions.Count));
            Grid.SetRowSpan(overlay, Math.Max(1, grid.RowDefinitions.Count));
        }
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(overlay, KeyboardNavigationMode.Cycle);

        var box = new Border
        {
            Width = Math.Min(preferredWidth ?? (wide ? 560 : 480), Math.Max(280, owner.ActualWidth - 64)),
            MaxHeight = Math.Max(220, owner.ActualHeight - 40),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12), Padding = new Thickness(22),
            BorderThickness = new Thickness(1),
            BorderBrush = owner.TryFindResource("PanelBrush") as Brush ?? Brushes.Gray,
            Background = owner.TryFindResource("CardBrush") as Brush ?? SystemColors.WindowBrush,
        };
        if (owner.TryFindResource("BorderBrush") is Brush)
        {
            box.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            box.SetResourceReference(Border.BackgroundProperty, "OverlayBackgroundBrush");
        }
        AutomationProperties.SetName(box, title);
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var scroll = new ScrollViewer
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 12, 0, 20),
        };
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var primary = new Button { Content = accept, MinWidth = 84, Padding = new Thickness(12, 6, 12, 6) };
        var secondary = new Button { Content = cancel ?? "", MinWidth = 84, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        foreach (var button in new[] { primary, secondary })
        {
            button.SetResourceReference(FrameworkElement.MinHeightProperty, "QuickClipVisual36");
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
        }
        if (accent) primary.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        if (destructive && owner.TryFindResource("DangerButtonStyle") is Style danger)
            primary.Style = danger;
        if (cancel != null) buttons.Children.Add(secondary);
        buttons.Children.Add(primary);
        Grid.SetRow(buttons, 2);
        body.Children.Add(buttons);
        box.Child = body;
        overlay.Children.Add(box);

        var frame = new DispatcherFrame();
        bool accepted = false;
        primary.Click += (_, _) => { if (canClose?.Invoke() == false || validate?.Invoke() == false) return; accepted = true; frame.Continue = false; };
        secondary.Click += (_, _) => { if (canClose?.Invoke() != false) frame.Continue = false; };
        RoutedEventHandler dismiss = (_, _) => { if (canClose?.Invoke() != false) frame.Continue = false; };
        if (dismissOnClick != null) dismissOnClick.Click += dismiss;
        void Keys(object sender, KeyEventArgs args)
        {
            if (!overlay.IsKeyboardFocusWithin || (handleTextKeys && Keyboard.FocusedElement is TextBox && args.Key is Key.Enter or Key.Escape)) return;
            if (canClose?.Invoke() == false && args.Key is Key.Escape or Key.Enter) { args.Handled = true; return; }
            if (args.Key == Key.Escape)
            {
                frame.Continue = false;
                args.Handled = true;
            }
            else if (args.Key == Key.Enter && Keyboard.FocusedElement is not Button)
            {
                if (!safeDefault && validate?.Invoke() == false) { args.Handled = true; return; }
                accepted = !safeDefault;
                frame.Continue = false;
                args.Handled = true;
            }
        }

        var priorFocus = Keyboard.FocusedElement;
        // HWND children sit above WPF visuals. Hide them while a dialog owns the surface.
        var airspace = FindNativeHosts(host).Where(native => native.IsVisible).ToArray();
        foreach (var native in airspace) native.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Hidden);
        host.Children.Add(overlay);
        owner.PreviewKeyDown += Keys;
        EventHandler close = (_, _) => frame.Continue = false;
        owner.Closed += close;
        try
        {
            Keyboard.Focus(initialFocus ?? (safeDefault && cancel != null ? secondary : primary));
            Dispatcher.PushFrame(frame);
            return accepted;
        }
        finally
        {
            owner.Closed -= close;
            owner.PreviewKeyDown -= Keys;
            host.Children.Remove(overlay);
            scroll.Content = null;
            if (dismissOnClick != null) dismissOnClick.Click -= dismiss;
            foreach (var native in airspace) native.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
            if (priorFocus != null && owner.IsVisible) Keyboard.Focus(priorFocus);
        }
    }

    private static IEnumerable<HwndHost> FindNativeHosts(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is HwndHost native) yield return native;
            else
                foreach (var nested in FindNativeHosts(child)) yield return nested;
        }
    }
}
