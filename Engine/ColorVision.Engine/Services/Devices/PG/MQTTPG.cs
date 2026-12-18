using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.PG.Templates;
using System.Collections.Generic;
using System.ComponentModel;

namespace ColorVision.Engine.Services.Devices.PG
{
    public enum CommunicateType
    {
        [Description("TCP")]
        Tcp,
        [Description("串口")]
        Serial,
    }

    public partial class MQTTPG : MQTTDeviceService<ConfigPG>
    {
        public Dictionary<string, Dictionary<string, string>> PGCategoryLib { get; } = new();

        public MQTTPG(ConfigPG pGConfig) : base(pGConfig)
        {
            SubscribeCache();
            ReLoadCategoryLib();
        }

        public void PGStartPG() => SetParam([new() { Name = PGParam.StartKey }]);
        public void PGStopPG() => SetParam([new() { Name = PGParam.StopKey }]);
        public void PGReSetPG() => SetParam([new() { Name = PGParam.ReSetKey }]);
        public void PGSwitchUpPG() => SetParam([new() { Name = PGParam.SwitchUpKey }]);
        public void PGSwitchDownPG() => SetParam([new() { Name = PGParam.SwitchDownKey }]);
        public void PGSwitchFramePG(int index) =>
            SetParam([new() { Name = PGParam.SwitchFrameKey, Params = new Dictionary<string, object> { ["index"] = index } }]);

        public bool SetParam(List<ParamFunction> Functions)
        {
            MsgSend msg = new()
            {
                EventName = "SetParam",
                ServiceName = Config.Code,
                Params = Functions
            };
            PublishAsyncClient(msg);
            return true;
        }

        public MsgRecord Open(CommunicateType communicateType, string value1, int value2)
        {
            if (!PGCategoryLib.TryGetValue(Config.Category, out var cmd))
                cmd = new();

            var parameters = new Dictionary<string, object>
            {
                { "eCOM_Type", (int)communicateType },
                { "PGCustomCmd", cmd }
            };

            if (communicateType == CommunicateType.Serial)
            {
                parameters.Add("szComName", value1);
                parameters.Add("BaudRate", value2);
            }
            else
            {
                parameters.Add("szIPAddress", value1);
                parameters.Add("nPort", value2);
            }

            if (Config.Category == "CH431.I2C")
            {
                parameters.Add("RegisterAddress", Config.RegisterAddress);
                parameters.Add("CH341_Stream_Speed", Config.BaudRate);
            }

            MsgSend msg = new()
            {
                EventName = "Open",
                ServiceName = Config.Code,
                Params = parameters
            };

            return PublishAsyncClient(msg);
        }

        public bool GetData()
        {
            MsgSend msg = new()
            {
                EventName = "GetData",
            };
            PublishAsyncClient(msg);
            return true;
        }

        public MsgRecord Close()
        {
            MsgSend msg = new()
            {
                EventName = "Close",
                ServiceName = Config.Code,
            };
            return PublishAsyncClient(msg);
        }

        public void ReLoadCategoryLib()
        {
            PGCategoryLib.Clear();
            foreach (var item in TemplatePGParam.Params)
            {
                PGCategoryLib.Add(item.Key, item.Value.ConvertToMap());
            }
            PGCategoryLib.Add("GXCLCM", new()
            {
                [PGParam.StartKey] = "open\r",
                [PGParam.StopKey] = "close\r",
                [PGParam.ReSetKey] = "reset\r",
                [PGParam.SwitchUpKey] = "Key UP\r",
                [PGParam.SwitchDownKey] = "Key DN\r",
                [PGParam.SwitchFrameKey] = "pat {0}\r"
            });

            foreach (string category in new[] { "SkyCode", "COMM.GXCLCM", "COMM.SkyCode", "CH431.I2C", "GECS.V2.4" })
            {
                PGCategoryLib.Add(category, new()
                {
                    [PGParam.StartKey] = "start\r",
                    [PGParam.StopKey] = "stop\r",
                    [PGParam.SwitchUpKey] = "Switch_UP\r",
                    [PGParam.SwitchDownKey] = "Switch_DOWN\r",
                    [PGParam.SwitchFrameKey] = "frame {0}"
                });
            }
        }

        public void CustomPG(string text)
        {
            text = text.Replace("\\r", "\r").Replace("\\n", "\n");
            SetParam([new() { Name = PGParam.CustomKey, Params = new Dictionary<string, object> { ["cmdTxt"] = text } }]);
        }
    }
}
