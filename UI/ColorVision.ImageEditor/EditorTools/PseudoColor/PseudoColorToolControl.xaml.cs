using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.PseudoColor
{
    public partial class PseudoColorToolControl : UserControl
    {
        public PseudoColorToolControl()
        {
            InitializeComponent();
        }

        private void EffectToggle_Checked(object sender, RoutedEventArgs e)
        {
            // The range slider and text fields are deferred resources local to this control.
            ToolPanel.Children.Add((Grid)Resources["RangeEditor"]);
            EffectToggle.Checked -= EffectToggle_Checked;
        }
    }
}
