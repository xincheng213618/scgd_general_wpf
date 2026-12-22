using ColorVision.UI.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.UI
{
    public static class DisPlayManagerExtension
    {

        /// <summary>
        /// 注册视图控件到 DockViewManager。
        /// 控件只需是 UserControl，标题通过 title 参数传入。
        /// 双击控件时激活对应视图，单击只保留控件自身的选择和编辑行为。
        /// </summary>
 


        public static void ApplyChangedSelectedColor(this IDisPlayControl disPlayControl, Border border)
        {
            var userControl = disPlayControl as UserControl;
            if (userControl?.FindName("DisplayHeaderRow") is DisplayControlHeader)
                userControl.SetCurrentValue(Control.FocusVisualStyleProperty, null);

            var header = userControl?.FindName("DisplayHeaderToggle") as ToggleButton;
            disPlayControl.SelectChanged += (_, _) => UpdateSelection();
            if (border.ReadLocalValue(Border.BackgroundProperty) == DependencyProperty.UnsetValue)
                border.SetResourceReference(Border.BackgroundProperty, "CV.Surface.DeviceCard");
            UpdateSelection();
            if (userControl != null)
                RegisterSelectionInput(disPlayControl, userControl);

            void UpdateSelection()
            {
                if (header != null)
                    Selector.SetIsSelected(header, disPlayControl.IsSelected);

                if (disPlayControl.IsSelected)
                    border.SetResourceReference(Border.BorderBrushProperty, "CV.Border.WorkspaceSelection");
                else
                    border.BorderBrush = Brushes.Transparent;
            }
        }

        internal static void RegisterSelectionInput(IDisPlayControl disPlayControl, UserControl userControl)
        {
            userControl.Focusable = true;
            userControl.PreviewMouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left || !DisplayPinButton.IsPinInput(e.OriginalSource as DependencyObject))
                    DisPlayManager.GetInstance().SelectControl(disPlayControl);
            };
            userControl.MouseDown += (s, e) =>
            {
                userControl.Focus();
            };
        }

        public static void AddViewConfig(this UserControl userControl, UserControl viewControl, string title)
        {
            var manager = DockViewManager.GetInstance();
            if (userControl is IDisPlayControl display)
            {
                string key = DisPlayManager.GetControlKey(display);
                if (!string.IsNullOrWhiteSpace(key)) manager.SetViewIdentity(viewControl, key);
                manager.SetViewVisibility(viewControl, DisPlayManager.IsControlVisible(display));
            }
            if (!string.IsNullOrEmpty(title))
                manager.SetViewTitle(viewControl, title);
            manager.AddView(viewControl);

            userControl.MouseDoubleClick += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left)
                    return;

                if (DisplayPinButton.IsPinInput(e.OriginalSource as DependencyObject))
                    return;

                manager.ActiveView(viewControl);
                e.Handled = true;
            };
        }

        public static void AddViewConfig(this UserControl userControl, DockViewRegistration registration, string title)
        {
            var manager = DockViewManager.GetInstance();
            registration.Title = title;
            if (userControl is IDisPlayControl display)
            {
                registration.PersistenceKey = DisPlayManager.GetControlKey(display);
                registration.IsVisible = DisPlayManager.IsControlVisible(display);
                if (registration.Current is { } current && !string.IsNullOrWhiteSpace(registration.PersistenceKey))
                    manager.SetViewIdentity(current, registration.PersistenceKey);
            }
            manager.RegisterView(registration);
            userControl.MouseDoubleClick += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left || DisplayPinButton.IsPinInput(e.OriginalSource as DependencyObject)) return;
                manager.OpenView(registration);
                e.Handled = true;
            };
        }

    }
}
