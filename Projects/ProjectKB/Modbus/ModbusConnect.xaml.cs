using LocalizedText = global::ProjectKB.DisplayText;
using ColorVision.Themes;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ProjectKB.Modbus
{


    /// <summary>
    /// AutoModbusConnect.xaml 的交互逻辑
    /// </summary>
    public partial class ModbusConnect : Window
    {
        private ModbusConfigurationDraft _draft = null!;

        public ModbusConnect()
        {
            InitializeComponent();
            this.ApplyCaption();
        }

        public void NumberValidationTextBox(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter || e.Key == Key.Back || e.Key == Key.Left || e.Key == Key.Right)
            {
                e.Handled = false;
                return;
            }
            if ((e.Key >= Key.D0 && e.Key <= Key.D9) || (e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9))
            {
                e.Handled = false;
            }
            else
            {
                e.Handled = true;
            }
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            ModbusTarget target = _draft.Apply(ModbusSetting.Instance, ModbusConfig);
            _ = ModbusControl.GetInstance().ConnectToAsync(target);
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

        public ModbusConfig ModbusConfig { get;set;}

        public ObservableCollection<ModbusConfig> ModbusConfigs { get; set; }

        private void Window_Initialized(object sender, EventArgs e)
        {
            _draft = new ModbusConfigurationDraft(ModbusSetting.Instance);
            ModbusConfigs = _draft.Profiles;
            ModbusConfig = ModbusConfigs[0];
            GridModbus.DataContext = ModbusConfig;
            ListViewMySql.ItemsSource = ModbusConfigs;
            ListViewMySql.SelectedIndex = 0;
        }

        private async void Button_Click_Test(object sender, RoutedEventArgs e)
        {
            ModbusTarget target = ModbusTarget.Capture(ModbusConfig);
            bool connected = await ModbusControl.TestConnectAsync(target);
            if (IsVisible)
            {
                string outcome = connected ? LocalizedText.Get("连接成功") : LocalizedText.Get("连接失败");
                MessageBox.Show(this, $"{outcome}{Environment.NewLine}{target.Host}:{target.Port} {LocalizedText.Get("寄存器地址")} {target.RegisterAddress}", "ColorVision");
            }
        }

        private void Button_Click_Test1(object sender, RoutedEventArgs e)
        {
            if (ListViewMySqlBorder.Visibility == Visibility.Visible)
            {
                ListViewMySqlBorder.Visibility = Visibility.Collapsed;
                Width -= 170;
            }
            else
            {
                ListViewMySqlBorder.Visibility = Visibility.Visible;
                Width += 170;
            }           
        }

        private void SCManipulationBoundaryFeedback(object sender, ManipulationBoundaryFeedbackEventArgs e)
        {

        }

        private void ListView1_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ListView listView && listView.SelectedIndex > -1)
            {
                ModbusConfig = ModbusConfigs[listView.SelectedIndex];
                GridModbus.DataContext = ModbusConfig;
            }
        }


        private void MenuItem_Click_Delete(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.Tag is ModbusConfig mySqlConfig)
            {
                ModbusConfigs.Remove(mySqlConfig);
            }
        }

        private void Button_Click_Copy(object sender, RoutedEventArgs e)
        {
            ModbusConfig copy = ModbusConfigurationDraft.Copy(ModbusConfig);
            copy.Name += "_1";
            ModbusConfigs.Add(copy);
        }

        private void Button_Click_New(object sender, RoutedEventArgs e)
        {
            ModbusConfig newCfg = new();
            newCfg.Name = "New Profile";
            ModbusConfigs.Add(newCfg);
        }
    }
}
