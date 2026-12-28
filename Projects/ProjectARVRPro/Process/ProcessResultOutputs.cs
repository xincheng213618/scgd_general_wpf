using ProjectARVRPro.Process.AOI;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.BlackLuminance;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Demura;
using ProjectARVRPro.Process.DemuraAOI;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.MTF.MTF048;
using ProjectARVRPro.Process.MTF.MTF07.MTFH;
using ProjectARVRPro.Process.MTF.MTF07.MTFV;
using ProjectARVRPro.Process.MTF.MTFH;
using ProjectARVRPro.Process.MTF.MTFHV;
using ProjectARVRPro.Process.MTF.MTFHV0478_5;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.MTF.MTFV;
using ProjectARVRPro.Process.MTF.VRPartition;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.POI;
using ProjectARVRPro.Process.ScreenDefects;
using ProjectARVRPro.Process.W255;
using ProjectARVRPro.Process.W51;
using Result = ProjectARVRPro.ObjectiveTestResult;

namespace ProjectARVRPro.Process;

internal readonly record struct ProcessResultOutput(string PropertyName, string? Key = null);

internal static class ProcessResultOutputs
{
    // 标准 ProjectARVRResult.Data 中本步骤写入的字段。使用执行实例，以保留组内同名 MTF 的实际 Key。
    internal static IReadOnlyList<ProcessResultOutput> Get(IProcess process) => process switch
    {
        LuminanceChromaticityProcess p => Keyed(nameof(Result.LuminanceChromaticityTestResults),
            p.Config.GetOutputKey(), nameof(Result.W255TestResult), "White"),
        LuminanceChromaticityYWProcess p => [new(nameof(Result.LuminanceChromaticityYWTestResults), p.Config.GetOutputKey())],
        White255Process => [new(nameof(Result.W255TestResult))],
        BlackProcess p => Keyed(nameof(Result.BlackTestResults), p.Config.GetOutputKey(), nameof(Result.BlackTestResult), BlackProcessConfig.DefaultKey),
        BlackLuminanceProcess => [Dynamic(BlackLuminanceProcess.OutputKey)],
        PoiDynamicProcess p => [new(nameof(Result.DynamicPoixyuvDatas), p.GetOutputName())],
        StrayLightProcess p => StrayLight(p),

        FieldOfViewProcess p => Keyed(nameof(Result.FieldOfViewTestResults), p.Config.GetOutputKey(), nameof(Result.W51TestResult), "White"),
        White51Process p => White51(p.Config.GetOutputKey()),
        FieldOfViewCrossProcess p => [.. White51(p.FovKey), .. Center(p.CenterKey)],
        OpticCenterProcess p => Center(p.Config.GetOutputKey()),
        OpticCenterDynamicProcess p => Center(OpticCenterProcessConfig.NormalizeKey(p.Config.Name)),
        DistortionProcess p => DistortionOutputs(p.Config.GetOutputKey()),
        DistortionDynamicProcess p => DistortionOutputs(DistortionProcessConfig.NormalizeKey(p.Config.Name)),
        ChessboardProcess p => ChessboardOutputs(p.Config.GetOutputKey()),
        ChessboardDynamicProcess p => ChessboardOutputs(p.Config.GetOutputKey()),
        RgbCrossProcess p => [new(nameof(Result.DynamicRgbCrossResults), p.OutputKey)],
        WhiteFrameChromaticAberrationProcess p => [Dynamic(p.OutputKey)],

        MTFProcess p => [Dynamic(p.OutputKey)],
        VRMtfPartitionProcess p => [Dynamic(p.Config.GetOutputKey())],
        MTFHProcess p => [Dynamic(p.Config.GetOutputName())],
        MTFVProcess p => [Dynamic(p.Config.GetOutputName())],
        MTF048Process p => [Dynamic(p.OutputKey), new(nameof(Result.Mtf048))],
        MTFH07Process p => [new(nameof(Result.MTFH07TestResults), p.Config.GetOutputKey())],
        MTFV07Process p => [new(nameof(Result.MTFV07TestResults), p.Config.GetOutputKey())],
        MTFHVProcess => [new(nameof(Result.MTFHVTestResult))],
        MTFHV048Process => [new(nameof(Result.MTFHV048TestResults))],
        MTFHV0478_5Process p => [new(nameof(Result.MTFHV0478_5TestResults), p.Config.GetOutputKey())],
        MTFHV058Process p => p.GetOutputName() is { Length: > 0 } key
            ? [new(nameof(Result.DynamicMTFHV058TestResults), key)]
            : [new(nameof(Result.MTFHV058TestResults))],

        DetectScreenDefectsProcess p => [new(nameof(Result.DynamicScreenDefectResults), p.GetOutputName())],
        RingGhostProcess p => [new(nameof(Result.RingGhostTestResults), p.OutputKey)],
        LineGhostProcess p => [new(nameof(Result.LineGhostTestResults), p.Config.GetOutputKey())],
        TrailingWidthProcess p => [new(nameof(Result.TrailingWidthTestResults), p.OutputKey)],
        AOIProcess p => [Dynamic(p.Config.Name)],
        DemuraAoiProcess p => [Dynamic(p.Config.Name)],
        DemuraProcess p => [new(nameof(Result.DemuraTestResults), p.Config.Name), Dynamic(p.Config.Name)],
        _ => []
    };

    private static ProcessResultOutput Dynamic(string key) => new(nameof(Result.DynamicTestResults), key);

    private static ProcessResultOutput[] Keyed(string property, string key, string singleProperty, params string[] singleKeys) =>
        singleKeys.Any(candidate => KeyedTestResultDictionary.IsKey(key, candidate))
            ? [new(property, key), new(singleProperty)]
            : [new(property, key)];

    // White51Process.Publish 同时兼容 W51 和 KeyedTestResultWriter 的 White。
    private static ProcessResultOutput[] White51(string key) =>
        Keyed(nameof(Result.FieldOfViewTestResults), key, nameof(Result.W51TestResult), W51ProcessConfig.DefaultKey, "White");

    private static ProcessResultOutput[] Center(string key) =>
        Keyed(nameof(Result.OpticCenterTestResults), key, nameof(Result.OpticCenterTestResult), OpticCenterProcessConfig.DefaultKey);

    private static ProcessResultOutput[] DistortionOutputs(string key) =>
        Keyed(nameof(Result.DistortionTestResults), key, nameof(Result.DistortionTestResult), DistortionProcessConfig.DefaultKey);

    private static ProcessResultOutput[] ChessboardOutputs(string key) =>
        Keyed(nameof(Result.ChessboardTestResults), key, nameof(Result.ChessboardTestResult), ChessboardProcessConfig.DefaultKey);

    private static ProcessResultOutput[] StrayLight(StrayLightProcess process)
    {
        string key = process.GetOutputKey();
        return [new(nameof(Result.StrayLightTestResults), key),
            .. process.GetPoiOutputKeys(key).Select(name => new ProcessResultOutput(nameof(Result.DynamicPoixyuvDatas), name))];
    }
}
