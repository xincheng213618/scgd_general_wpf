using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Controls;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Themes;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Windows;

namespace ColorVision.UI.Tests;

public class VidRangeFocusTests
{
    // D = (position - 500) / 1000, with a non-finite distance at position 500.
    private const string Calibration = """{"a":999500,"b":1,"c":-500,"d":-1}""";

    private static VidRangeFocusPlan Plan(bool fast = false, double coarse = 0.1, double fine = 0.02)
    {
        var motor = LocalMotorSettings.FromConfig(LocalCameraMotorTests.Configuration().MotorConfig);
        return VidRangeFocusPlan.Create(new(CoarseDiopters: coarse, FineDiopters: fine, Fast: fast),
            motor with { UseVid = true, VidFile = "test.json" }, JObject.Parse(Calibration));
    }

    [Fact]
    public void SameWindowAndVerifiedPeakWithFewerFramesOnASmoothCurve()
    {
        var standard = Plan();
        var fast = Plan(true);
        Assert.Equal((250, 750), (standard.Minimum, standard.Maximum));
        Assert.Equal(standard.Coarse, fast.Coarse);
        Assert.Equal(new[] { 250, 350, 450, 550, 650, 750 }, fast.Coarse);
        LocalAutoFocusResult Run(VidRangeFocusPlan plan)
        {
            var frames = new List<int>();
            int final = 0;
            var result = VidRangeFocusSearch.Run(plan, (position, _) =>
            {
                frames.Add(position);
                final = position;
                return 100000 - Math.Pow(position - 438.4, 2);
            }, (p, _) => final = p);
            Assert.Equal(438, result.Position);
            Assert.Equal(438, final);
            Assert.Equal(result.Samples, frames.Count);
            Assert.Contains(250, frames);
            Assert.Contains(750, frames);
            Assert.Equal(438, result.Verification?.Position);
            Assert.Equal(438, frames[^1]);
            Assert.DoesNotContain(500, frames);
            return result;
        }
        var fullResult = Run(standard);
        var fastResult = Run(fast);
        Assert.Equal(fullResult.Verification, fastResult.Verification);
        Assert.True(fastResult.Samples < fullResult.Samples);
    }

    [Theory]
    [InlineData(250)]
    [InlineData(750)]
    public void FastRechecksBoundariesWithoutExtrapolating(int peak)
    {
        var plan = Plan(true, 0.13, 0.019);
        var frames = new List<int>();
        var result = VidRangeFocusSearch.Run(plan, (position, _) =>
        {
            frames.Add(position);
            return 1000000 - Math.Pow(position - peak, 2);
        }, (_, _) => throw new InvalidOperationException());
        Assert.Equal(peak, result.Position);
        Assert.Equal(peak == 250 ? FocusBoundary.Lower : FocusBoundary.Upper, result.Boundary);
        Assert.Null(result.Verification);
        Assert.All(plan.FineWindow(peak), p => Assert.Contains(p, frames));
        Assert.All(frames, p => Assert.InRange(p, 250, 750));
        Assert.Equal(2, frames.Count(p => p == peak));
        Assert.DoesNotContain(500, frames);
    }

    [Fact]
    public void CompetingPeakRestoresFullFineWindowAndRejectedFitReturnsToMeasuredMaximum()
    {
        var plan = Plan(true);
        var frames = new List<int>();
        int final = 0;
        var result = VidRangeFocusSearch.Run(plan, (p, _) =>
        {
            frames.Add(p);
            final = p;
            if (p == 510) return 99500;
            if (p == 447) return 10000;
            return 100000 - Math.Pow(p - 447.4, 2);
        }, (p, _) => final = p);
        Assert.All(plan.FineWindow(450), p => Assert.Contains(p, frames));
        Assert.Equal(447, result.Verification?.Position);
        Assert.Equal(450, result.Position);
        Assert.Equal(450, final);
    }

    [Fact]
    public void RejectsInvalidInputUnreachableOrAmbiguousEndpoints()
    {
        var motor = LocalMotorSettings.FromConfig(LocalCameraMotorTests.Configuration().MotorConfig) with { UseVid = true, VidFile = "test.json" };
        var map = JObject.Parse(Calibration);
        Assert.Throws<ArgumentException>(() => VidRangeFocusPlan.Create(new(StartMeters: 0), motor, map));
        Assert.Throws<ArgumentException>(() => VidRangeFocusPlan.Create(new(FineDiopters: double.NaN), motor, map));
        Assert.Throws<ArgumentException>(() => VidRangeFocusPlan.Create(new(FineDiopters: 0.00001), motor, map));
        Assert.Throws<InvalidOperationException>(() => VidRangeFocusPlan.Create(new(), motor with { Maximum = 749 }, map));
        Assert.Throws<InvalidOperationException>(() => VidRangeFocusPlan.Create(new(), motor with { UseVid = false }, map));
        var ambiguous = JObject.Parse("""
            {"VidNewVision":{"positionValue":500,"shortSighted":{"a":0,"b":0,"c":0.1,"d":0},
                "longSighted":{"a":-500,"b":0,"c":0.1,"d":0}}}
            """);
        Assert.Throws<InvalidOperationException>(() => VidRangeFocusPlan.Create(new(4, 3), motor, ambiguous));
    }

    [Fact]
    public void SplitCalibrationCrossesTheGapWithBothEndpointsAndNoInvalidSamples()
    {
        var motor = LocalMotorSettings.FromConfig(LocalCameraMotorTests.Configuration().MotorConfig) with { UseVid = true, VidFile = "test.json" };
        var map = JObject.Parse("""
            {"VidNewVision":{"positionValue":500,"shortSighted":{"a":999510,"b":1,"c":-490,"d":-1},
                "longSighted":{"a":999490,"b":1,"c":-510,"d":-1}}}
            """);
        Assert.Throws<InvalidOperationException>(() => VidRangeFocusPlan.Create(new(), motor, map));
        map["VidNewVision"]!["shortSighted"]!["c"] = -510;
        map["VidNewVision"]!["shortSighted"]!["a"] = 999490;
        map["VidNewVision"]!["longSighted"]!["c"] = -490;
        map["VidNewVision"]!["longSighted"]!["a"] = 999510;
        var plan = VidRangeFocusPlan.Create(new(CoarseDiopters: 0.125), motor, map);
        Assert.Equal((260, 740), (plan.Minimum, plan.Maximum));
        Assert.Equal(plan.Coarse, plan.Coarse.Distinct().Order());
        Assert.All(plan.Coarse, p => Assert.InRange(Math.Abs(1000 / VidMappingCoefficients.Evaluate(map, p)), 0.01, 0.25));
    }

    [Fact]
    public void CancellationAndDeadlinePreventFurtherMoves()
    {
        var plan = Plan(true);
        using var stop = new CancellationTokenSource();
        var frames = new List<int>();
        Assert.Throws<OperationCanceledException>(() => VidRangeFocusSearch.Run(plan, (p, _) =>
        {
            frames.Add(p);
            stop.Cancel();
            return 1;
        }, (_, _) => throw new InvalidOperationException(), stop.Token));
        Assert.Single(frames);
        Assert.Throws<TimeoutException>(() => VidRangeFocusSearch.Run(plan, (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), elapsedMilliseconds: () => plan.Timeout));
    }

    [Fact]
    public void PanelParametersRoundTripIndependentlyOfLegacyFocus()
    {
        var display = new DisplayCameraConfig { LocalAutoFocusJson = "legacy", UseLocalAutoFocus = true };
        Assert.False(display.VidRangeFocus.Fast);
        display.VidRangeFocus = new(5, -3.5, Fast: true);
        var store = new DisplayConfigManager();
        store.Configs["vid"] = display;
        var reloaded = new DisplayConfigManager { Object = store.Object }.GetDisplayConfig<DisplayCameraConfig>("vid");
        Assert.Equal(display.VidRangeFocus, reloaded.VidRangeFocus);
        Assert.Equal("legacy", reloaded.LocalAutoFocusJson);
        Assert.True(reloaded.UseLocalAutoFocus);
        Assert.False(new DisplayCameraConfig().VidRangeFocus.Fast);
    }

    [Fact]
    public void ManualControlsValidateTheRangeAndKeepStopAvailableDuringScanning() => WpfTestHost.Invoke(() =>
    {
        var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        string file = Path.GetTempFileName();
        try
        {
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
            var capture = new CameraCaptureControl();
            Assert.Equal(Visibility.Collapsed, capture.VidRangePanel.Visibility);
            var button = capture.VidRangeFocusButton;
            var original = button.Content;
            capture.SetFocusOperationState(true, true, button, true, false);
            Assert.True(button.IsEnabled);
            Assert.False(capture.AutoFocusButton.IsEnabled);
            Assert.False(capture.EditVidRangeButton.IsEnabled);
            Assert.False(capture.VidRangeStrategy.IsEnabled);
            Assert.NotEqual(original, button.Content);
            capture.ResetFocusButton(button);
            capture.SetFocusOperationState(false, false, null, false, false, motorPowerEnabled: false);
            Assert.False(button.IsEnabled);
            Assert.Equal(original, button.Content);
            Assert.True(capture.EditVidRangeButton.IsEnabled);
            Assert.True(capture.VidRangeStrategy.IsEnabled);

            File.WriteAllText(file, Calibration);
            var motor = LocalMotorSettings.FromConfig(LocalCameraMotorTests.Configuration().MotorConfig) with { UseVid = true, VidFile = file };
            var display = new DisplayCameraConfig();
            var editor = new VidRangeFocusWindow(display, motor);
            Assert.True(editor.ApplyButton.IsEnabled);
            Assert.Contains("250", editor.Status.Text);
            editor.StartMeters.Text = "0";
            Assert.False(editor.ApplyButton.IsEnabled);
            editor.StartMeters.Text = "5";
            Assert.True(editor.ApplyButton.IsEnabled);
            Assert.Contains("700", editor.Status.Text);
            editor.Close();
            Assert.Equal(4, display.VidRangeFocus.StartMeters);
        }
        finally
        {
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            File.Delete(file);
        }
    });

    [Fact]
    public void SessionUsesOneCalibrationActualReadbackAndLeavesLegacyHistoryAlone()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, Calibration);
            var config = LocalCameraMotorTests.Configuration("COM782");
            var motor = config.MotorConfig;
            motor.eFOCUSCOMMUN = FOCUS_COMMUN.VID_SERIAL;
            motor.VID.IsUseVID = true;
            motor.VID.MappingFileName = file;
            var native = new LocalCameraMotorTests.FakeMotor { FocusPosition = 438 };
            native.PositionResponse = () => (native.Position + 1, 1);
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config,
                motorNative: native, vidHistory: new AutoFocusVidHistory(file + ".db"));
            session.Open("camera", TakeImageMode.Measure_Normal, 16);
            var plan = VidRangeFocusPlan.Create(new(Fast: true), LocalMotorSettings.FromConfig(motor));
            File.WriteAllText(file, "{}");
            var result = session.AutoFocus(plan, 10, 1);
            Assert.Equal(result.Position + 1, result.ActualPosition);
            Assert.Equal(1000000d / (result.MotorPosition - 500), result.VidPosition!.Value, 6);
            Assert.False(File.Exists(file + ".db"));
            Assert.Empty(native.ScopeChanges);
            Assert.Equal((1, 1), (native.ScanStarts, native.ScanEnds));
            motor.MinPosition = 300;
            Assert.Throws<InvalidOperationException>(() => session.AutoFocus(plan, 10, 1));
            Assert.Equal(1, native.ScanStarts);
        }
        finally { File.Delete(file); File.Delete(file + ".db"); }
    }
}
