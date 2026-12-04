using System.Collections.Generic;
using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using Newtonsoft.Json.Linq;
using System;

namespace ColorVision.Engine.Services.Devices.Motor
{
    public class MQTTMotor : MQTTDeviceService<ConfigMotor>
    {
        public MQTTMotor(ConfigMotor config) : this(config, MQTTControl.GetInstance())
        {
        }

        internal MQTTMotor(ConfigMotor config, MQTTControl mqttControl) : base(config, mqttControl)
        {
            MsgReturnReceived += ProcessingReceived;
            DeviceStatus = DeviceStatusType.Closed;
        }

        internal override bool NotifyUnmatchedResponses => false;

        internal override bool MatchesResponse(MsgSend request, MsgReturn response) =>
            (string.IsNullOrWhiteSpace(response.DeviceCode) || string.Equals(response.DeviceCode, request.DeviceCode, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(response.EventName) || string.Equals(response.EventName, request.EventName, StringComparison.Ordinal));

        internal override void NormalizeResponse(MsgReturn response, MsgSend request)
        {
            if (string.IsNullOrWhiteSpace(response.DeviceCode)) response.DeviceCode = request.DeviceCode;
            if (string.IsNullOrWhiteSpace(response.EventName)) response.EventName = request.EventName;

            if (!response.HasCode)
            {
                log.Warn($"Motor response has no Code. DeviceCode:{response.DeviceCode}, EventName:{response.EventName}, MsgID:{response.MsgID}");
                response.Code = -1;
                response.Message = EngineLocalization.Get("电机命令结果待确认，服务未返回状态码（Code）。");
                return;
            }

            if (response.EventName != "GetPosition" || response.Code != 0 || TryReadPosition(response, out _))
                return;

            log.Warn($"Motor GetPosition response has no valid Data.nPosition. DeviceCode:{response.DeviceCode}, MsgID:{response.MsgID}");
            response.Code = -1;
            response.Message = EngineLocalization.Get("获取电机位置失败，服务未返回有效的位置值（nPosition）。");
        }

        private static bool TryReadPosition(MsgReturn response, out int position) =>
            MsgReturn.TryReadInteger((response.Data as JObject)?["nPosition"], out position);

        private void ProcessingReceived(MsgReturn msg)
        {

            if (msg.Code == 0)
            {
                switch (msg.EventName)
                {
                    case "Open":
                        DeviceStatus = DeviceStatusType.Opened;
                        break;
                    case "Move":
                        break;
                    case "MoveDiaphragm":
                        break;
                    case "GetPosition":
                        if (TryReadPosition(msg, out int position))
                            Config.Position = position;
                        break;
                    case "Close":
                        DeviceStatus = DeviceStatusType.Closed;
                        break;
                }
          
            }
            else if (msg.Code == 1)
            {
                switch (msg.EventName)
                {
                    case "Open":
                        DeviceStatus = DeviceStatusType.Closed;
                        break;
                    case "Move":
                        DeviceStatus = DeviceStatusType.Closed;
                        break;
                    case "GetPosition":
                        DeviceStatus = DeviceStatusType.Closed;
                        break;
                    case "Close":
                        DeviceStatus = DeviceStatusType.Closed;
                        break;
                    default:
                        DeviceStatus = DeviceStatusType.Closed;
                        break;

                }
            }
        }

        public MsgRecord Open()
        {

            MsgSend msg = new()
            {
                EventName = "Open",
                //CIEParams = new Dictionary<string, object>() { { "CodeID", Config.Key }, { "eFOCUS_COMMUN",(int)Config.eFOCUSCOMMUN },{ "szComName", Config.SzComName }, { "BaudRate", Config.BaudRate } }
            };

            return PublishAsyncClient(msg,1000);
        }

        public MsgRecord Close()
        {

            MsgSend msg = new()
            {
                EventName = "Close",
                Params = new Dictionary<string, object>() {  }
            };

            return PublishAsyncClient(msg,1000);
        }

        public MsgRecord Move(int nPosition ,bool IsbAbs =true, int dwTimeOut = 5000)
        {

            MsgSend msg = new()
            {
                EventName = "Move",
                Params = new Dictionary<string, object>() {
                    {"nPosition",nPosition },{"dwTimeOut", Config.MotorConfig.DwTimeOut },{ "bAbs", IsbAbs}
                }
            };
            return PublishAsyncClient(msg);
        }
        public MsgRecord MoveDiaphragm(double dPosition, int dwTimeOut = 5000)
        {

            MsgSend msg = new()
            {
                EventName = "MoveDiaphragm",
                Params = new Dictionary<string, object>() { { "dPosition", dPosition },{"dwTimeOut", Config.MotorConfig.DwTimeOut }   }
            };
            return PublishAsyncClient(msg);
        }


        

        public MsgRecord GoHome()
        {
            MsgSend msg = new()
            {
                EventName = "GoHome",
                Params = new Dictionary<string, object>() { { "dwTimeOut", Config.MotorConfig.DwTimeOut } }
            };
            return PublishAsyncClient(msg);
        }

        public MsgRecord GetPosition()
        {
            MsgSend msg = new()
            {
                EventName = "GetPosition",
                Params = new Dictionary<string, object>() { { "dwTimeOut", Config.MotorConfig.DwTimeOut } }
            };
            return PublishAsyncClient(msg);
        }




    }
}
