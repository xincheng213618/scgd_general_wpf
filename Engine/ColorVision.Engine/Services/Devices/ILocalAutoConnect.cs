using ColorVision.Engine.Messages;

namespace ColorVision.Engine.Services.Devices;

// Only the device knows how to reserve its local backend without falling back to a service command.
internal interface ILocalAutoConnect
{
    MsgRecord? TryConnectAtStartup();
}
