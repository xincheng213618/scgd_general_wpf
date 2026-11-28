#pragma warning disable CS4014
using log4net;
using ProjectKB.Modbus;
using System.Windows;

namespace ProjectKB
{
    /// <summary>
    /// TestWindow.xaml 的交互逻辑
    /// </summary>
    public partial class TestWindow : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(TestWindow));

        public TestWindow()
        {
            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            ModbusControl.TestConnect(ModbusControl.Config);
        }

        private void Button1_Click(object sender, RoutedEventArgs e)
        {
            ModbusControl.GetInstance().SetRegisterValue(1);
        }

        private void Test_Mesh_Click(object sender, RoutedEventArgs e)
        {
            IntPtr a = MesDll.Testdll();
            var result = MesDll.PtrToString(a);
            MessageBox.Show(result);
        }

        private void Test_Mesh_Upload_Click(object sender, RoutedEventArgs e)
        {
            if (ReadMesSummary() is not Summary summary) return;
            log.Info($"CheckWIP Stage{summary.Stage},SN:{ProjectKBConfig.Instance.SN}");
            IntPtr a = MesDll.CheckWIP(summary.Stage, ProjectKBConfig.Instance.SN);
      
            var result = MesDll.PtrToString(a);
            log.Info(result);
            MessageBox.Show(result);
        }

        private void Test_CheckCollect_test_Click(object sender, RoutedEventArgs e)
        {
            if (ReadMesSummary() is not Summary summary) return;
            log.Info($"CheckWIP Stage{summary.Stage},SN:{ProjectKBConfig.Instance.SN}");
            IntPtr a = MesDll.Collect_test(summary.Stage, ProjectKBConfig.Instance.SN, "N", summary.MachineNO, summary.LineNO, "NG", "NG", "NG");

            var result = MesDll.PtrToString(a);
            log.Info(result);
            MessageBox.Show(result);
        }

        private Summary? ReadMesSummary()
        {
            SummaryManager manager = SummaryManager.GetInstance();
            if (manager.LoadError is not string error) return manager.Summary;
            MessageBox.Show(this, error, DisplayText.Get("键盘生产信息配置"), MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
    }
}
