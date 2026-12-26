using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;

namespace ColorVision.Engine.Messages
{
    public class MsgReturn : IMsg
    {
        public string Version { get; set; }
        public string EventName { get; set; }
        public string ServiceName { get; set; }
        public string DeviceName { get; set; }        /// <summary>
        /// 设备Code
        /// </summary>
        public string DeviceCode { get; set; }

        public string SerialNumber { get; set; }

        /// <summary>
        /// 函数执行状态
        /// </summary>
        public int Code
        {
            get => _code;
            set { _code = value; HasCode = true; }
        }
        private int _code;

        [JsonIgnore]
        internal bool HasCode { get; private set; }

        internal bool IsProgress => Code == 102;
        internal bool IsFinal => HasCode && !IsProgress;

        internal bool TryGetPersistedResult(out int id, out int? type)
        {
            id = 0;
            type = null;
            if (!IsFinal || Data is not JObject data || !TryReadInteger(data["MasterId"], out id) || id <= 0) return false;
            if (TryReadInteger(data["MasterResultType"], out int reported)) type = reported;
            return true;
        }

        public string MsgID { get; set; }

        [JsonProperty("data")]
        public dynamic Data { get; set; }
        
        public string Message { get; set; }

        public int ZIndex { get; set; } = -1;

        // Older services may omit the echoed request fields or acknowledge without a saved result.
        internal bool MatchesRequest(string deviceCode, string eventName, string? serialNumber) =>
            HasCode && (string.IsNullOrEmpty(DeviceCode) || DeviceCode == deviceCode)
            && (string.IsNullOrEmpty(EventName) || EventName == eventName)
            && (string.IsNullOrWhiteSpace(serialNumber) || string.IsNullOrEmpty(SerialNumber) || SerialNumber == serialNumber);

        internal bool HasValidOptionalMasterId() =>
            Code != 0 || Data is not JObject data || data["MasterId"] is not { Type: not (JTokenType.Null or JTokenType.Undefined) } id
            || TryReadInteger(id, out _);

        internal static bool TryReadInteger(JToken? token, out int value)
        {
            value = 0;
            return token is { Type: JTokenType.Integer or JTokenType.String }
                && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        public override string ToString() => JsonConvert.SerializeObject(this, Formatting.Indented, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
    }
}
