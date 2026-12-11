using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.Engine.Templates.POI.POIGenCali;
using ColorVision.FileIO;
using CVCommCore.CVAlgorithm;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using MQTTMessageLib.Algorithm;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class SpectrumRawCalibrationTests
{
    [Theory]
    [InlineData(0, GenCalibrationType.BrightnessAndChroma)]
    [InlineData(0, GenCalibrationType.BrightnessOnly)]
    [InlineData(0, GenCalibrationType.ChromaOnly)]
    [InlineData(1, GenCalibrationType.BrightnessAndChroma)]
    [InlineData(1, GenCalibrationType.BrightnessOnly)]
    [InlineData(1, GenCalibrationType.ChromaOnly)]
    public void CorrectionReplaysFromUnchangedRawAndRetriesDoNotCompound(int kind, GenCalibrationType mode)
    {
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-raw-{Guid.NewGuid():N}.cvraw");
        try
        {
            using CVCIEFile raw = WriteRaw(path);
            byte[] originalPixelsAndHeader = File.ReadAllBytes(path);
            ColorCalibrationSnapshot original = Snapshot(kind);
            CameraFileTestData.WriteCalibration(path, original, true);
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            ColorCalibrationSnapshot corrected = SpectrumRawCalibrationService.Calculate(frame, Point(), .3, .4, 120, mode, 12, 34);
            Assert.Equal(original.Coefficients, corrected.SpectrumCorrection!.OriginalCoefficients);
            Assert.Equal(original.Exposure, corrected.Exposure);
            Assert.Equal(original.Template, corrected.Template);
            Assert.False(frame.HasCie);
            int id = SpectrumRawCalibrationService.Save(frame, corrected, () =>
            {
                // The latest database row is published only after the actual file contains the new matrix.
                Assert.Equal(corrected.Coefficients, ColorCalibrationSnapshot.Read(path, raw)!.Coefficients);
                return 45;
            });
            Assert.Equal(45, id);
            Assert.Equal(45, frame.MasterId);
            Assert.False(frame.HasCie);
            Assert.Equal(originalPixelsAndHeader, File.ReadAllBytes(path).Take(originalPixelsAndHeader.Length));
            Assert.Equal(corrected.Coefficients,
                SpectrumRawCalibrationService.Calculate(frame, Point(), .3, .4, 120, mode, 12, 34).Coefficients);
            // Reopening preserves the baseline too; a second application must not scale twice.
            using LocalFlowFrame reopened = LocalFrameFileService.Load(path);
            Assert.Equal(corrected.Coefficients,
                SpectrumRawCalibrationService.Calculate(reopened, Point(), .3, .4, 120, mode, 12, 34).Coefficients);
            using var reader = new CalibratedRawFileReader(path);
            for (int c = 0; c < 3; c++)
            {
                using CVCIEFile channel = reader.ReadChannel(c);
                double expected = corrected.SpectrumCorrection.ReferenceXyz![c] * corrected.SpectrumCorrection.Factors[c];
                // Native output is float32; this is its rounding bound, not a measurement tolerance.
                Assert.InRange(Math.Abs(BitConverter.ToSingle(channel.Data, 0) - expected), 0, Math.Abs(expected) * 2e-7);
            }
            Assert.False(File.Exists(Path.ChangeExtension(path, ".cvcie")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MonochromeBrightnessOnlyReplaysUnchangedRawWithoutCompounding()
    {
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-mono-{Guid.NewGuid():N}.cvraw");
        try
        {
            using CVCIEFile raw = WriteRaw(path, monochrome: true);
            byte[] originalPixelsAndHeader = File.ReadAllBytes(path);
            ColorCalibrationSnapshot original = MonochromeSnapshot();
            CameraFileTestData.WriteCalibration(path, original, true);
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            LocalPoiPointResult point = Assert.Single(MeasureLuminancePoi(frame).Points);
            Assert.Equal(70, Assert.IsType<POIResultDataCIEY>(point.Value).Y);

            ColorCalibrationSnapshot corrected = SpectrumRawCalibrationService.Calculate(frame, point, null, null, 210,
                GenCalibrationType.BrightnessOnly, 12, 34);
            Assert.Equal(1.5, corrected.Coefficients[0]);
            Assert.Equal(original.Coefficients.Skip(1), corrected.Coefficients.Skip(1));
            SpectrumRawCalibrationService.Save(frame, corrected, () => 45);
            Assert.Equal(originalPixelsAndHeader, File.ReadAllBytes(path).Take(originalPixelsAndHeader.Length));

            using LocalFlowFrame reopened = LocalFrameFileService.Load(path);
            SpectrumColorCorrection correction = Assert.IsType<SpectrumColorCorrection>(reopened.ColorCalibration?.SpectrumCorrection);
            Assert.Equal(GenCalibrationType.BrightnessOnly, correction.Mode);
            Assert.Equal(70d, correction.ReferenceLuminance);
            Assert.Equal(210d, correction.SpectrumLuminance);
            Assert.Equal(3, Assert.Single(correction.Factors));
            Assert.Empty(correction.ReferenceXyz ?? []);
            Assert.Empty(correction.SpectrumXyz ?? []);
            Assert.Equal(original.Coefficients, correction.OriginalCoefficients);

            LocalPoiPointResult reopenedPoint = Assert.Single(MeasureLuminancePoi(reopened).Points);
            Assert.Equal(210, Assert.IsType<POIResultDataCIEY>(reopenedPoint.Value).Y);
            Assert.Equal(corrected.Coefficients,
                SpectrumRawCalibrationService.Calculate(reopened, reopenedPoint, null, null, 210,
                    GenCalibrationType.BrightnessOnly, 12, 34).Coefficients);
            using var reader = new CalibratedRawFileReader(path);
            using CVCIEFile luminance = reader.ReadChannel(0);
            Assert.Equal(150f, BitConverter.ToSingle(luminance.Data, 0));
            Assert.Equal(210f, BitConverter.ToSingle(luminance.Data, 4 * sizeof(float)));
            Assert.False(File.Exists(Path.ChangeExtension(path, ".cvcie")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MonochromeRejectsChromaOnlyAndInvalidOrMissingBaseLuminance()
    {
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-mono-invalid-{Guid.NewGuid():N}.cvraw");
        try
        {
            using CVCIEFile raw = WriteRaw(path, monochrome: true);
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.Calculate(frame, Point(), null, null, 210,
                GenCalibrationType.BrightnessOnly, 12, 34));

            frame.ColorCalibration = MonochromeSnapshot();
            LocalPoiPointResult point = Assert.Single(MeasureLuminancePoi(frame).Points);
            Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.Calculate(frame, point, .3, .4, 210,
                GenCalibrationType.ChromaOnly, 12, 34));
            Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.Calculate(frame, point, null, null, 0,
                GenCalibrationType.BrightnessOnly, 12, 34));

            frame.ColorCalibration = MonochromeSnapshot() with { Coefficients = new double[9] };
            Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.Calculate(frame, point, null, null, 210,
                GenCalibrationType.BrightnessOnly, 12, 34));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedResultPersistenceRestoresFileAndLeavesFrameUnchanged(bool diskAlreadyHasAnotherCorrection)
    {
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-rollback-{Guid.NewGuid():N}.cvraw");
        try
        {
            using CVCIEFile raw = WriteRaw(path);
            CameraFileTestData.WriteCalibration(path, Snapshot(0), true);
            CVFileMetadata.SetProperty(path, "unrelated", 9, [1, 3, 5]);
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            ColorCalibrationSnapshot original = frame.ColorCalibration!;
            if (diskAlreadyHasAnotherCorrection)
            {
                var committed = SpectrumRawCalibrationService.Calculate(frame, Point(), .3, .4, 210,
                    GenCalibrationType.BrightnessAndChroma, 12, 33);
                committed.UpdateRawFile(path, canReplay: true);
            }
            byte[] before = File.ReadAllBytes(path);
            ColorCalibrationSnapshot corrected = SpectrumRawCalibrationService.Calculate(frame, Point(), .3, .4, 120,
                GenCalibrationType.BrightnessAndChroma, 12, 34);
            Assert.Throws<IOException>(() => SpectrumRawCalibrationService.Save(frame, corrected, () => throw new IOException("DB unavailable")));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Same(original, frame.ColorCalibration);
            Assert.Equal(-1, frame.MasterId);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MemoryOnlyCaptureIsSavedAsRawBeforePublishingResult()
    {
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-memory-{Guid.NewGuid():N}.cvraw");
        try
        {
            using CVCIEFile raw = WriteRaw(path);
            CameraFileTestData.WriteCalibration(path, Snapshot(0), true);
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            File.Delete(path);
            var corrected = SpectrumRawCalibrationService.Calculate(frame, Point(), .3, .4, 120,
                GenCalibrationType.BrightnessAndChroma, 12, 34);
            SpectrumRawCalibrationService.Save(frame, corrected, () =>
            {
                Assert.True(File.Exists(path));
                return 46;
            });
            using LocalFlowFrame reopened = LocalFrameFileService.Load(path);
            Assert.Equal(corrected.Coefficients, reopened.ColorCalibration!.Coefficients);
            Assert.False(reopened.HasCie);
            using LocalFlowFrameLease lease = reopened.Acquire();
            byte[] actual = new byte[lease.RawLength];
            System.Runtime.InteropServices.Marshal.Copy(lease.RawPointer, actual, 0, actual.Length);
            Assert.Equal(raw.Data, actual);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("success", false, false)]
    [InlineData("success", true, false)]
    [InlineData("success", true, true)]
    [InlineData("foreign-batch", false, false)]
    [InlineData("insert-error", false, false)]
    public void NodeKeepsSpectrumAndCalibratedImageInTheFlowDatabase(string outcome, bool monochrome, bool mirrored)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-spectrum-calibration-");
        try
        {
            WpfTestHost.Invoke(() =>
            {
                MySqlConnectedEndpoint? current = null;
                MySqlConnectedEndpoint OpenEndpoint(string file) => new(candidate => ReferenceEquals(candidate, current),
                    () => new SqlSugarClient(new ConnectionConfig
                    {
                        ConnectionString = $"Data Source={Path.Combine(directory.FullName, file)};Pooling=False",
                        DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                    }));
                var a = OpenEndpoint("a.db");
                var b = OpenEndpoint("b.db");
                current = a;
                using var dbA = a.CreateDbClient();
                using var dbB = b.CreateDbClient();
                Type[] tables = [typeof(MeasureBatchModel), typeof(SpectumResultEntity), typeof(MeasureResultImgModel)];
                dbA.CodeFirst.InitTables(tables);
                dbB.CodeFirst.InitTables(tables);

                var action = new CVStartCFC(directory.Name) { PersistResults = true };
                using var resources = action.RuntimeResources;
                var batchA = new MeasureBatchModel { Code = action.SerialNumber };
                FlowMeasurementBatch.Insert(batchA, a).Bind(resources);
                var batchB = new MeasureBatchModel { Code = action.SerialNumber };
                _ = FlowMeasurementBatch.Insert(batchB, b);
                Assert.Equal(batchA.Id, batchB.Id);
                int spectrumLuminance = mirrored ? 255 : monochrome ? 210 : 120;
                int spectrumId = dbA.Insertable(new SpectumResultEntity
                {
                    BatchId = outcome == "foreign-batch" ? batchA.Id + 1 : batchA.Id,
                    fx = monochrome ? null : .3f, fy = monochrome ? null : .4f, fPh = spectrumLuminance
                }).ExecuteReturnIdentity();
                int otherSpectrumId = dbB.Insertable(new SpectumResultEntity
                {
                    BatchId = batchB.Id, fx = .2f, fy = .3f, fPh = 240
                }).ExecuteReturnIdentity();
                Assert.Equal(spectrumId, otherSpectrumId);
                if (outcome == "insert-error")
                    dbA.Ado.ExecuteCommand("CREATE TRIGGER reject_image BEFORE INSERT ON t_scgd_measure_result_img BEGIN SELECT RAISE(ABORT, 'synthetic image insert failure'); END");

                string path = Path.Combine(directory.FullName, "camera.cvraw");
                using var raw = CreateRaw(monochrome);
                ColorCalibrationSnapshot baseline = monochrome ? MonochromeSnapshot() : Snapshot(0);
                if (!mirrored)
                {
                    Assert.True(CVFileUtil.WriteCIEFile(path, raw));
                    CameraFileTestData.WriteCalibration(path, baseline, true);
                }
                var frame = mirrored ? CreateMirrorPendingFrame(raw, baseline) : LocalFrameFileService.Load(path);
                if (monochrome)
                {
                    LocalFrameCalibrationService.ReuseColorCalibration(frame, LocalColorCalibrationOutput.FullCie);
                    Assert.True(frame.HasCie);
                    if (mirrored)
                    {
                        Assert.True(frame.IsCieFlipApplied);
                        Assert.False(frame.IsRawFlipApplied);
                        LocalFrameFileService.SaveCapture(frame, path);
                    }
                }
                byte[] originalFile = File.ReadAllBytes(path);
                action.SetCurrentFrame(frame);
                ColorCalibrationSnapshot originalCalibration = frame.ColorCalibration!;
                const int sourceImageId = 117;
                frame.MasterId = sourceImageId;
                var sibling = new CVStartCFC(action);
                sibling.MasterValue(null!, sourceImageId, (int)CVCommCore.CVResultType.Camera_Img);

                const int poiId = 42;
                int referenceRow = mirrored ? 0 : 1;
                LocalPoiResultSet poiResult = monochrome ? MeasureLuminancePoi(frame, referenceRow)
                    : new LocalPoiResultSet { FrameId = frame.FrameId.ToString("N"), Points = [Point()] };
                resources.Set(LocalPoiCalculator.ResultResourceKey(poiId), poiResult);
                var poi = new CVStartCFC(action);
                poi.MasterValue(null!, poiId, (int)LocalPoiCalculator.ResolveResultType(frame.Metadata.Channels));
                var spectrum = new CVStartCFC(action);
                spectrum.MasterValue(null!, spectrumId, 300);
                var node = new LocalSpectrumCalibrationNode();
                node.Create();
                using var execution = node.CreateCompatibilityExecution(new CVMQTTRequest { SerialNumber = action.SerialNumber }, null, poi, spectrum);
                execution.Bind(action);
                List<ResultMessage> messages = [];
                using var subscription = ResultMessageBus.Default.Subscribe(message =>
                {
                    if (message.SerialNumber == action.SerialNumber) messages.Add(message);
                });

                current = b;
                Assert.False(a.IsCurrent);
                if (outcome == "success")
                {
                    execution.Execute();
                    _ = execution.Complete(action);
                    MeasureResultImgModel stored = Assert.Single(dbA.Queryable<MeasureResultImgModel>().ToList());
                    Assert.Equal(sourceImageId, frame.MasterId);
                    Assert.Same(originalCalibration, frame.ColorCalibration);
                    Assert.True(sibling.TryGetCurrentFrame(out var siblingFrame));
                    Assert.Same(frame, siblingFrame);
                    Assert.True(action.TryGetCurrentFrame(out var outputFrame));
                    Assert.NotEqual(frame.FrameId, outputFrame!.FrameId);
                    string resultPath = outputFrame.CvRawFilePath;
                    Assert.Equal((batchA.Id, resultPath, stored.Id), (stored.BatchId, stored.RawFile, outputFrame.MasterId));
                    SpectrumColorCorrection storedCorrection = ColorCalibrationSnapshot.Read(resultPath, raw)!.SpectrumCorrection!;
                    SpectrumColorCorrection outputCorrection = outputFrame.ColorCalibration!.SpectrumCorrection!;
                    if (monochrome)
                    {
                        Assert.Equal(GenCalibrationType.BrightnessOnly, storedCorrection.Mode);
                        Assert.Equal((double)spectrumLuminance, storedCorrection.SpectrumLuminance);
                        Assert.Equal((double)spectrumLuminance, outputCorrection.SpectrumLuminance);
                        Assert.True(frame.HasCie);
                        Assert.False(outputFrame.HasCie);
                        Assert.Equal(mirrored ? 85 : 70, Assert.IsType<POIResultDataCIEY>(Assert.Single(poiResult.Points).Value).Y);
                        int downstreamRow = mirrored ? 2 : 1;
                        double expectedDownstreamY = mirrored ? 165 : 210;
                        Assert.Equal(expectedDownstreamY, MeasureLuminanceWithLocalPoiNode(action, downstreamRow));
                        if (mirrored)
                        {
                            Assert.NotEqual(path, resultPath);
                            Assert.False(frame.IsRawFlipApplied);
                            Assert.True(outputFrame.IsRawFlipApplied);
                            Assert.Equal(originalFile, File.ReadAllBytes(path));
                            ColorCalibrationSnapshot savedBaseline = ColorCalibrationSnapshot.Read(path, raw)!;
                            Assert.Equal(baseline.Coefficients, savedBaseline.Coefficients);
                            Assert.Null(savedBaseline.SpectrumCorrection);
                            using LocalFlowFrame reopened = LocalFrameFileService.Load(resultPath);
                            Assert.Equal(CVImageFlipMode.X, reopened.Metadata.FlipMode);
                            LocalPoiPointResult point = Assert.Single(MeasureLuminancePoi(reopened, downstreamRow).Points);
                            Assert.Equal(expectedDownstreamY, Assert.IsType<POIResultDataCIEY>(point.Value).Y);
                        }
                    }
                    else
                    {
                        Assert.Equal(120.0, storedCorrection.SpectrumXyz![1]);
                        Assert.Equal(120.0, outputCorrection.SpectrumXyz![1]);
                    }
                    using (LocalFlowFrameLease input = frame.Acquire())
                    using (LocalFlowFrameLease output = outputFrame.Acquire())
                        Assert.Equal(!mirrored, input.RawPointer == output.RawPointer);
                    ResultMessage notice = Assert.Single(messages);
                    Assert.Equal((ResultRoutes.Camera, ResultKinds.Image, stored.Id, (int)ViewResultAlgType.Calibration),
                        (notice.Route, notice.ResultKind, notice.Data.MasterId, notice.Data.MasterResultType));
                    Assert.Equal(stored.Id, Assert.IsType<MeasureResultImgModel>(notice.Attachment).Id);
                    Assert.Same(a, notice.DatabaseEndpoint);
                }
                else
                {
                    Exception error = Assert.ThrowsAny<Exception>(execution.Execute);
                    Assert.Contains(outcome == "foreign-batch" ? "光谱结果必须属于本次流程" : "synthetic image insert failure", error.ToString());
                    Assert.Empty(dbA.Queryable<MeasureResultImgModel>().ToList());
                    Assert.Empty(messages);
                    Assert.Equal(originalFile, File.ReadAllBytes(path));
                    Assert.Same(originalCalibration, frame.ColorCalibration);
                    Assert.Equal(sourceImageId, frame.MasterId);
                }
                Assert.Empty(dbB.Queryable<MeasureResultImgModel>().ToList());
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void MemoryOnlyReferenceFeedsSpectrumCorrectionAndOnlyFinalPoiIsPersisted()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-spectrum-memory-poi-");
        try
        {
            WpfTestHost.Invoke(() =>
            {
                var template = new TemplateModel<PoiParam>(directory.Name, LuminancePoiTemplate(1));
                TemplatePoi.Params.Add(template);
                try
                {
                    var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
                    {
                        ConnectionString = $"Data Source={Path.Combine(directory.FullName, "results.db")};Pooling=False",
                        DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                    }));
                    using var db = endpoint.CreateDbClient();
                    db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(SpectumResultEntity), typeof(MeasureResultImgModel),
                        typeof(AlgResultMasterModel), typeof(PoiPointResultModel));

                    var camera = new CVStartCFC(directory.Name) { PersistResults = true };
                    using var resources = camera.RuntimeResources;
                    var batch = new MeasureBatchModel { Code = camera.SerialNumber };
                    FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
                    int spectrumId = db.Insertable(new SpectumResultEntity { BatchId = batch.Id, fPh = 210 }).ExecuteReturnIdentity();
                    var spectrum = new CVStartCFC(camera);
                    spectrum.MasterValue(null!, spectrumId, 300);

                    string path = Path.Combine(directory.FullName, "camera.cvraw");
                    using CVCIEFile raw = WriteRaw(path, monochrome: true);
                    CameraFileTestData.WriteCalibration(path, MonochromeSnapshot(), true);
                    LocalFlowFrame frame = LocalFrameFileService.Load(path);
                    frame.MasterId = 117;
                    camera.SetCurrentFrame(frame);
                    camera.MasterValue(null!, frame.MasterId, (int)CVCommCore.CVResultType.Camera_Img);

                    var referenceAction = new CVStartCFC(camera);
                    var referenceNode = new LocalPoiNode { POITempName = template.Key, SaveResultToDatabase = false };
                    var reference = Assert.IsType<LocalPoiNodeResultData>(ExecuteLocalNode(referenceNode, referenceAction, camera));
                    Assert.Equal(0, reference.MasterId);
                    Assert.Equal((int)ViewResultAlgType.POI_Y, reference.MasterResultType);
                    Assert.False(reference.DatabasePersisted);
                    Assert.True(reference.MemoryOnly);
                    Assert.Null(reference.ResultCsvFile);
                    Assert.Equal(reference.ResultHandle, referenceAction.Data["MasterValue"]);
                    Assert.True(resources.TryGet(reference.ResultHandle!, out LocalPoiResultSet? referencePoints));
                    Assert.Equal(70f, Assert.IsType<POIResultDataCIEY>(Assert.Single(referencePoints!.Points).Value).Y);
                    Assert.Empty(directory.EnumerateFiles("*.csv"));
                    Assert.Empty(db.Queryable<AlgResultMasterModel>().ToList());
                    Assert.Empty(db.Queryable<PoiPointResultModel>().ToList());

                    var corrected = new CVStartCFC(referenceAction);
                    ExecuteLocalNode(new LocalSpectrumCalibrationNode(), corrected, referenceAction, spectrum);
                    MeasureResultImgModel calibrated = Assert.Single(db.Queryable<MeasureResultImgModel>().ToList());
                    SpectrumColorCorrection audit = ColorCalibrationSnapshot.Read(calibrated.RawFile!, raw)!.SpectrumCorrection!;
                    Assert.Equal(0, audit.PoiMasterId);
                    Assert.Equal(spectrumId, audit.SpectrumMasterId);
                    Assert.Equal(70d, audit.ReferenceLuminance);
                    Assert.Equal(210d, audit.SpectrumLuminance);

                    var finalAction = new CVStartCFC(corrected);
                    var finalNode = new LocalPoiNode { POITempName = template.Key };
                    Assert.True(finalNode.SaveResultToDatabase);
                    var final = Assert.IsType<LocalPoiNodeResultData>(ExecuteLocalNode(finalNode, finalAction, corrected));
                    Assert.True(final.DatabasePersisted);
                    Assert.Equal((int)ViewResultAlgType.POI_Y, final.MasterResultType);
                    AlgResultMasterModel result = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
                    Assert.Equal(final.MasterId, result.Id);
                    Assert.Equal(batch.Id, result.BatchId);
                    JObject resultParameters = JObject.Parse(result.Params!);
                    Assert.Equal(calibrated.Id, resultParameters.Value<int>("CieMasterId"));
                    Assert.Equal("RAW", resultParameters.Value<string>("InputBuffer"));
                    PoiPointResultModel detail = Assert.Single(db.Queryable<PoiPointResultModel>().ToList());
                    Assert.Equal(result.Id, detail.Pid);
                    Assert.Equal("Reference", detail.PoiName);
                    Assert.Equal(210f, JObject.Parse(detail.Value!).Value<float>("Y"));
                }
                finally { TemplatePoi.Params.Remove(template); }
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void ReferenceMustBeUniqueAndInvalidDataCannotProduceMatrix()
    {
        LocalPoiResultSet poi = new() { Points = [Point(), Point()] };
        Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.SelectPoint(poi, ""));
        Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.SelectPoint(poi, "Reference"));
        Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.SelectPoint(poi, "missing"));
        Assert.Same(poi.Points[0], SpectrumRawCalibrationService.SelectPoint(new() { Points = [poi.Points[0]] }, ""));
        foreach (double invalid in new[] { 0d, -1, double.NaN, double.PositiveInfinity })
            Assert.Throws<InvalidOperationException>(() => SpectrumRawCalibrationService.GetFactors([100, 120, invalid], [90, 120, 90], GenCalibrationType.BrightnessAndChroma));
    }

    [Fact]
    public void MatrixScalesXyzRowsAndOneColorCrossTerm()
    {
        var matrix = Snapshot(0) with { Coefficients = [1,2,3,4,5,6,7,8,9] };
        Assert.Equal(new double[] { 2,4,6,12,15,18,28,32,36 }, SpectrumRawCalibrationService.Compose(matrix, [2,3,4]));
        var oneColor = matrix with { TransformKind = 1 };
        Assert.Equal(new double[] { 2,6,12,8,5,6,7,8,9 }, SpectrumRawCalibrationService.Compose(oneColor, [2,3,4]));
    }

    private static LocalPoiPointResult Point() => new()
    {
        Name = "Reference", X = 1, Y = 1, Width = 1, Height = 1, PointType = POIPointTypes.SolidPoint, Value = new object()
    };

    private static ColorCalibrationSnapshot Snapshot(int kind) => new()
    {
        Width = 3, Height = 3, RawBpp = 16, Channels = 3, TransformKind = kind,
        Coefficients = [.5, .25, .125, .25, .5, .125, .25, .125, .5],
        Exposure = [10, 20, 30], Template = "CameraOriginal", CanReplay = true
    };

    private static ColorCalibrationSnapshot MonochromeSnapshot() => new()
    {
        Width = 3, Height = 3, RawBpp = 16, Channels = 1, TransformKind = 2,
        CalibrationType = (int)cvColorVision.CalibrationType.Luminance,
        Coefficients = [.5, 0, 0, 0, 0, 0, 0, 0, 0], Exposure = [10, 10, 10], Template = "CameraLuminance", CanReplay = true
    };

    private static LocalFlowFrame CreateMirrorPendingFrame(CVCIEFile raw, ColorCalibrationSnapshot calibration)
    {
        var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = raw.Cols, Height = raw.Rows, Channels = raw.Channels, SourceBpp = raw.Bpp,
            Exposure = raw.Exp, PrimaryBufferKind = LocalFrameBufferKind.CvRaw, FlipMode = CVImageFlipMode.X
        }, raw.Data.Length, 0);
        using LocalFlowFrameLease lease = frame.Acquire();
        Marshal.Copy(raw.Data, 0, lease.RawPointer, lease.RawLength);
        frame.ColorCalibration = calibration;
        return frame;
    }

    private static LocalPoiResultSet MeasureLuminancePoi(LocalFlowFrame frame, int row = 1)
    {
        using LocalFlowFrameLease lease = frame.Acquire();
        return LocalPoiCalculator.Calculate(lease, LuminancePoiTemplate(row));
    }

    private static double MeasureLuminanceWithLocalPoiNode(CVStartCFC correctedImage, int row)
    {
        var template = new TemplateModel<PoiParam>($"Spectrum calibration {correctedImage.SerialNumber}", LuminancePoiTemplate(row));
        TemplatePoi.Params.Add(template);
        try
        {
            var action = new CVStartCFC(correctedImage) { PersistResults = false };
            var node = new LocalPoiNode { POITempName = template.Key };
            var measured = Assert.IsType<LocalPoiNodeResultData>(ExecuteLocalNode(node, action, correctedImage));
            Assert.Equal((int)ViewResultAlgType.POI_Y, measured.MasterResultType);
            Assert.True(action.RuntimeResources.TryGet(measured.ResultHandle!, out LocalPoiResultSet? result));
            return Assert.IsType<POIResultDataCIEY>(Assert.Single(result!.Points).Value).Y;
        }
        finally
        {
            TemplatePoi.Params.Remove(template);
        }
    }

    private static object? ExecuteLocalNode(LocalFlowNodeBase node, CVStartCFC action, params CVStartCFC[] inputs)
    {
        node.Create();
        using var execution = node.CreateCompatibilityExecution(new CVMQTTRequest { SerialNumber = action.SerialNumber }, null, inputs);
        execution.Bind(action);
        execution.Execute();
        return execution.Complete(action);
    }

    private static PoiParam LuminancePoiTemplate(int row) => new()
    {
        PoiPoints = [new PoiPoint { Name = "Reference", PointType = PoiShape.Point, PixX = 1, PixY = row }]
    };

    private static CVCIEFile WriteRaw(string path, bool monochrome = false)
    {
        CVCIEFile raw = CreateRaw(monochrome);
        Assert.True(CVFileUtil.WriteCIEFile(path, raw));
        return raw;
    }

    private static CVCIEFile CreateRaw(bool monochrome)
    {
        IEnumerable<ushort> pixels = monochrome ? Enumerable.Range(0, 9).Select(index => (ushort)(100 + index * 10))
            : Enumerable.Range(0, 9).SelectMany(_ => new ushort[] { 100, 200, 300 });
        return new CVCIEFile { Version = 2, Rows = 3, Cols = 3, Bpp = 16, Channels = monochrome ? 1 : 3, FileExtType = CVType.Raw,
            Exp = monochrome ? [10] : [10, 20, 30], Data = pixels.SelectMany(BitConverter.GetBytes).ToArray() };
    }
}
