using ColorVision.Engine.Messages;
using ColorVision.Themes.Controls;
using log4net;
using System;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Algorithm
{
    public partial class DisplayAlgorithmControl : UserControl
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(DisplayAlgorithmControl));
        private readonly IDisplayAlgorithm _algorithm;

        public DisplayAlgorithmControl(IDisplayAlgorithm algorithm)
        {
            _algorithm = algorithm ?? throw new ArgumentNullException(nameof(algorithm));
            InitializeComponent();
            ConfigurationContent.Content = new DisplayAlgorithmConfigurationBuilder().Build(algorithm.Configuration);
        }

        internal Button DetachCalculateButton()
        {
            CalculateButtonHost.Content = null;
            CalculateButtonHost.Visibility = Visibility.Collapsed;
            return CalculateButton;
        }

        internal static MsgRecord? Submit(IDisplayAlgorithm algorithm)
        {
            var config = algorithm.Configuration as SingleTemplateDisplayAlgorithmConfig;
            if (config?.MissingTemplate is { } missing) throw new InvalidOperationException(missing);
            var record = algorithm.Execute();
            if (record?.MsgRecordState is MsgRecordState.Sended or MsgRecordState.Success)
                config?.RememberSubmission();
            return record;
        }

        private void CalculateButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Submit(_algorithm) is { } record) ServicesHelper.SendCommand(CalculateButton, record);
            }
            catch (Exception ex)
            {
                log.Error($"Could not execute display algorithm {_algorithm.GetType().FullName}.", ex);
                MessageBox1.Show(
                    Window.GetWindow(this),
                    ex.Message,
                    "ColorVision");
            }
        }
    }
}
