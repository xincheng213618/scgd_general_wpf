using System;
using System.ComponentModel;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ThreeAxisControl
{
    public partial class MainWindow : Window
    {
        private readonly ControllerPanel xy;
        private readonly ControllerPanel z;
        private readonly AxisRow[] axes;
        private readonly DispatcherTimer pollTimer;
        private readonly Brush neutral;
        private readonly Brush connected;
        private readonly Brush attention;
        private readonly Brush busy;
        private bool stopping;
        private bool closing;
        private bool canClose;

        public MainWindow()
        {
            InitializeComponent();

            neutral = XyStatus.Foreground;
            connected = CreateBrush(89, 214, 167);
            attention = CreateBrush(255, 136, 142);
            busy = CreateBrush(121, 190, 255);

            xy = new ControllerPanel("PMC100-2", 2, XyConnect, XyStatus, XyPort, XyBaud);
            z = new ControllerPanel("MC06-004A", 1, ZConnect, ZStatus, ZLocalIp, ZControllerIp, ZUdp, ZChannel);
            axes = new[]
            {
                new AxisRow("X", xy, 0, XPosition, XStatus, XStep, XSpeed, XMinus, XPlus),
                new AxisRow("Y", xy, 1, YPosition, YStatus, YStep, YSpeed, YMinus, YPlus),
                new AxisRow("Z", z, 0, ZPosition, ZAxisStatus, ZStep, ZSpeed, ZMinus, ZPlus)
            };

            XyConnect.Click += async (_, __) => await ChangeConnectionAsync(xy);
            ZConnect.Click += async (_, __) => await ChangeConnectionAsync(z);
            XyPort.DropDownOpened += (_, __) => RefreshPorts();
            Simulation.Checked += (_, __) => UpdateControls();
            Simulation.Unchecked += (_, __) =>
            {
                RefreshPorts();
                UpdateControls();
            };
            Stop.Click += async (_, __) => await StopAsync();
            CopyLog.Click += (_, __) => CopyOperationLog();
            foreach (var axis in axes)
            {
                axis.Minus.Click += async (_, __) => await MoveAsync(axis, -1);
                axis.Plus.Click += async (_, __) => await MoveAsync(axis, 1);
            }

            pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            pollTimer.Tick += async (_, __) => await PollBothAsync();
            Loaded += (_, __) => pollTimer.Start();
            Closing += CloseControllers;
            Closed += (_, __) => pollTimer.Stop();

            Rect workArea = SystemParameters.WorkArea;
            MinWidth = Math.Min(MinWidth, workArea.Width);
            MinHeight = Math.Min(MinHeight, workArea.Height);
            Width = Math.Min(Width, workArea.Width);
            Height = Math.Min(Height, workArea.Height);
            UpdateControls();
        }

        private bool InSimulation => Simulation.IsChecked == true;

        protected override async void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Key != Key.Escape || !Stop.IsEnabled)
                return;

            e.Handled = true;
            if (!e.IsRepeat)
                await StopAsync();
        }

        private void RefreshPorts()
        {
            try
            {
                string selected = XyPort.Text;
                string[] ports = SerialPort.GetPortNames();
                Array.Sort(ports, StringComparer.OrdinalIgnoreCase);
                XyPort.ItemsSource = ports;
                XyPort.Text = string.IsNullOrWhiteSpace(selected) && ports.Length == 1 ? ports[0] : selected;
            }
            catch (Exception ex)
            {
                WriteLog($"读取串口列表失败 · {ex.Message}");
            }
        }

        private IMotionController CreateController(ControllerPanel panel)
        {
            if (InSimulation)
                return new SimulatedController(panel.AxisCount);

            if (panel == xy)
            {
                if (string.IsNullOrWhiteSpace(XyPort.Text))
                    throw new InvalidOperationException("请选择或输入串口号。");

                return new Pmc100Controller(XyPort.Text.Trim(), ReadNumber(XyBaud, "波特率", 1000000));
            }

            return new Mc06Controller(ZLocalIp.Text, ZControllerIp.Text, ReadNumber(ZUdp, "本机 UDP 端口", 65535),
                ReadNumber(ZChannel, "Z 轴通道", 8));
        }

        private async Task ChangeConnectionAsync(ControllerPanel panel)
        {
            bool disconnecting = panel.Session.IsConnected;
            string action = disconnecting ? "断开" : "连接";
            panel.Operation = action + "中…";
            panel.ConnectionError = null;
            panel.ReadError = null;
            panel.InvalidateStates();
            UpdateControls();
            try
            {
                if (disconnecting)
                    await panel.Session.DisconnectAsync();
                else
                    await panel.Session.ConnectAsync(CreateController(panel));

                WriteLog($"{panel.Name} · {action}成功{(InSimulation ? "（模拟）" : "")}");
            }
            catch (Exception ex)
            {
                panel.ConnectionError = disconnecting ? "停止未确认" : "连接失败";
                WriteLog($"{panel.Name} · {ex.Message}");
            }
            finally
            {
                panel.Operation = null;
                UpdateControls();
            }

            await PollAsync(panel);
        }

        private Task PollBothAsync() => Task.WhenAll(PollAsync(xy), PollAsync(z));

        private async Task PollAsync(ControllerPanel panel)
        {
            if (closing || stopping || panel.Polling || panel.Operation != null || !panel.Session.IsConnected)
                return;

            panel.Polling = true;
            int revision = panel.Revision;
            try
            {
                AxisState[] states = await panel.Session.ReadAxesAsync();
                if (states == null || panel.Revision != revision)
                    return;

                panel.States = states;
                if (panel.ReadError != null)
                    WriteLog($"{panel.Name} · 状态读取恢复");
                panel.ReadError = null;
            }
            catch (Exception ex)
            {
                if (panel.Revision != revision)
                    return;

                panel.States = null;
                if (panel.ReadError != ex.Message)
                    WriteLog($"{panel.Name} · 读取状态失败 · {ex.Message}");
                panel.ReadError = ex.Message;
            }
            finally
            {
                panel.Polling = false;
                if (!closing)
                    UpdateControls();
            }
        }

        private async Task MoveAsync(AxisRow axis, int direction)
        {
            int pulses;
            int? speed;
            try
            {
                pulses = direction * ReadNumber(axis.Step, $"{axis.Name} 轴步长");
                speed = axis.Controller == xy && string.IsNullOrWhiteSpace(axis.Speed.Text)
                    ? (int?)null
                    : ReadNumber(axis.Speed, $"{axis.Name} 轴速度", axis.Controller == z ? 2000000 : int.MaxValue);
            }
            catch (ArgumentException ex)
            {
                WriteLog(ex.Message);
                return;
            }

            var panel = axis.Controller;
            panel.Operation = "发送移动…";
            panel.InvalidateStates();
            UpdateControls();
            try
            {
                await panel.Session.MoveRelativeAsync(axis.Index, pulses, speed);
                string speedLabel = speed.HasValue ? $"速度 {speed.Value}" : "沿用当前速度";
                WriteLog($"{axis.Name} · 移动指令已发送 · {pulses:+#;-#} 脉冲 · {speedLabel}");
            }
            catch (Exception ex)
            {
                WriteLog($"{axis.Name} · {ex.Message}");
            }
            finally
            {
                panel.Operation = null;
                UpdateControls();
            }

            await PollAsync(panel);
        }

        private async Task StopAsync()
        {
            if (stopping || closing)
                return;

            stopping = true;
            xy.InvalidateStates();
            z.InvalidateStates();
            UpdateControls();
            try
            {
                await Task.WhenAll(StopControllerAsync(xy), StopControllerAsync(z));
            }
            finally
            {
                stopping = false;
                UpdateControls();
            }

            await PollBothAsync();
        }

        private async Task StopControllerAsync(ControllerPanel panel)
        {
            if (!panel.Session.IsConnected)
                return;
            try
            {
                await panel.Session.StopAsync();
                WriteLog($"{panel.Name} · 停止指令已确认");
            }
            catch (Exception ex)
            {
                WriteLog($"{panel.Name} · 停止未确认 · {ex.Message}");
            }
        }

        private async void CloseControllers(object sender, CancelEventArgs args)
        {
            if (canClose)
                return;

            args.Cancel = true;
            if (closing)
                return;

            closing = true;
            xy.InvalidateStates();
            z.InvalidateStates();
            pollTimer.Stop();
            UpdateControls();
            bool[] results = await Task.WhenAll(DisconnectOnCloseAsync(xy), DisconnectOnCloseAsync(z));
            if (results.All(success => success))
            {
                canClose = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
                return;
            }

            closing = false;
            pollTimer.Start();
            UpdateControls();
            MessageBox.Show(this, "停止命令未得到确认，请检查设备和操作记录。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private async Task<bool> DisconnectOnCloseAsync(ControllerPanel panel)
        {
            try
            {
                await panel.Session.DisconnectAsync();
                return true;
            }
            catch (Exception ex)
            {
                panel.ConnectionError = "停止未确认";
                WriteLog($"{panel.Name} · {ex.Message}");
                return false;
            }
        }

        private void UpdateControls()
        {
            bool anyConnected = xy.Session.IsConnected || z.Session.IsConnected;
            Simulation.IsEnabled = !anyConnected && !closing && xy.Operation == null && z.Operation == null;
            Stop.IsEnabled = anyConnected && !stopping && !closing;
            UpdateConnection(xy);
            UpdateConnection(z);
            foreach (var axis in axes)
                UpdateAxis(axis);
        }

        private void UpdateConnection(ControllerPanel panel)
        {
            bool isConnected = panel.Session.IsConnected;
            bool available = !closing && !stopping && panel.Operation == null;
            panel.Connect.IsEnabled = available;
            panel.Connect.Content = isConnected ? "断开" : "连接";
            foreach (var field in panel.Fields)
                field.IsEnabled = available && !isConnected && !InSimulation;

            panel.Status.Text = panel.Operation ?? (panel.ReadError != null ? "读取失败" : panel.ConnectionError)
                ?? (isConnected ? (InSimulation ? "模拟已连接" : "已连接") : "未连接");
            panel.Status.Foreground = panel.Operation != null ? busy : panel.ReadError != null || panel.ConnectionError != null
                ? attention : isConnected ? connected : neutral;
        }

        private void UpdateAxis(AxisRow axis)
        {
            var panel = axis.Controller;
            var state = panel.States?[axis.Index];
            axis.Position.Text = state?.Position?.ToString("N0", CultureInfo.InvariantCulture) ?? "—";
            axis.Status.Foreground = neutral;
            if (state == null)
            {
                axis.Status.Text = panel.ReadError != null ? "读取失败" : panel.Session.IsConnected ? "等待状态" : "未连接";
                axis.Minus.IsEnabled = false;
                axis.Plus.IsEnabled = false;
                return;
            }

            string text = state.Moving.HasValue ? (state.Moving.Value ? "移动中" : "已停止")
                : state.Position.HasValue ? "位置已读取" : "等待位置回复";
            if (state.PositiveLimit == true)
                text += " · 正限位";
            if (state.NegativeLimit == true)
                text += " · 负限位";
            if (state.Alarm == true)
                text += " · 报警";
            axis.Status.Text = text;
            if (state.Alarm == true || state.PositiveLimit == true || state.NegativeLimit == true)
                axis.Status.Foreground = attention;
            else if (state.Moving == true)
                axis.Status.Foreground = busy;

            bool ready = !closing && !stopping && panel.Operation == null && state.Moving != true && state.Alarm != true
                && panel.States.All(value => value.Position.HasValue);
            axis.Minus.IsEnabled = ready && state.NegativeLimit != true;
            axis.Plus.IsEnabled = ready && state.PositiveLimit != true;
        }

        private void WriteLog(string message)
        {
            if (Log.Items.Count >= 150)
                Log.Items.RemoveAt(0);

            string entry = $"{DateTime.Now:HH:mm:ss}   {message}";
            Log.Items.Add(entry);
            LogEmpty.Visibility = Visibility.Collapsed;
            CopyLog.Content = "复制记录";
            CopyLog.IsEnabled = true;
            Log.ScrollIntoView(entry);
        }

        private void CopyOperationLog()
        {
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, Log.Items.Cast<string>()));
                CopyLog.Content = "已复制";
            }
            catch (ExternalException)
            {
                WriteLog("剪贴板暂不可用，请重试复制。");
            }
        }

        private static int ReadNumber(TextBox field, string name, int maximum = int.MaxValue)
        {
            if (int.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                && value > 0 && value <= maximum)
                return value;

            field.Focus();
            field.SelectAll();
            throw new ArgumentException($"{name}请输入 1 至 {maximum} 的整数。");
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private sealed class ControllerPanel
        {
            public ControllerPanel(string name, int axisCount, Button connect, TextBlock status, params Control[] fields)
            {
                Name = name;
                AxisCount = axisCount;
                Session = new MotionSession(axisCount);
                Connect = connect;
                Status = status;
                Fields = fields;
            }

            public readonly string Name;
            public readonly int AxisCount;
            public readonly MotionSession Session;
            public readonly Button Connect;
            public readonly TextBlock Status;
            public readonly Control[] Fields;
            public AxisState[] States;
            public string Operation;
            public string ReadError;
            public string ConnectionError;
            public bool Polling;
            public int Revision;

            public void InvalidateStates()
            {
                States = null;
                Revision++;
            }
        }

        private sealed class AxisRow
        {
            public AxisRow(string name, ControllerPanel controller, int index, TextBlock position, TextBlock status,
                TextBox step, TextBox speed, Button minus, Button plus)
            {
                Name = name;
                Controller = controller;
                Index = index;
                Position = position;
                Status = status;
                Step = step;
                Speed = speed;
                Minus = minus;
                Plus = plus;
            }

            public readonly string Name;
            public readonly ControllerPanel Controller;
            public readonly int Index;
            public readonly TextBlock Position;
            public readonly TextBlock Status;
            public readonly TextBox Step;
            public readonly TextBox Speed;
            public readonly Button Minus;
            public readonly Button Plus;
        }
    }
}
