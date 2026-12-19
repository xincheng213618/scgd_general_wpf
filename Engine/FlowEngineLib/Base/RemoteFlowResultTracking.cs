using FlowEngineLib.MQTT;
using FlowEngineLib.Start;
using log4net;
using MQTTnet;
using System;
using System.Threading;

namespace FlowEngineLib.Base;

public delegate Action<CVServerResponse> RemoteFlowResultBinder(
	CVStartCFC flow, CVMQTTRequest request, string sendTopic, string replyTopic, Func<MqttClientOptions, bool> matchesBroker);

/// <summary>Associates host-owned result publication with a pending legacy remote command.</summary>
public static class RemoteFlowResultTracking
{
	private static readonly ILog log = LogManager.GetLogger(typeof(RemoteFlowResultTracking));

	public static RemoteFlowResultBinder BindRegisteredResult { private get; set; }

	// A null binder result means the command is unregistered. This value requests validation without publication.
	public static Action<CVServerResponse> ValidateOnly { get; } = static _ => { };

	internal static void TrackRegistered(CVStartCFC flow, BaseStartNode start, MQActionEvent action, CVBaseEventCmd command,
		RemoteFlowResultBinder binder)
	{
		binder ??= BindRegisteredResult;
		if (binder == null || command.RemoteResult != null || string.IsNullOrEmpty(command.ReplyTopic)) return;
		try
		{
			Func<MqttClientOptions, bool> matchesConnection = null;
			Action<CVServerResponse> publish = binder(flow, command.cmd, action.Topic, command.ReplyTopic,
				options => Volatile.Read(ref matchesConnection)?.Invoke(options) == true);
			if (publish == null) return;

			bool validateOnly = ReferenceEquals(publish, ValidateOnly);
			Track(command, validateOnly ? null : publish);
			if (validateOnly) return;
			if (start is MQTTStartNode)
				action.ObservePublishConnection = connection => Volatile.Write(ref matchesConnection, connection);
			else
				Volatile.Write(ref matchesConnection, _ => true);
		}
		catch (Exception error)
		{
			log.Warn("无法绑定远程流程结果的来源，本次流程仍按原协议执行。", error);
		}
	}

	internal static void Track(CVBaseEventCmd command, Action<CVServerResponse> publish) =>
		command.RemoteResult = new PendingRemoteFlowResult(command.cmd.EventName, command.cmd.DeviceCode, command.ReplyTopic, publish);

	internal static void Complete(CVStartCFC flow, CVBaseEventCmd command, CVServerResponse response)
	{
		var publish = command.RemoteResult?.Publish;
		command.RemoteResult = null;
		if (publish == null || flow.RuntimeResources.StopToken.IsCancellationRequested
			|| response.Status != ActionStatusEnum.Finish || !response.HasExplicitCode) return;

		try { publish(response); }
		catch (Exception error) { log.Warn("无法发布远程流程结果。", error); }
	}
}

internal sealed record PendingRemoteFlowResult(string EventName, string DeviceCode, string ReplyTopic, Action<CVServerResponse> Publish)
{
	internal bool CanAccept(CVBaseDataFlowResp response) =>
		string.Equals(EventName, response.EventName, StringComparison.Ordinal)
		&& (string.IsNullOrEmpty(response.DeviceCode) || string.Equals(DeviceCode, response.DeviceCode, StringComparison.Ordinal))
		&& (response.ReceivedTopic == null || string.Equals(ReplyTopic, response.ReceivedTopic, StringComparison.Ordinal));
}
