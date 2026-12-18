using ColorVision.UI;
using Conoscope.ApplicationServices;
using System;
using System.Globalization;
using System.Linq;
using System.Windows.Media;

namespace Conoscope.Core;

// Draft values can be edited freely. The host sees a complete section before any live
// profile, listener or renderer is touched. Existing profile objects keep their bindings.
internal sealed class ConoscopeSettingsEdit
{
    private readonly ConoscopeConfig config;
    internal ConoscopeConfig Draft { get; } = new();
    internal bool CurrentModelGeometryChanged { get; private set; }
    internal bool CurrentModelViewSettingsChanged { get; private set; }

    internal ConoscopeSettingsEdit(ConoscopeConfig config)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        CopyEditableSettings(config, Draft);
    }

    internal void RestoreDefaults()
    {
        CopyGeneralSettings(new ConoscopeConfig(), Draft);
        CopyProfile(ConoscopeModelProfile.CreateDefault(Draft.CurrentModel), Draft.CurrentModelProfile);
    }

    internal ConfigSavePublicationStatus Apply(IConfigService service, out string error)
    {
        UpdateCurrentModelChangeFlags();
        var candidate = CreateCandidate(config, Draft);
        return ConoscopeConfigPersistence.SaveAndApply(service, candidate, () => CopyEditableSettings(candidate, config), out error);
    }

    // References, ND calibration and advanced export are owned by other operations.
    // Read their latest values at commit, including changes made while the dialog was open.
    internal static ConoscopeConfig CreateCandidate(ConoscopeConfig current, ConoscopeConfig? edited = null)
    {
        ConoscopeConfig candidate = new()
        {
            ModelProfiles = [],
            ColorDifferenceReferenceMode = current.ColorDifferenceReferenceMode,
            ColorDifferenceCustomU = current.ColorDifferenceCustomU,
            ColorDifferenceCustomV = current.ColorDifferenceCustomV,
            ColorDifferenceReferenceUMatPath = current.ColorDifferenceReferenceUMatPath,
            ColorDifferenceReferenceVMatPath = current.ColorDifferenceReferenceVMatPath,
            ColorDifferenceReferenceDisplayName = current.ColorDifferenceReferenceDisplayName,
            ContrastReferenceKind = current.ContrastReferenceKind,
            ContrastBlackReferenceYMatPath = current.ContrastBlackReferenceYMatPath,
            ContrastBlackReferenceDisplayName = current.ContrastBlackReferenceDisplayName,
            ContrastWhiteReferenceYMatPath = current.ContrastWhiteReferenceYMatPath,
            ContrastWhiteReferenceDisplayName = current.ContrastWhiteReferenceDisplayName,
            NdCalibrationBindings = current.NdCalibrationBindings,
            AdvancedExport = current.AdvancedExport.Copy()
        };
        CopyEditableSettings(edited ?? current, candidate);
        return candidate;
    }

    private void UpdateCurrentModelChangeFlags()
    {
        ConoscopeModelProfile source = Draft.CurrentModelProfile;
        ConoscopeModelProfile? target = config.ModelProfiles.FirstOrDefault(item => item.ModelType == source.ModelType);
        if (target == null)
        {
            CurrentModelGeometryChanged = true;
            CurrentModelViewSettingsChanged = true;
            return;
        }

        CurrentModelGeometryChanged = source.MaxAngle != target.MaxAngle
            || source.CalculationDiameterPixels != target.CalculationDiameterPixels
            || source.ManualConoscopeCoefficient != target.ManualConoscopeCoefficient;
        CurrentModelViewSettingsChanged = CurrentModelGeometryChanged
            || !HaveEquivalentCoordinateAxis(source.CoordinateAxisParam, target.CoordinateAxisParam);
    }

    private static bool HaveEquivalentCoordinateAxis(ConoscopeCoordinateAxisParam left, ConoscopeCoordinateAxisParam right)
    {
        return left.IsInteractionEnabled == right.IsInteractionEnabled
            && left.MaxAngle == right.MaxAngle
            && left.ConoscopeCoefficient == right.ConoscopeCoefficient
            && left.CenterX == right.CenterX
            && left.CenterY == right.CenterY
            && left.AxisRadius == right.AxisRadius
            && left.AzimuthStep == right.AzimuthStep
            && left.PolarStep == right.PolarStep
            && left.LineWidth == right.LineWidth
            && HaveEquivalentBrush(left.AxisBrush, right.AxisBrush)
            && left.ReferenceMode == right.ReferenceMode
            && left.ReferenceAngle == right.ReferenceAngle
            && left.ReferenceRadiusAngle == right.ReferenceRadiusAngle
            && left.ReferenceHorizontalAngle == right.ReferenceHorizontalAngle
            && left.ReferenceVerticalAngle == right.ReferenceVerticalAngle
            && left.ReferenceLineWidth == right.ReferenceLineWidth
            && HaveEquivalentBrush(left.ReferenceBrush, right.ReferenceBrush)
            && left.IsMaskVisible == right.IsMaskVisible
            && left.MaskOpacity == right.MaskOpacity
            && left.MaskColor == right.MaskColor
            && left.IsTextVisible == right.IsTextVisible
            && left.FontSize == right.FontSize
            && HaveEquivalentBrush(left.TextBrush, right.TextBrush);
    }

    private static bool HaveEquivalentBrush(Brush left, Brush right)
    {
        return string.Equals(
            left.ToString(CultureInfo.InvariantCulture),
            right.ToString(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static void CopyEditableSettings(ConoscopeConfig source, ConoscopeConfig target)
    {
        CopyGeneralSettings(source, target);
        foreach (ConoscopeModelProfile sourceProfile in source.ModelProfiles)
        {
            ConoscopeModelProfile? targetProfile = target.ModelProfiles.FirstOrDefault(item => item.ModelType == sourceProfile.ModelType);
            if (targetProfile == null)
            {
                targetProfile = ConoscopeModelProfile.CreateDefault(sourceProfile.ModelType);
                target.ModelProfiles.Add(targetProfile);
            }

            CopyProfile(sourceProfile, targetProfile);
        }

        target.CurrentModel = source.CurrentModel;
    }

    private static void CopyGeneralSettings(ConoscopeConfig source, ConoscopeConfig target)
    {
        target.DisplayChannel = source.DisplayChannel;
        target.PseudoColorMap = source.PseudoColorMap;
        target.UsePseudoColor = source.UsePseudoColor;
        target.UsePseudoColorRangeLimit = source.UsePseudoColorRangeLimit;

        target.ApplyFilterOnOpen = source.ApplyFilterOnOpen;
        target.ClampNonPositiveXyzOnLoad = source.ClampNonPositiveXyzOnLoad;
        target.FilterType = source.FilterType;
        target.FilterKernelSize = source.FilterKernelSize;
        target.FilterSigma = source.FilterSigma;
        target.FilterD = source.FilterD;
        target.FilterSigmaColor = source.FilterSigmaColor;
        target.FilterSigmaSpace = source.FilterSigmaSpace;
        target.DustRemovalEnabled = source.DustRemovalEnabled;
        target.DustRemovalMode = source.DustRemovalMode;
        target.DustThresholdPercent = source.DustThresholdPercent;
        target.DustMinArea = source.DustMinArea;
        target.DustMaxArea = source.DustMaxArea;
        target.DustRepairRadius = source.DustRepairRadius;

        target.CurrentCurveExportStepDegrees = source.CurrentCurveExportStepDegrees;
        target.CurrentCurveExportIncludeMetadata = source.CurrentCurveExportIncludeMetadata;
        target.ExportDecimalPlaces = source.ExportDecimalPlaces;
    }

    private static void CopyProfile(ConoscopeModelProfile source, ConoscopeModelProfile target)
    {
        target.ModelType = source.ModelType;
        target.DisplayName = source.DisplayName;
        target.MaxAngle = source.MaxAngle;
        target.CalculationDiameterPixels = source.CalculationDiameterPixels;
        target.ManualConoscopeCoefficient = source.ManualConoscopeCoefficient;
        target.HasObservationCamera = source.HasObservationCamera;
        target.ObservationCameraScaleCoefficient = source.ObservationCameraScaleCoefficient;
        target.ObservationCameraCenterX = source.ObservationCameraCenterX;
        target.ObservationCameraCenterY = source.ObservationCameraCenterY;
        CopyCoordinateAxis(source.CoordinateAxisParam, target.CoordinateAxisParam);
    }

    private static void CopyCoordinateAxis(ConoscopeCoordinateAxisParam source, ConoscopeCoordinateAxisParam target)
    {
        target.IsInteractionEnabled = source.IsInteractionEnabled;
        target.MaxAngle = source.MaxAngle;
        target.ConoscopeCoefficient = source.ConoscopeCoefficient;
        target.CenterX = source.CenterX;
        target.CenterY = source.CenterY;
        target.AxisRadius = source.AxisRadius;
        target.AzimuthStep = source.AzimuthStep;
        target.PolarStep = source.PolarStep;
        target.LineWidth = source.LineWidth;
        target.AxisBrush = source.AxisBrush.CloneCurrentValue();
        target.ReferenceMode = source.ReferenceMode;
        target.ReferenceAngle = source.ReferenceAngle;
        target.ReferenceRadiusAngle = source.ReferenceRadiusAngle;
        target.ReferenceHorizontalAngle = source.ReferenceHorizontalAngle;
        target.ReferenceVerticalAngle = source.ReferenceVerticalAngle;
        target.ReferenceLineWidth = source.ReferenceLineWidth;
        target.ReferenceBrush = source.ReferenceBrush.CloneCurrentValue();
        target.IsMaskVisible = source.IsMaskVisible;
        target.MaskOpacity = source.MaskOpacity;
        target.MaskColor = source.MaskColor;
        target.IsTextVisible = source.IsTextVisible;
        target.FontSize = source.FontSize;
        target.TextBrush = source.TextBrush.CloneCurrentValue();
    }
}
