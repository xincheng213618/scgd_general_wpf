using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.BinocularFusion;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class FieldOfViewCrossProcessTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-fov-cross-");

    [Fact]
    public async Task SavedFrameDrawsTheMeasuredCrossAndFovWithoutAddingDuplicateOverlays()
    {
        var ctx = CreateContext(Fov(), Cross(), new AlgResultMasterModel
            { Id = 3, ImgFileType = ViewResultAlgType.FindLightArea, ImgFile = "capture.tif" });
        var process = new FieldOfViewCrossProcess();
        Assert.True(await process.Execute(ctx));
        var saved = new ProjectARVRReuslt { ViewResultJson = ctx.Result.ViewResultJson };
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            using ImageView image = new();
            var replay = new IProcessExecutionContext { ImageView = image, Result = saved };
            process.Render(replay);
            process.Render(replay);
            Assert.Single(image.ImageShow.Visuals.OfType<DVPolygon>());
            var lines = image.ImageShow.Visuals.OfType<DVLine>().ToArray();
            Assert.Equal(6, lines.Length);
            Assert.Contains(lines, line => line.Points.All(point => point.X == 93));
            Assert.Contains(lines, line => line.Points.All(point => point.Y == 61));
            process.Config.DrawCrossOverlay = false;
            process.Render(replay);
            Assert.Equal(4, image.ImageShow.Visuals.OfType<DVLine>().Count());
            process.Config.DrawFovOverlay = false;
            process.Render(replay);
            process.Render(replay);
            Assert.Single(image.ImageShow.Visuals.OfType<DVPolygon>());
            Assert.Empty(image.ImageShow.Visuals.OfType<DVLine>());
        });
    }

    [Theory]
    [InlineData("W51")]
    [InlineData("White")]
    public async Task BothDefaultFovScreensKeepCompatibilityFieldsAndReplaySixMeasurements(string screen)
    {
        var process = new FieldOfViewCrossProcess();
        var fov = Fov();
        var cross = Cross();
        if (screen == "White")
        {
            process.Config.Key = screen;
            fov.ImgFile = cross.ImgFile = null;
        }
        var ctx = CreateContext(cross, fov);
        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(ctx.ObjectiveTestResult))!;
        Assert.Equal(24, saved.FieldOfViewTestResults[screen].HorizontalFieldOfViewAngle.Value);
        Assert.Equal(18, saved.W51TestResult.VerticalFieldOfViewAngle.Value);
        Assert.Equal(30, saved.W51TestResult.DiagonalFieldOfViewAngle.Value);
        Assert.Equal(0, saved.OpticCenterTestResults["Optical_Center"].OptCenterXTilt.Value);
        Assert.Equal(-0.0625, saved.OpticCenterTestResult.OptCenterYTilt.Value);
        Assert.Equal(0.125, saved.OpticCenterTestResult.OptCenterRotation.Value);
        Assert.Equal(6, ObjectiveTestResultCsvExporter.CollectRows(saved, true).Count);

        ResultProcessResolver.Capture(ctx.Result, process);
        process.Config.Key = "Edited";
        process.Config.CenterKey = "EditedCenter";
        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([process]).CollectRows([ctx.Result]);
        Assert.Equal(6, rows.Count);
        Assert.Equal(6, rows.Select(row => row.MetricKey).Distinct().Count());
        Assert.Equal(3, rows.Count(row => row.TestScreen == screen));
        Assert.Equal(3, rows.Count(row => row.TestScreen == "Optical_Center"));
        Assert.Contains(rows, row => row.TestItem == "OptCenterXTilt" && row.TestValue == "0");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EitherRecipeCanFailWhileBothCorrectedReadingsRemainAvailableUntilUpstreamFailure(bool fovFails)
    {
        var ctx = CreateContext(Fov(), Cross());
        var process = new FieldOfViewCrossProcess();
        Assert.True(await process.Execute(ctx));
        var objective = ctx.ObjectiveTestResult;
        process.Config.Key = " FOV_R ";
        process.Config.CenterKey = " Center_R ";
        var recipe = process.Config.RecipeConfig;
        recipe.HorizontalFieldOfViewAngle.Fix = 0.5;
        recipe.HorizontalFieldOfViewAngle.B = 1;
        recipe.HorizontalFieldOfViewAngle.Min = fovFails ? 14 : 12;
        recipe.HorizontalFieldOfViewAngle.Max = 15;
        recipe.OptCenterYTilt.Fix = 2;
        recipe.OptCenterYTilt.B = 0.03125;
        recipe.OptCenterYTilt.Min = fovFails ? -0.1 : -0.05;

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.Equal(13, objective.FieldOfViewTestResults["FOV_R"].HorizontalFieldOfViewAngle.Value);
        Assert.Equal(-0.09375, objective.OpticCenterTestResults["Center_R"].OptCenterYTilt.Value);
        Assert.Contains(objective.DynamicTestResults["Center_R"], item => item.Name == "OptCenterYTilt" && item.Value == -0.09375);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(6, rows.Count);
        Assert.Equal(fovFails ? "FOV_R" : "Center_R", Assert.Single(rows, row => row.TestResult == "fail").TestScreen);
        Assert.Equal(24, objective.W51TestResult.HorizontalFieldOfViewAngle.Value);
        Assert.Equal(-0.0625, objective.OpticCenterTestResult.OptCenterYTilt.Value);

        ctx.Result.Msg = "upstream failure";
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Equal("W51", Assert.Single(objective.FieldOfViewTestResults).Key);
        Assert.Equal("Optical_Center", Assert.Single(objective.OpticCenterTestResults).Key);
        Assert.Empty(objective.DynamicTestResults);
    }

    [Theory]
    [InlineData("missing-fov")]
    [InlineData("missing-cross")]
    [InlineData("failed-fov")]
    [InlineData("failed-cross")]
    [InlineData("different-images")]
    [InlineData("duplicate-cross")]
    [InlineData("local-failure")]
    [InlineData("rgb")]
    [InlineData("image-center")]
    [InlineData("fusion")]
    public async Task IncompletePairClearsBothOutputsWithoutAffectingOtherScreens(string problem)
    {
        var fov = Fov();
        var cross = Cross();
        switch (problem)
        {
            case "failed-fov": fov.ResultCode = -1; break;
            case "failed-cross": cross.ResultCode = -1; break;
            case "local-failure": cross.TName = "LocalFindCross"; cross.ResultCode = -1; break;
            case "different-images": cross.ImgFile = "other.tif"; break;
            case "rgb": cross.version = "2.0"; break;
            case "image-center": cross.TName = "ImageCenter"; break;
            case "fusion": cross.ImgFileType = ViewResultAlgType.ARVR_BinocularFusion; break;
        }
        var ctx = problem switch
        {
            "missing-fov" => CreateContext(cross),
            "missing-cross" => CreateContext(fov),
            "duplicate-cross" => CreateContext(fov, cross, new AlgResultMasterModel
                { Id = 4, TName = "optCenter", ImgFileType = ViewResultAlgType.FindCross }),
            _ => CreateContext(fov, cross)
        };
        ctx.Result.ViewResultJson = "previous snapshot";
        var objective = ctx.ObjectiveTestResult;
        objective.FieldOfViewTestResults["W51"] = new();
        objective.W51TestResult = new();
        objective.OpticCenterTestResults["Optical_Center"] = objective.OpticCenterTestResult = new();
        objective.FieldOfViewTestResults["OtherFov"] = new();
        objective.OpticCenterTestResults["OtherCenter"] = new() { Key = "OtherCenter" };
        var process = new FieldOfViewCrossProcess();

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(objective.TotalResult);
        Assert.False(string.IsNullOrWhiteSpace(ctx.Result.Msg));
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Null(objective.W51TestResult);
        Assert.Null(objective.OpticCenterTestResult);
        Assert.Equal("OtherFov", Assert.Single(objective.FieldOfViewTestResults).Key);
        Assert.Equal("OtherCenter", Assert.Single(objective.OpticCenterTestResults).Key);
    }

    private static AlgResultMasterModel Fov() => new()
        { Id = 1, ImgFileType = ViewResultAlgType.FOV, ImgFile = "capture.tif", ResultCode = 0 };

    private static AlgResultMasterModel Cross() => new()
        { Id = 2, ImgFileType = ViewResultAlgType.FindCross, ImgFile = "capture.tif", TName = "optCenter", version = "1.0", ResultCode = 0 };

    private IProcessExecutionContext CreateContext(params AlgResultMasterModel[] masters)
    {
        const int batchId = 32;
        var details = new List<DetailCommonModel>();
        foreach (var master in masters.Where(m => m.ImgFileType is ViewResultAlgType.FOV or ViewResultAlgType.FindCross))
        {
            string path = Path.Combine(directory.FullName, $"{master.Id}.json");
            File.WriteAllText(path, master.ImgFileType == ViewResultAlgType.FOV
                ? """{"result":{"clolorVisionH_Fov":24,"clolorVisionV_Fov":18,"D_Fov":30}}"""
                : """{"result":[{"center":{"x":93,"y":61},"tilt":{"tilt_x":0,"tilt_y":-0.0625},"rotationAngle":0.125}]}""");
            details.Add(new DetailCommonModel { PId = master.Id, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) });
        }
        var open = ScopedProcessBatch.Create(directory, batchId, masters, details,
            lightAreas: masters.Any(m => m.ImgFileType == ViewResultAlgType.FindLightArea) ?
            [
                new() { Pid = 3, PosX = 10, PosY = 20 }, new() { Pid = 3, PosX = 210, PosY = 20 },
                new() { Pid = 3, PosX = 210, PosY = 120 }, new() { Pid = 3, PosX = 10, PosY = 120 }
            ] : null,
            images: [new MeasureResultImgModel { FileUrl = "capture.tif" }]);
        if (masters.SingleOrDefault(m => m.ImgFileType == ViewResultAlgType.ARVR_BinocularFusion) is { } fusion)
        {
            using var db = open();
            db.CodeFirst.InitTables<BinocularFusionModel>();
            db.Insertable(new BinocularFusionModel { PId = fusion.Id, XDegree = 0.125f }).ExecuteCommand();
        }
        return new IProcessExecutionContext(open)
        {
            Batch = new MeasureBatchModel { Id = batchId },
            Result = new ProjectARVRReuslt(),
            ObjectiveTestResult = new ObjectiveTestResult()
        };
    }

    public void Dispose() => ScopedProcessBatch.Delete(directory);
}
