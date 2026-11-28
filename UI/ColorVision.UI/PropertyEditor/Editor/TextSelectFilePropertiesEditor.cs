using ColorVision.Common.Utilities;
using ColorVision.Themes.Controls;
using ColorVision.UI;
using ColorVision.UI.PropertyEditor.Editor.List;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace System.ComponentModel
{
    public class TextSelectFilePropertiesEditor : IPropertyEditor
    {
        public DockPanel GenProperties(PropertyInfo property, object obj)
        {
            string historyKey = (obj as ListEditorWindow.ListItemViewModel)?.FilePickerHistoryKey ?? $"PropertyGrid:{obj.GetType().FullName}";
            var rm = PropertyEditorHelper.GetResourceManager(obj);
            var dockPanel = new DockPanel();
            var textBlock = PropertyEditorHelper.CreateLabel(property, rm);
            dockPanel.Children.Add(textBlock);

            var textbox = new FilePathTextBox { Margin = new Thickness(5, 0, 0, 0), Style = PropertyEditorHelper.TextBoxSmallStyle };
            textbox.SetBinding(TextBox.TextProperty, PropertyEditorHelper.CreateTwoWayBinding(obj, property));

            var selectBtn = new Button { Content = "...", Margin = new Thickness(5, 0, 0, 0) };
            selectBtn.Click += (_, __) =>
            {
                var path = property.GetValue(obj) as string;
                if (BrowseFile(Window.GetWindow(dockPanel), path, historyKey) is string selectedPath)
                {
                    property.SetValue(obj, selectedPath);
                    textbox.SetCurrentValue(TextBox.TextProperty, selectedPath);
                }
            };

            var openFolderBtn = new Button { Content = "🗁", Margin = new Thickness(5, 0, 0, 0), ToolTip = ColorVision.UI.Properties.Resources.OpenContainingFolder };
            openFolderBtn.Click += (_, __) =>
            {
                var path = property.GetValue(obj) as string;
                if (string.IsNullOrWhiteSpace(path)) return;

                if (File.Exists(path))
                {
                    PlatformHelper.OpenFolderAndSelectFile(path);
                    return;
                }

                var folder = PathSelectionHelper.GetExistingDirectory(path);
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    PlatformHelper.OpenFolder(folder);
                }
            };

            DockPanel.SetDock(selectBtn, Dock.Right);
            DockPanel.SetDock(openFolderBtn, Dock.Right);
            dockPanel.Children.Add(openFolderBtn);
            dockPanel.Children.Add(selectBtn);
            dockPanel.Children.Add(textbox);
            return dockPanel;
        }

        protected virtual string? BrowseFile(Window? owner, string? currentPath, string historyKey) =>
            OpenFilePicker.ShowDialog(new Microsoft.Win32.OpenFileDialog(), owner, currentPath, historyKey);
    }
}
