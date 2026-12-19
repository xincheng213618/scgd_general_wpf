using ColorVision.Database;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Local;
using ColorVision.Engine.Services.Devices.Spectrum;
using FlowEngineLib.Base;
using FlowEngineLib.Node.SMU;
using MQTTMessageLib.Camera;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ColorVision.Engine.FlowProcessing;

internal static class RemoteDeviceFlowResult
{
    [ModuleInitializer]
    internal static void Register() => RemoteFlowResultTracking.BindRegisteredResult = CreateBinder(static () => ServiceManager.Current?.DeviceServices);

    internal static RemoteFlowResultBinder CreateBinder(Func<IEnumerable<DeviceService>?> getDevices) =>
        (flow, request, sendTopic, replyTopic, matchesBroker) =>
        {
            string deviceCode = request.DeviceCode;
            string eventName = request.EventName;
            bool Matches(DeviceService device) => device.Code == deviceCode && SupportsEvent(device, eventName)
                && device.GetMQTTService() is { } mqtt && mqtt.DeviceCode == deviceCode
                && mqtt.SendTopic == sendTopic && mqtt.SubscribeTopic == replyTopic;
            DeviceService? FindSource() => getDevices()?.Where(Matches).Take(2).ToArray() is [var match] ? match : null;

            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(sendTopic) || string.IsNullOrWhiteSpace(replyTopic)
                || FindSource() is not { } owner || owner.GetMQTTService() is not { } service) return null!;

            // Keep FlowEngineLib's reply validation. The device subscription handles all persisted results.
            if (owner is not DeviceSMU smu || service is not MQTTSMU mqttSmu || eventName != "Scan" || mqttSmu.UsesPersistedScanResults)
                return static _ => { };

            // Legacy scans carry only V/I arrays. Channel, source and end value come from the command.
            if (request.Data is not SMUSweepParam { DeviceParam: { } sweep }) return null!;
            var endpoint = smu.ResultDatabaseEndpoint;
            if (FlowMeasurementBatch.TryGetBoundBatchEndpoint(flow, out MySqlConnectedEndpoint? batchEndpoint)
                && !ReferenceEquals(endpoint, batchEndpoint)) return null!;

            var route = mqttSmu.CaptureMqttRoute(pinConnection: true);
            var target = smu.CaptureConfigurationTarget();
            var address = LocalSmuConnection.From(smu.Config);
            var channel = (SMUChannelType)sweep.Channel;
            var parameters = new MQTTSMU.ScanResultParameters(sweep.IsSourceV, sweep.EndValue);
            bool OwnsScan() => mqttSmu.OwnsRemoteDevice(smu) && ReferenceEquals(FindSource(), smu)
                && (endpoint == null ? target.IsCurrentResource(smu) : target.IsCurrent(smu))
                && ReferenceEquals(smu.ResultDatabaseEndpoint, endpoint) && LocalSmuConnection.From(smu.Config) == address
                && mqttSmu.IsMqttRouteUsable(route) && route.HasSameDestination(mqttSmu.CaptureMqttRoute(pinConnection: true));

            if (!OwnsScan()) return null!;
            return response =>
            {
                if (matchesBroker(route.ConnectionOptions!) && (object?)response.Data is JObject data)
                    mqttSmu.EnqueueResult(smu, "Scan", endpoint, data, OwnsScan, channel, persistedScan: false, parameters);
            };
        };

    private static bool SupportsEvent(DeviceService device, string eventName) => device switch
    {
        DeviceAlgorithm => true,
        DeviceCamera => eventName == MQTTCameraEventEnum.Event_GetData,
        DeviceSMU => eventName is "GetData" or "Scan",
        DeviceSpectrum => eventName is "GetData" or "EQE.GetData",
        _ => false,
    };
}
