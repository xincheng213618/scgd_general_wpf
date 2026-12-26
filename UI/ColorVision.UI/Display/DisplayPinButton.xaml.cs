using ColorVision.Common.MVVM;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.UI;

public partial class DisplayPinButton : ToggleButton
{
    private CardMenu? menu;

    public DisplayPinButton() => InitializeComponent();

    private void OpenMenu(object sender, RoutedEventArgs e)
    {
        var owner = ViewHelper.FindVisualParent<IDisPlayControl>(this);
        if (owner is not UserControl card || Window.GetWindow(this) is not { Content: UIElement root } window
            || AdornerLayer.GetAdornerLayer(root) is not { } layer)
        {
            IsChecked = false;
            return;
        }

        menu = new CardMenu(root, this, BuildActions(owner, card.ContextMenu));
        layer.Add(menu);
        window.PreviewMouseDown += Window_MouseDown;
        window.PreviewKeyDown += Window_KeyDown;
        menu.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(Action_Click));
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
        {
            menu.UpdateLayout();
            menu.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    private static IEnumerable<Control> BuildActions(IDisPlayControl owner, ContextMenu? source)
    {
        bool pinned = DisPlayManager.IsPinned(owner);
        yield return new Button
        {
            Content = pinned ? Properties.Resources.DisplayUnpin : Properties.Resources.DisplayPin,
            DataContext = pinned ? "\uE77A" : "\uE718",
            Command = new RelayCommand(_ => DisPlayManager.GetInstance().SetPinned(owner, !pinned))
        };

        if (source == null) yield break;
        foreach (object item in source.Items)
        {
            if (item is Separator) yield return new Separator();
            if (item is MenuItem { Command: not null, Visibility: Visibility.Visible } action)
                yield return new Button
                {
                    Content = action.Header,
                    DataContext = (action.Icon as TextBlock)?.Text,
                    Command = action.Command,
                    CommandParameter = action.CommandParameter,
                    CommandTarget = action.CommandTarget
                };
        }
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        for (var target = e.OriginalSource as DependencyObject; target != null; target = GetParent(target))
            if (target == menu || (target == this && e.ChangedButton == MouseButton.Left)) return;
        IsChecked = false;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        IsChecked = false;
        Focus();
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button) return;
        IsChecked = false;
        Focus();
    }

    private void Button_Unloaded(object sender, RoutedEventArgs e) => IsChecked = false;

    private void CloseMenu(object sender, RoutedEventArgs e)
    {
        if (menu == null) return;
        if (Window.GetWindow(menu) is { } window)
        {
            window.PreviewMouseDown -= Window_MouseDown;
            window.PreviewKeyDown -= Window_KeyDown;
        }
        (VisualTreeHelper.GetParent(menu) as AdornerLayer)?.Remove(menu);
        menu = null;
    }

    // Keep the menu in the window's own visual tree when a screenshot tool takes focus.
    private sealed class CardMenu : Adorner
    {
        private readonly DisplayPinButton anchor;
        private readonly ContentPresenter content;

        internal CardMenu(UIElement root, DisplayPinButton anchor, IEnumerable<Control> actions) : base(root)
        {
            this.anchor = anchor;
            content = new ContentPresenter { Content = actions.ToList(), ContentTemplate = (DataTemplate)anchor.FindResource("CardMenuTemplate") };
            AddVisualChild(content);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => content;

        protected override Size MeasureOverride(Size constraint)
        {
            content.Measure(AdornedElement.RenderSize);
            return AdornedElement.RenderSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Point origin = anchor.TranslatePoint(new Point(), AdornedElement);
            Size size = content.DesiredSize;
            double x = Math.Clamp(origin.X - 8, 0, Math.Max(0, finalSize.Width - size.Width));
            double y = origin.Y + anchor.ActualHeight - 4;
            if (y + size.Height > finalSize.Height) y = Math.Max(0, origin.Y - size.Height + 4);
            content.Arrange(new Rect(new Point(x, y), size));
            return finalSize;
        }
    }

    internal static bool IsPinInput(DependencyObject? source)
    {
        for (; source != null; source = GetParent(source))
            if (source is DisplayPinButton)
                return true;
        return false;
    }

    private static DependencyObject? GetParent(DependencyObject source) => source is Visual
        ? VisualTreeHelper.GetParent(source) ?? LogicalTreeHelper.GetParent(source)
        : LogicalTreeHelper.GetParent(source);
}
