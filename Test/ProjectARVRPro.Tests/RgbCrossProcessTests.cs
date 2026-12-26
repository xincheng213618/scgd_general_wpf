using ProjectARVRPro.Recipe;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class RgbCrossProcessTests
{
    private static JObject Measurement()
    {
        var points = new JArray();
        for (int i = 0; i < 9; i++)
        {
            double x = 100 + i % 3 * 100, y = 100 + i / 3 * 100;
            var channels = new JObject();
            foreach (var (name, shift) in new[] { ("R", 1d), ("G", 0d), ("B", -0.5d) })
                channels[name] = new JObject { ["status"] = "VALID", ["reasonCodes"] = new JArray(), ["horizontalArm"] = Box(x - 15, y - 2, 30, 4), ["verticalArm"] = Box(x - 2 + shift, y - 15, 4, 30) };
            points.Add(new JObject { ["id"] = $"P{i + 1}", ["row"] = i / 3 + 1, ["column"] = i % 3 + 1, ["status"] = "VALID", ["reasonCodes"] = new JArray(), ["warnings"] = new JArray(), ["region"] = Box(x - 20, y - 20, 40, 40), ["channels"] = channels, ["separation"] = new JObject { ["maximumEdgeSeparationPx"] = 1.5, ["leftEdgeSpreadPx"] = 1.5, ["rightEdgeSpreadPx"] = 1.5, ["topEdgeSpreadPx"] = 0, ["bottomEdgeSpreadPx"] = 0 } });
        }
        return new JObject { ["schemaId"] = "colorvision.rgb-cross-measurement", ["schemaVersion"] = "1.0.0", ["capabilityProfile"] = "rgb-cross.measurement.v1", ["measurementId"] = Guid.NewGuid().ToString(), ["algorithm"] = new JObject { ["id"] = RgbCrossResultParser.AlgorithmId, ["version"] = "1.2.0" }, ["source"] = new JObject { ["imageId"] = "synthetic", ["width"] = 400, ["height"] = 400, ["sha256"] = null }, ["coordinates"] = new JObject { ["space"] = "source-image", ["unit"] = "px", ["origin"] = "top-left", ["pixelCenters"] = "integer", ["axes"] = "x-right-y-down" }, ["execution"] = new JObject { ["status"] = "SUCCEEDED" }, ["searchRegion"] = Box(0, 0, 400, 400), ["summary"] = new JObject { ["validPointCount"] = 9, ["invalidPointCount"] = 0, ["complete"] = true, ["maximumEdgeSeparationPx"] = 1.5 }, ["points"] = points };
    }
    private static JObject Box(double x, double y, double w, double h) => new() { ["x"] = x, ["y"] = y, ["width"] = w, ["height"] = h };

    [Fact]
    public void StructuredExportKeepsMultiPeakMeasurementAndWarning()
    {
        const string version = "1.6.3";
        var json = Measurement();
        json["algorithm"]!["version"] = version;
        json["points"]![0]!["warnings"] = new JArray("B:multiple_arm_bands");
        var wrapped = new JObject { ["algorithmId"] = RgbCrossResultParser.AlgorithmId, ["algorithmVersion"] = version,
            ["invocationId"] = json["measurementId"], ["status"] = "Succeeded",
            ["artifacts"] = new JArray(new JObject { ["kind"] = "structuredData", ["name"] = "rgb-cross-measurement", ["data"] = json }) };
        var parsed = RgbCrossResultParser.Parse(wrapped.ToString());
        Assert.Equal(JsonConvert.SerializeObject(RgbCrossResultParser.Parse(json.ToString())), JsonConvert.SerializeObject(parsed));
        Assert.Equal(version, parsed.AlgorithmVersion);
        Assert.Equal("B:multiple_arm_bands", parsed.Points[0].Warning);
        Assert.Equal(0.5, parsed.Points[0].Comparisons["B-G"].Value);
        Assert.Equal("MEASURED", parsed.Points[0].Comparisons["B-G"].Judgment);
    }

    [Theory]
    [InlineData("NaN", "NaN")]
    [InlineData("Infinity", "Infinity")]
    [InlineData("-Infinity", "-Infinity")]
    [InlineData("1e400", "Infinity")]
    public void StructuredExportKeepsLegacyNumericTokenNormalization(string token, string expectedSource)
    {
        var measurement = Measurement();
        measurement["algorithm"]!["version"] = "1.6.2";
        var wrapped = new JObject
        {
            ["algorithmId"] = RgbCrossResultParser.AlgorithmId,
            ["algorithmVersion"] = "1.6.2",
            ["invocationId"] = measurement["measurementId"],
            ["status"] = "Succeeded",
            ["artifacts"] = new JArray(new JObject
            {
                ["kind"] = "structuredData",
                ["name"] = "rgb-cross-measurement",
                ["data"] = measurement,
            }),
        };
        string json = wrapped.ToString(Formatting.None);
        string legacySource = json.Replace("\"synthetic\"", token, StringComparison.Ordinal);
        Assert.Equal(expectedSource, RgbCrossResultParser.Parse(legacySource).SourceImageId);

        string invalidMeasurement = json.Replace("\"maximumEdgeSeparationPx\":1.5", "\"maximumEdgeSeparationPx\":" + token, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Parse(invalidMeasurement));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    public void ExtendedLayoutParsesEvaluatesAndRendersEveryPoint(int rowCount, int columnCount)
    {
        var json = Measurement();
        json["schemaVersion"] = "1.1.0";
        json["grid"] = new JObject { ["rows"] = rowCount, ["columns"] = columnCount };
        var points = (JArray)json["points"]!;
        while (points.Count > rowCount * columnCount) points.RemoveAt(points.Count - 1);
        for (int i = 0; i < points.Count; i++) { points[i]["row"] = i / columnCount + 1; points[i]["column"] = i % columnCount + 1; }
        json["summary"]!["validPointCount"] = points.Count;
        var parsed = RgbCrossResultParser.Parse(json.ToString());
        Assert.Equal(rowCount, parsed.GridRows); Assert.Equal(columnCount, parsed.GridColumns);
        RgbCrossResultParser.Evaluate(parsed, new RecipeBase(0, 2)); Assert.Equal("PASS", parsed.Status);
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            using var view = new ImageView();
            new RgbCrossProcess().Render(new IProcessExecutionContext { ImageView = view, Result = new() { ViewResultJson = JsonConvert.SerializeObject(parsed) } });
            Assert.Equal(points.Count, view.ImageShow.Visuals.OfType<DVRectangleText>().Count());
        });
        var wrapped = new JObject { ["algorithmId"] = RgbCrossResultParser.AlgorithmId, ["algorithmVersion"] = "1.4.0", ["invocationId"] = json["measurementId"], ["status"] = "Succeeded",
            ["artifacts"] = new JArray(new JObject { ["kind"] = "structuredData", ["name"] = "rgb-cross-measurement", ["data"] = json.DeepClone() }) };
        wrapped["artifacts"]![0]!["data"]!["algorithm"]!["version"] = "1.4.0";
        Assert.Equal(points.Count, RgbCrossResultParser.Parse(wrapped.ToString()).Points.Count);
        json.Remove("grid"); Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Parse(json.ToString()));
        json["schemaVersion"] = "1.0.0"; Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Parse(json.ToString()));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("reference")]
    [InlineData("missing")]
    [InlineData("signedOffset")]
    [InlineData("maximum")]
    [InlineData("status")]
    public void GreenReferenceContractChecksValuesAgainstGeometry(string defect)
    {
        var json = Measurement();
        json["schemaVersion"] = "1.2.0"; json["referenceChannel"] = "G";
        json["grid"] = new JObject { ["rows"] = 3, ["columns"] = 3 };
        foreach (var point in json["points"]!)
        {
            var pairs = new JObject();
            foreach (var (key, value) in new[] { ("R-G", 1d), ("B-G", -0.5d) })
                pairs[key] = new JObject { ["status"] = "VALID", ["leftEdgeOffsetPx"] = value, ["rightEdgeOffsetPx"] = value,
                    ["topEdgeOffsetPx"] = 0, ["bottomEdgeOffsetPx"] = 0, ["maximumAbsoluteEdgeOffsetPx"] = Math.Abs(value) };
            point["comparisons"] = pairs;
        }
        var pair = (JObject)json["points"]![0]!["comparisons"]!["B-G"]!;
        switch (defect)
        {
            case "reference": json["referenceChannel"] = "R"; break;
            case "missing": ((JObject)json["points"]![0]!).Remove("comparisons"); break;
            case "signedOffset": pair["leftEdgeOffsetPx"] = 0.5; break;
            case "maximum": pair["maximumAbsoluteEdgeOffsetPx"] = 1.5; break;
            case "status": pair["status"] = "INVALID"; break;
        }
        if (defect != "none") Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Parse(json.ToString()));
        else
        {
            var parsed = RgbCrossResultParser.Parse(json.ToString());
            Assert.All(parsed.Points, p => { Assert.Equal(1, p.Comparisons["R-G"].Value); Assert.Equal(0.5, p.Comparisons["B-G"].Value); });
        }
    }

    [Fact]
    public void MeasurementAndRecipeJudgmentAreSeparateAndZeroDisablesBound()
    {
        var result = RgbCrossResultParser.Parse(Measurement().ToString());
        Assert.Equal("MEASURED", result.Status); Assert.Null(result.AppliedRecipe);
        RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 1.5)); Assert.Equal("PASS", result.Status);
        RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 0.9)); Assert.Equal("FAIL", result.Status);
        RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 0)); Assert.Equal("PASS", result.Status);
        RgbCrossResultParser.Evaluate(result, null); Assert.Equal("MEASURED", result.Status);
        Assert.All(result.Points, p => Assert.Equal(1.5, p.MaximumEdgeSeparation));
    }

    [Fact]
    public void RecipeCorrectionUsesExistingBoundsAndSnapshotsWithoutChangingRawMeasurement()
    {
        var result = RgbCrossResultParser.Parse(Measurement().ToString());
        var recipe = new RecipeBase(1, 3, 2, 0.5);
        RgbCrossResultParser.Evaluate(result, recipe);
        Assert.Equal("PASS", result.Status);
        Assert.All(result.Points, p => { Assert.Equal(1.5, p.MaximumEdgeSeparation); Assert.Null(p.JudgedEdgeSeparation); Assert.Equal(2.5,p.Comparisons["R-G"].JudgedValue); Assert.Equal(1.5,p.Comparisons["B-G"].JudgedValue); });
        recipe.Max = 2;
        Assert.Equal(3, result.AppliedRecipe!.Max);
        RgbCrossResultParser.Evaluate(result, recipe);
        Assert.Equal("FAIL", result.Status);
        RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 0));
        Assert.Equal("PASS", result.Status);
        RgbCrossResultParser.Evaluate(result, null);
        Assert.Null(result.AppliedRecipe); Assert.All(result.Points, p => Assert.Null(p.JudgedEdgeSeparation));
    }

    [Fact]
    public void InvalidRecipeCannotBecomePassingJudgment()
    {
        var result = RgbCrossResultParser.Parse(Measurement().ToString());
        Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Evaluate(result, new RecipeBase(4, 3)));
        Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 3, double.NaN)));
        Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 3, double.MaxValue, double.MaxValue)));
    }

    [Theory]
    [InlineData("version")][InlineData("duplicate")][InlineData("missing")][InlineData("nonfinite")][InlineData("mismatch")][InlineData("bounds")][InlineData("execution")][InlineData("summary")][InlineData("search")]
    public void InvalidPayloadCannotBecomeSuccessfulMeasurements(string defect)
    {
        var json = Measurement(); var rows = (JArray)json["points"]!;
        switch (defect)
        {
            case "version": json["schemaVersion"] = "9.0"; break;
            case "duplicate": rows[1]["id"] = "P1"; break;
            case "missing": rows.RemoveAt(8); break;
            case "nonfinite": rows[0]["channels"]!["R"]!["horizontalArm"]!["x"] = double.NaN; break;
            case "mismatch": rows[0]["separation"]!["maximumEdgeSeparationPx"] = 0; break;
            case "bounds": rows[0]["region"]!["width"] = 1000; break;
            case "execution": json["execution"]!["status"] = "FAILED"; break;
            case "summary": json["summary"]!["validPointCount"] = 8; break;
            case "search": json["searchRegion"]!["width"] = 20; break;
        }
        Assert.ThrowsAny<Exception>(() => RgbCrossResultParser.Parse(json.ToString()));
    }

    [Fact]
    public void InvalidPointKeepsValidChannelsButHasNoMeasurementOrPass()
    {
        var json = Measurement(); var p = json["points"]![5]!;
        json["summary"]!["validPointCount"] = 8; json["summary"]!["invalidPointCount"] = 1; json["summary"]!["complete"] = false;
        p["status"] = "INVALID"; p["reasonCodes"] = new JArray("B:ambiguous_arm_edges"); p["separation"] = null;
        p["channels"]!["B"] = new JObject { ["status"] = "INVALID", ["horizontalArm"] = null, ["verticalArm"] = null };
        var result = RgbCrossResultParser.Parse(json.ToString()); RgbCrossResultParser.Evaluate(result, new RecipeBase(0, 2));
        Assert.Equal("INVALID", result.Status); Assert.Null(result.Points[5].MaximumEdgeSeparation); Assert.Equal(2, result.Points[5].Channels.Count);
    }

    [Fact]
    public void ExistingArtifactExportIgnoresItsCustomerJudgment()
    {
        var source = Measurement(); var rows = new JArray(); var shapes = new JArray();
        foreach (var p in source["points"]!)
        {
            var r = p["region"]!;
            rows.Add(new JObject { ["point"] = p["id"], ["row"] = p["row"], ["column"] = p["column"], ["valid"] = true, ["result"] = "NG", ["maximumEdgeSeparation_px"] = 1.5, ["roiX_px"] = r["x"], ["roiY_px"] = r["y"], ["roiWidth_px"] = r["width"], ["roiHeight_px"] = r["height"] });
            foreach (string channel in new[] { "R", "G", "B" }) foreach (var (arm, key) in new[] { ("horizontal", "horizontalArm"), ("vertical", "verticalArm") })
            {
                var b = p["channels"]![channel]![key]!;
                shapes.Add(new JObject { ["id"] = $"{p["id"]}-{channel}-{arm}", ["kind"] = "rectangle", ["points"] = new JArray(new JObject { ["x"] = b["x"], ["y"] = b["y"] }, new JObject { ["x"] = b.Value<double>("x") + b.Value<double>("width"), ["y"] = b.Value<double>("y") + b.Value<double>("height") }) });
            }
        }
        var root = new JObject { ["algorithmId"] = RgbCrossResultParser.AlgorithmId, ["algorithmVersion"] = "1.2.0", ["invocationId"] = "test-run", ["status"] = "Succeeded", ["artifacts"] = new JArray(new JObject { ["kind"] = "table", ["name"] = "RGB-cross-separation", ["rows"] = rows }, new JObject { ["kind"] = "geometry", ["name"] = "rgb-cross-regions", ["coordinateSpace"] = "pixel", ["geometries"] = shapes }) };
        var parsed = RgbCrossResultParser.Parse(root.ToString()); Assert.Equal("MEASURED", parsed.Status); Assert.Equal(9, parsed.Points.Count);
    }

    [Fact]
    public async Task ExecutionAndCsvSnapshotMeasurementWithoutImplicitPass()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-rgb-cross-batch-");
        string path = Path.Combine(directory.FullName, "measurement.json");
        try
        {
            await File.WriteAllTextAsync(path, Measurement().ToString());
            var process = new RgbCrossProcess();
            var ctx = CreateBatchContext(directory, path);
            Assert.True(await process.Execute(ctx)); Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => Assert.Equal("MEASURED", row.TestResult));
            process.Config.RecipeConfig.EnableJudgment = true; process.Config.RecipeConfig.EdgeSeparation = new RecipeBase(0, 0.4);
            Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => Assert.Equal("MEASURED", row.TestResult));
            Assert.True(await process.Execute(ctx)); Assert.False(ctx.Result.Result); Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => Assert.Equal("FAIL", row.TestResult));
            process.Config.RecipeConfig.EdgeSeparation = null!;
            Assert.False(await process.Execute(ctx)); Assert.Equal("DATA_ERROR", Assert.Single(process.GetObjectiveCsvRows(ctx.Result)).TestResult); Assert.Equal("DATA_ERROR", ctx.ObjectiveTestResult.DynamicRgbCrossResults["RgbCross"].Status);
        }
        finally { ScopedProcessBatch.Delete(directory); }
    }

    [Fact]
    public void RenderUsesGlobalCoordinatesAndReplacesItsOwnOverlays()
    {
        var parsed = RgbCrossResultParser.Parse(Measurement().ToString());
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            using var view = new ImageView();
            var context = new IProcessExecutionContext { ImageView = view, Result = new() { ViewResultJson = JsonConvert.SerializeObject(parsed) } };
            var baseline = view.ImageShow.Visuals.ToArray();
            var process = new RgbCrossProcess(); process.Render(context);
            Assert.Equal(baseline.Length + 63, view.ImageShow.Visuals.Count());
            var labels = view.ImageShow.Visuals.OfType<DVRectangleText>().ToArray();
            Assert.Equal(9, labels.Length);
            Assert.Equal("P1 R-G 1.000 px\nB-G 0.500 px", labels[0].Attribute.Msg);
            Assert.All(labels, label => { Assert.DoesNotContain("PASS", label.Attribute.Msg); Assert.DoesNotContain("FAIL", label.Attribute.Msg); Assert.DoesNotContain("MEASURED", label.Attribute.Msg); });
            Assert.Contains(view.ImageShow.Visuals.OfType<DVRectangle>(), r => r.Rect.X == 99 && r.Rect.Y == 85);
            process.Config.DrawRgbEdges = false; process.Render(context); Assert.Equal(baseline.Length + 9, view.ImageShow.Visuals.Count());
            process.Config.DrawPointLabels = false; process.Render(context); Assert.Equal(baseline, view.ImageShow.Visuals.ToArray());
        });
    }

    [Fact]
    public async Task ActualAlgorithmExportCanBeReadByProjectParser()
    {
        const int size = 400;
        byte[] pixels = new byte[size * size * 6];
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) for (int channel = 0; channel < 3; channel++)
        {
            bool lit = false;
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++)
            {
                int dx = x - (100 + c * 100 + channel - 1), dy = y - (100 + r * 100);
                lit |= Math.Abs(dx) <= 1 && Math.Abs(dy) <= 16 || Math.Abs(dy) <= 1 && Math.Abs(dx) <= 16;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * size + x) * 6 + channel * 2, 2), (ushort)(lit ? 50000 : 500));
        }
        using var image = new ColorVision.Algorithms.AlgorithmImageBuffer(size, size, size * 6, ColorVision.Algorithms.AlgorithmImageFormat.Bgr48, pixels);
        using var result = await ColorVision.ImageEditor.Algorithms.ImageAlgorithmPlatform.Runner.RunAsync(new ColorVision.Algorithms.AlgorithmRunRequest
        {
            Invocation = ColorVision.Algorithms.AlgorithmInvocation.Create(ColorVision.ImageEditor.Algorithms.DisplayMetrologyIds.RgbCrossRegistration, new ColorVision.ImageEditor.Algorithms.RgbCrossRegistrationParameters()),
            Inputs = [new() { Name = "source", Image = image, Ownership = ColorVision.Algorithms.AlgorithmInputOwnership.Borrowed, ColorSpace = "linear-device-values" }],
            RequiredCapabilities = ColorVision.Algorithms.AlgorithmHostCapabilities.Local | ColorVision.Algorithms.AlgorithmHostCapabilities.Headless
        });
        Assert.Equal(ColorVision.Algorithms.AlgorithmResultStatus.Succeeded, result.Status);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            ColorVision.ImageEditor.Algorithms.AlgorithmResultExporter.ExportJson(result, path);
            string exportedJson = File.ReadAllText(path);
            var parsed = RgbCrossResultParser.Parse(exportedJson);
            Assert.Equal(result.AlgorithmVersion.ToString(), parsed.AlgorithmVersion);
            Assert.Equal(9, parsed.Points.Count); Assert.All(parsed.Points, p => Assert.True(p.Valid));
            var unknownVersion = JObject.Parse(exportedJson);
            unknownVersion["algorithmVersion"] = "99.0.0";
            Assert.Equal(result.AlgorithmVersion.ToString(), RgbCrossResultParser.Parse(unknownVersion.ToString()).AlgorithmVersion);
            var measurement = unknownVersion["artifacts"]!.Single(a => a.Value<string>("name") == "rgb-cross-measurement")["data"]!;
            measurement["algorithm"]!["version"] = "99.0.0";
            var parsedNewVersion = RgbCrossResultParser.Parse(unknownVersion.ToString());
            Assert.Equal("99.0.0", parsedNewVersion.AlgorithmVersion);
            Assert.Equal(9, parsedNewVersion.Points.Count);
            Assert.All(parsedNewVersion.Points, p => Assert.True(p.Valid));
            File.Delete(path);
            ColorVision.ImageEditor.Algorithms.RgbCrossMeasurementExporter.Export(result, path);
            parsed = RgbCrossResultParser.Parse(File.ReadAllText(path));
            Assert.Equal(size, parsed.ImageWidth); Assert.All(parsed.Points, p => Assert.Equal(2, p.MaximumEdgeSeparation));
            string? output = Environment.GetEnvironmentVariable("COLORVISION_RGB_CROSS_FIXTURE_OUTPUT");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output); File.Copy(path, Path.Combine(output,"synthetic-csharp.json"),true); File.WriteAllBytes(Path.Combine(output,"synthetic.bgr"),pixels);
                foreach (string mode in new[] { "field-full", "field-roi" })
                {
                    string field = Path.Combine(output, mode, "measurement.json");
                    if (File.Exists(field)) { var actual = RgbCrossResultParser.Parse(File.ReadAllText(field)); Assert.Equal(7, actual.Points.Count(p => p.Valid)); Assert.Equal("INVALID", actual.Status); }
                }
            }

        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RgbCrossSharesTheOpticCenterCategoryAndRoundTripsConfiguration()
    {
        Assert.Equal(ProcessTypeCatalog.GetSubcategory(typeof(OpticCenterProcess)), ProcessTypeCatalog.GetSubcategory(typeof(RgbCrossProcess)));
        var p = new RgbCrossProcess(); p.Config.Name = "Nine_Red"; p.Config.RecipeConfig.EnableJudgment = true; p.Config.RecipeConfig.EdgeSeparation = new RecipeBase(0, 2);
        var restored = new RgbCrossProcess(); restored.SetProcessConfig(JsonConvert.SerializeObject(p.Config));
        Assert.Equal(p.Config.Name, restored.Config.Name); Assert.Equal(2, restored.Config.RecipeConfig.EdgeSeparation.Max);
    }
    [Fact]
    public void BatchSelectorUsesFindCrossVersionAndExactDetail()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-rgb-cross-selection-");
        try
        {
            string path = Path.Combine(directory.FullName, "measurement.json");
            var old = new AlgResultMasterModel { Id = 1, ImgFileType = ViewResultAlgType.FindCross, version = "1.0" };
            var selected = new AlgResultMasterModel { Id = 2, TName = "Nine", ImgFileType = ViewResultAlgType.FindCross, version = "2.0", ResultCode = 0 };
            var duplicate = new AlgResultMasterModel { Id = 3, ImgFileType = ViewResultAlgType.FindCross, version = "2.0", ResultCode = 0 };
            var openBatch = ScopedProcessBatch.Create(directory, 5, [old, selected], [ResultPointer(2, path)]);
            var input = RgbCrossBatchResults.Resolve(Context(openBatch));
            Assert.Equal(2, input.MasterId);
            Assert.Equal(path, input.JsonFile);
            Assert.Throws<InvalidDataException>(() => RgbCrossBatchResults.Resolve(Context(openBatch, batchId: 6)));
            Assert.Throws<InvalidDataException>(() => RgbCrossBatchResults.Resolve(Context(
                ScopedProcessBatch.Create(directory, 5, [selected, duplicate], [ResultPointer(2, path)]))));
            Assert.Throws<InvalidDataException>(() => RgbCrossBatchResults.Resolve(Context(
                ScopedProcessBatch.Create(directory, 5, [selected], [ResultPointer(1, path)]))));
            selected.ResultCode = -1;
            Assert.Throws<InvalidDataException>(() => RgbCrossBatchResults.Resolve(Context(
                ScopedProcessBatch.Create(directory, 5, [selected], [ResultPointer(2, path)]))));
        }
        finally { ScopedProcessBatch.Delete(directory); }
    }

    [Fact]
    public async Task BatchExecutionUsesPersistedJsonAndKeepsSourceMasterSnapshot()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-rgb-cross-batch-");
        string path = Path.Combine(directory.FullName, "measurement.json");
        try
        {
            await File.WriteAllTextAsync(path,Measurement().ToString());
            var process = new RgbCrossProcess();
            var ctx = CreateBatchContext(directory, path);
            Assert.True(await process.Execute(ctx));
            var snapshot = JsonConvert.DeserializeObject<RgbCrossViewResult>(ctx.Result.ViewResultJson)!;
            Assert.Equal(42,snapshot.SourceMasterId);Assert.Equal(path,snapshot.JsonFile);Assert.Equal("MEASURED",snapshot.Status);
            Assert.Equal(18,process.GetObjectiveCsvRows(ctx.Result).Count());
            Assert.Equal("MEASURED", ctx.ObjectiveTestResult.DynamicRgbCrossResults["RgbCross"].Status);
            process.Config.Name = "Nine_Red";
            Assert.True(await process.Execute(ctx));
            Assert.Equal(2, ctx.ObjectiveTestResult.DynamicRgbCrossResults.Count);
            Assert.Equal(9, ctx.ObjectiveTestResult.DynamicRgbCrossResults["Nine_Red"].Points.Count);
            var exported = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(ctx.ObjectiveTestResult))!;
            Assert.Equal(9, exported.DynamicRgbCrossResults["Nine_Red"].Points.Count);
            var metrics = ObjectiveTestResultMetricCollector.Collect(exported);
            Assert.Equal("1", Assert.Single(metrics, m => m.Header == "Nine_Red_P1_R-G").Value);
            Assert.Equal("0.5", Assert.Single(metrics, m => m.Header == "Nine_Red_P1_B-G").Value);
            exported.DynamicRgbCrossResults["Nine_Red"].Points[0].Comparisons.Clear();
            Assert.Equal("1", Assert.Single(ObjectiveTestResultMetricCollector.Collect(exported), m => m.Header == "Nine_Red_P1_R-G").Value);
            exported.DynamicRgbCrossResults["Nine_Red"].Points[0].Valid = false;
            exported.DynamicRgbCrossResults["Nine_Red"].Points[0].MaximumEdgeSeparation = null;
            exported.DynamicRgbCrossResults["Nine_Red"].Points[0].Comparisons["B-G"].Value = null;
            Assert.Equal("", Assert.Single(ObjectiveTestResultMetricCollector.Collect(exported), m => m.Header == "Nine_Red_P1_B-G").Value);
            process.Config.Name = "Changed";
            Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => Assert.Equal("Nine_Red", row.TestScreen));
        }
        finally { ScopedProcessBatch.Delete(directory); }
    }
    [Fact]
    public async Task MeasurementOnlyCompletesDespiteMissingPairAndTextContainsTwoValues()
    {
        var json = Measurement(); var point = json["points"]![6]!;
        point["status"]="INVALID"; point["separation"]=null; point["reasonCodes"]=new JArray("B:low_contrast");
        point["channels"]!["B"]=new JObject { ["status"]="INVALID",["horizontalArm"]=null,["verticalArm"]=null };
        json["summary"]!["validPointCount"]=8;json["summary"]!["invalidPointCount"]=1;json["summary"]!["complete"]=false;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-rgb-cross-batch-");
        string path = Path.Combine(directory.FullName, "measurement.json");
        try
        {
            await File.WriteAllTextAsync(path,json.ToString());
            var process = new RgbCrossProcess();
            var ctx = CreateBatchContext(directory, path);
            Assert.True(await process.Execute(ctx));Assert.True(ctx.Result.Result);Assert.Equal("Completed",ctx.Result.Msg);
            var rows=process.GetObjectiveCsvRows(ctx.Result);Assert.Equal(18,rows.Count);
            ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(()=>
            {
                var paragraph=new System.Windows.Documents.Paragraph();
                process.GenText(ctx,paragraph,System.Windows.Media.Brushes.Black,12);
                var text=new System.Windows.Documents.TextRange(paragraph.ContentStart,paragraph.ContentEnd).Text;
                Assert.Contains("完成",text);Assert.Contains("R-G",text);Assert.Contains("B-G",text);
                Assert.DoesNotContain("未判定",text);Assert.DoesNotContain("MEASURED",text);
            });
            var saved=JsonConvert.DeserializeObject<RgbCrossViewResult>(ctx.Result.ViewResultJson)!;
            Assert.Equal(1,saved.Points[6].Comparisons["R-G"].Value);Assert.Null(saved.Points[6].Comparisons["B-G"].Value);
            process.Config.RecipeConfig.EnableJudgment=true;
            Assert.True(await process.Execute(ctx));Assert.False(ctx.Result.Result);
        }
        finally { ScopedProcessBatch.Delete(directory); }
    }

    private static IProcessExecutionContext CreateBatchContext(DirectoryInfo directory, string path)
    {
        var master = new AlgResultMasterModel { Id = 42, ImgFileType = ViewResultAlgType.FindCross, version = "2.0", ResultCode = 0 };
        return Context(ScopedProcessBatch.Create(directory, 5, [master], [ResultPointer(master.Id, path)]));
    }

    private static IProcessExecutionContext Context(Func<SqlSugarClient> openBatch, int batchId = 5) => new(openBatch)
    {
        Batch = new() { Id = batchId },
        Result = new() { Result = true },
        ObjectiveTestResult = new(),
    };

    private static DetailCommonModel ResultPointer(int id, string path) =>
        new() { PId = id, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) };

    private static JObject CompactMeasurement()
    {
        var original = Measurement(); var points = new JArray();
        foreach (var item in original["points"]!)
        {
            var p = new JObject { ["id"] = points.Count + 1, ["separation"] = item["separation"]!["maximumEdgeSeparationPx"]!.DeepClone() };
            foreach (string channel in new[] { "R", "G", "B" })
            {
                var c = item["channels"]![channel]!; var arms = new JObject();
                foreach (var (name, key) in new[] { ("horizontal", "horizontalArm"), ("vertical", "verticalArm") })
                    arms[name] = new JArray(new[] { "x", "y", "width", "height" }.Select(k => c[key]![k]!.DeepClone()));
                p[channel] = arms;
            }
            points.Add(p);
        }
        return new JObject { ["width"] = 400, ["height"] = 400, ["points"] = points };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeSourcePreservesEveryMeasuredPointAndStillRequiresValidGeometry(bool compact)
    {
        JObject json = compact ? CompactMeasurement() : Measurement();
        var original = RgbCrossResultParser.Parse(json.ToString());
        JToken source = compact ? json : json["source"]!;
        source["width"] = 10000;
        source["height"] = 7000;
        var parsed = RgbCrossResultParser.Parse(json.ToString());
        Assert.Equal(10000, parsed.ImageWidth);
        Assert.Equal(7000, parsed.ImageHeight);
        Assert.Equal(JsonConvert.SerializeObject(original.Points), JsonConvert.SerializeObject(parsed.Points));
        source["width"] = 31;
        Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Parse(json.ToString()));
    }

    [Fact]
    public void IndependentCompactContractNeedsNoHostMetadata()
    {
        var parsed = RgbCrossResultParser.Parse(CompactMeasurement().ToString());
        Assert.Equal("MEASURED", parsed.Status); Assert.Equal(9, parsed.Points.Count);
        Assert.All(parsed.Points, p => { Assert.Equal(3, p.Channels.Count); Assert.Equal(1.5, p.MaximumEdgeSeparation); });
        var compact = CompactMeasurement(); compact["points"]![5]!["B"] = null; compact["points"]![5]!["separation"] = null;
        compact["points"]![5]!["reason"] = "B:ambiguous_arm_edges";
        parsed = RgbCrossResultParser.Parse(compact.ToString());
        Assert.Equal("INVALID", parsed.Status); Assert.Equal(2, parsed.Points[5].Channels.Count);
        string? sample = Environment.GetEnvironmentVariable("COLORVISION_RGB_CROSS_COMPACT_SAMPLE");
        if (!string.IsNullOrWhiteSpace(sample))
        {
            parsed = RgbCrossResultParser.Parse(File.ReadAllText(sample));
            Assert.Equal(9, parsed.Points.Count(p => p.Valid)); Assert.Equal("MEASURED", parsed.Status);
        }
    }

    [Theory]
    [InlineData("id")]
    [InlineData("geometry")]
    [InlineData("separation")]
    [InlineData("channel")]
    [InlineData("missing")]
    public void CompactContractRejectsInconsistentMeasurements(string scenario)
    {
        var compact = CompactMeasurement(); var p = (JObject)compact["points"]![0]!;
        switch (scenario)
        {
            case "id": p["id"] = 2; break;
            case "geometry": p["R"]!["horizontal"]![0] = -1; break;
            case "separation": p["separation"] = 0; break;
            case "channel": p["B"] = null; break;
            case "missing": p.Remove("G"); break;
        }
        Assert.Throws<InvalidDataException>(() => RgbCrossResultParser.Parse(compact.ToString()));
    }

}
