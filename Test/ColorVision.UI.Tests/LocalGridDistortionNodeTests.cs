using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.Distortion2;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class LocalGridDistortionNodeTests
{
    [Fact]
    public void PoiSearchRegionOverridesFixedBoundsAndReloadsEveryRun()
    {
        CVStartCFC action = CreateAction();
        int reads = 0;
        FakeServices services = new()
        {
            LoadSearchRegionTemplateHandler = name =>
            {
                Assert.Equal("发光区", name);
                return new Int32Rect(5 + reads++, 6, 40, 30);
            },
            DetectHandler = (_, roi, _) =>
            {
                Assert.Equal(4 + reads, roi.X);
                Assert.Equal(6, roi.Y);
                Assert.Equal(40, roi.Width);
                Assert.Equal(30, roi.Height);
                return CreateDetection();
            },
            PersistHandler = request =>
            {
                JObject audit = JObject.FromObject(request.Parameters);
                Assert.Equal("发光区", audit.Value<string>("SearchRegionPoiTemplate"));
                Assert.Equal(4 + reads, audit["SearchRegion"]!.Value<int>("X"));
                return new() { MasterId = 73, ResultFilePath = @"C:\result.json" };
            }
        };
        LocalGridDistortionNode node = new(services) { SearchRegion = new Int32Rect(100, 100, 10, 10), SearchRegionPoiTemplate = " 发光区 " };
        try
        {
            node.ExecuteSynchronously(action);
            node.ExecuteSynchronously(action);
            Assert.Equal(2, reads);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidPoiSearchRegionStopsBeforeDetection(bool outOfBounds)
    {
        CVStartCFC action = CreateAction();
        FakeServices services = new()
        {
            LoadSearchRegionTemplateHandler = _ => outOfBounds ? new Int32Rect(50, 40, 40, 30) : throw new InvalidOperationException("找不到搜索区域关注点模板")
        };
        LocalGridDistortionNode node = new(services) { SearchRegionPoiTemplate = "错误模板" };
        try
        {
            Assert.ThrowsAny<Exception>(() => node.ExecuteSynchronously(action));
            Assert.Equal(0, services.DetectCount);
            Assert.Equal(0, services.PersistCount);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void TypedConfigurationRoundTripsAndNodeHasOneImageInput()
    {
        LocalGridDistortionNode node = new();
        node.Create();
        Assert.Equal("LocalGridDistortion", node.NodeType);
        Assert.Equal("点阵畸变", node.Title);
        Assert.Equal(["IN"], node.GetAllInputOptions().Select(option => option.Text));
        Assert.Equal(["OUT"], node.GetAllOutputOptions().Select(option => option.Text));
        Assert.Equal(3, node.ExpectedRows);
        Assert.Equal(3, node.ExpectedCols);
        Assert.True(node.BrightTarget);
        Assert.Equal(0.02, node.MinimumContrast);
        Assert.Equal(Int32Rect.Empty, node.SearchRegion);
        node.ExpectedRows = 7;
        node.ExpectedCols = 9;
        node.BrightTarget = false;
        node.MinimumContrast = 0.04;
        node.SearchRegionPoiTemplate = "发光区";
        node.SearchRegion = new Int32Rect(10, 20, 400, 300);
        node.ResultDirectory = @"C:\results\distortion";
        LocalGridDistortionNode restored = new();
        restored.Create();
        Dictionary<string, byte[]> state = ParseState(node.GetSaveData());
        state["PublishOpticalEstimate"] = BitConverter.GetBytes(false);
        restored.OnLoadNode(state);
        Assert.Equal(node.ExpectedRows, restored.ExpectedRows);
        Assert.Equal(node.ExpectedCols, restored.ExpectedCols);
        Assert.False(restored.BrightTarget);
        Assert.Equal(node.MinimumContrast, restored.MinimumContrast);
        Assert.Equal(node.SearchRegion, restored.SearchRegion);
        Assert.Equal(node.SearchRegionPoiTemplate, restored.SearchRegionPoiTemplate);
        Assert.Equal(node.ResultDirectory, restored.ResultDirectory);
        Assert.False(ParseState(restored.GetSaveData()).ContainsKey("PublishOpticalEstimate"));
    }

    [Fact]
    public void LegacyNodeStateWithoutTargetPolarityDefaultsToBrightScreen()
    {
        LocalGridDistortionNode original = new() { BrightTarget = false };
        original.Create();
        Dictionary<string, byte[]> state = ParseState(original.GetSaveData());
        Assert.True(state.Remove(nameof(LocalGridDistortionNode.BrightTarget)));
        LocalGridDistortionNode restored = new();
        restored.Create();
        restored.OnLoadNode(state);
        Assert.True(restored.BrightTarget);
    }

    [Theory]
    [InlineData("Standard", "OppositeEdgeMean")]
    [InlineData("Half", "LegacyThreeSpanMean")]
    public void LegacyOutputSelectionsAreIgnoredAndNotResaved(string tvFormula, string point9Formula)
    {
        LocalGridDistortionNode original = new();
        original.Create();
        Dictionary<string, byte[]> state = ParseState(original.GetSaveData());
        state["TvFormula"] = Encoding.UTF8.GetBytes(tvFormula);
        state["Point9Formula"] = Encoding.UTF8.GetBytes(point9Formula);
        LocalGridDistortionNode restored = new();
        restored.Create();
        restored.OnLoadNode(state);
        Assert.Null(typeof(LocalGridDistortionNode).GetProperty("TvFormula"));
        Assert.Null(typeof(LocalGridDistortionNode).GetProperty("Point9Formula"));
        Dictionary<string, byte[]> saved = ParseState(restored.GetSaveData());
        Assert.DoesNotContain("TvFormula", saved.Keys);
        Assert.DoesNotContain("Point9Formula", saved.Keys);
        Assert.Equal(state["NodeID"], saved["NodeID"]);
    }

    [Fact]
    public void MemoryExecutionPreservesPixelsAndSnapshotsConfigurationBeforePersistenceAndPublish()
    {
        CVStartCFC action = CreateAction();
        Assert.True(action.TryGetCurrentFrame(out LocalFlowFrame? frame));
        frame!.MasterId = 73;
        using LocalFlowFrameLease lease = frame.Acquire();
        byte[] pixels = Enumerable.Repeat((byte)37, 64 * 48).ToArray();
        Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
        GridDistortionResult detection = CreateDetection(7, 7);
        LocalGridDistortionPersistenceRequest? persisted = null;
        List<string> events = [];
        LocalGridDistortionNode? node = null;
        FakeServices services = new()
        {
            DetectHandler = (image, roi, options) =>
            {
                events.Add("Detect");
                Assert.Equal(lease.RawPointer, image.pData);
                Assert.Equal(64, image.cols);
                Assert.Equal(48, image.rows);
                Assert.Equal(7, options.ExpectedRows);
                Assert.Equal(7, options.ExpectedCols);
                Assert.False(options.BrightTarget);
                Assert.Equal(0, roi.Width);
                node!.ExpectedRows = 9;
                node.BrightTarget = true;
                node.MinimumContrast = 0.9;
                node.ResultDirectory = @"C:\changed";
                return detection;
            },
            PersistHandler = request =>
            {
                events.Add("Persist");
                persisted = request;
                Assert.False(action.Data.ContainsKey("LocalGridDistortionResult"));
                return new() { MasterId = 311, ResultFilePath = @"C:\results\grid.json" };
            },
            PublishHandler = request =>
            {
                events.Add("Publish");
                Assert.Equal(311, request.MasterId);
                Assert.Equal(311, Convert.ToInt32(action.Data["MasterId"]));
                Assert.Same(detection, action.Data["LocalGridDistortionResult"]);
            }
        };
        node = new(services)
        {
            ExpectedRows = 7, ExpectedCols = 7, BrightTarget = false, ResultDirectory = @"C:\initial"
        };
        try
        {
            LocalGridDistortionNodeResultData result = node.ExecuteSynchronously(action);
            Assert.Equal(["Detect", "Persist", "Publish"], events);
            Assert.Equal(73, result.SourceMasterId);
            Assert.Equal(9, result.MasterResultType);
            Assert.Equal(frame.FrameId.ToString("N"), result.FrameId);
            Assert.Equal(@"C:\initial", persisted!.ResultDirectory);
            JObject parameters = JObject.FromObject(persisted.Parameters);
            Assert.Equal(7, parameters["Options"]!.Value<int>("ExpectedRows"));
            Assert.False(parameters["Options"]!.Value<bool>("BrightTarget"));
            Assert.Equal(0.02, parameters["Options"]!.Value<double>("MinimumContrast"));
            Assert.True(parameters.Value<bool>("MemoryOnly"));
            Assert.False(parameters.Value<bool>("ImageRead"));
            Assert.Equal("percent", parameters.Value<string>("Units"));
            Assert.Same(result.Analysis, action.Data["LocalGridDistortionAnalysis"]);
            Assert.Same(result.Analysis, persisted.Analysis);
            Assert.Equal("Standard", parameters["OutputSelection"]!.Value<string>("TvFormula"));
            Assert.Equal("OppositeEdgeMean", parameters["OutputSelection"]!.Value<string>("Point9Formula"));
            Assert.Equal(result.Analysis.StandardTv.HorizontalPercent, action.Data["LocalGridDistortionHorizontalTvPercent"]);
            Assert.Equal(result.Analysis.StandardTv.VerticalPercent, action.Data["LocalGridDistortionVerticalTvPercent"]);
            Assert.Equal(result.Analysis.ReferencePoint9.KeystoneHorizontalPercent, action.Data["LocalGridDistortionKeystoneHorizontalPercent"]);
            Assert.Equal(result.Analysis.ReferencePoint9.KeystoneVerticalPercent, action.Data["LocalGridDistortionKeystoneVerticalPercent"]);
            JObject metrics = JObject.FromObject(action.Data["LocalGridDistortionMetrics"]);
            Assert.Equal(JObject.FromObject(result.Analysis.StandardTv).ToString(), metrics["TV"]!.ToString());
            Assert.Equal(JObject.FromObject(result.Analysis.ReferencePoint9).ToString(), metrics["Point9"]!.ToString());
            Assert.Same(result.Analysis.Geometry, action.Data["LocalGridDistortionGeometry"]);
            Assert.Equal(result.Analysis.Geometry.MaximumTiltDegrees, action.Data["LocalGridDistortionMaximumTiltDegrees"]);
            Assert.Equal(result.Analysis.Geometry.MaximumEdgeLengthDifferencePercent, action.Data["LocalGridDistortionMaximumEdgeLengthDifferencePercent"]);
            Assert.NotEqual(Math.Max(Math.Abs(result.Analysis.LegacyPoint9.KeystoneHorizontalPercent), Math.Abs(result.Analysis.LegacyPoint9.KeystoneVerticalPercent)), result.Analysis.Geometry.MaximumEdgeLengthDifferencePercent);
            Assert.Equal(result.Analysis.Geometry.MaximumTiltDegrees, parameters["Analysis"]!["Geometry"]!.Value<double>("MaximumTiltDegrees"));
            Assert.NotNull(parameters["Analysis"]?["Optical"]);
            Assert.False(action.Data.ContainsKey("DIFF_H"));
            byte[] after = new byte[pixels.Length];
            Marshal.Copy(lease.RawPointer, after, 0, after.Length);
            Assert.Equal(pixels, after);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void CieFrameBorrowsYPlaneAndKeepsSourceMaster()
    {
        CVStartCFC action = CreateAction(cie: true);
        action.TryGetCurrentFrame(out LocalFlowFrame? frame);
        frame!.MasterId = 84;
        using LocalFlowFrameLease lease = frame.Acquire();
        FakeServices services = new()
        {
            DetectHandler = (image, _, _) =>
            {
                Assert.Equal(IntPtr.Add(lease.CiePointer, 64 * 48 * sizeof(float)), image.pData);
                Assert.Equal(32, image.depth);
                Assert.Equal(1, image.channels);
                Assert.Equal(64 * sizeof(float), image.stride);
                return CreateDetection();
            }
        };
        try
        {
            LocalGridDistortionNodeResultData result = new LocalGridDistortionNode(services).ExecuteSynchronously(action);
            Assert.Equal(84, result.SourceMasterId);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpstreamImageResultTransfersLoadedFrameOnlyAfterSuccessfulPersistence(bool replacesCurrentImage)
    {
        string path = Path.GetTempFileName();
        CVStartCFC action = new("grid-file");
        LocalFlowFrame loaded = CreateFrame();
        LocalFlowFrame? previous = null;
        if (replacesCurrentImage)
        {
            previous = CreateFrame();
            previous.MasterId = 40;
            action.SetCurrentFrame(previous);
            action.MasterValue(null!, previous.MasterId, (int)CVCommCore.CVResultType.Camera_Img);
        }
        FakeServices services = new()
        {
            GetImageResultHandler = masterId => { Assert.Equal(41, masterId); return new MeasureResultImgModel { FileUrl = path }; },
            LoadFrameHandler = file => { Assert.Equal(path, file); return loaded; },
            PersistHandler = request =>
            {
                action.TryGetCurrentFrame(out LocalFlowFrame? pending);
                Assert.Same(previous, pending);
                Assert.Equal(path, request.ImageFilePath);
                Assert.True(JObject.FromObject(request.Parameters).Value<bool>("ImageRead"));
                return new() { MasterId = 303, ResultFilePath = @"C:\grid.json" };
            }
        };
        new CVTransAction(action).NodeFinished("Camera", JObject.FromObject(new
        {
            MasterId = 41, MasterResultType = (int)CVCommCore.CVResultType.Camera_Img,
        }));
        LocalGridDistortionNode node = new(services);
        node.OnLoadNode(new() { ["ImageFilePath"] = Encoding.UTF8.GetBytes(@"C:\missing-legacy-input.cvraw") });
        try
        {
            LocalGridDistortionNodeResultData result = node.ExecuteSynchronously(action);
            Assert.True(action.TryGetCurrentFrame(out LocalFlowFrame? current));
            Assert.Same(loaded, current);
            Assert.Equal(41, result.SourceMasterId);
        }
        finally { action.RuntimeResources.Dispose(); loaded.Dispose(); File.Delete(path); }
    }

    [Fact]
    public void MissingUpstreamDoesNotUseLegacyConfiguredFile()
    {
        string path = Path.GetTempFileName();
        CVStartCFC action = new("grid-missing");
        FakeServices services = new();
        LocalGridDistortionNode node = new(services);
        node.OnLoadNode(new() { ["ImageFilePath"] = Encoding.UTF8.GetBytes(path) });
        try
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => node.ExecuteSynchronously(action));
            Assert.Contains("加载图片", error.Message);
            Assert.Equal(0, services.DetectCount);
            Assert.Equal(0, services.PersistCount);
        }
        finally { action.RuntimeResources.Dispose(); File.Delete(path); }
    }

    [Fact]
    public void UnappliedDirectionFailsBeforeDetection()
    {
        CVStartCFC action = CreateAction(flip: CVImageFlipMode.X);
        FakeServices services = new();
        try
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => new LocalGridDistortionNode(services).ExecuteSynchronously(action));
            Assert.Contains("方向变换尚未完成", error.Message);
            Assert.Equal(0, services.DetectCount);
            Assert.Equal(0, services.PersistCount);
            Assert.Equal(0, services.PublishCount);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Theory]
    [InlineData(4, 7, 0.02)]
    [InlineData(7, 17, 0.02)]
    [InlineData(7, 7, -1)]
    [InlineData(7, 7, double.NaN)]
    public void InvalidProductConfigurationFailsBeforeLoading(int rows, int cols, double contrast)
    {
        FakeServices services = new();
        LocalGridDistortionNode node = new(services) { ExpectedRows = rows, ExpectedCols = cols, MinimumContrast = contrast };
        Assert.Throws<InvalidOperationException>(() => node.ExecuteSynchronously(new CVStartCFC("invalid-config")));
        Assert.Equal(0, services.DetectCount);
        Assert.Equal(0, services.PersistCount);
    }

    [Theory]
    [InlineData("IncompleteGrid")]
    [InlineData("ResultParseFailed")]
    [InlineData("NativeLibraryUnavailable")]
    public void RejectionPublishesFailedMasterWithoutOverwritingExistingMainResult(string failureStatus)
    {
        CVStartCFC action = CreateAction();
        action.Data["MasterId"] = 81;
        action.Data["MasterResultType"] = 22;
        action.Data["MasterValue"] = "existing-result";
        FakeServices services = new()
        {
            DetectHandler = (_, _, _) => GridDistortionResult.CreateFailure(failureStatus, "Detection cannot produce a usable grid"),
            PersistHandler = request =>
            {
                Assert.Equal(-1, request.ResultCode);
                Assert.Null(request.Result);
                Assert.Contains(failureStatus, request.ResultDescription);
                Assert.False(JObject.FromObject(request.Parameters)["Detection"]!.Value<bool>("Success"));
                return new() { MasterId = 401 };
            },
            PublishHandler = request => Assert.Equal(401, request.MasterId)
        };
        try
        {
            Assert.Throws<InvalidOperationException>(() => new LocalGridDistortionNode(services).ExecuteSynchronously(action));
            Assert.Equal(81, action.Data["MasterId"]);
            Assert.Equal(22, action.Data["MasterResultType"]);
            Assert.Equal("existing-result", action.Data["MasterValue"]);
            Assert.False(action.Data.ContainsKey("LocalGridDistortionResult"));
            Assert.Equal(1, services.PersistCount);
            Assert.Equal(1, services.PublishCount);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void AnalysisRejectsDegenerateCoordinatesThroughFailurePersistence()
    {
        CVStartCFC action = CreateAction();
        action.Data["MasterValue"] = "original";
        GridDistortionResult detection = CreateDetection();
        detection = detection with { Points = detection.Points.Select(point => point with { X = 29, Y = 23 }).ToArray() };
        FakeServices services = new()
        {
            DetectHandler = (_, _, _) => detection,
            PersistHandler = request =>
            {
                Assert.Equal(-1, request.ResultCode);
                Assert.Null(request.Result);
                Assert.Null(request.Analysis);
                Assert.Contains("参考跨度退化", request.ResultDescription);
                Assert.NotNull(JObject.FromObject(request.Parameters)["Detection"]);
                return new() { MasterId = 402 };
            }
        };
        try
        {
            Assert.Throws<InvalidOperationException>(() => new LocalGridDistortionNode(services).ExecuteSynchronously(action));
            Assert.Equal("original", action.Data["MasterValue"]);
            Assert.Equal(1, services.PersistCount);
            Assert.Equal(1, services.PublishCount);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistenceAndPublishingFailuresKeepDistinctCommitStates(bool failPublish)
    {
        CVStartCFC action = CreateAction();
        action.Data["MasterId"] = 81;
        FakeServices services = new()
        {
            PersistHandler = _ => failPublish ? new() { MasterId = 501, ResultFilePath = @"C:\committed.json" } : throw new InvalidOperationException("save failed"),
            PublishHandler = _ => throw new InvalidOperationException("publish failed")
        };
        try
        {
            Assert.Throws<InvalidOperationException>(() => new LocalGridDistortionNode(services).ExecuteSynchronously(action));
            Assert.Equal(failPublish ? 501 : 81, action.Data["MasterId"]);
            Assert.Equal(failPublish, action.Data.ContainsKey("LocalGridDistortionResult"));
            Assert.Equal(failPublish ? 1 : 0, services.PublishCount);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void FailedFileExecutionDisposesFrameWithoutTransferringOwnership()
    {
        string path = Path.GetTempFileName();
        CVStartCFC action = new("grid-file-failed");
        action.Data["MasterId"] = 41;
        action.Data["MasterResultType"] = (int)CVCommCore.CVResultType.Camera_Img;
        LocalFlowFrame loaded = CreateFrame();
        FakeServices services = new()
        {
            GetImageResultHandler = _ => new MeasureResultImgModel { FileUrl = path },
            LoadFrameHandler = _ => loaded,
            PersistHandler = _ => throw new InvalidOperationException("save failed")
        };
        try
        {
            Assert.Throws<InvalidOperationException>(() => new LocalGridDistortionNode(services).ExecuteSynchronously(action));
            Assert.False(action.TryGetCurrentFrame(out _));
            Assert.Throws<ObjectDisposedException>(() => loaded.Acquire());
            Assert.Equal(0, services.PublishCount);
        }
        finally { action.RuntimeResources.Dispose(); File.Delete(path); }
    }

    [Fact]
    public void GridValidationRejectsFalseSuccessInvalidReferencesAndZeroSpanMetrics()
    {
        GridDistortionOptions options = new() { ExpectedRows = 7, ExpectedCols = 7 };
        GridDistortionResult valid = CreateDetection(7, 7);
        LocalGridDistortionNode.ValidateDetection(valid, options, 64, 48);
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionNode.ValidateDetection(valid with { Metrics = null }, options, 64, 48));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionNode.ValidateDetection(valid with { Metrics = new() }, options, 64, 48));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionNode.ValidateDetection(valid with { ReferencePointIds = Enumerable.Range(0, 9).ToArray() }, options, 64, 48));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionNode.ValidateDetection(valid with { SelectedCount = 9 }, options, 64, 48));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionNode.ValidateDetection(valid with { Metrics = valid.Metrics! with { KeystoneHorizontalPercent = double.NaN } }, options, 64, 48));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionNode.ValidateDetection(valid with { Quality = valid.Quality with { MinimumContrast = 0.001 } }, options, 64, 48));
    }

    [Fact]
    public void DefaultStandardPoint9UsesLegacyJsonFieldsWithStandardValues()
    {
        GridDistortionResult result = CreateDetection(7, 7);
        GridDistortionAnalysis analysis = GridDistortionAnalysis.Calculate(result);
        string json = LocalGridDistortionResultPersistence.BuildLegacyResultJson(result, analysis);
        DistortionReslut legacy = JsonConvert.DeserializeObject<DistortionReslut>(json)!;
        Assert.Null(legacy.OpticDistortion);
        Assert.Equal(analysis.StandardTv.HorizontalPercent, legacy.TVDistortion.HorizontalRatio);
        Assert.Equal(analysis.StandardTv.VerticalPercent, legacy.TVDistortion.VerticalRatio);
        Assert.Equal(analysis.ReferencePoint9.TopPercent, legacy.Point9Distortion.TopRatio);
        Assert.Equal(analysis.ReferencePoint9.BottomPercent, legacy.Point9Distortion.BottomRatio);
        Assert.Equal(analysis.ReferencePoint9.LeftPercent, legacy.Point9Distortion.LeftRatio);
        Assert.Equal(analysis.ReferencePoint9.RightPercent, legacy.Point9Distortion.RightRatio);
        Assert.Equal(analysis.ReferencePoint9.KeystoneHorizontalPercent, legacy.Point9Distortion.KeyStoneHoriRatio);
        Assert.Equal(analysis.ReferencePoint9.KeystoneVerticalPercent, legacy.Point9Distortion.KeyStoneVercRatio);
        Assert.NotEqual(analysis.LegacyPoint9.KeystoneHorizontalPercent, legacy.Point9Distortion.KeyStoneHoriRatio);
        Assert.Equal(49, legacy.TVDistortion.FinalPoints.Count);
        Assert.Equal(new[] { 0, 3, 6, 21, 24, 27, 42, 45, 48 }, legacy.Point9Distortion.FinalPoints.Select(point => point.Id));
        JObject root = JObject.Parse(json);
        Assert.Equal("OppositeEdgeMean", root["OutputSelection"]!.Value<string>("Point9Formula"));
        Assert.NotNull(root["Point9_distortion"]);
        Assert.NotNull(root["TV_distortion"]);
        Assert.Equal("percent", root.Value<string>("Units"));
        Assert.NotNull(root["GridDistortion"]?["Quality"]);
        Assert.Equal(result.RawJson, root["GridDistortion"]!.Value<string>("RawJson"));
        Assert.Null(root["DIFF_H"]);
        Assert.NotNull(root["Analysis"]?["Optical"]);
        Assert.Equal(analysis.Geometry.MaximumTiltDegrees, root["Analysis"]!["Geometry"]!.Value<double>("MaximumTiltDegrees"));
        Assert.Equal(analysis.Geometry.MaximumEdgeLengthDifferencePercent, root["Analysis"]!["Geometry"]!.Value<double>("MaximumEdgeLengthDifferencePercent"));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionResultPersistence.BuildLegacyResultJson(result with { Success = false }, analysis));
    }

    [Fact]
    public void AutomaticallyPublishesOnlyValidOpticalEstimateAndPreservesAllConventions()
    {
        GridDistortionResult result = CreateDetection(7, 7);
        // Valid independent Brown fixture: the older asymmetric TV fixture is
        // intentionally outside the centred radial model and must not publish.
        result = result with { Points = result.Points.Select(point =>
        {
            double u = (point.Col - 3) / 3.0, v = (point.Row - 3) / 3.0;
            double factor = 1 + 0.06 * (u * u + v * v);
            return point with { X = 29 + 22 * u * factor, Y = 23 + 22 * v * factor };
        }).ToArray() };
        GridDistortionAnalysis analysis = GridDistortionAnalysis.Calculate(result);
        Assert.True(analysis.Optical.IsAvailable);
        Assert.InRange(Math.Abs(analysis.Optical.OpticRatioPercent!.Value - 12), 0, 1e-6);
        string json = LocalGridDistortionResultPersistence.BuildLegacyResultJson(result, analysis);
        JObject root = JObject.Parse(json);
        DistortionReslut legacy = JsonConvert.DeserializeObject<DistortionReslut>(json)!;
        Assert.Equal(analysis.StandardTv.HorizontalPercent, legacy.TVDistortion.HorizontalRatio);
        Assert.Equal(analysis.ReferencePoint9.KeystoneHorizontalPercent, legacy.Point9Distortion.KeyStoneHoriRatio);
        Assert.Equal(analysis.ReferencePoint9.KeystoneVerticalPercent, legacy.Point9Distortion.KeyStoneVercRatio);
        Assert.NotNull(legacy.OpticDistortion);
        Assert.Equal(analysis.Optical.OpticRatioPercent, legacy.OpticDistortion.OpticRatio);
        Assert.Equal(49, legacy.OpticDistortion.FinalPoints.Count);
        Assert.Contains("未标定", legacy.OpticDistortion.Message);
        Assert.Null(root["Optic_Distortion"]?["t"]);
        Assert.Equal(string.Empty, ViewHandleDistortion2.GetOpticTText(new Distortion2View { Result = json, DistortionReslut = legacy }));
        Assert.False(root["Optic_Distortion"]!.Value<bool>("isCalibrated"));
        Assert.Equal("Standard", root["OutputSelection"]!.Value<string>("TvFormula"));
        Assert.Equal(analysis.HalfTv.HorizontalPercent, root["Analysis"]!["HalfTv"]!.Value<double>("HorizontalPercent"));
        Assert.Equal(analysis.LegacyPoint9.TopPercent, root["Analysis"]!["LegacyPoint9"]!.Value<double>("TopPercent"));
        Assert.NotNull(root["Analysis"]?["ReferencePoint9"]);
        GridDistortionAnalysis unavailable = analysis with { Optical = analysis.Optical with { IsAvailable = false, OpticRatioPercent = null } };
        JObject absent = JObject.Parse(LocalGridDistortionResultPersistence.BuildLegacyResultJson(result, unavailable));
        Assert.Equal(JTokenType.Null, absent["Optic_Distortion"]!.Type);
        GridDistortionResult incompatible = CreateDetection(7, 7);
        GridDistortionAnalysis rejected = GridDistortionAnalysis.Calculate(incompatible);
        Assert.False(rejected.Optical.IsAvailable);
        JObject rejectedOutput = JObject.Parse(LocalGridDistortionResultPersistence.BuildLegacyResultJson(incompatible, rejected));
        Assert.Equal(JTokenType.Null, rejectedOutput["Optic_Distortion"]!.Type);
    }

    [Fact]
    public void PersistenceUsesVersionTwoTypeNineAndSingleResultFileDetail()
    {
        LocalGridDistortionPersistenceRequest request = new()
        {
            Action = new CVStartCFC("contract"), Parameters = new { Algorithm = "GridDistortionV2" },
            ImageFilePath = @"C:\dots.cvraw", ZIndex = 7, TotalTime = 18, Result = CreateDetection()
        };
        AlgResultMasterModel master = LocalGridDistortionResultPersistence.CreateMasterModel(request, 17);
        Assert.Equal(ViewResultAlgType.Distortion, master.ImgFileType);
        Assert.Equal("2.0", master.version);
        Assert.Equal("LocalGridDistortion", master.TName);
        Assert.Equal(17, master.BatchId);
        Assert.Equal(0, master.ResultCode);
        FakeTransaction transaction = new();
        Assert.Equal(701, LocalGridDistortionResultPersistence.SaveDatabaseCore(master, @"C:\grid.json", () => transaction));
        Assert.Equal(["Begin", "Master", "Details", "Commit", "Dispose"], transaction.Events);
        DetailCommonModel detail = Assert.Single(transaction.Details);
        Assert.Equal(701, detail.PId);
        Assert.Equal(@"C:\grid.json", JObject.Parse(detail.ResultJson).Value<string>("ResultFileName"));
        AlgResultMasterModel failed = LocalGridDistortionResultPersistence.CreateMasterModel(request with { Result = null, ResultCode = -1, ResultDescription = "IncompleteGrid" }, 17);
        Assert.Equal(702, LocalGridDistortionResultPersistence.SaveMasterOnlyCore(failed, model => { Assert.Equal(-1, model.ResultCode); return 702; }));
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionResultPersistence.SaveMasterOnlyCore(master, _ => 703));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GridWritesSuccessOrDiagnosticAndReadsDetailsFromTheBatchDatabaseAfterReconnect(bool accepted)
    {
        using var files = new FusionFixture();
        var action = CreateAction();
        MySqlConnectedEndpoint? current = null;
        var original = new MySqlConnectedEndpoint(candidate => ReferenceEquals(candidate, current), () => Open("original.db"));
        var replacement = new MySqlConnectedEndpoint(candidate => ReferenceEquals(candidate, current), () => Open("replacement.db"));
        current = original;
        using (var first = original.CreateDbClient()) Init(first);
        using (var second = replacement.CreateDbClient()) Init(second);
        var batch = new MeasureBatchModel { Code = action.SerialNumber };
        FlowMeasurementBatch.Insert(batch, original).Bind(action.RuntimeResources);
        using (var second = replacement.CreateDbClient())
            Assert.Equal(batch.Id, second.Insertable(new MeasureBatchModel { Code = action.SerialNumber }).ExecuteReturnIdentity());

        ResultMessage? published = null;
        using var subscription = ResultMessageBus.Default.Subscribe(result =>
        {
            if (result.SerialNumber == action.SerialNumber) published = result;
        });
        var node = new LocalGridDistortionNode(new FakeServices
        {
            DetectHandler = (_, _, _) =>
            {
                current = replacement;
                return accepted ? CreateDetection() : CreateDetection() with { Success = false, StatusCode = "IncompleteGrid" };
            },
            PersistHandler = LocalGridDistortionResultPersistence.Save,
            PublishHandler = LocalGridDistortionNodeServices.Instance.Publish,
        }) { ResultDirectory = files.Directory };

        try
        {
            if (accepted) Assert.True(node.ExecuteSynchronously(action).MasterId > 0);
            else Assert.Contains("IncompleteGrid", Assert.Throws<InvalidOperationException>(() => node.ExecuteSynchronously(action)).Message);

            Assert.Same(original, Assert.IsType<ResultMessage>(published).DatabaseEndpoint);
            using var first = original.CreateDbClient();
            var master = Assert.Single(first.Queryable<AlgResultMasterModel>().ToList());
            Assert.Equal(batch.Id, master.BatchId);
            Assert.Equal(accepted ? 0 : -1, master.ResultCode);
            Assert.Equal(master.Id, published!.Data.MasterId);
            using var second = replacement.CreateDbClient();
            Assert.Empty(second.Queryable<AlgResultMasterModel>().ToList());
            master.DatabaseEndpoint = published.DatabaseEndpoint;
            var selected = new ViewResultAlg(master, action.SerialNumber);
            new ViewHandleDistortion2().Load(null!, selected);
            Assert.Equal(accepted ? 1 : 0, selected.ViewResults.Count);
        }
        finally { action.RuntimeResources.Dispose(); }

        SqlSugarClient Open(string name) => new(new ConnectionConfig
        {
            DbType = DbType.Sqlite, ConnectionString = $"Data Source={Path.Combine(files.Directory, name)};Pooling=False",
            InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
        });

        static void Init(SqlSugarClient db)
        {
            db.CodeFirst.InitTables<MeasureBatchModel>();
            db.CodeFirst.InitTables<AlgResultMasterModel>();
            db.CodeFirst.InitTables<DetailCommonModel>();
        }
    }

    [Fact]
    public void DetailInsertFailureRollsBackAndPreservesRollbackFailure()
    {
        FakeTransaction transaction = new() { InsertedCount = 0 };
        Assert.Throws<InvalidOperationException>(() => LocalGridDistortionResultPersistence.SaveDatabaseCore(new(), @"C:\grid.json", () => transaction));
        Assert.Equal(["Begin", "Master", "Details", "Rollback", "Dispose"], transaction.Events);
        FakeTransaction failedRollback = new() { InsertedCount = 0, FailRollback = true };
        AggregateException error = Assert.Throws<AggregateException>(() => LocalGridDistortionResultPersistence.SaveDatabaseCore(new(), @"C:\grid.json", () => failedRollback));
        Assert.Equal(2, error.InnerExceptions.Count);
    }

    [Fact]
    public void VersionTwoRoutesUniquelyAndFailedMasterHasInspectableText()
    {
        ViewResultAlg result = new()
        {
            ResultType = ViewResultAlgType.Distortion, Version = "2.0", ResultCode = -1, ResultDesc = "IncompleteGrid",
            ViewResults = new ObservableCollection<IViewResult>(), AlgResultMasterModel = new() { Params = "{\"MissingCount\":1}" }
        };
        Assert.True(new ViewHandleDistortion2().CanHandle1(result));
        Assert.Contains("IncompleteGrid", ViewHandleDistortion2.BuildResultText(result));
        Assert.Contains("MissingCount", ViewHandleDistortion2.BuildResultText(result));
        result.Version = "1.0";
        Assert.False(new ViewHandleDistortion2().CanHandle1(result));
    }

    private static GridDistortionResult CreateDetection(int rows = 3, int cols = 3)
    {
        GridDistortionPoint[] points = Enumerable.Range(0, rows * cols).Select(id =>
        {
            double u = 2.0 * (id % cols) / (cols - 1) - 1, v = 2.0 * (id / cols) / (rows - 1) - 1;
            double radial = u * u + v * v;
            return new GridDistortionPoint
            {
                Id = id, Row = id / cols, Col = id % cols,
                X = 29 + u * 22 * (1 + 0.07 * v + 0.04 * radial),
                Y = 23 + v * 16 * (1 + 0.05 * u + 0.03 * radial),
                Area = 12, Contrast = 0.8, Name = $"P{id}"
            };
        }).ToArray();
        int[] references = new[] { 0, rows / 2, rows - 1 }.SelectMany(row => new[] { 0, cols / 2, cols - 1 }.Select(col => row * cols + col)).ToArray();
        GridDistortionResult result = new()
        {
            Success = true, StatusCode = "ok", Message = "ok", ExpectedRows = rows, ExpectedCols = cols,
            CandidateCount = rows * cols, SelectedCount = rows * cols, Points = points, ReferencePointIds = references,
            Quality = new() { Score = 0.9, MinimumContrast = 0.8, GridResidualFraction = 0.01, ProcessingScale = 1 },
            RawJson = "{\"algorithm\":\"GridDistortion\",\"version\":\"2.0\"}"
        };
        GridDistortionAnalysis analysis = GridDistortionAnalysis.Calculate(result);
        double Span(int a, int b)
        {
            GridDistortionPoint p = points[references[a]], q = points[references[b]];
            return Math.Sqrt(Math.Pow(p.X - q.X, 2) + Math.Pow(p.Y - q.Y, 2));
        }
        return result with
        {
            Metrics = new()
            {
                HorizontalTvPercent = analysis.StandardTv.HorizontalPercent, VerticalTvPercent = analysis.StandardTv.VerticalPercent,
                TopPercent = analysis.ReferencePoint9.TopPercent, BottomPercent = analysis.ReferencePoint9.BottomPercent,
                LeftPercent = analysis.ReferencePoint9.LeftPercent, RightPercent = analysis.ReferencePoint9.RightPercent,
                KeystoneHorizontalPercent = analysis.ReferencePoint9.KeystoneHorizontalPercent,
                KeystoneVerticalPercent = analysis.ReferencePoint9.KeystoneVerticalPercent,
                TopWidth = Span(0, 2), MiddleWidth = Span(3, 5), BottomWidth = Span(6, 8),
                LeftHeight = Span(0, 6), CenterHeight = Span(1, 7), RightHeight = Span(2, 8)
            }
        };
    }

    private static LocalFlowFrame CreateFrame(bool cie = false, CVImageFlipMode flip = CVImageFlipMode.None) => LocalFlowFrame.Allocate(
        new LocalFrameMetadata { Width = 64, Height = 48, SourceBpp = 8, Channels = 1, PrimaryBufferKind = cie ? LocalFrameBufferKind.CvCie : LocalFrameBufferKind.CvRaw, FlipMode = flip },
        rawLength: cie ? 0 : 64 * 48, cieLength: cie ? 64 * 48 * sizeof(float) * 3 : 0);

    private static CVStartCFC CreateAction(bool cie = false, CVImageFlipMode flip = CVImageFlipMode.None)
    {
        CVStartCFC action = new($"grid-{Guid.NewGuid():N}");
        action.SetCurrentFrame(CreateFrame(cie, flip));
        return action;
    }

    private sealed class FakeServices : ILocalGridDistortionNodeServices
    {
        public Func<string, Int32Rect> LoadSearchRegionTemplateHandler { get; init; } = _ => throw new InvalidOperationException("Unexpected POI lookup");
        public Int32Rect LoadSearchRegionTemplate(string templateName, MySqlConnectedEndpoint? endpoint) => LoadSearchRegionTemplateHandler(templateName);
        public Func<string, LocalFlowFrame> LoadFrameHandler { get; init; } = _ => throw new InvalidOperationException("Unexpected file load");
        public Func<int, MeasureResultImgModel?> GetImageResultHandler { get; init; } = _ => throw new InvalidOperationException("Unexpected image result lookup");
        public Func<HImage, RoiRect, GridDistortionOptions, GridDistortionResult> DetectHandler { get; init; } = (_, _, _) => CreateDetection();
        public Func<LocalGridDistortionPersistenceRequest, LocalGridDistortionPersistenceResult> PersistHandler { get; init; } = _ => new() { MasterId = 301, ResultFilePath = @"C:\grid.json" };
        public Action<LocalGridDistortionPublishRequest> PublishHandler { get; init; } = _ => { };
        public int DetectCount { get; private set; }
        public int PersistCount { get; private set; }
        public int PublishCount { get; private set; }
        public LocalFlowFrame LoadFrame(string path) => LoadFrameHandler(path);
        public MeasureResultImgModel? GetImageResult(int masterId, MySqlConnectedEndpoint? endpoint) => GetImageResultHandler(masterId);
        public GridDistortionResult Detect(HImage image, RoiRect roi, GridDistortionOptions options) { DetectCount++; return DetectHandler(image, roi, options); }
        public LocalGridDistortionPersistenceResult Persist(LocalGridDistortionPersistenceRequest request) { PersistCount++; return PersistHandler(request); }
        public void Publish(LocalGridDistortionPublishRequest request) { PublishCount++; PublishHandler(request); }
    }

    private sealed class FakeTransaction : ILocalFlowResultTransaction<DetailCommonModel>
    {
        public List<string> Events { get; } = [];
        public IReadOnlyCollection<DetailCommonModel> Details { get; private set; } = [];
        public int InsertedCount { get; init; } = 1;
        public bool FailRollback { get; init; }
        public void Begin() => Events.Add("Begin");
        public int InsertMaster(AlgResultMasterModel model) { Events.Add("Master"); return 701; }
        public int InsertDetails(IReadOnlyCollection<DetailCommonModel> details) { Events.Add("Details"); Details = details; return InsertedCount; }
        public void Commit() => Events.Add("Commit");
        public void Rollback() { Events.Add("Rollback"); if (FailRollback) throw new InvalidOperationException("rollback failed"); }
        public void Dispose() => Events.Add("Dispose");
    }

    private static Dictionary<string, byte[]> ParseState(byte[] data)
    {
        int position = 0;
        position += data[position] + 1;
        position += data[position] + 1;
        Dictionary<string, byte[]> state = new();
        while (position < data.Length)
        {
            int keyLength = BitConverter.ToInt32(data, position);
            position += sizeof(int);
            string key = Encoding.UTF8.GetString(data, position, keyLength);
            position += keyLength;
            int valueLength = BitConverter.ToInt32(data, position);
            position += sizeof(int);
            byte[] value = new byte[valueLength];
            Array.Copy(data, position, value, 0, valueLength);
            position += valueLength;
            state.Add(key, value);
        }
        return state;
    }
}
