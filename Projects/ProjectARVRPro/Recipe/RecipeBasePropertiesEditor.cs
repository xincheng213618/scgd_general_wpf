using LocalizedText = global::ProjectARVRPro.DisplayText;
#pragma warning disable CS8603
using ColorVision.UI;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ProjectARVRPro.Recipe
{
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class ExclusiveRecipeLowerLimitAttribute : Attribute { }

    public class RecipeBasePropertiesEditor : IPropertyEditor
    {
        static RecipeBasePropertiesEditor()
        {
            PropertyEditorHelper.RegisterEditor<RecipeBasePropertiesEditor>(typeof(RecipeBase));
        }

        public DockPanel GenProperties(PropertyInfo property, object obj)
        {
            if (property.GetValue(obj) is not RecipeBase recipeBase) return null;

            bool exclusiveLower = obj.GetType().IsDefined(typeof(ExclusiveRecipeLowerLimitAttribute), inherit: true);
            var rm = PropertyEditorHelper.GetResourceManager(obj);
            var row = new DockPanel();
            var label = PropertyEditorHelper.CreateLabel(property, rm);
            label.MinWidth = 0;
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 10, 0);

            var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(grid, Dock.Bottom);
            row.Children.Add(grid);
            row.Children.Add(label);
            // 窄面板中把数值放在名称下方，避免色坐标等名称仅末尾不同的字段被截断。
            row.SizeChanged += (_, e) =>
            {
                if (!e.WidthChanged) return;
                bool stacked = e.NewSize.Width < 560;
                DockPanel.SetDock(grid, stacked ? Dock.Bottom : Dock.Right);
                grid.Width = stacked ? double.NaN : Math.Clamp(e.NewSize.Width - 260, 340, 420);
                grid.Margin = stacked ? new Thickness(0, 4, 0, 4) : default;
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(60) });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(60) });

            var labelStyle = new Style(typeof(TextBlock))
            {
                Setters =
                {
                    new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center),
                    new Setter(TextBlock.MarginProperty, new Thickness(3, 0, 3, 0)),
                    new Setter(TextBlock.ForegroundProperty, SystemColors.GrayTextBrush),
                    new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold),
                }
            };

            TextBlock CreateHintLabel(string text, string tooltip)
            {
                return new TextBlock() { Text = text, ToolTip = LocalizedText.Get(tooltip), Style = labelStyle };
            }

            Binding bindingMin = PropertyEditorHelper.CreateTwoWayBinding(recipeBase, "Min");
            bindingMin.UpdateSourceTrigger = UpdateSourceTrigger.Default;
            bindingMin.StringFormat = "0.0################";
            var textboxMin = PropertyEditorHelper.CreateSmallTextBox(bindingMin);
            textboxMin.ToolTip = LocalizedText.Get(exclusiveLower ? "结果必须大于下限，等于下限不通过" : "下限：结果需大于或等于此值");
            textboxMin.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            Grid.SetColumn(textboxMin, 0);
            grid.Children.Add(textboxMin);

            var labelRange = new TextBlock
            {
                Text = exclusiveLower ? "< x ≤" : "≤ x ≤",
                ToolTip = LocalizedText.Get(exclusiveLower ? "x 表示最终判定值，上限填 0 表示不限" : "x 表示应用 K/B 修正后的判定值"),
                Style = labelStyle
            };
            Grid.SetColumn(labelRange, 1);
            grid.Children.Add(labelRange);

            Binding bindingMax = PropertyEditorHelper.CreateTwoWayBinding(recipeBase, "Max");
            bindingMax.UpdateSourceTrigger = UpdateSourceTrigger.Default;
            bindingMax.StringFormat = "0.0################";
            var textboxMax = PropertyEditorHelper.CreateSmallTextBox(bindingMax);
            textboxMax.ToolTip = LocalizedText.Get("上限：结果需小于或等于此值");
            textboxMax.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            Grid.SetColumn(textboxMax, 2);
            grid.Children.Add(textboxMax);

            var labelFix = CreateHintLabel("K", "修正系数 K：修正后 = 原值 * K + B");
            Grid.SetColumn(labelFix, 4);
            grid.Children.Add(labelFix);

            Binding bindingFix = PropertyEditorHelper.CreateTwoWayBinding(recipeBase, "Fix");
            bindingFix.UpdateSourceTrigger = UpdateSourceTrigger.Default;
            bindingFix.StringFormat = "0.0################";
            var textboxFix = PropertyEditorHelper.CreateSmallTextBox(bindingFix);
            textboxFix.ToolTip = LocalizedText.Get("修正系数 K：修正后 = 原值 * K + B");
            textboxFix.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            Grid.SetColumn(textboxFix, 5);
            grid.Children.Add(textboxFix);

            var labelB = CreateHintLabel("B", "修正偏移 B：修正后 = 原值 * K + B");
            Grid.SetColumn(labelB, 6);
            grid.Children.Add(labelB);

            Binding bindingB = PropertyEditorHelper.CreateTwoWayBinding(recipeBase, "B");
            bindingB.UpdateSourceTrigger = UpdateSourceTrigger.Default;
            bindingB.StringFormat = "0.0################";
            var textboxB = PropertyEditorHelper.CreateSmallTextBox(bindingB);
            textboxB.ToolTip = LocalizedText.Get("修正偏移 B：修正后 = 原值 * K + B");
            textboxB.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            Grid.SetColumn(textboxB, 7);
            grid.Children.Add(textboxB);

            return row;
        }
    }
}
