using ColorVision.SocketProtocol;
using log4net;
using ProjectARVRPro.PluginConfig;
using System.Net.Sockets;

namespace ProjectARVRPro.Services
{
    public class SwitchGroupSocket : ISocketJsonHandler
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SwitchGroupSocket));
        public string EventName => "SwitchGroup";

        public SocketResponse Handle(NetworkStream stream, SocketRequest request)
        {
            try
            {
                string groupName = request.Params;
                if (string.IsNullOrWhiteSpace(groupName))
                {
                    return new SocketResponse { MsgID = request.MsgID, EventName = EventName, Code = -1, Msg = "GroupName is empty" };
                }

                return GetProcessEnableSocket.RunOnUiThread(() =>
                {
                    var processManager = Process.ProcessManager.GetInstance();
                    for (int index = 0; index < processManager.ProcessGroups.Count; index++)
                    {
                        if (!string.Equals(processManager.ProcessGroups[index].Name, groupName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (ProjectWindowInstance.WindowInstance?.IsTestConfigurationBusy == true)
                            return new SocketResponse { MsgID = request.MsgID, EventName = EventName, Code = -4, Msg = "ARVR test is busy" };

                        processManager.ActiveGroupIndex = index;
                        log.Info($"Socket切换组: {groupName}");
                        return new SocketResponse
                        {
                            MsgID = request.MsgID,
                            EventName = EventName,
                            Code = 0,
                            Msg = $"Switched to {groupName}",
                            Data = new { GroupName = groupName, MetaCount = processManager.ProcessMetas.Count }
                        };
                    }
                    return new SocketResponse { MsgID = request.MsgID, EventName = EventName, Code = -2, Msg = $"Group not found: {groupName}" };
                });
            }
            catch (Exception ex)
            {
                log.Error("SwitchGroup异常", ex);
                return new SocketResponse { MsgID = request.MsgID, EventName = EventName, Code = -99, Msg = ex.Message };
            }
        }
    }
}
