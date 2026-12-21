using ColorVision.Common.MVVM;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.Demura;
using ProjectARVRPro.Process.MTF.MTF07.MTFH;
using ProjectARVRPro.Process.MTF.MTF07.MTFV;
using ProjectARVRPro.Process.MTF.MTFHV;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV0478_5;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.ScreenDefects;
using ProjectARVRPro.Process.W255;
using ProjectARVRPro.Process.W51;
using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace ProjectARVRPro
{
    /// <summary>
    /// 表示一组客观测试项的测试结果，每个属性对应一个具体的测试项目，包含测试值、上下限、结果等信息。
    /// </summary>
    public class ObjectiveTestResult:ViewModelBase
    {
        [JsonIgnore]
        public DateTime? SessionStartTime { get; set; }

        [JsonIgnore]
        internal string? ObjectiveSessionKey { get; private init; }

        internal static ObjectiveTestResult StartSession(DateTime startedAt) => new()
        {
            SessionStartTime = startedAt,
            ObjectiveSessionKey = Guid.NewGuid().ToString("N"),
        };

        [DisplayName("W51")]
        public W51TestResult W51TestResult { get; set; }

        [DisplayName("W255")]
        public W255TestResult W255TestResult { get; set; }

        [DisplayName("Black")]
        public BlackTestResult BlackTestResult { get; set; }

        [DisplayName("黑场测试")]
        public Dictionary<string, BlackTestResult> BlackTestResults { get; set; } = new();
        public bool ShouldSerializeBlackTestResults() => BlackTestResults is { Count: > 0 };
        internal bool HasKeyedBlackResult() => KeyedTestResultDictionary.TryGetValue(BlackTestResults, BlackProcessConfig.DefaultKey, out var black) && black != null;

        [DisplayName("Demura")]
        public Dictionary<string, DemuraTestResult> DemuraTestResults { get; set; } = new();

        [DisplayName("视场角测试")]
        public Dictionary<string, FieldOfViewTestResult> FieldOfViewTestResults { get; set; } = new();

        [DisplayName("圆环鬼影")]
        public Dictionary<string, Process.Ghost.RingGhostTestResult> RingGhostTestResults { get; set; } = new();

        [DisplayName("杂散光")]
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, ObjectiveTestItem>? StrayLightTestResults { get; set; }

        [DisplayName("拖影亮度比")]
        public Dictionary<string, Process.Ghost.DragGhostTestResult> DragGhostTestResults { get; set; } = new();
        public bool ShouldSerializeDragGhostTestResults() => DragGhostTestResults is { Count: > 0 };

        [DisplayName("亮色度测试")]
        public Dictionary<string, LuminanceChromaticityTestResult> LuminanceChromaticityTestResults { get; set; } = new();

        [DisplayName("YW亮色度测试")]
        public Dictionary<string, LuminanceChromaticityYWTestResult> LuminanceChromaticityYWTestResults { get; set; } = new();

        [DisplayName("Chessborad")]
        public ChessboardTestResult ChessboardTestResult { get; set; }

        [DisplayName("棋盘格测试")]
        public Dictionary<string, ChessboardTestResult> ChessboardTestResults { get; set; } = new();

        [DisplayName("MTF")]
        public MTFHVTestResult MTFHVTestResult { get; set; }

        [DisplayName("MTF048")]
        public List<MTFHV048TestResult> MTFHV048TestResults { get; set; } = new List<MTFHV048TestResult>();

        [DisplayName("MTFHV 0478_5")]
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, MTFHV0478_5TestResult>? MTFHV0478_5TestResults { get; set; }

        [DisplayName("MTF058")]
        public List<MTFHV058TestResult> MTFHV058TestResults { get; set; } = new List<MTFHV058TestResult>();

        [DisplayName("DynamicMTFHV058")]
        public Dictionary<string, MTFHV058TestResult> DynamicMTFHV058TestResults { get; set; } = new Dictionary<string, MTFHV058TestResult>();

        [DisplayName("MTFH07")]
        public Dictionary<string, MTFH07TestResult> MTFH07TestResults { get; set; } = new();

        [DisplayName("MTFV07")]
        public Dictionary<string, MTFV07TestResult> MTFV07TestResults { get; set; } = new();

        [DisplayName("Distortion")]
        public DistortionTestResult DistortionTestResult { get; set; }

        [DisplayName("畸变测试")]
        public Dictionary<string, DistortionTestResult> DistortionTestResults { get; set; } = new();
        public bool ShouldSerializeDistortionTestResults() => DistortionTestResults is { Count: > 0 };

        [DisplayName("Optical_Center")]
        public OpticCenterTestResult OpticCenterTestResult { get; set; }

        [DisplayName("光学中心测试")]
        public Dictionary<string, OpticCenterTestResult> OpticCenterTestResults { get; set; } = new();
        public bool ShouldSerializeOpticCenterTestResults() => OpticCenterTestResults is { Count: > 0 };

        internal bool HasDistortionProjection(string key, DistortionTestResult result) =>
            HasGeometryProjection(key, result, KeyedTestResultDictionary.IsKey(key, DistortionProcessConfig.DefaultKey) ? DistortionTestResult : null,
                DistortionBatchResults.GetItems);

        internal bool HasOpticCenterProjection(string key, OpticCenterTestResult result) =>
            HasGeometryProjection(key, result, KeyedTestResultDictionary.IsKey(OpticCenterTestResult?.GetOutputKey(), key) ? OpticCenterTestResult : null,
                OpticCenterBatchResults.GetItems);

        // Existing exports already consume the fixed field and the old dynamic arrays.
        // After a JSON round trip the two copies no longer share item references.
        private bool HasGeometryProjection<T>(string key, T result, T? single, Func<T, IEnumerable<ObjectiveTestItem>> getItems) where T : class
        {
            if (ReferenceEquals(single, result))
                return true;
            var items = getItems(result);
            if (single != null && items.SequenceEqual(getItems(single), ItemComparer))
                return true;

            return DynamicTestResults?.TryGetValue(key, out var dynamicItems) == true && dynamicItems != null
                && items.SequenceEqual(dynamicItems, ItemComparer);
        }

        private static readonly EqualityComparer<ObjectiveTestItem> ItemComparer = EqualityComparer<ObjectiveTestItem>.Create(
            (a, b) => ReferenceEquals(a, b) || a != null && b != null && a.Name == b.Name && a.Value.Equals(b.Value)
                && a.TestValue == b.TestValue && a.Unit == b.Unit && a.LowLimit.Equals(b.LowLimit) && a.UpLimit.Equals(b.UpLimit)
                && a.ExclusiveLowerLimit == b.ExclusiveLowerLimit && a.ExclusiveUpperLimit == b.ExclusiveUpperLimit
                && a.MeasurementUnavailable == b.MeasurementUnavailable && a.DisplayAsPercentage == b.DisplayAsPercentage);

        /// <summary>
        /// 动态测试结果字典，Key为测试画面名称，Value为测试项集合。
        /// 用于动态添加MTF等测试结果，无需静态声明属性，与现有静态属性导出兼容。
        /// </summary>
        public Dictionary<string, ObservableCollection<ObjectiveTestItem>> DynamicTestResults { get; set; } = new Dictionary<string, ObservableCollection<ObjectiveTestItem>>();

        /// <summary>
        /// 动态关注点结果字典，Key为测试画面名称，Value为关注点集合。
        /// 用于动态添加 POI_XYZ 关注点结果，无需静态声明属性。
        /// </summary>
        public Dictionary<string, ObservableCollection<PoixyuvData>> DynamicPoixyuvDatas { get; set; } = new Dictionary<string, ObservableCollection<PoixyuvData>>();

        /// <summary>
        /// 动态屏幕缺陷检测结果，Key为测试画面名称，Value为已清理的缺陷汇总与缺陷框参数。
        /// 该结果仅用于展示、绘制和客户JSON输出，不参与上下限或总结果判定。
        /// </summary>
        public Dictionary<string, ScreenDefectsData> DynamicScreenDefectResults { get; set; } = new Dictionary<string, ScreenDefectsData>();

        /// <summary>九点 RGB 结果按导出名称保存；保留原始/修正值、测量有效性和可选判定。</summary>
        public Dictionary<string, ProjectARVRPro.Process.OpticCenter.RgbCrossViewResult> DynamicRgbCrossResults { get; set; } = new();

        /// <summary>
        /// 总体测试结果（true表示通过，false表示不通过）
        /// </summary>
        public bool TotalResult { get => _TotalResult; set { _TotalResult = value; OnPropertyChanged(); OnPropertyChanged(nameof(TotalResultString)); } } 
        private bool _TotalResult = true;

        /// <summary>
        /// 总体失败说明；测试失败时用于告诉调用方具体失败原因。
        /// </summary>
        public string Msg { get => _Msg; set { _Msg = value; OnPropertyChanged(); } }
        private string _Msg = string.Empty;

        /// <summary>
        /// 总体测试结果字符串（如“pass”或“fail”）
        /// </summary>
        public string TotalResultString => TotalResult?"PASS":"Fail";

    }


}
