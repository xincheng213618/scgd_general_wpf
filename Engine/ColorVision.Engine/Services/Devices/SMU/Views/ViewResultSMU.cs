using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Results;
using Newtonsoft.Json;
using System;
using System.Collections.ObjectModel;

namespace ColorVision.Engine.Services.Devices.SMU.Views
{
    public class ViewResultSMU : ViewModelBase
    {
        public ViewResultSMU(SmuScanModel item) : this(item, null) { }

        internal ViewResultSMU(SmuScanModel item, string? failure)
        {
            Failure = failure ?? MeasurementFailure.Describe(item.ResultCode);
            LocalDetails = item.LocalDetails;
            Type = "Scan";
            Id = item.Id;
            CreateTime = item.CreateDate;
            TotalTime = item.TotalTime;
            BatchID = item.BatchId;
            ChannelType = item.ChannelType;
            if (item.IsSourceV!=null)
                MeasurementType = item.IsSourceV ==true ? MeasurementType.Voltage : MeasurementType.Current;
            LimitStart = item.SrcBegin ?? 0;
            LimitEnd = item.SrcEnd??0;
            ProtectionLimit = item.LimitValue;

            if (Failure != null) return;
            VList = SmuScanModel.ReadValues(item.VResult);
            IList = SmuScanModel.ReadValues(item.IResult);
            if (VList != null && IList != null)
            {
                for (int i = 0; i < Math.Min(VList.Length, IList.Length); i++)
                {
                    SMUDatas.Add(new SMUData() { Voltage = VList[i], Current = DisplayCurrent(IList[i]) });
                }
            }
            Gen();
        }


        /// <summary>
        /// Constructor for single-point measurement data from SMUResultModel.
        /// Unlike SmuScanModel (which has arrays of V/I data), SMUResultModel contains only one VI point.
        /// VList and IList arrays are sized to 1 element to match the single measurement point.
        /// </summary>
        public ViewResultSMU(SMUResultModel item) : this(item, null) { }

        internal ViewResultSMU(SMUResultModel item, string? failure)
        {
            Failure = failure ?? MeasurementFailure.Describe(item.ResultCode);
            LocalDetails = item.LocalDetails;
            Type = "GetData";
            Id = item.Id;
            CreateTime = item.CreateDate;
            TotalTime = item.TotalTime;
            BatchID = item.BatchId;
            ChannelType = item.ChannelType;
            MeasurementType = item.IsSourceV == true ? MeasurementType.Voltage : MeasurementType.Current;
            LimitStart = item.SrcValue ?? 0;
            LimitEnd = item.LimitValue ?? 0;
            ProtectionLimit = item.LimitValue;
            if (Failure != null) return;
            VResult = item.VResult ?? 0;
            IResult = item.IResult ?? 0;
            // For single-point measurement (SMUResultModel), use actual VResult/IResult as the single data point
            VList = new double[] { VResult };
            IList = new double[] { IResult };
            SMUDatas.Add(new SMUData() { Voltage = VResult, Current = IResult });
            Gen();
        }


        public ViewResultSMU(MeasurementType measurementType , float LimitEnd ,double[] VList, double[] IList)
        {
            Type = "Scan";
            Id = 0;

            this.VList = VList;
            this.IList = IList;
            MeasurementType = measurementType;
            this.LimitEnd = LimitEnd;
            if (VList != null && IList != null)
            {
                for (int i = 0; i < Math.Min(VList.Length, IList.Length); i++)
                {
                    SMUDatas.Add(new SMUData() { Voltage = VList[i], Current = DisplayCurrent(IList[i]) });
                }
            }
            Gen();
        }

        public string Type { get; set; }

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string? Failure { get; }

        public string? LocalDetails { get; private set; }
        private Local.LocalSmuSettings? localSettings;
        private void ApplyLocalDetails()
        {
            if (string.IsNullOrWhiteSpace(LocalDetails)) return;
            try
            {
                var details = JsonConvert.DeserializeObject<Local.LocalSmuDetails>(LocalDetails);
                localSettings = details?.Settings;
                if (details?.RelativeTimestampsSeconds is { } times && times.Length == SMUDatas.Count)
                    for (int index = 0; index < times.Length; index++)
                        if (double.IsFinite(times[index]) && times[index] is >= 0 and < 1e36)
                            SMUDatas[index].RelativeTimestampMilliseconds = times[index] * 1000;
                if (details?.Settings?.Measurement != Local.SmuMeasurement.Resistance || details.Resistance == null) return;
                for (int index = 0; index < Math.Min(SMUDatas.Count, details.Resistance.Length); index++)
                { SMUDatas[index].HasNativeResistance = true; SMUDatas[index].NativeResistance = details.Resistance[index]; }
            }
            catch (JsonException ex) { log4net.LogManager.GetLogger(typeof(ViewResultSMU)).Warn("无法读取源表历史结果的本地模式信息", ex); }
        }
        public double VResult { get; set; }
        public double IResult { get; set; }

        public double[] VList { get; set; } = [];
        public double[] IList { get; set; } = [];

        public int IdShow { get; set; }

        public void Gen()
        {
            ApplyLocalDetails();
            int count = Math.Min(VList?.Length ?? 0, IList?.Length ?? 0);
            for (int index = 0; index < count && index < SMUDatas.Count; index++)
                SMUDatas[index].Index = index + 1;
        }

        // Scan storage/payloads retain A; the chart and table use mA, like single-point results.
        private double DisplayCurrent(double current) => Type == "Scan" ? current * 1000 : current;

        public int Id { get => _ID; set { _ID = value; OnPropertyChanged(); } }
        private int _ID;
        public DateTime? CreateTime { get; set; }
        public int? TotalTime { get; set; }
        public string? Batch { get; set; }
        public int? BatchID { get; set; }
        public ObservableCollection<SMUData> SMUDatas { get; set; } = new ObservableCollection<SMUData>();

        public MeasurementType MeasurementType { get; set; }

        public SMUChannelType ChannelType { get; set; } = SMUChannelType.A;

        public  bool IsSourceV { get => MeasurementType == MeasurementType.Voltage; }

        public float LimitStart { get; set; }
        public float LimitEnd { get; set; }
        public float? ProtectionLimit { get; private set; }
        public bool HasCurve => Type == "Scan" && SMUDatas.Count > 1;
        public int PointCount => SMUDatas.Count;
        public string ResultKind => localSettings?.Waveform == Local.SmuWaveform.Pulse ? "脉冲" : Type == "Scan" ? "扫描" : "单点";
        public string SourceMode => IsSourceV ? "电压源" : "电流源";
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string ResultKindDisplay => EngineLocalization.Get(ResultKind);
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string SourceModeDisplay => EngineLocalization.Get(SourceMode);
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string ProtectionDisplay => ProtectionLimit is { } limit
            ? $"{EngineLocalization.Get(IsSourceV ? "限流" : "限压")} {limit:G6} {(IsSourceV ? "mA" : "V")}" : EngineLocalization.Get("保护限值未记录");
        public double? LastVoltage => SMUDatas.Count > 0 ? SMUDatas[^1].Voltage : null;
        public double? LastCurrent => SMUDatas.Count > 0 ? SMUDatas[^1].Current : null;
        public double? LastResistance => SMUDatas.Count > 0 ? SMUDatas[^1].Resistance : null;
        public double? LastPower => SMUDatas.Count > 0 ? SMUDatas[^1].Power : null;
        public string SourceDescription => Type == "Scan" ? $"{LimitStart:G6} → {LimitEnd:G6} {(IsSourceV ? "V" : "mA")}" : $"{LimitStart:G6} {(IsSourceV ? "V" : "mA")}";
        public string ProtectionDescription => ProtectionLimit is { } limit ? $"{(IsSourceV ? "限流" : "限压")} {limit:G6} {(IsSourceV ? "mA" : "V")}" : "保护限值未记录";





    }
}
