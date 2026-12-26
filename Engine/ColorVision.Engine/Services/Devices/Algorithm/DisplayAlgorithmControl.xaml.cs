using ColorVision.Engine.Messages;
using ColorVision.Engine.Templates.Jsons.KB;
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

        internal static MsgRecord? Submit(IDisplayAlgorithm algorithm)
        {
            var config = algorithm.Configuration as SingleTemplateDisplayAlgorithmConfig;
            if (config?.MissingTemplate is { } missing) throw new InvalidOperationException(missing);
            var record = algorithm.Execute();
            if (record?.MsgRecordState is MsgRecordState.Sended or MsgRecordState.Success)
                config?.RememberSubmission();
            return record;
        }

        private async void CalculateButton_Click(object sender, RoutedEventArgs e)
        {
            var record = Calculate(_algorithm, CalculateButton);
            if (_algorithm is AlgorithmKB && record?.WorkerCompletion is { } completion
                && await completion == MsgRecordState.Fail && IsLoaded)
                MessageBox1.Show(Window.GetWindow(this), record.MsgReturn.Message, "ColorVision");
        }

        internal static MsgRecord? Calculate(IDisplayAlgorithm algorithm, Button button)
        {
            try
            {
                var record = Submit(algorithm);
                if (record != null) ServicesHelper.SendCommand(button, record);
                return record;
            }
            catch (Exception ex)
            {
                log.Error($"Could not execute display algorithm {algorithm.GetType().FullName}.", ex);
                MessageBox1.Show(Window.GetWindow(button), ex.Message, "ColorVision");
                return null;
            }
        }
    }
}
