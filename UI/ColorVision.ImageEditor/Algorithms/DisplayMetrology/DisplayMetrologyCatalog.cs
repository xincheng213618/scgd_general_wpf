// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;

namespace ColorVision.ImageEditor.Algorithms;

public static class DisplayMetrologyIds
{
    public static readonly AlgorithmId RgbRegistration = new("colorvision.display.rgb-registration");
    public static readonly AlgorithmId RgbCrossRegistration = new("colorvision.display.rgb-cross-registration");
    public static readonly AlgorithmId WhiteFrameChromaticAberration = new("colorvision.display.white-frame-chromatic-aberration");
    public static readonly AlgorithmId Ghost = new("colorvision.display.ghost-measurement");
    public static readonly AlgorithmId RingGhost = new("colorvision.display.ring-ghost-measurement");
    public static readonly AlgorithmId TrailingWidth = new("colorvision.display.trailing-width");
    public static readonly AlgorithmId LineGhost = new("colorvision.display.line-ghost");
    public static readonly AlgorithmId Defects = new("colorvision.display.defects");
    public static readonly AlgorithmId Dust = new("colorvision.display.dust-detection");
    public static readonly AlgorithmId Binocular = new("colorvision.display.binocular-quality");
    public static readonly AlgorithmId Eyebox = new("colorvision.display.eyebox-scan");
    public static readonly AlgorithmId FieldSfr = new("colorvision.display.field-sfr");
    public static IReadOnlySet<AlgorithmId> All { get; } = new HashSet<AlgorithmId>
        { RgbRegistration, RgbCrossRegistration, WhiteFrameChromaticAberration, Ghost, RingGhost, TrailingWidth, LineGhost, Defects, Dust, Binocular, Eyebox, FieldSfr };
}

internal static class DisplayMetrologyCatalog
{
    internal const AlgorithmHostCapabilities Capabilities = AlgorithmHostCapabilities.Interactive
        | AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Deterministic
        | AlgorithmHostCapabilities.Flow;

    internal static void Register(AlgorithmCatalog catalog)
    {
        Add(catalog, DisplayMetrologyIds.RgbRegistration, "RGB 图案套色", new RgbRegistrationParameters(), 1, 1, 2, AlgorithmMenuGroups.ColorRegistration, "Algorithm_RgbRegistration");
        Add(catalog, DisplayMetrologyIds.RgbCrossRegistration, "十字 RGB 分离", new RgbCrossRegistrationParameters(), 1, 1, 1, AlgorithmMenuGroups.ColorRegistration, "Algorithm_RgbCross");
        Add(catalog, DisplayMetrologyIds.WhiteFrameChromaticAberration, "白框横向色差", new WhiteFrameChromaticAberrationParameters(), 1, 1, 3, AlgorithmMenuGroups.ColorRegistration, "Algorithm_WhiteFrameChromaticAberration");
        Add(catalog, DisplayMetrologyIds.Ghost, "鬼影与杂散光评价", new GhostMeasurementParameters(), 1, 1, 4, AlgorithmMenuGroups.Defects, "Algorithm_GhostMetrology");
        Add(catalog, DisplayMetrologyIds.RingGhost, "圆环鬼影亮度比", new RingGhostMeasurementParameters(), 1, 1, 5, AlgorithmMenuGroups.Defects, "Algorithm_RingGhostMetrology");
        Add(catalog, DisplayMetrologyIds.TrailingWidth, "方块拖尾宽度", new TrailingWidthParameters(), 1, 1, 6, AlgorithmMenuGroups.Defects, "Algorithm_TrailingWidth");
        Add(catalog, DisplayMetrologyIds.LineGhost, "五点重影检测（线图）", new LineGhostParameters(), 1, 1, 7, AlgorithmMenuGroups.Defects, "Algorithm_LineGhost");
        Add(catalog, DisplayMetrologyIds.Defects, "亮暗点 / 线缺陷 / Mura", new DisplayDefectParameters(), 1, 1, 2, AlgorithmMenuGroups.Defects, "Algorithm_DisplayDefects");
        Add(catalog, DisplayMetrologyIds.Dust, "灰尘 / 脏污检测", new DustDetectionParameters(), 1, 1, 3, AlgorithmMenuGroups.Defects, "Algorithm_DustDetection");
        Add(catalog, DisplayMetrologyIds.Binocular, "左右眼对准与信号一致性", new BinocularQualityParameters(), 2, 2, 2, AlgorithmMenuGroups.Stereo, "Algorithm_BinocularQuality");
        Add(catalog, DisplayMetrologyIds.Eyebox, "Eyebox 扫描评价", new EyeboxScanParameters(), 4, 81, 3, AlgorithmMenuGroups.Stereo, "Algorithm_Eyebox");
        Add(catalog, DisplayMetrologyIds.FieldSfr, "全视场斜边 SFR", new FieldSfrParameters(), 1, 1, 3, AlgorithmMenuGroups.ImageQuality, "Algorithm_FieldSfr");
    }

    private static void Add(AlgorithmCatalog catalog, AlgorithmId id, string name, IAlgorithmParameters parameters, int minimum, int maximum, int order, AlgorithmInteractiveGroupPresentation group, string resourceKey)
    {
        var fields = parameters.GetType().GetProperties().Where(p => p.CanWrite && p.GetCustomAttribute<BrowsableAttribute>()?.Browsable != false).Select(p => new AlgorithmParameterField(
            p.Name, p.PropertyType.Name, AlgorithmJson.ToElement(p.GetValue(parameters)),
            Description: p.GetCustomAttribute<DescriptionAttribute>()?.Description ?? p.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName)).ToArray();
        bool whiteFrame = id == DisplayMetrologyIds.WhiteFrameChromaticAberration;
        bool supportsRoi = whiteFrame || id == DisplayMetrologyIds.RgbCrossRegistration || id == DisplayMetrologyIds.TrailingWidth || id == DisplayMetrologyIds.LineGhost;
        bool requiresColor = whiteFrame || id == DisplayMetrologyIds.RgbRegistration || id == DisplayMetrologyIds.RgbCrossRegistration;
        var formats = Enum.GetValues<AlgorithmImageFormat>().Where(f => (!requiresColor || f.Channels() >= 3)
            && (!whiteFrame || !f.IsFloatingPoint())
            && (id != DisplayMetrologyIds.Dust || f.Channels() <= 3)).ToHashSet();
        catalog.Register(new AlgorithmDescriptor(id, id == DisplayMetrologyIds.RgbCrossRegistration ? new AlgorithmVersion(1, 6, 3)
            : id == DisplayMetrologyIds.RingGhost ? new AlgorithmVersion(1, 4, 0)
            : id == DisplayMetrologyIds.TrailingWidth ? new AlgorithmVersion(1, 3, 0)
            : id == DisplayMetrologyIds.LineGhost ? new AlgorithmVersion(1, 4, 0)
            : id == DisplayMetrologyIds.FieldSfr ? new AlgorithmVersion(1, 1, 0)
            : id == DisplayMetrologyIds.Dust ? new AlgorithmVersion(1, 0, 1)
            : whiteFrame ? new AlgorithmVersion(1, 2, 0) : new AlgorithmVersion(1, 0, 0), name, "显示计量",
            whiteFrame ? "定位黑底白框（含曲边/非完整四边形）的三通道线条，支持矩形 ROI，输出原图像素位置和水平色差角。"
                : id == DisplayMetrologyIds.FieldSfr ? "优先使用校正亮度 Y，未校正时按原通道和解码指数测量。双击分区行查看 SFR 曲线和 MTF50。"
                : id == DisplayMetrologyIds.LineGhost ? "优先使用校正亮度 Y，未校正图使用 G 通道或灰度。选区须含五点。竖线测列间距，横线测行间距。双击结果点位查看曲线。0 px 表示未分辨出稳定副线。"
                : id == DisplayMetrologyIds.TrailingWidth ? "优先使用校正亮度 Y，未校正图使用 G 通道或灰度。自动定位方块阵列或按 POI 逐点测量。按列均值测左右，按行均值测上下，分别输出四边的过渡宽度（原图 px），阈值默认 30%～80%。"
                : "离线图案评价；输出像素坐标与相对信号，不附带客户 Recipe、量产合格判定或绝对光度标定。", parameters.GetType(),
            new AlgorithmParameterSchema(1, fields, AlgorithmJson.ToElement(parameters)), formats,
            Capabilities | (supportsRoi ? AlgorithmHostCapabilities.Roi : AlgorithmHostCapabilities.None) | (maximum > 1 ? AlgorithmHostCapabilities.MultiInput : 0), minimum, maximum,
            SupportsRectangleRoi: supportsRoi,
            OutputFormats: new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 }, OutputFormatPolicy: "analysis-only; masks=gray8")
        {
            ResultSemantics = AlgorithmResultSemantics.Analysis,
            Presentation = new AlgorithmPresentationMetadata(InteractiveEntries:
                [new AlgorithmInteractivePresentation(id.Value, order, name + "...", resourceKey) { Group = group }]),
        });
    }
}
