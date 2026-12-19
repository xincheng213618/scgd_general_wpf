using ColorVision.Engine.Messages;
using Newtonsoft.Json;
using MQTTnet;
using MQTTnet.Packets;
using System.Reflection;
using System.Text;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class SpectrumNdSelectionTests
{
    public class CalibrationMqttClient : MQTTControlTests.ClientProxy
    {
        private Func<MqttApplicationMessageReceivedEventArgs, Task>? _messageReceived;
        public Channel<string> Commands { get; } = Channel.CreateUnbounded<string>();

        public Task ReplyAsync(string topic, MsgReturn response) => ReplyAsync(topic, JsonConvert.SerializeObject(response));

        public Task ReplyAsync(string topic, string payload)
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build();
            return _messageReceived!(new("cfw-test", message, new MqttPublishPacket(), (_, _) => Task.CompletedTask));
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "add_ApplicationMessageReceivedAsync":
                    _messageReceived += (Func<MqttApplicationMessageReceivedEventArgs, Task>)args![0]!;
                    return null;
                case "PublishAsync":
                    Commands.Writer.TryWrite(Encoding.UTF8.GetString(((MqttApplicationMessage)args![0]!).Payload));
                    return Task.FromResult<MqttClientPublishResult>(null!);
                default:
                    return base.Invoke(targetMethod, args);
            }
        }
    }
}
