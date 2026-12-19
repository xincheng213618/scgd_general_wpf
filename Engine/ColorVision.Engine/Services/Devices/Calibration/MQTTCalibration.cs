using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Database;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Results;
using MQTTMessageLib;
using MQTTMessageLib.Calibration;
using MQTTMessageLib.FileServer;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace ColorVision.Engine.Services.Devices.Calibration
{
    public class MQTTCalibration : MQTTDeviceService<ConfigCalibration>
    {
        private readonly DeviceCalibration? owner;
        private volatile bool _isDisposed;
        internal bool IsDisposed => _isDisposed;

        public MQTTCalibration(ConfigCalibration config) : this(config, MQTTControl.GetInstance()) { }

        internal MQTTCalibration(DeviceCalibration owner, MQTTControl? control = null)
            : this(owner.Config, control ?? MQTTControl.GetInstance())
        {
            this.owner = owner;
            MsgReturnReceived += reply =>
            {
                if (reply.DeviceCode == owner.Code && !_isDisposed && !owner.IsDisposed && ReferenceEquals(owner.DService, this)
                    && owner.ResultDatabaseEndpoint is { IsCurrent: true } endpoint)
                    PublishResult(reply, endpoint, reply.SerialNumber);
            };
        }

        private MQTTCalibration(ConfigCalibration config, MQTTControl control) : base(config, control)
        {
            DeviceStatus = DeviceStatusType.Unknown;
        }

        public MsgRecord Calibration(CalibrationParam item, string fileName, FileExtType fileExtType, int pid, string tempName, string serialNumber, float R, float G, float B)
        {
            string sn = string.IsNullOrWhiteSpace(serialNumber)
                ? DateTime.Now.ToString("yyyyMMdd'T'HHmmss.fffffff") : serialNumber;
            var Params = new Dictionary<string, object>() { { "ImgFileName", fileName }, { "FileType", fileExtType }, };
            Params.Add("TemplateParam", new CVTemplateParam() { ID = pid, Name = tempName });
            Params.Add("DeviceParam", new DeviceParamCalibration() { exp = new float[] { R, G, B }, gain = 1, });

            MsgSend msg = new()
            {
                EventName = MQTTCalibrationEventEnum.Event_GetData,
                SerialNumber = sn,
                Params = Params,
                CompleteWithoutDispatcher = owner != null,
            };
            if (owner == null) return PublishAsyncClient(msg);

            var target = owner.CaptureConfigurationTarget();
            var endpoint = owner.ResultDatabaseEndpoint is { IsCurrent: true } currentEndpoint ? currentEndpoint : null;
            var route = CaptureMqttRoute(pinConnection: true);
            bool OwnsRequest() => !_isDisposed && !owner.IsDisposed && ReferenceEquals(owner.DService, this)
                && target.IsCurrent(owner) && CaptureMqttRoute(pinConnection: true) == route && IsMqttRouteUsable(route);

            if (!OwnsRequest())
                throw new InvalidOperationException(EngineLocalization.Get("原校正设备或 MQTT 连接已失效，请重新选择设备后重试。"));

            MsgRecord record = PublishOnMqttRoute(msg, route, canDispatch: OwnsRequest,
                acceptsReply: reply => AcceptsCalibrationReply(reply, route.DeviceCode, sn));
            record.BeforeWorkerCompletion(state =>
            {
                if (state == MsgRecordState.Success && endpoint?.IsCurrent == true
                    && ReferenceEquals(owner.ResultDatabaseEndpoint, endpoint) && OwnsRequest())
                    PublishResult(record.MsgReturn, endpoint, sn);
            });
            return record;
        }

        private void PublishResult(MsgReturn reply, MySqlConnectedEndpoint endpoint, string serialNumber)
        {
            if (!reply.HasCode || reply.Code != 0 || reply.EventName != MQTTCalibrationEventEnum.Event_GetData
                || reply.Data is not JObject data || !TryReadPositiveInt(data["MasterId"], out int id)) return;
            int type = TryReadPositiveInt(data["MasterResultType"], out int reported) ? reported : (int)ViewResultAlgType.Calibration;
            ResultMessageBus.Default.PublishPersisted(ResultRoutes.Calibration, ResultKinds.Image, DeviceCode,
                reply.EventName, serialNumber, string.Empty, reply.ZIndex, id, type, databaseEndpoint: endpoint, sourceDevice: owner);
        }

        private static bool AcceptsCalibrationReply(MsgReturn reply, string deviceCode, string serialNumber)
        {
            if (!reply.HasCode || (!string.IsNullOrEmpty(reply.DeviceCode) && !string.Equals(reply.DeviceCode, deviceCode, StringComparison.Ordinal))
                || (!string.IsNullOrEmpty(reply.SerialNumber) && !string.Equals(reply.SerialNumber, serialNumber, StringComparison.Ordinal))) return false;

            bool matchesEvent = string.Equals(reply.EventName, MQTTCalibrationEventEnum.Event_GetData, StringComparison.Ordinal);
            if (reply.Code != 0) return matchesEvent || string.IsNullOrEmpty(reply.EventName);
            return matchesEvent && reply.Data is JObject data && TryReadPositiveInt(data["MasterId"], out _);
        }

        private static bool TryReadPositiveInt(JToken? token, out int value) => MsgReturn.TryReadInteger(token, out value) && value > 0;

        public MsgRecord CacheClear()
        {
            MsgSend msg = new()
            {
                EventName = MQTTCalibrationEventEnum.Event_Delete_Data,
                Params = new Dictionary<string, object> { }
            };
            return PublishAsyncClient(msg);
        }

        public override void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            MsgReturnReceived = null!;
            base.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
