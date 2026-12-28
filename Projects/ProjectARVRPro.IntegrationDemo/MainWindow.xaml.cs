using LocalizedText = global::ProjectARVRPro.IntegrationDemo.DisplayText;
using ProjectARVRPro;
using ProjectARVRPro.Process.W51;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ProjectARVRPro.IntegrationDemo
{
    public partial class MainWindow : Window
    {
        private ParsedProjectArvrResult _currentResult;
        private Connection _connection;

        private sealed class Connection
        {
            public TcpClient Client { get; set; }
            public NetworkStream Stream { get; set; }
            public JsonStreamMessageReader Reader { get; set; }
            public HashSet<string> ConfirmedMessages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public MainWindow()
        {
            InitializeComponent();
            SerialNumberTextBox.Text = "SN-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            ContractTextBox.Text = BuildContractSummary();
            FieldGuideTextBox.Text = OpticalParameterDescriptions.BuildGuideText();
            Loaded += delegate { LoadSample("project-arvr-result.json"); };
            Closed += delegate { Disconnect(); };
        }

        private async void ConnectInitButton_Click(object sender, RoutedEventArgs e)
        {
            await ConnectAsync("init");
        }

        private async void ConnectOnlyButton_Click(object sender, RoutedEventArgs e)
        {
            await ConnectAsync(null);
        }

        private async void ConnectRunAllButton_Click(object sender, RoutedEventArgs e)
        {
            await ConnectAsync("runall");
        }

        private async void SendCommandButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string eventName = GetSelectedCommandEventName();
                string requestParams = eventName == "GetProcessEnable" ? string.Empty : CommandParamsTextBox.Text.Trim();
                if ((eventName == "SwitchGroup" || eventName == "SetProcessEnable") && string.IsNullOrWhiteSpace(requestParams))
                {
                    MessageBox.Show(this, eventName + LocalizedText.Get(" 需要填写 Params。"), LocalizedText.Get("缺少参数"), MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                await SendEventAsync(_connection, eventName, requestParams);
            }
            catch (Exception ex)
            {
                AppendLog("Send command failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, LocalizedText.Get("发送失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void SwitchPgCompleteButton_Click(object sender, RoutedEventArgs e)
        {
            await SendEventAsync(_connection, "SwitchPGCompleted");
        }

        private async void AoiCompleteButton_Click(object sender, RoutedEventArgs e)
        {
            await SendEventAsync(_connection, "AOITestSwitchImageComplete");
        }

        private void DisconnectButton_Click(object sender, RoutedEventArgs e)
        {
            Disconnect();
            AppendLog("Disconnected.");
        }

        private void LoadSampleButton_Click(object sender, RoutedEventArgs e)
        {
            LoadSample("project-arvr-result.json");
        }

        private void OpenJsonButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*" };
            if (dialog.ShowDialog(this) == true)
                LoadJson(File.ReadAllText(dialog.FileName, System.Text.Encoding.UTF8));
        }

        private void SaveCsvButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentResult == null)
            {
                MessageBox.Show(this, LocalizedText.Get("请先加载或接收 ProjectARVRResult。"), LocalizedText.Get("无结果"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new SaveFileDialog { Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*", FileName = "ProjectARVRResult_items.csv" };
            if (dialog.ShowDialog(this) == true)
            {
                ResultParser.WriteCsv(dialog.FileName, _currentResult.Items);
                AppendLog("Saved CSV: " + dialog.FileName);
            }
        }

        private async Task ConnectAsync(string mode)
        {
            Disconnect();
            var connection = new Connection();
            _connection = connection;

            try
            {
                await OpenConnectionAsync(connection);
                if (connection != _connection)
                    return;

                ArvrResultCorrelation correlation = null;
                if (!string.IsNullOrEmpty(mode))
                {
                    string startEvent = mode == "runall" ? "RunAll" : "ProjectARVRInit";
                    string requestJson = await SendEventAsync(connection, startEvent);
                    if (connection != _connection)
                        return;
                    string requestId = ResultParser.GetString(ResultParser.DeserializeDictionary(requestJson), "MsgID");
                    correlation = new ArvrResultCorrelation(startEvent, requestId);
                }
                if (connection == _connection)
                    _ = ReceiveLoopAsync(connection, correlation);
            }
            catch (Exception ex)
            {
                if (connection != _connection)
                    return;

                Disconnect();
                AppendLog("Connect failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, LocalizedText.Get("连接失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async Task OpenConnectionAsync(Connection connection)
        {
            string host = HostTextBox.Text.Trim();
            int port = ParsePositiveInt(PortTextBox.Text, "Port");
            var client = new TcpClient();
            connection.Client = client;
            await client.ConnectAsync(host, port);
            if (connection != _connection)
                return;

            connection.Stream = client.GetStream();
            connection.Reader = new JsonStreamMessageReader(connection.Stream);
            AppendLog("Connected " + host + ":" + port.ToString(CultureInfo.InvariantCulture));
        }

        private async Task ReceiveLoopAsync(Connection connection, ArvrResultCorrelation correlation)
        {
            int maxMessages = GetMaxMessages();
            TimeSpan timeout = TimeSpan.FromSeconds(GetTimeoutSeconds());

            try
            {
                for (int messageIndex = 0; messageIndex < maxMessages && connection == _connection;)
                {
                    string json;
                    try
                    {
                        json = await connection.Reader.ReadMessageAsync(timeout);
                    }
                    catch (Exception ex) when ((ex is TimeoutException || ex is IOException || ex is ObjectDisposedException) && correlation?.UnconfirmedFinal != null)
                    {
                        break;
                    }
                    if (connection != _connection)
                        return;

                    if (json == null)
                    {
                        PostConnectionAction(connection, () => AppendLog("Connection closed by server."));
                        break;
                    }

                    PostConnectionAction(connection, () => AppendLog("Received: " + json));

                    Dictionary<string, object> root = ResultParser.DeserializeDictionary(json);
                    string eventName = ResultParser.GetString(root, "EventName");
                    string serialNumber = ResultParser.GetString(root, "SerialNumber");

                    if (eventName == "ProjectARVRResult")
                    {
                        ArvrFinalDisposition disposition = correlation?.ObserveFinal(serialNumber, json) ?? ArvrFinalDisposition.Accept;
                        if (disposition == ArvrFinalDisposition.Accept)
                        {
                            PostConnectionAction(connection, () => LoadReceivedJson(json));
                            return;
                        }
                        if (disposition == ArvrFinalDisposition.Ignore)
                        {
                            PostConnectionAction(connection, () => AppendLog("Ignored ProjectARVRResult for SN=" + serialNumber + "; confirmed SN=" + correlation.ConfirmedSerialNumber));
                            continue;
                        }
                        messageIndex++;
                        continue;
                    }

                    messageIndex++;
                    int pendingFinalCount = correlation?.PendingFinalCount ?? 0;
                    string pendingFinal = correlation?.ObserveResponse(eventName, ResultParser.GetString(root, "MsgID"), ResultParser.GetString(root, "Code"), serialNumber);
                    if (correlation?.StartRejected == true)
                    {
                        PostConnectionAction(connection, () => ShowStartRejection(json, root));
                        return;
                    }
                    if (pendingFinal != null)
                    {
                        PostConnectionAction(connection, () => LoadReceivedJson(pendingFinal));
                        return;
                    }
                    messageIndex -= pendingFinalCount - (correlation?.PendingFinalCount ?? 0);

                    if (eventName == "SwitchPG" && GetCheckBoxValue(AutoSwitchPgCheckBox))
                    {
                        await SendConfirmOnceAsync(connection, root, "SwitchPG", "SwitchPGCompleted");
                        continue;
                    }

                    if (eventName == "AoiSwitchPG" && GetCheckBoxValue(AutoAoiCheckBox))
                    {
                        await SendConfirmOnceAsync(connection, root, "AoiSwitchPG", "AOITestSwitchImageComplete");
                    }
                }

                string unconfirmedFinal = correlation?.UnconfirmedFinal;
                if (unconfirmedFinal != null)
                {
                    PostConnectionAction(connection, () =>
                    {
                        AppendLog("ARVR receive wait ended without a matching start response. Using the first final result.");
                        LoadReceivedJson(unconfirmedFinal);
                    });
                }
            }
            catch (TimeoutException ex)
            {
                PostConnectionAction(connection, () => AppendLog("Receive timeout: " + ex.Message));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException ex)
            {
                PostConnectionAction(connection, () => AppendLog("Receive stopped: " + ex.Message));
            }
            catch (Exception ex)
            {
                PostConnectionAction(connection, () => AppendLog("Receive failed: " + ex.Message));
            }
        }

        private void PostConnectionAction(Connection connection, Action action)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (connection == _connection)
                    action();
            }));
        }

        private async Task SendConfirmOnceAsync(Connection connection, Dictionary<string, object> root, string sourceEventName, string replyEventName)
        {
            string serialNumber = ResultParser.GetString(root, "SerialNumber");
            if (string.IsNullOrWhiteSpace(serialNumber))
                serialNumber = GetSerialNumber();

            string json = await ArvrClient.SendConfirmOnceAsync(connection.Stream, connection.ConfirmedMessages, root, sourceEventName, replyEventName, serialNumber);
            if (!string.IsNullOrEmpty(json))
                PostConnectionAction(connection, () => AppendLog("Sent: " + json));
            else
                PostConnectionAction(connection, () => AppendLog("Skipped duplicate " + sourceEventName + " confirmation."));
        }

        private async Task<string> SendEventAsync(Connection connection, string eventName, string requestParams = "")
        {
            if (connection?.Stream == null)
            {
                AppendLog("Cannot send " + eventName + ": not connected.");
                return null;
            }

            try
            {
                string json = await ArvrClient.SendRequestAsync(connection.Stream, eventName, GetSerialNumber(), requestParams);
                if (connection == _connection)
                    AppendLog("Sent: " + json);
                return json;
            }
            catch (Exception) when (connection != _connection)
            {
                return null;
            }
        }

        private string GetSelectedCommandEventName()
        {
            var selectedItem = CommandEventNameComboBox.SelectedItem as ComboBoxItem;
            string eventName = selectedItem == null ? string.Empty : Convert.ToString(selectedItem.Content, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(eventName))
                throw new InvalidOperationException("请选择同步命令。");
            return eventName;
        }

        private void Disconnect()
        {
            Connection connection = _connection;
            _connection = null;
            try
            {
                connection?.Client?.Close();
            }
            catch
            {
            }
        }

        private void LoadSample(string fileName)
        {
            string filePath = FindSamplePath(fileName);
            if (string.IsNullOrEmpty(filePath))
            {
                AppendLog("Sample not found: " + fileName);
                return;
            }

            LoadJson(File.ReadAllText(filePath, System.Text.Encoding.UTF8));
            AppendLog("Loaded sample: " + fileName);
        }

        private static string FindSamplePath(string fileName)
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, "Samples", fileName),
                Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "Samples", fileName)),
                Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "..", "Samples", fileName))
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private void LoadJson(string json)
        {
            try
            {
                ShowParsedResult(ResultParser.Parse(json));
            }
            catch (Exception ex)
            {
                AppendLog("Parse failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, LocalizedText.Get("解析失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void LoadReceivedJson(string json)
        {
            try
            {
                ParsedProjectArvrResult parsed = ResultParser.ParseJson(json, GetOutputDirectory());
                ShowParsedResult(parsed);
                AppendLog("Saved JSON: " + parsed.SavedJsonPath);
                AppendLog("Saved CSV : " + parsed.SavedCsvPath);
            }
            catch (Exception ex)
            {
                AppendLog("Parse/export failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, LocalizedText.Get("解析或导出失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ShowStartRejection(string json, Dictionary<string, object> response)
        {
            Disconnect();
            _currentResult = null;
            RawJsonTextBox.Text = json;
            ItemsGrid.ItemsSource = null;
            UpdateW51(null);
            string status = LocalizedText.Get("ARVR 启动被拒绝");
            string code = ResultParser.GetString(response, "Code");
            string message = ResultParser.GetString(response, "Msg");
            SummaryTextBlock.Text = status + "\r\nCode: " + code + "\r\nMsg: " + message;
            AppendLog(status + " (Code=" + code + "): " + message);
        }

        private void ShowParsedResult(ParsedProjectArvrResult parsed)
        {
            _currentResult = parsed;
            RawJsonTextBox.Text = parsed.RawJson;
            ItemsGrid.ItemsSource = null;
            ItemsGrid.ItemsSource = parsed.Items;
            SummaryTextBlock.Text = string.Format(CultureInfo.InvariantCulture,
                "EventName: {0}\r\nSN: {1}\r\nCode: {2}\r\nMsg: {3}\r\nTotalResult: {4}\r\nTotalResultString: {5}\r\nItems: {6}",
                parsed.EventName,
                parsed.SerialNumber,
                parsed.Code.HasValue ? parsed.Code.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
                parsed.Msg,
                parsed.TotalResult.HasValue ? parsed.TotalResult.Value.ToString() : string.Empty,
                parsed.TotalResultString,
                parsed.Items.Count);
            UpdateW51(parsed.W51TestResult);
        }

        private void UpdateW51(W51TestResult w51)
        {
            W51HorizontalTextBox.Text = FormatItem(w51 == null ? null : w51.HorizontalFieldOfViewAngle);
            W51VerticalTextBox.Text = FormatItem(w51 == null ? null : w51.VerticalFieldOfViewAngle);
            W51DiagonalTextBox.Text = FormatItem(w51 == null ? null : w51.DiagonalFieldOfViewAngle);
        }

        private void AppendLog(string message)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(new Action(() => AppendLog(message)));
                return;
            }

            LogTextBox.AppendText("[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + message + Environment.NewLine);
            LogTextBox.ScrollToEnd();
        }

        private static string FormatItem(ObjectiveTestItem item)
        {
            if (item == null)
                return "未包含";

            string result = item.TestResult ? "PASS" : "FAIL";
            return string.Format(CultureInfo.InvariantCulture, "{0} {1}  [{2}, {3}]  {4}", item.Value, item.Unit, item.LowLimit, item.UpLimit, result);
        }

        private int GetTimeoutSeconds()
        {
            return ParsePositiveInt(TimeoutTextBox.Text, "超时秒数");
        }

        private int GetMaxMessages()
        {
            return ParsePositiveInt(MaxMessagesTextBox.Text, "消息上限");
        }

        private string GetOutputDirectory()
        {
            string outputDirectory = OutputDirectoryTextBox.Text.Trim();
            return string.IsNullOrWhiteSpace(outputDirectory) ? "output" : outputDirectory;
        }

        private string GetSerialNumber()
        {
            return Dispatcher.CheckAccess() ? SerialNumberTextBox.Text.Trim() : (string)Dispatcher.Invoke(new Func<string>(GetSerialNumber));
        }

        private bool GetCheckBoxValue(System.Windows.Controls.CheckBox checkBox)
        {
            return Dispatcher.CheckAccess() ? checkBox.IsChecked == true : (bool)Dispatcher.Invoke(new Func<bool>(() => GetCheckBoxValue(checkBox)));
        }

        private static int ParsePositiveInt(string value, string name)
        {
            int number;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) || number <= 0)
                throw new ArgumentException(name + "必须是大于 0 的整数。");
            return number;
        }

        private static string BuildContractSummary()
        {
            return "// Contracts/Process/W255/W255TestResult.cs\r\n" +
                   "var data = ResultParser.Parse(json).Data;\r\n" +
                   "double? averageNit = data?.W255TestResult?.AverageLuminance?.Value;\r\n" +
                   "double? maximumNit = data?.W255TestResult?.MaximumLuminance?.Value;\r\n" +
                   "double? minimumNit = data?.W255TestResult?.MinimumLuminance?.Value;\r\n\r\n" +
                   "// Contracts/Process/Ghost/TrailingWidthTestResult.cs\r\n" +
                   "double? Px(ObjectiveTestItem item) => item?.MeasurementUnavailable == false ? (double?)item.Value : null;\r\n" +
                   "if (data?.TrailingWidthTestResults?.TryGetValue(\"TrailingWidth\", out var width) == true && width != null)\r\n" +
                   "{\r\n" +
                   "    double? maxPx = Px(width.MaxTrailingWidth);\r\n" +
                   "    foreach (var p in width.Points)\r\n" +
                   "        Console.WriteLine($\"POI{p.Point}  上 {Px(p.Top)}  下 {Px(p.Bottom)}  左 {Px(p.Left)}  右 {Px(p.Right)} px\");\r\n" +
                   "}\r\n\r\n" +
                   "public class ObjectiveTestResult : ViewModelBase\r\n" +
                   "{\r\n" +
                   "    public W51TestResult W51TestResult { get; set; }\r\n" +
                   "    public W255TestResult W255TestResult { get; set; }\r\n" +
                   "    public BlackTestResult BlackTestResult { get; set; }\r\n" +
                   "    public Dictionary<string, BlackTestResult> BlackTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, LineGhostTestResult> LineGhostTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, TrailingWidthTestResult> TrailingWidthTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, DemuraTestResult> DemuraTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, RingGhostTestResult> RingGhostTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, DragGhostTestResult> DragGhostTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, ObjectiveTestItem> StrayLightTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, FieldOfViewTestResult> FieldOfViewTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, LuminanceChromaticityTestResult> LuminanceChromaticityTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, LuminanceChromaticityYWTestResult> LuminanceChromaticityYWTestResults { get; set; }\r\n" +
                   "    public ChessboardTestResult ChessboardTestResult { get; set; }\r\n" +
                   "    public Dictionary<string, ChessboardTestResult> ChessboardTestResults { get; set; }\r\n" +
                   "    public MTFHVTestResult MTFHVTestResult { get; set; }\r\n" +
                   "    public List<MTFHV048TestResult> MTFHV048TestResults { get; set; }\r\n" +
                   "    public Dictionary<string, MTFHV0478_5TestResult> MTFHV0478_5TestResults { get; set; }\r\n" +
                   "    public List<MTFHV058TestResult> MTFHV058TestResults { get; set; }\r\n" +
                   "    public Dictionary<string, MTFHV058TestResult> DynamicMTFHV058TestResults { get; set; }\r\n" +
                   "    public Dictionary<string, MTFH07TestResult> MTFH07TestResults { get; set; }\r\n" +
                   "    public Dictionary<string, MTFV07TestResult> MTFV07TestResults { get; set; }\r\n" +
                   "    public DistortionTestResult DistortionTestResult { get; set; }\r\n" +
                   "    public Dictionary<string, DistortionTestResult> DistortionTestResults { get; set; }\r\n" +
                   "    public OpticCenterTestResult OpticCenterTestResult { get; set; }\r\n" +
                   "    public Dictionary<string, OpticCenterTestResult> OpticCenterTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, ObservableCollection<ObjectiveTestItem>> DynamicTestResults { get; set; }\r\n" +
                   "    public Dictionary<string, ObservableCollection<PoixyuvData>> DynamicPoixyuvDatas { get; set; }\r\n" +
                   "    public Dictionary<string, ScreenDefectsData> DynamicScreenDefectResults { get; set; }\r\n" +
                   "    public Dictionary<string, RgbCrossViewResult> DynamicRgbCrossResults { get; set; }\r\n" +
                   "    public string Msg { get; set; }\r\n" +
                   "    public bool TotalResult { get; set; }\r\n" +
                   "    public string TotalResultString { get; }\r\n" +
                   "}";
        }
    }
}
