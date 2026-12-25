using ColorVision.Database;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using Newtonsoft.Json;
using System.IO;

namespace ColorVision.UI.Tests;

public class LocalAutoFocusConfigurationTests
{
    private sealed class TempDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("AutoFocus-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    private static AutoFocusParam Example() => new()
    {
        MinPosition = 120000, MaxPosition = 150000, CurStep = 5000, Forwardparam = 500,
        Curtailparam = 0.3, StopStep = 200, nTimeout = 300000
    };

    private static int[] Scan(LocalAutoFocusSettings settings, int peak = 135030)
    {
        var points = new List<int>();
        LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            points.Add(position);
            return 1e9 - Math.Pow(position - peak, 2);
        }, (_, _) => { }, initialPosition: 135000);
        return points.ToArray();
    }

    [Fact]
    public void LegacyPitchAndExplicitPitchUseSeparateFineGridsAndRetainFitVerification()
    {
        var motor = new MotorConfig();
        var original = LocalAutoFocusParameters.FromTemplate(Example());
        var legacy = LocalAutoFocusParameters.FromJson(original.ToJson()).Build(motor);
        Assert.Equal(150, legacy.MaxDiffStep);
        Assert.Equal(200, legacy.MicroInitialStep);
        Assert.Equal((7L, 34L, 68L), LocalAutoFocusParameters.Estimate(legacy));
        var points = Scan(legacy);
        Assert.Equal([120000, 125000, 130000, 135000, 140000, 145000, 150000], points[..7]);
        Assert.Equal(Enumerable.Range(0, 67).Select(i => 130000 + i * 150).Append(135000).Order(), points[7..^1]);
        var manual = (original with { MaxDiffStepOverride = 1000 }).Build(motor);
        Assert.Equal((7L, 6L, 11L), LocalAutoFocusParameters.Estimate(manual));
        var edited = Scan(manual);
        Assert.Equal(points[..7], edited[..7]);
        Assert.Equal(Enumerable.Range(0, 11).Select(i => 130000 + i * 1000), edited[7..^1]);
        Assert.Equal(points[^1], edited[^1]);
        Assert.Equal(Scan(legacy with { FineOnly = true }), Scan(manual with { FineOnly = true }));
        Assert.Equal(135200, Scan(manual with { FineOnly = true })[1]);
    }

    [Theory]
    [InlineData(FindFuncModel.FindDichotomy)]
    [InlineData(FindFuncModel.FindMaxSearch)]
    public void OtherSearchMethodsUseMotorSettingsAndIgnoreTheManualFineStep(FindFuncModel method)
    {
        var motor = new MotorConfig { FindFuncModel = method, FocusEarlyStopRatio = 0.4 };
        var value = LocalAutoFocusParameters.FromTemplate(Example());
        var manual = (value with { MaxDiffStepOverride = 999 }).Build(motor);
        Assert.Equal(method, manual.Method);
        Assert.Equal(0.4, manual.EarlyStopRatio);
        Assert.Null(LocalAutoFocusParameters.Estimate(manual));
        Assert.Equal(Scan(value.Build(motor)), Scan(manual));
    }

    [Fact]
    public void InvalidOrMissingDeviceParametersNeverFallBackToSharedTemplates()
    {
        foreach (var json in new[] { "", "null", "{}", "{bad" })
            Assert.Throws<InvalidOperationException>(() => LocalAutoFocusParameters.FromJson(json));
        var value = LocalAutoFocusParameters.FromTemplate(Example());
        foreach (int invalid in new[] { -1, 0, 30001 })
            Assert.Throws<ArgumentException>(() => (value with { MaxDiffStepOverride = invalid }).Build(new MotorConfig()));
    }

    [Fact]
    public void FractionalLegacyPitchSurvivesCopyAndPreservesSignedSampling()
    {
        var example = Example();
        example.MinPosition = -1000;
        example.MaxPosition = 9000;
        example.Forwardparam = 501.25;
        var copy = LocalAutoFocusParameters.FromJson(LocalAutoFocusParameters.FromTemplate(example).ToJson());
        var settings = copy.Build(new MotorConfig());
        Assert.Null(settings.MaxDiffStepOverride);
        Assert.Equal(150.375, settings.MaxDiffStep);
        Assert.Null(LocalAutoFocusParameters.Estimate(settings));
        var expected = new LocalAutoFocusSettings(example.EvaFunc, FindFuncModel.FindMaxDiff, -1000, 9000, 5000, 501.25, 0.3, 200, 0, 300000);
        var positions = Scan(settings, 4050);
        Assert.Equal(Scan(expected, 4050), positions);
        Assert.Equal(-849, positions[4]);
    }

    [Fact]
    public void FirstDeviceFocusCopiesLegacyTemplateOnceAndNeverOverwritesSavedSettings() => WpfTestHost.Invoke(() =>
    {
        var previous = TemplateAutoFocus.Params;
        var display = new DisplayCameraConfig { AutoFocusTemplateIndex = 1 };
        var original = Example();
        original.Forwardparam = 501.25;
        original.MinValue = 12.5;
        var motor = new MotorConfig();
        int saves = 0, updates = 0;
        display.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DisplayCameraConfig.LocalAutoFocusJson)) updates++;
        };
        LocalAutoFocusSettings Resolve() => LocalAutoFocusParameters.ResolveSelection(display, motor, () => saves++, out _);
        try
        {
            TemplateAutoFocus.Params = [new("Other", new AutoFocusParam()), new("AutoFocus1", original)];
            var expected = LocalAutoFocusSettings.FromTemplate(original, motor);
            var first = Resolve();
            Assert.Equal(expected, first);
            Assert.Equal(150.375, first.MaxDiffStep);
            Assert.Equal(200, first.MicroInitialStep);
            Assert.True(display.UseLocalAutoFocus);
            Assert.Equal(original.Name, display.LocalAutoFocusOriginalName);
            Assert.Equal(display.LocalAutoFocusJson, display.LocalAutoFocusCopies[original.Name]);
            Assert.Equal(1, display.AutoFocusTemplateIndex);
            Assert.Equal((1, 1), (saves, updates));
            string copy = display.LocalAutoFocusJson;
            Assert.Equal(LocalAutoFocusParameters.FromTemplate(original), LocalAutoFocusParameters.FromJson(copy));

            original.CurStep = 3000;
            Assert.Equal(first, Resolve());
            display.UseLocalAutoFocus = false;
            Assert.Equal(5000, Resolve().InitialStep);
            Assert.False(display.UseLocalAutoFocus);
            Assert.Equal(copy, display.LocalAutoFocusJson);

            display.UseLocalAutoFocus = true;
            TemplateAutoFocus.Params = [];
            Assert.Equal(Scan(expected), Scan(Resolve()));
            Assert.Equal(Scan(expected with { FineOnly = true }), Scan(Resolve() with { FineOnly = true }));
            display.LocalAutoFocusJson = (LocalAutoFocusParameters.FromJson(copy) with { MaxDiffStepOverride = 1000 }).ToJson();
            Assert.Equal(1000, Resolve().MaxDiffStep);
            Assert.Equal((1, 1), (saves, updates));
        }
        finally { TemplateAutoFocus.Params = previous; }
    });

    [Fact]
    public void VidFocusRejectsMissingOrInvalidSelectionsAndRollsBackFailedConversion() => WpfTestHost.Invoke(() =>
    {
        var previous = TemplateAutoFocus.Params;
        var display = new DisplayCameraConfig { AutoFocusTemplateIndex = -1 };
        var original = Example();
        int saves = 0, updates = 0;
        display.PropertyChanged += (_, _) => updates++;
        void FailSave() { saves++; throw new IOException(); }
        LocalAutoFocusSettings Resolve() => LocalAutoFocusParameters.ResolveSelection(display, new MotorConfig(), FailSave, out _);
        try
        {
            TemplateAutoFocus.Params = [new("Empty", new AutoFocusParam { Id = -1 }), new("AutoFocus1", original)];
            Assert.Throws<InvalidOperationException>(() => Resolve());
            display.AutoFocusTemplateIndex = 0;
            Assert.Throws<InvalidOperationException>(() => Resolve());
            display.AutoFocusTemplateIndex = 1;
            original.CurStep = 0;
            Assert.Throws<ArgumentException>(() => Resolve());
            Assert.Equal(0, saves);
            original.CurStep = 5000;
            Assert.Throws<IOException>(() => Resolve());
            Assert.Empty(display.LocalAutoFocusCopies);
            Assert.Empty(display.LocalAutoFocusOriginalName);
            Assert.Empty(display.LocalAutoFocusJson);
            Assert.False(display.UseLocalAutoFocus);
            Assert.Equal(1, display.AutoFocusTemplateIndex);
            Assert.Equal((1, 0), (saves, updates));
            display.UseLocalAutoFocus = true;
            display.LocalAutoFocusJson = "{bad";
            Assert.Throws<InvalidOperationException>(() => Resolve());
            Assert.Equal("{bad", display.LocalAutoFocusJson);
            Assert.Equal(1, saves);
        }
        finally { TemplateAutoFocus.Params = previous; }
    });

    [Fact]
    public void ExplicitFitOverridesTheDeviceAndLegacyRecipesStillInheritItsPreference()
    {
        var motor = new MotorConfig();
        var device = new DisplayCameraConfig();
        var legacy = LocalAutoFocusParameters.FromTemplate(Example());
        var weighted = legacy with { FitMode = FocusFitMode.GaussianWeightedQuadratic, FitSigmaSteps = 1.25, FitScoreTolerancePercent = 2.5 };
        Assert.Throws<IOException>(() => weighted.Apply(device, () => throw new IOException()));
        Assert.Equal(FocusFitMode.FullRangeQuadratic, device.FocusFitMode);
        Assert.Equal(1, device.FocusFitSigmaSteps);
        Assert.Equal(1, device.FitScoreTolerancePercent);
        weighted.Apply(device, () => { });
        var inherited = LocalAutoFocusParameters.FromJson(legacy.ToJson()).Build(motor, device).WithCameraPreferences(device);
        Assert.Equal(FocusFitMode.GaussianWeightedQuadratic, inherited.FitMode);
        Assert.Equal(1.25, inherited.FitSigmaSteps);
        Assert.Equal(2.5, inherited.FitScoreTolerancePercent);
        var node = legacy with { FitMode = FocusFitMode.FullRangeQuadratic, FitScoreTolerancePercent = 0 };
        var explicitSettings = LocalAutoFocusParameters.FromJson(node.ToJson()).Build(motor, device).WithCameraPreferences(device);
        Assert.Equal(FocusFitMode.FullRangeQuadratic, explicitSettings.FitMode);
        Assert.Equal(0, explicitSettings.FitScoreTolerancePercent);
        device.FocusFitMode = FocusFitMode.LocalFivePointQuadratic;
        var current = LocalAutoFocusParameters.ResolveSelection(device, motor, () => { }, out _);
        Assert.Equal(device.FocusFitMode, current.FitMode);
        Assert.Equal(2.5, current.FitScoreTolerancePercent);
    }

    [Fact]
    public void EditorKeepsMetricNamesAndReadsFitAndFractionalSecondsIntoANode() => WpfTestHost.Invoke(() =>
    {
        using var directory = new TempDirectory();
        var store = new LocalTemplateStore(Path.Combine(directory.Path, "presets.db"));
        var editor = new LocalAutoFocusConfigurationWindow(new DisplayCameraConfig(), new MotorConfig(), store,
            nodeJson: LocalAutoFocusParameters.FromTemplate(Example()).ToJson());
        try
        {
            Assert.Equal(FocusFitMode.FullRangeQuadratic, editor.FitMode.SelectedValue);
            editor.FitMode.SelectedValue = FocusFitMode.GaussianWeightedQuadratic;
            editor.Evaluation.SelectedItem = EvaFunc.Laplace;
            Assert.Equal("Laplace", editor.Evaluation.Text);
            editor.TimeoutSeconds.Text = 32.5m.ToString();
            editor.SigmaSteps.Text = "0";
            Assert.False(editor.ApplyButton.IsEnabled);
            editor.SigmaSteps.Text = 1.25m.ToString();
            editor.Advanced.IsExpanded = true;
            editor.Tolerance.Text = "101";
            Assert.False(editor.ApplyButton.IsEnabled);
            editor.Tolerance.Text = 0.75m.ToString();
            editor.Score.Text = "12";
            Assert.True(editor.TryRead(out var parameters, out var settings), editor.Status.Text);
            Assert.Equal(0.75, settings.FitScoreTolerancePercent);
            Assert.Equal(12, settings.MinimumScore);
            Assert.Equal(32500, settings.Timeout);
            Assert.Equal(EvaFunc.Laplace, settings.Evaluation);
            Assert.Equal(FocusFitMode.GaussianWeightedQuadratic, settings.FitMode);
            Assert.Equal(1.25, settings.FitSigmaSteps);
            Assert.Equal(parameters, LocalAutoFocusParameters.FromJson(parameters.ToJson()));
        }
        finally { editor.Close(); }
    });

    [Fact]
    public void CameraConfigurationLeavesBothFitOptionsToTheFocusEditor()
    {
        Assert.DoesNotContain(nameof(DisplayCameraConfig.FocusFitMode), CameraAcquisitionSettingsDraft.EditableProperties);
        Assert.DoesNotContain(nameof(DisplayCameraConfig.FitScoreTolerancePercent), CameraAcquisitionSettingsDraft.EditableProperties);
    }

    [Fact]
    public void NewNodeOpensWithMotorDefaultsAndKeepsTheFineStepWhileEditingTimeout() => WpfTestHost.Invoke(() =>
    {
        using var directory = new TempDirectory();
        var store = new LocalTemplateStore(Path.Combine(directory.Path, "presets.db"));
        var display = new DisplayCameraConfig { AutoFocusTemplateIndex = -1 };
        var editor = new LocalAutoFocusConfigurationWindow(display, new MotorConfig(), store, nodeJson: "");
        try
        {
            Assert.Equal("Variance", editor.Evaluation.Text);
            Assert.Equal("0", editor.Minimum.Text);
            Assert.Equal("7800", editor.Maximum.Text);
            Assert.Equal("5000", editor.Initial.Text);
            Assert.Equal("600", editor.Fine.Text);
            Assert.Equal("30", editor.TimeoutSeconds.Text);
            editor.TimeoutSeconds.Clear();
            Assert.Equal("600", editor.Fine.Text);
            Assert.False(editor.ApplyButton.IsEnabled);
        }
        finally { editor.Close(); }
    });

    [Fact]
    public void TimingUsesTheLastFiveMatchingSuccessfulScansAndIncludesAnOptionalVerification()
    {
        using var directory = new TempDirectory();
        string file = Path.Combine(directory.Path, "20261102.txt");
        const string begin = "[LocalAutoFocus] Begin Camera=A Method=FindMaxDiff FineOnly=False Evaluation=Variance Range=[0,1000]";
        const string end = "[LocalAutoFocus] Completed Camera=A Position=500 Score=50 Samples=10 TotalMs=";
        File.WriteAllLines(file, new[] { 100, 100, 200, 300, 400, 9000 }.SelectMany(ms => new[] { begin, end + ms })
            .Concat([begin.Replace("Camera=A", "Camera=AB"), end.Replace("Camera=A", "Camera=AB") + "8888",
                begin + " HardwareRoi=50", end + "8888", begin.Replace("FineOnly=False", "FineOnly=True"), end + "9999",
                begin, "[LocalAutoFocus] Failed Camera=A", begin.Replace("Variance", "Laplace"), end + "500"]));
        var history = LocalAutoFocusTiming.ReadRecent(file, "A");
        Assert.Equal((330d, 540d, 5), history.Estimate(EvaFunc.Variance, (2, 9, 15)));
        Assert.Equal((550d, 900d, 1), history.Estimate(EvaFunc.Laplace, (2, 9, 15)));
        Assert.Null(history.Estimate(EvaFunc.Tenengrad, (2, 9, 15)));
    }

    [Fact]
    public void DeviceSettingsSurviveReloadWithoutChangingSharedTemplateIndex()
    {
        var manager = new DisplayConfigManager();
        var display = manager.GetDisplayConfig<DisplayCameraConfig>("A");
        display.AutoFocusTemplateIndex = 3;
        var value = LocalAutoFocusParameters.FromTemplate(Example());
        Assert.Throws<IOException>(() => value.Apply(display, () => throw new IOException()));
        Assert.False(display.UseLocalAutoFocus);
        Assert.Empty(display.LocalAutoFocusJson);
        value.Apply(display, () => Assert.Equal(value, LocalAutoFocusParameters.FromJson(display.LocalAutoFocusJson)));
        var restored = JsonConvert.DeserializeObject<DisplayConfigManager>(JsonConvert.SerializeObject(manager))!;
        var first = restored.GetDisplayConfig<DisplayCameraConfig>("A");
        Assert.True(first.UseLocalAutoFocus);
        Assert.Equal(3, first.AutoFocusTemplateIndex);
        Assert.Equal(display.LocalAutoFocusJson, first.LocalAutoFocusJson);
        Assert.False(restored.GetDisplayConfig<DisplayCameraConfig>("B").UseLocalAutoFocus);
    }
}
