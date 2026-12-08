using ColorVision.UI;
using ColorVision.UI.PropertyEditor.Editor.List;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.Process;

internal sealed class StrayLightPoiNamesPropertiesEditor : IPropertyEditor
{
    public DockPanel GenProperties(PropertyInfo property, object obj)
    {
        var row = new DockPanel();
        row.Children.Add(PropertyEditorHelper.CreateLabel(property, PropertyEditorHelper.GetResourceManager(obj)));

        var editor = PropertyEditorHelper.CreateSmallTextBox(PropertyEditorHelper.CreateTwoWayBinding(obj, property));
        editor.ToolTip = StrayLightProcessConfig.PoiNamesDescription;
        editor.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
        DataObject.AddPastingHandler(editor, NormalizePastedLines);

        var editButton = new Button { Content = "编辑点位列表…", Margin = new Thickness(5, 0, 0, 0), MinWidth = 102 };
        editButton.Click += (_, _) =>
        {
            List<string> names = StrayLightProcessConfig.ParsePoiNames(property.GetValue(obj) as string).ToList();
            string? groupName = property.GetCustomAttribute<CategoryAttribute>()?.Category;
            var dialog = new ListEditorWindow(names, typeof(string))
            {
                Owner = Window.GetWindow(row),
                Title = $"{groupName} POI 点位名称"
            };

            if (dialog.ShowDialog() == true)
                property.SetValue(obj, string.Join(", ", StrayLightProcessConfig.ParsePoiNames(string.Join(",", names))));
        };

        row.Children.Add(editButton);
        row.Children.Add(editor);
        return row;
    }

    private static void NormalizePastedLines(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || (!text.Contains('\r') && !text.Contains('\n')))
            return;

        e.DataObject = new DataObject(DataFormats.UnicodeText, text.ReplaceLineEndings(", "));
        e.FormatToApply = DataFormats.UnicodeText;
    }
}
