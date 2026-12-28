using ProjectARVRPro.Process.AOI;
using ProjectARVRPro.Process.Blank;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Demura;
using ProjectARVRPro.Process.DemuraAOI;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.OpticCenter;
using System.Windows.Media;

namespace ProjectARVRPro.Process
{
    public sealed class ProcessTypeOption
    {
        public required IProcess Process { get; init; }
        public required string Category { get; init; }
        public required string Subcategory { get; init; }
        public required string DisplayName { get; init; }
        public required string Description { get; init; }
        public required string Capabilities { get; init; }

        public string TypeName => Process.GetType().Name;
        public string FullTypeName => Process.GetType().FullName ?? TypeName;
        public DrawingImage? ReferenceImage => referenceImage ??= ProcessReferenceImage.Create(TypeName, marked: true);
        public DrawingImage? InputPattern => inputPattern ??= ProcessReferenceImage.Create(TypeName, marked: false);
        private DrawingImage? referenceImage, inputPattern;
        public string ConfigurationSummary =>
            Process.GetProcessConfig() != null && Process.GetRecipeConfig() != null ? "支持 Process 与 Recipe 配置" :
            Process.GetProcessConfig() != null ? "支持 Process 配置" :
            Process.GetRecipeConfig() != null ? "支持 Recipe 配置" :
            "无需额外配置";
    }

    public static class ProcessTypeCatalog
    {
        public const string ArvrCategory = "ARVR";
        public const string BlankCategory = "空流程";
        public const string AoiCategory = "AOI";
        public const string DemuraCategory = "Demura";
        public const string MtfSubcategory = "MTF";
        public const string ChessboardSubcategory = "棋盘格";
        public const string LuminanceSubcategory = "亮度与色度";
        public const string GeometrySubcategory = "光学与几何";
        public const string DefectSubcategory = "缺陷检测";
        public const string OtherSubcategory = "其他";

        internal static bool IsHistoryOnly(Type type) =>
            type == typeof(DragGhostProcess) || type == typeof(ChessboardDynamicProcess)
            || type == typeof(DistortionDynamicProcess) || type == typeof(OpticCenterDynamicProcess);

        public static IReadOnlyList<ProcessTypeOption> CreateOptions(IEnumerable<IProcess> processes)
        {
            ArgumentNullException.ThrowIfNull(processes);

            return processes
                .Where(process => !IsHistoryOnly(process.GetType()))
                .GroupBy(process => process.GetType().FullName, StringComparer.Ordinal)
                .Select(group => CreateOption(group.First()))
                .OrderBy(option => GetCategoryOrder(option.Category))
                .ThenBy(option => GetSubcategoryOrder(option.Subcategory))
                .ThenBy(option => GetMtfOrder(option.TypeName))
                .ThenBy(option => option.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        // Keep each pattern's HV, H and V together, independent of the UI language.
        private static int GetMtfOrder(string typeName) => typeName switch
        {
            "MTFHV048Process" => 0, "MTFH048Process" => 1, "MTFV048Process" => 2,
            "MTFHV058Process" => 3, "MTFHProcess" => 4, "MTFVProcess" => 5,
            "MTFHVProcess" => 6, "MTFH07Process" => 7, "MTFV07Process" => 8,
            "MTFHV0478_5Process" => 9, "MTFProcess" => 10, "VRMtfPartitionProcess" => 11,
            "CustomMTFProcess" => 12,
            _ => int.MaxValue
        };

        public static string GetCategory(Type processType)
        {
            ArgumentNullException.ThrowIfNull(processType);

            if (typeof(BlankProcess).IsAssignableFrom(processType))
                return BlankCategory;

            if (typeof(AOIProcess).IsAssignableFrom(processType))
                return AoiCategory;

            if (typeof(DemuraProcess).IsAssignableFrom(processType)
                || typeof(DemuraAoiProcess).IsAssignableFrom(processType))
                return DemuraCategory;

            return ArvrCategory;
        }

        public static bool IsBlankProcess(IProcess? process) => process is null or BlankProcess;

        public static string GetSubcategory(Type processType)
        {
            ArgumentNullException.ThrowIfNull(processType);

            string category = GetCategory(processType);
            if (category != ArvrCategory)
                return category;

            string typeName = processType.Name;
            if (typeName.StartsWith("MTF", StringComparison.Ordinal) || typeName is "VRMtfPartitionProcess" or "CustomMTFProcess")
                return MtfSubcategory;

            if (typeName.StartsWith("Chessboard", StringComparison.Ordinal))
                return ChessboardSubcategory;

            if (typeName is "BlackProcess"
                or "BlackLuminanceProcess"
                or "LuminanceChromaticityProcess"
                or "LuminanceChromaticityYWProcess"
                or "PoiDynamicProcess"
                or "StrayLightProcess"
                or "White51Process"
                or "White255Process")
            {
                return LuminanceSubcategory;
            }

            if (typeName.StartsWith("Distortion", StringComparison.Ordinal)
                || typeName.StartsWith("OpticCenter", StringComparison.Ordinal)
                || typeName is "FieldOfViewProcess" or "FieldOfViewCrossProcess" or "RgbCrossProcess" or "WhiteFrameChromaticAberrationProcess")
            {
                return GeometrySubcategory;
            }

            if (typeName is "DetectScreenDefectsProcess" or "RingGhostProcess" or "TrailingWidthProcess" or "LineGhostProcess")
                return DefectSubcategory;

            return OtherSubcategory;
        }

        private static ProcessTypeOption CreateOption(IProcess process)
        {
            string typeName = process.GetType().Name;
            var (displayName, description, capabilities) = GetDocumentation(typeName);
            return new ProcessTypeOption
            {
                Process = process,
                Category = GetCategory(process.GetType()),
                Subcategory = GetSubcategory(process.GetType()),
                DisplayName = displayName,
                Description = description,
                Capabilities = capabilities
            };
        }

        private static int GetCategoryOrder(string category) => category switch
        {
            ArvrCategory => 0,
            BlankCategory => 1,
            AoiCategory => 2,
            DemuraCategory => 3,
            _ => 4
        };

        private static int GetSubcategoryOrder(string subcategory) => subcategory switch
        {
            MtfSubcategory => 0,
            ChessboardSubcategory => 1,
            LuminanceSubcategory => 2,
            GeometrySubcategory => 3,
            DefectSubcategory => 4,
            OtherSubcategory => 5,
            _ => 6
        };

        private static (string DisplayName, string Description, string Capabilities) GetDocumentation(string typeName) => typeName switch
        {
            "BlankProcess" => ("空流程", "执行绑定的 Flow 模板，完成后直接通过，不解析业务指标。", "无需配置 · 无业务指标 · 无额外 CSV 项"),
            "BlackProcess" => ("黑画面", "按画面输出黑场点位，有白场结果时计算 FOFO 对比度。", "黑场点位 · FOFO 对比度 · 输出 Key · 阈值判定"),
            "BlackLuminanceProcess" => ("黑态亮度", "读取独立纯黑流程的 POI 实测亮度，计算 Ldark 平均值及最大、最小亮度。", "Ldark · 亮度极值 · 独立 Recipe"),
            "ChessboardProcess" => ("棋盘格", "测量棋盘格对比度。默认 Key 为 Chessboard，同时输出旧版字段。多画面可分别填 ChessboardNear、ChessboardFar 等。", "对比度 · 按 Key 分组 · 点位叠加"),
            "DistortionProcess" => ("畸变", "默认 Key 为 Distortion，留空也会输出旧版 TV 畸变字段。多画面可分别填 Distortion_R、Distortion_G 等。", "点阵连线 · 按 Key 分组"),
            "FieldOfViewProcess" => ("视场角", "解析视场角关键结果，计算水平、垂直及对角视场并显示边界。", "FOV 计算 · 阈值判定 · 边界叠加 · 结构化结果"),
            "FieldOfViewCrossProcess" => ("FOV + 十字", "同图读取 FOV 和 FindCross（optCenter），判定三个视场角和十字三轴角度。可按全图像素坐标分别限制十字中心 X、Y。", "视场角 · 光学中心 · FindCross"),
            "LuminanceChromaticityProcess" => ("亮色度", "解析关键点亮度与色度结果，用于亮度、色坐标及均匀性评价。", "亮度 · 色度 · 均匀性 · 点位叠加"),
            "LuminanceChromaticityYWProcess" => ("YW亮色度（12X7 + 8X7）", "分别解析YW的12X7与8X7两组POI，并直接计算平均亮度、亮度均匀性和色度均匀性。", "双POI组 · 本地均匀性计算 · 独立Recipe · 强类型Key"),
            "MTFProcess" => ("MTF 通用", "按测量点解析 MTF，支持阈值判定、区域叠加和文本结果。", "按点名解析"),
            "CustomMTFProcess" => ("MTF 自定义组合", "自由组合视场和点位，按 H、V 或 HV 解析。支持多画面导出 C# 结果类。", "自定义点位 · 强类型导出"),
            "VRMtfPartitionProcess" => ("VR MTF 分区", "按自然点名顺序组成方形网格，计算互斥 A/B/C/D 区域的最小值、最大值与平均值，支持独立输出 Key。", "圆环分区 · 12 项"),
            "MTFHProcess" => ("MTF 058-H", "使用一张横条纹图，分别读取中心、0.5F 和 0.8F 共九个区域的 MTF。", "9 点 · 横条纹"),
            "MTFVProcess" => ("MTF 058-V", "使用一张竖条纹图，分别读取中心、0.5F 和 0.8F 共九个区域的 MTF。", "9 点 · 竖条纹"),
            "MTFH048Process" => ("MTF 048-H", "竖条纹测水平 H。读取 0F、0.4F、0.8F 的 MTFH1～9，逐点 K/B 修正后使用光机 H 基准。", "9 点 · 竖条纹"),
            "MTFV048Process" => ("MTF 048-V", "横条纹测垂直 V。读取 0F、0.4F、0.8F 的 MTFV1～9，逐点 K/B 修正后使用光机 V 基准。", "9 点 · 横条纹"),
            "MTFH07Process" => ("MTF 07-H", "从横条纹图读取中心 0F 和四角 0.7F，分别配置解析 Key 与 Recipe。", "5 点 · 横条纹"),
            "MTFV07Process" => ("MTF 07-V", "从竖条纹图读取中心 0F 和四角 0.7F，分别配置解析 Key 与 Recipe。", "5 点 · 竖条纹"),
            "MTFHVProcess" => ("MTF 0368-HV", "四部图每组包含交错的横竖条纹。按中心、0.3F、0.6F、0.8F 分别读取水平和垂直 MTF。", "13 组 · 双向"),
            "MTFHV048Process" => ("MTF 048-HV", "四部图每组包含交错的横竖条纹。按中心、0.4F 和 0.8F 共九组读取水平和垂直 MTF。", "9 组 · 双向"),
            "MTFHV0478_5Process" => ("MTF 0478_5-HV", "解析 SZ 图卡的 11 个点，按 0F、0.4F、0.7F、0.85F 分别判定水平和垂直 MTF。", "11 点 · SZ CSV"),
            "MTFHV058Process" => ("MTF 058-HV", "四部图每组包含交错的横竖条纹。按中心、0.5F 和 0.8F 共九组读取水平、垂直及平均 MTF。", "9 组 · 双向及均值"),
            "RgbCrossProcess" => ("十字 RGB 分离", "读取十字测量 JSON，绘制 RGB 边缘；默认只测量，可由本项目配置分离判定。", "单十字/矩阵 · JSON 解析 · RGB 边缘叠加 · 可选判定"),
            "WhiteFrameChromaticAberrationProcess" => ("白框横向色差", "解析黑底白框同侧红蓝角度分离，可判定指定侧或左右较大值。", "Δa · 角度标定 · 独立 Recipe · 严格上限"),
            "OpticCenterProcess" => ("光学中心", "读取十字的水平倾角、垂直倾角和旋转角。默认 Key 为 Optical_Center，同时输出旧版字段。多画面可分别填 Optical_Center_G、Optical_Center_R 等。", "三轴角度 · 按 Key 分组"),
            "OpticCenterLuxProcess" => ("光学中心（回包）", "复用光学中心解析与判定，选择此类型即可从本次流程结果生成三轴回包。", "光学中心 · 实例Recipe · 回包接口 · 本次结果快照"),
            "PoiDynamicProcess" => ("动态 POI", "解析动态 POI 测量结果，用于运行时生成点位的亮色度展示。", "动态点位 · POI 解析 · 图形叠加 · 文本结果"),
            "StrayLightProcess" => ("杂散光", "按主像和杂散光平均亮度计算比值。配置背景光时扣除背景，留空时按 0 计算。", "POI 分组 · 比值判定 · SZ CSV"),
            "DetectScreenDefectsProcess" => ("屏幕缺陷", "解析屏幕缺陷算法结果，显示缺陷类型、位置、尺寸及缺陷区域。", "缺陷解析 · 缺陷列表 · 区域叠加 · 结构化结果"),
            "RingGhostProcess" => ("圆环鬼影", "解析本地圆环鬼影测量；正常未检出输出 0，对外输出 GMR1、GMR2。", "GMR1/GMR2 · 百分比 · 独立 Recipe · 测量区域叠加"),
            "LineGhostProcess" => ("五点重影检测（线图）", "单图测四角与中心的原像、鬼影间距。按图卡方向分别配置步骤，竖线测 X，横线测 Y。0 px 表示未分辨出稳定副线。", "独立方向 Key · 五点间距 · 检测框叠加"),
            "TrailingWidthProcess" => ("方块拖尾宽度", "按 Flow 点序输出上、下、左、右四边宽度。测量阈值由 Flow 设置，默认 30%～80%。四边和整体 Max 共用配方上限，达到上限即失败，0 表示仅测量。", "逐点拖尾 · 整体 Max · 四方向明细 · 测量线叠加"),
            "White51Process" => ("White 51", "按画面输出水平、垂直和对角视场角，默认使用 W51 并保留兼容字段。", "视场角 · 输出 Key · W51 配方 · 边界叠加"),
            "White255Process" => ("White 255", "读取白场各点亮色度并计算均匀性。点位以流程为准，同批次有视场角结果时一并解析。", "白场 · 均匀性 · 可选 FOV"),
            "AOIProcess" => ("OLED AOI", "解析 OLED AOI 检测结果，用于画面异常、缺陷与检测状态的综合评价。", "AOI 结果解析 · 缺陷判定 · 图形展示 · 结构化结果"),
            "DemuraProcess" => ("Demura", "执行并解析 Demura 补偿流程，包括测量数据准备、补偿文件生成与设备交互。", "数据准备 · 补偿文件生成/合并 · 设备通信 · 统计结果"),
            "DemuraAoiProcess" => ("Demura AOI", "解析 Demura AOI 检测结果并按配方完成缺陷评价与结构化输出。", "Demura 缺陷解析 · 配方判定 · 文本结果 · 结构化结果"),
            _ => (typeName, $"使用 {typeName} 解析对应流程结果。", "结果解析 · 结果展示")
        };
    }
}
