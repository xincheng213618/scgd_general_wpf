using ProjectARVRPro.Process.AOI;
using ProjectARVRPro.Process.Blank;
using ProjectARVRPro.Process.Demura;
using ProjectARVRPro.Process.DemuraAOI;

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

        public static IReadOnlyList<ProcessTypeOption> CreateOptions(IEnumerable<IProcess> processes)
        {
            ArgumentNullException.ThrowIfNull(processes);

            return processes
                .GroupBy(process => process.GetType().FullName, StringComparer.Ordinal)
                .Select(group => CreateOption(group.First()))
                .OrderBy(option => GetCategoryOrder(option.Category))
                .ThenBy(option => GetSubcategoryOrder(option.Subcategory))
                .ThenBy(option => option.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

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
            if (typeName.StartsWith("MTF", StringComparison.Ordinal) || typeName == "VRMtfPartitionProcess")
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
                || typeName is "FieldOfViewProcess" or "RgbCrossProcess" or "WhiteFrameChromaticAberrationProcess")
            {
                return GeometrySubcategory;
            }

            if (typeName is "DetectScreenDefectsProcess" or "RingGhostProcess")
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
            "ChessboardProcess" => ("棋盘格", "解析静态棋盘格结果，用于对比度及棋盘格亮暗区域评价。", "对比度 · 阈值判定 · 点位叠加 · 文本结果"),
            "ChessboardDynamicProcess" => ("动态棋盘格", "解析动态棋盘格结果，适合运行时生成点位的棋盘格对比度评价。", "动态点位 · 对比度 · 阈值判定 · 图形叠加"),
            "DistortionProcess" => ("畸变", "解析固定点位的畸变测量结果，计算并显示几何畸变数据。", "畸变计算 · 阈值判定 · 点位叠加 · 文本结果"),
            "DistortionDynamicProcess" => ("动态畸变", "解析动态点位的畸变测量结果，适配点位数量或布局变化的测试。", "动态点位 · 畸变计算 · 图形叠加 · 文本结果"),
            "FieldOfViewProcess" => ("视场角", "解析视场角关键结果，计算水平、垂直及对角视场并显示边界。", "FOV 计算 · 阈值判定 · 边界叠加 · 结构化结果"),
            "LuminanceChromaticityProcess" => ("亮色度", "解析关键点亮度与色度结果，用于亮度、色坐标及均匀性评价。", "亮度 · 色度 · 均匀性 · 点位叠加"),
            "LuminanceChromaticityYWProcess" => ("YW亮色度（12X7 + 8X7）", "分别解析YW的12X7与8X7两组POI，并直接计算平均亮度、亮度均匀性和色度均匀性。", "双POI组 · 本地均匀性计算 · 独立Recipe · 强类型Key"),
            "MTFProcess" => ("MTF 通用", "解析通用 MTF 结果，按测量点输出清晰度评价。", "MTF 解析 · 阈值判定 · 区域叠加 · 文本结果"),
            "VRMtfPartitionProcess" => ("VR MTF 分区", "按自然点名顺序组成方形网格，计算互斥A/B/C/D区域的最小值、最大值与平均值。", "VR圆环分区 · 12项独立Recipe · 独立输出Key · 原始点叠加"),
            "MTFHProcess" => ("MTF 058-H（横条纹）", "解析058测试点位方案的横条纹MTF结果。", "横条纹 · 058点位 · 固定区域 · 独立阈值"),
            "MTFVProcess" => ("MTF 058-V（竖条纹）", "解析058测试点位方案的竖条纹MTF结果。", "竖条纹 · 058点位 · 固定区域 · 独立阈值"),
            "MTFH07Process" => ("MTFH07（横条纹）", "解析07测试点位方案的横条纹结果；中心0F和四角0.7F分别配置解析Key与Recipe。", "横条纹 · 5个固定点位 · 逐点Recipe · 独立输出Key"),
            "MTFV07Process" => ("MTFV07（竖条纹）", "解析07测试点位方案的竖条纹结果；中心0F和四角0.7F分别配置解析Key与Recipe。", "竖条纹 · 5个固定点位 · 逐点Recipe · 独立输出Key"),
            "MTFHVProcess" => ("MTF-HV 0368（特殊图案）", "解析0368测试点位方案的HV特殊图案结果。", "HV特殊图案 · 0368点位 · 阈值判定 · 区域叠加"),
            "MTFHVDynamicProcess" => ("动态 MTF-HV（特殊图案）", "解析HV特殊图案的动态测量区域；它不是横条纹与竖条纹流程的合并。", "HV特殊图案 · 动态区域 · 双向特征 · 独立Key"),
            "MTFHV048Process" => ("MTF-HV 048（特殊图案）", "解析048测试点位方案的HV特殊图案结果。", "HV特殊图案 · 048点位 · 阈值判定 · 区域叠加"),
            "MTFHV0478_5Process" => ("MTFHV 0478_5", "解析 SZ 特殊图卡的 11 个点，按 0F、0.4F、0.7F、0.85F 分别判定水平和垂直 MTF。", "11 点 · 四视场独立限值 · SZ CSV"),
            "MTFHV058Process" => ("MTF-HV 058（特殊图案）", "解析058测试点位方案的HV特殊图案结果。", "HV特殊图案 · 058点位 · 阈值判定 · 区域叠加"),
            "RgbCrossProcess" => ("十字 RGB 分离", "读取十字测量 JSON，绘制 RGB 边缘；默认只测量，可由本项目配置分离判定。", "单十字/矩阵 · JSON 解析 · RGB 边缘叠加 · 可选判定"),
            "WhiteFrameChromaticAberrationProcess" => ("白框横向色差", "解析黑底白框同侧红蓝角度分离，可判定指定侧或左右较大值。", "Δa · 角度标定 · 独立 Recipe · 严格上限"),
            "OpticCenterProcess" => ("光学中心", "解析固定点位光学中心结果，用于中心偏移及位置评价。", "中心定位 · 偏移评价 · 阈值判定 · 文本结果"),
            "OpticCenterLuxProcess" => ("光学中心（回包）", "复用光学中心解析与判定，选择此类型即可从本次流程结果生成三轴回包。", "光学中心 · 实例Recipe · 回包接口 · 本次结果快照"),
            "OpticCenterDynamicProcess" => ("动态光学中心", "解析动态点位光学中心结果，适配运行时变化的中心定位流程。", "动态点位 · 中心定位 · 偏移评价 · 文本结果"),
            "PoiDynamicProcess" => ("动态 POI", "解析动态 POI 测量结果，用于运行时生成点位的亮色度展示。", "动态点位 · POI 解析 · 图形叠加 · 文本结果"),
            "StrayLightProcess" => ("杂散光", "按主像和杂散光平均亮度计算比值。配置背景光时扣除背景，留空时按 0 计算。", "POI 分组 · 比值判定 · SZ CSV"),
            "DetectScreenDefectsProcess" => ("屏幕缺陷", "解析屏幕缺陷算法结果，显示缺陷类型、位置、尺寸及缺陷区域。", "缺陷解析 · 缺陷列表 · 区域叠加 · 结构化结果"),
            "RingGhostProcess" => ("圆环鬼影", "解析本地圆环鬼影测量；正常未检出输出 0，对外输出 GMR1、GMR2。", "GMR1/GMR2 · 百分比 · 独立 Recipe · 测量区域叠加"),
            "White51Process" => ("White 51", "按画面输出水平、垂直和对角视场角，默认使用 W51 并保留兼容字段。", "视场角 · 输出 Key · W51 配方 · 边界叠加"),
            "White255Process" => ("White 255", "解析 White 255 点位结果，用于高密度白画面亮色度及均匀性评价。", "255 点位 · 亮色度 · 均匀性 · 点位叠加"),
            "AOIProcess" => ("OLED AOI", "解析 OLED AOI 检测结果，用于画面异常、缺陷与检测状态的综合评价。", "AOI 结果解析 · 缺陷判定 · 图形展示 · 结构化结果"),
            "DemuraProcess" => ("Demura", "执行并解析 Demura 补偿流程，包括测量数据准备、补偿文件生成与设备交互。", "数据准备 · 补偿文件生成/合并 · 设备通信 · 统计结果"),
            "DemuraAoiProcess" => ("Demura AOI", "解析 Demura AOI 检测结果并按配方完成缺陷评价与结构化输出。", "Demura 缺陷解析 · 配方判定 · 文本结果 · 结构化结果"),
            _ => (typeName, $"使用 {typeName} 解析对应流程结果。", "结果解析 · 结果展示")
        };
    }
}
