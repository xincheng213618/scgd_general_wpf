using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ThreeAxisControl
{
    internal sealed class Mc06Controller : IMotionController
    {
        private const int PositiveLimitMask = 0x0004 | 0x0020;
        private const int NegativeLimitMask = 0x0008 | 0x0040;
        private const int AlarmMask = 0x0001 | 0x0002 | 0x0010 | 0x0080 | 0x0100;
        private const int EnabledMask = 0x0200;
        private const int MovingMask = 0x0400 | 0x1000;
        private const int MaxPulsesPerSecond = 2000000;
        private const double RampMilliseconds = 250;
        private const ushort ConnectRetries = 5;

        private readonly IPAddress localIp;
        private readonly IPAddress controllerIp;
        private readonly ushort localPort;
        private readonly short channel;
        private readonly int channelMask;
        private bool connected;

        public Mc06Controller(string localIp, string controllerIp, int port, int channel)
        {
            this.localIp = ParseIpv4(localIp, "电脑 IP");
            this.controllerIp = ParseIpv4(controllerIp, "控制器 IP");
            if (this.localIp.Equals(this.controllerIp))
                throw new ArgumentException("Z 轴电脑 IP 和控制器 IP 必须不同。");
            if (port < 1 || port > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(port), "电脑 UDP 端口必须在 1 至 65535 之间。");
            if (channel < 1 || channel > 8)
                throw new ArgumentOutOfRangeException(nameof(channel), "Z 轴控制卡通道必须在 1 至 8 之间。");

            localPort = (ushort)port;
            this.channel = (short)channel;
            channelMask = 1 << (channel - 1);
        }

        public void Connect()
        {
            if (connected)
                return;
            if (!Environment.Is64BitProcess)
                throw new InvalidOperationException("Z 轴控制卡需要 64 位程序和 64 位 GAS.dll。");

            string sdkPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Native.DllName);
            if (!File.Exists(sdkPath))
                throw new FileNotFoundException("请将 Z 轴厂商提供的 64 位 GAS.dll 放在程序同一目录。", sdkPath);

            bool hasAddress = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Any(address => localIp.Equals(address.Address));
            if (!hasAddress)
                throw new InvalidOperationException($"电脑当前启用的网卡未配置 Z 轴电脑 IP {localIp}。");

            try
            {
                Check(Native.GA_SetPCEthernetPort(localPort), "设置电脑 UDP 端口");
                // The single-card SDK sends to controller UDP port 60000. ID 0 selects by IP.
                int result = Native.GA_OpenByIP(localIp.ToString(), controllerIp.ToString(), 0, ConnectRetries);
                if (result != 0)
                {
                    Native.GA_Close();
                    Check(result, "连接控制卡");
                }

                connected = true;
                ReadAxis(0);
            }
            catch (BadImageFormatException ex)
            {
                Dispose();
                throw new InvalidOperationException("Z 轴 GAS.dll 加载失败，请检查是否为厂商提供的 64 位版本。", ex);
            }
            catch (DllNotFoundException ex)
            {
                Dispose();
                throw new InvalidOperationException("Z 轴 GAS.dll 或其运行依赖加载失败。", ex);
            }
            catch (EntryPointNotFoundException ex)
            {
                Dispose();
                throw new InvalidOperationException("Z 轴 GAS.dll 缺少控制接口，请检查厂商 SDK 版本。", ex);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public AxisState ReadAxis(int axis)
        {
            EnsureAxis(axis);
            int status = ReadStatus();
            return new AxisState(ReadPosition(), (status & MovingMask) != 0,
                (status & PositiveLimitMask) != 0, (status & NegativeLimitMask) != 0,
                (status & AlarmMask) != 0);
        }

        public void MoveRelative(int axis, int pulses, int? speed)
        {
            EnsureAxis(axis);
            if (pulses == 0)
                throw new ArgumentOutOfRangeException(nameof(pulses));
            if (!speed.HasValue || speed < 1 || speed > MaxPulsesPerSecond)
                throw new ArgumentOutOfRangeException(nameof(speed), "Z 轴速度必须在 1 至 2000000 脉冲/秒之间。");

            int status = ReadStatus();
            if ((status & AlarmMask) != 0)
                throw new InvalidOperationException("Z 轴存在报警或停止信号，请先检查控制器。");
            if ((status & MovingMask) != 0)
                throw new InvalidOperationException("Z 轴正在运动。");
            int limitMask = pulses > 0 ? PositiveLimitMask : NegativeLimitMask;
            if ((status & limitMask) != 0)
                throw new InvalidOperationException("Z 轴在移动方向上的限位已触发。");

            int position = ReadPosition();
            int target = checked(position + pulses);
            if ((status & EnabledMask) == 0)
                Check(Native.GA_AxisOn(channel), "使能");

            // GAS takes pulses/ms and pulses/ms². Start from zero and use a 250 ms ramp.
            double velocity = speed.Value / 1000.0;
            double acceleration = velocity / RampMilliseconds;
            Check(Native.GA_PrfTrap(channel), "选择点位模式");
            Check(Native.GA_SetTrapPrmSingle(channel, acceleration, acceleration, 0, 0), "设置加减速");
            Check(Native.GA_SetVel(channel, velocity), "设置速度");
            Check(Native.GA_SetPos(channel, target), "设置目标位置");

            int result = Native.GA_Update(channelMask);
            if (result != 0)
            {
                // A lost acknowledgement can leave the drive moving. Try to stop the same channel.
                int stopResult = Native.GA_Stop(channelMask, channelMask);
                if (stopResult != 0)
                    throw new IOException($"Z 轴移动未确认（{result}），停止也未确认（{stopResult}）。");
                Check(result, "启动移动");
            }
        }

        public void StopAll()
        {
            if (connected)
                Check(Native.GA_Stop(channelMask, channelMask), "停止");
        }

        public void Dispose()
        {
            if (!connected)
                return;

            connected = false;
            Check(Native.GA_Close(), "关闭连接");
        }

        private void EnsureAxis(int axis)
        {
            if (axis != 0)
                throw new ArgumentOutOfRangeException(nameof(axis));
            if (!connected)
                throw new InvalidOperationException("Z 轴控制器尚未连接。");
        }

        private int ReadStatus()
        {
            Check(Native.GA_GetSts(channel, out int status, 1, out _), "读取状态");
            return status;
        }

        private int ReadPosition()
        {
            Check(Native.GA_GetPrfPos(channel, out double position, 1, out _), "读取规划位置");
            double rounded = Math.Round(position, MidpointRounding.AwayFromZero);
            if (double.IsNaN(rounded) || rounded < int.MinValue || rounded > int.MaxValue)
                throw new IOException("Z 轴返回的规划位置超出可读脉冲范围。");
            return (int)rounded;
        }

        private static IPAddress ParseIpv4(string text, string field)
        {
            if (!IPAddress.TryParse(text?.Trim(), out IPAddress ip) ||
                ip.AddressFamily != AddressFamily.InterNetwork || ip.GetAddressBytes()[0] == 0 ||
                ip.GetAddressBytes()[0] >= 224)
                throw new ArgumentException($"请输入有效的 Z 轴{field}（IPv4）。");
            return ip;
        }

        private static void Check(int code, string operation)
        {
            if (code == 0)
                return;

            string detail;
            switch (code)
            {
                case -1: detail = "发送失败"; break;
                case -6: detail = "打开失败"; break;
                case -7: detail = "控制卡无响应"; break;
                case 1: detail = "控制卡拒绝执行"; break;
                case 2: detail = "当前控制卡授权不支持"; break;
                case 7: detail = "控制卡拒绝参数"; break;
                default: detail = "控制卡报错"; break;
            }

            throw new IOException($"Z 轴{operation}失败，{detail}（GAS 返回 {code}）。");
        }

        private static class Native
        {
            internal const string DllName = "GAS.dll";
            private const DllImportSearchPath SearchPaths = DllImportSearchPath.AssemblyDirectory;

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_SetPCEthernetPort(ushort port);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Ansi)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_OpenByIP(string localIp, string controllerIp, uint id, ushort retries);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_Close();

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_GetSts(short channel, out int status, short count, out uint clock);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_GetPrfPos(short channel, out double position, short count, out uint clock);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_AxisOn(short channel);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_PrfTrap(short channel);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_SetTrapPrmSingle(short channel, double acceleration, double deceleration,
                double startVelocity, short smoothingTime);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_SetVel(short channel, double velocity);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_SetPos(short channel, long position);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_Update(int mask);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(SearchPaths)]
            internal static extern int GA_Stop(int mask, int option);
        }
    }
}
