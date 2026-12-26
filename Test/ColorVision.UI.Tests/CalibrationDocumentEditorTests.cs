using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Calibration.Editing;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.UI.Authorizations;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class CalibrationDocumentEditorTests : IDisposable
{
    private readonly Authorization previousAuthorization = Authorization.Instance;
    public CalibrationDocumentEditorTests() => Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
    public void Dispose() => Authorization.Instance = previousAuthorization;

    [Fact]
    public void SelectedCalibrationOrderDependsOnDarkSubtraction()
    {
        var normal = new CalibrationParam().Normal;
        normal.DefectPoint.IsSelected = normal.DSNU.IsSelected = normal.DarkNoise.IsSelected = normal.Uniformity.IsSelected = true;
        Assert.Equal(new[] { "DefectPoint", "DSNU", "DarkNoise", "Uniformity" }, normal.ToDictionary().Keys);
        normal.DSNU.IsSelected = false;
        Assert.Equal(new[] { "DarkNoise", "DefectPoint", "Uniformity" }, normal.ToDictionary().Keys);
    }

    [Theory]
    [InlineData(false, 0, "10gain_ND0_F3.6", 3.6)]
    [InlineData(true, 3.5999999046325684, "10gain_ND0_F3.6", 3.6)]
    [InlineData(true, 3.599, "10gain_ND0_F3.6", 3.599)]
    [InlineData(true, 3.5999999046325684, "10gain_ND0_F4", 3.5999999046325684)]
    public void GroupReadsDotDecimalApertureAndRepairsOnlyMatchingFloatNoise(bool initialized, double stored, string name, double expected)
        => WpfTestHost.Invoke(() =>
        {
            var previousCulture = CultureInfo.CurrentCulture;
            var resource = new CalibrationResource(new SysResourceModel
            {
                Name = name, Value = name + ".dat", Type = (int)ServiceTypes.Uniformity
            });
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                var group = new GroupResource(new SysResourceModel
                {
                    Name = "decimal-group",
                    Value = JsonConvert.SerializeObject(new ConfigGroup { IsInit = initialized, Aperture = stored })
                });
                group.VisualChildren.Add(resource);
                group.SetCalibrationResource();
                Assert.Equal(expected, group.Config.Aperture);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CalibrationResource.CalibrationResources.Remove(resource);
            }
        });

    [Fact]
    public Task GroupEditsUpdateTheOpenTemplateAndSurviveRefresh() => WpfTestHost.Invoke(async () =>
    {
        using var workspace = new CalibrationTestWorkspace();
        var camera = workspace.CreateCamera("SIM-CAM");
        var group = Assert.IsType<GroupResource>(GroupResource.AddGroupResource(camera, "0ND"));
        group.Config.FocalLength = 0.7f;
        var second = Assert.IsType<GroupResource>(GroupResource.AddGroupResource(camera, "8ND"));
        second.Config.ND = 8;
        second.Config.FocalLength = 35;
        second.Save();
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            foreach (var dictionary in theme)
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            var template = new CalibrationParam { CalibrationMode = group.Name };
            template.Normal.Uniformity.FilePath = "custom.dat";
            camera.CalibrationParams.Add(new("Template", template));
            var control = new CalibrationControl(camera, template);
            control.Initializedsss(template);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var labels = Descendants(control).OfType<TextBlock>().ToArray();
            Assert.Contains("ND0", labels.Select(label => label.Text));
            Assert.Contains("0.7mm", labels.Select(label => label.Text));
            var editor = new CalibrationEdit(camera);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var focal = (TextBox)editor.FindName("FocalLengthTextBox");
            Assert.Equal("0.7", focal.Text);
            Assert.Equal((double)0.7f, group.Config.FocalLength);
            ((TextBox)editor.FindName("NdTextBox")).SetCurrentValue(TextBox.TextProperty, "8");
            focal.SetCurrentValue(TextBox.TextProperty, "0.75");
            editor.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Assert.Contains("ND8", labels.Select(label => label.Text));
            Assert.Contains("0.75mm", labels.Select(label => label.Text));
            Assert.Contains("--", labels.Select(label => label.Text));
            var other = new GroupResource(SysResourceDao.Instance.GetById(group.Id)!);
            Assert.Equal(8, other.Config.ND);
            Assert.Equal(0.75, other.Config.FocalLength);
            Assert.Null(other.Config.FocusDistance);

            other.Config.ND = 64;
            other.Config.FocalLength = 0.7;
            other.Save();
            var invalid = SysResourceDao.Instance.GetById(second.Id)!;
            invalid.Value = "{";
            SysResourceDao.Instance.Save(invalid);
            var refresh = Descendants(control).OfType<Button>().Single(button => Equals(button.Content, Engine.Properties.Resources.刷新));
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Contains("ND64", labels.Select(label => label.Text));
            Assert.Contains("0.7mm", labels.Select(label => label.Text));
            Assert.Null(group.Config.FocusDistance);

            group.Config.FocalLength = 0.7123456789;
            other.Config.ND = 1000;
            other.Config.FocalLength = 1.5;
            other.Save();
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Contains("ND1000", labels.Select(label => label.Text));
            Assert.Contains("0.7123456789mm", labels.Select(label => label.Text));
            control.Initializedsss(new CalibrationParam { CalibrationMode = second.Name });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Contains("ND8", labels.Select(label => label.Text));
            Assert.Contains("35mm", labels.Select(label => label.Text));
            control.Initializedsss(template);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Contains("ND1000", labels.Select(label => label.Text));
            Assert.Equal("custom.dat", template.Normal.Uniformity.FilePath);
        }
        finally
        {
            foreach (var dictionary in theme)
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }

        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var item in Descendants(child)) yield return item;
            }
        }
    });

    public static IEnumerable<object[]> JsonTypes => new[]
    {
        ServiceTypes.DarkNoise, ServiceTypes.ColorShift, ServiceTypes.Distortion,
        ServiceTypes.ColorDiff, ServiceTypes.AngleShift, ServiceTypes.Luminance,
        ServiceTypes.LumOneColor, ServiceTypes.LumFourColor, ServiceTypes.LumMultiColor
    }.Select(type => new object[] { type });

    [Theory]
    [MemberData(nameof(JsonTypes))]
    public void EditingKnownValuesPreservesUnknownNestedDataAndNegativeNumbers(ServiceTypes type)
    {
        var original = CalibrationJsonDocument.CreateDefault(type).Json;
        original["vendor"] = JObject.Parse("""{"revision":4,"date":"2026-01-02","nested":[null,false,-2.5,{"extra":"keep"}]}""");
        var document = CalibrationJsonDocument.Parse(type, original.ToString());
        var value = document.Tables.SelectMany(table => table.Rows)
            .Concat(document.Parameters.Where(parameter => parameter.Kind == CalibrationParameterKind.Number))
            .First(parameter => parameter.Path is not "MeasDis" and not "interpolate_ratio");
        value.Value = "-0.125";
        var saved = JObject.Parse(document.BuildJson());
        Assert.True(JToken.DeepEquals(original["vendor"], saved["vendor"]));
        Assert.Equal(-0.125, saved.SelectToken(value.Path)!.Value<double>());
    }

    [Theory]
    [InlineData(ServiceTypes.Distortion, "cameraMatrix")]
    [InlineData(ServiceTypes.LumMultiColor, "pa")]
    [InlineData(ServiceTypes.LumMultiColor, "Gain")]
    public void LegacyArrayExtensionsSurviveEditing(ServiceTypes type, string key)
    {
        var root = CalibrationJsonDocument.CreateDefault(type).Json;
        ((JArray)root[key]!).Add(17.75);
        var document = CalibrationJsonDocument.Parse(type, root.ToString());
        document.Tables.First(table => table.Key == key).Rows[0].Value = "-0.5";
        var result = (JArray)JObject.Parse(document.BuildJson())[key]!;
        Assert.Equal(((JArray)root[key]!).Count, result.Count);
        Assert.Equal(17.75, result.Last!.Value<double>());
    }

    [Theory]
    [InlineData("{\"vendor\":{\"a\":1,\"a\":2}}")]
    [InlineData("[]")]
    [InlineData("{} {}")]
    public void AmbiguousJsonCannotEnterTheEditor(string json)
        => Assert.ThrowsAny<JsonException>(() => CalibrationJsonDocument.Parse(ServiceTypes.Luminance, json));

    [Theory]
    [InlineData("""{"DarkNoiseRatio":2}""")]
    [InlineData("""{"Texp_x":1,"DarkNoiseRatio":-0.5}""")]
    [InlineData("""{"Texp_x":1.25,"DarkNoiseRatio":0}""")]
    [InlineData("""{"DarkNoiseRatio":123456789012345678901234}""")]
    public void DarkNoiseMultiplierCanBeSavedIndependentlyOfExposureMetadata(string json)
    {
        var document = CalibrationJsonDocument.Parse(ServiceTypes.DarkNoise, json);
        Assert.Empty(document.Validate());
        Assert.True(JToken.DeepEquals(JObject.Parse(json), JObject.Parse(document.BuildJson())));
    }

    [Theory]
    [InlineData("""{"Texp_x":1.0}""")]
    [InlineData("""{"DarkNoiseRatio":null}""")]
    [InlineData("""{"DarkNoiseRatio":"2"}""")]
    [InlineData("""{"DarkNoiseRatio":340282348000000000000000000000000000000}""")]
    [InlineData("""{"DarkNoiseRatio":-1e100}""")]
    public void MissingOrUnusableDarkNoiseMultiplierBlocksSaving(string json)
    {
        var document = CalibrationJsonDocument.Parse(ServiceTypes.DarkNoise, json);
        Assert.Contains("DarkNoiseRatio", Assert.Single(document.Validate()));
        Assert.Throws<FormatException>(() => document.BuildJson());
    }

    [Theory]
    [InlineData(ServiceTypes.Distortion, "w", "0")]
    [InlineData(ServiceTypes.ColorDiff, "MeasDis", "0")]
    [InlineData(ServiceTypes.AngleShift, "interpolate_ratio", "0")]
    [InlineData(ServiceTypes.AngleShift, "target_row", "-1")]
    [InlineData(ServiceTypes.DarkNoise, "DarkNoiseRatio", "NaN")]
    public void UnsafeEditedValuesBlockSerialization(ServiceTypes type, string path, string value)
    {
        var document = CalibrationJsonDocument.CreateDefault(type);
        document.Parameters.Single(parameter => parameter.Path == path).Value = value;
        Assert.NotEmpty(document.Validate());
        Assert.Throws<FormatException>(() => document.BuildJson());
    }

    [Theory]
    [InlineData(ServiceTypes.Distortion, "cameraMatrix")]
    [InlineData(ServiceTypes.LumMultiColor, "pa")]
    [InlineData(ServiceTypes.AngleShift, "coeff_r")]
    [InlineData(ServiceTypes.ColorDiff, "ColRowCoeffs_GR")]
    public void WrongArrayShapesAndNonFiniteCoefficientsBlockSerialization(ServiceTypes type, string key)
    {
        var root = CalibrationJsonDocument.CreateDefault(type).Json;
        root[key] = new JArray();
        var malformed = CalibrationJsonDocument.Parse(type, root.ToString());
        Assert.NotEmpty(malformed.Validate());
        Assert.Throws<FormatException>(() => malformed.BuildJson());
        var document = CalibrationJsonDocument.CreateDefault(type);
        document.Tables.Single(table => table.Key == key).Rows[0].Value = "Infinity";
        Assert.Throws<FormatException>(() => document.BuildJson());
    }

    [Theory]
    [InlineData(ServiceTypes.LumOneColor, "Gain_x")]
    [InlineData(ServiceTypes.LumMultiColor, "Gain[0]")]
    public void ZeroEffectiveNormalizationGainCannotBeSaved(ServiceTypes type, string path)
    {
        var document = CalibrationJsonDocument.CreateDefault(type);
        document.Parameters.Concat(document.Tables.SelectMany(table => table.Rows)).Single(parameter => parameter.Path == path).Value = "0";
        Assert.Throws<FormatException>(() => document.BuildJson());
    }

    [Theory]
    [InlineData(ServiceTypes.LumMultiColor, "pa[0]")]
    [InlineData(ServiceTypes.LumMultiColor, "Gain[0]")]
    [InlineData(ServiceTypes.Distortion, "cameraMatrix[0]")]
    [InlineData(ServiceTypes.Distortion, "distCoeffs[0]")]
    [InlineData(ServiceTypes.DarkNoise, "DarkNoiseRatio")]
    [InlineData(ServiceTypes.ColorShift, "offset[0].X")]
    public void NativeNarrowingCannotOverflowFromFiniteDoubleValues(ServiceTypes type, string path)
    {
        var document = CalibrationJsonDocument.CreateDefault(type);
        document.Parameters.Concat(document.Tables.SelectMany(table => table.Rows)).Single(parameter => parameter.Path == path).Value = "1e300";
        Assert.Throws<FormatException>(() => document.BuildJson());
    }

    [Fact]
    public void NativeDoubleFieldsAndUnusedArrayExtensionsKeepTheirWiderRange()
    {
        var four = CalibrationJsonDocument.CreateDefault(ServiceTypes.LumFourColor);
        four.Tables.SelectMany(table => table.Rows).Single(parameter => parameter.Path == "a").Value = "1e300";
        Assert.Equal(1e300, JObject.Parse(four.BuildJson())["a"]!.Value<double>());
        var multi = CalibrationJsonDocument.CreateDefault(ServiceTypes.LumMultiColor).Json;
        ((JArray)multi["pa"]!).Add("vendor extension");
        Assert.Equal("vendor extension", JObject.Parse(CalibrationJsonDocument.Parse(ServiceTypes.LumMultiColor, multi.ToString()).BuildJson())["pa"]![9]!.Value<string>());
        var tinyGain = CalibrationJsonDocument.CreateDefault(ServiceTypes.LumMultiColor);
        tinyGain.Tables.SelectMany(table => table.Rows).Single(parameter => parameter.Path == "Gain[0]").Value = "1e-300";
        Assert.Throws<FormatException>(() => tinyGain.BuildJson());
    }

    [Fact]
    public void DraftJsonPreservesOtherFormEditsWhileStructuralValidationStillFails()
    {
        var document = CalibrationJsonDocument.CreateDefault(ServiceTypes.AngleShift);
        document.Parameters.Single(parameter => parameter.Path == "coefficient_order").Value = "3";
        document.Parameters.Single(parameter => parameter.Path == "optical_center_x").Value = "123.5";
        var draft = JObject.Parse(document.BuildDraftJson());
        Assert.Equal(3, draft["coefficient_order"]!.Value<int>());
        Assert.Equal(123.5, draft["optical_center_x"]!.Value<double>());
        Assert.Equal(2, ((JArray)draft["coeff_r"]!).Count);
        Assert.NotEmpty(document.Validate());
        Assert.Throws<FormatException>(() => document.BuildJson());
    }

    [Fact]
    public void SpatialPreviewUsesNativeBgrOrderAndTruncatedSourceSamplingOffsets()
    {
        var document = CalibrationJsonDocument.CreateDefault(ServiceTypes.ColorShift);
        var identity = CalibrationSpatialPreview.Create(document, 101, 81);
        Assert.Equal(new[] { "B", "G", "R" }, identity.Series.Select(series => series.Name));
        foreach (var series in identity.Series)
            Assert.Equal(identity.ReferenceGrid.SelectMany(line => line), series.Lines.SelectMany(line => line));
        document.Parameters.Single(parameter => parameter.Path == "offset[0].X").Value = "1.75";
        var shifted = CalibrationSpatialPreview.Create(document, 101, 81);
        // Grid line x=10 is the first retained vertical line after a positive one-pixel shift.
        Assert.Equal(9, shifted.Series[0].Lines[0][0].X);
        Assert.Equal(0, shifted.Series[0].Lines[0][0].Y);
    }

    [Fact]
    public void NeutralColorDiffAndAnglePreviewRetainIdentityAndAngleValidityMask()
    {
        var color = CalibrationSpatialPreview.Create(CalibrationJsonDocument.CreateDefault(ServiceTypes.ColorDiff));
        foreach (var series in color.Series)
        {
            var expected = color.ReferenceGrid.SelectMany(line => line).ToArray();
            var actual = series.Lines.SelectMany(line => line).ToArray();
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].X, actual[i].X, 9);
                Assert.Equal(expected[i].Y, actual[i].Y, 9);
            }
        }
        var angle = CalibrationSpatialPreview.Create(CalibrationJsonDocument.CreateDefault(ServiceTypes.AngleShift));
        Assert.Equal(3, angle.Series.Count);
        Assert.All(angle.Series, series => Assert.NotEmpty(series.Lines));
        Assert.All(angle.Series.SelectMany(series => series.Lines).SelectMany(line => line), point => Assert.True(
            Math.Pow(point.X - 960, 2) + Math.Pow(point.Y - 540, 2) <= 540 * 540 + 1e-6));
    }

    [Fact]
    public void AnglePreviewUsesDocumentTargetLayoutInsteadOfDefaultPreviewDimensions()
    {
        var json = CalibrationJsonDocument.CreateDefault(ServiceTypes.AngleShift).Json;
        json["target_col"] = 320; json["target_row"] = 240;
        json["optical_center_x"] = 160; json["optical_center_y"] = 120;
        var preview = CalibrationSpatialPreview.Create(CalibrationJsonDocument.Parse(ServiceTypes.AngleShift, json.ToString()), 1920, 1080);
        Assert.Equal(320, preview.Width); Assert.Equal(240, preview.Height);
        Assert.All(preview.Series.SelectMany(series => series.Lines).SelectMany(line => line), point =>
            Assert.True(point.X >= 0 && point.X < 320 && point.Y >= 0 && point.Y < 240));
        Assert.All(preview.Series, series => Assert.NotEmpty(series.Lines));
    }

    [Fact]
    public void ColorDiffConstantTermKeepsNativeCenterDirectionAndDistanceScale()
    {
        var json = CalibrationJsonDocument.CreateDefault(ServiceTypes.ColorDiff).Json;
        json["w"] = 101; json["h"] = 81; json["CenterCol"] = 50; json["CenterRow"] = 40;
        json["MeasDis"] = 2; json["CalibDis"] = 4;
        json["ColorDiffCoeffs_GR"] = new JArray(1, 0);
        var preview = CalibrationSpatialPreview.Create(CalibrationJsonDocument.Parse(ServiceTypes.ColorDiff, json.ToString()));
        Assert.Contains(new Point(50, 38), preview.Series.Single(series => series.Name == "R").Lines.SelectMany(line => line));
    }

    [Fact]
    public void FishEyePreviewSupportsOutputDimensionsAndProducesFiniteSourceCoordinates()
    {
        var json = CalibrationJsonDocument.CreateDefault(ServiceTypes.Distortion).Json;
        json["w"] = 640; json["h"] = 480; json["s_w"] = 320; json["s_h"] = 240;
        json["cameraMatrix"] = new JArray(500, 0, 300, 0, 500, 220, 0, 0, 1);
        json["useFisheye"] = true;
        var preview = CalibrationSpatialPreview.Create(CalibrationJsonDocument.Parse(ServiceTypes.Distortion, json.ToString()));
        Assert.Single(preview.Series);
        Assert.NotEmpty(preview.Series[0].Lines);
        Assert.Equal(319, preview.ReferenceGrid.SelectMany(line => line).Max(point => point.X));
        Assert.Equal(239, preview.ReferenceGrid.SelectMany(line => line).Max(point => point.Y));
        Assert.All(preview.Series.SelectMany(series => series.Lines).SelectMany(line => line), point =>
            Assert.True(double.IsFinite(point.X) && double.IsFinite(point.Y)));
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8bom")]
    [InlineData("utf16le")]
    [InlineData("utf16be")]
    [InlineData("utf32le")]
    public void ReplacementBacksUpOriginalBytesAndPreservesEncoding(string encodingName)
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "source.json");
        Encoding encoding = encodingName switch
        {
            "utf8" => new UTF8Encoding(false), "utf8bom" => new UTF8Encoding(true),
            "utf16le" => new UnicodeEncoding(false, true), "utf16be" => new UnicodeEncoding(true, true),
            _ => new UTF32Encoding(false, true)
        };
        File.WriteAllText(path, "{\"a\":1,\"vendor\":\"中文\"}", encoding);
        byte[] original = File.ReadAllBytes(path);
        var snapshot = CalibrationJsonFileStore.Load(path);
        var saved = CalibrationJsonFileStore.Save(snapshot, "{\"a\":-2,\"vendor\":\"中文\"}");
        Assert.NotNull(saved.LastBackupPath);
        Assert.Equal(original, File.ReadAllBytes(saved.LastBackupPath!));
        Assert.Equal(encoding.CodePage, saved.Encoding.CodePage);
        Assert.Equal(encoding.GetPreamble(), saved.Encoding.GetPreamble());
        Assert.Equal(-2, JObject.Parse(saved.Json)["a"]!.Value<int>());
        Assert.Throws<IOException>(() => CalibrationJsonFileStore.Save(snapshot, "{\"a\":3}"));
        Assert.Equal(-2, JObject.Parse(File.ReadAllText(path))["a"]!.Value<int>());
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public void SameNameEditLogsTheSaveAndCacheRefreshWithoutLoggingRoutineLoads()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "color.json");
        File.WriteAllText(path, """{"a":1}""");
        var original = CalibrationJsonFileStore.Load(path);
        const string camera = "calibration-log-camera";
        using var cache = new LocalCalibrationCacheManager(camera);
        DeviceCameraCalibrationFile[] files = [new("color", cvColorVision.CalibrationType.Luminance, "Y", "color.json", path)];
        var hierarchy = Assert.IsType<Hierarchy>(LogManager.GetRepository(typeof(CalibrationJsonFileStore).Assembly));
        bool configured = hierarchy.Configured;
        var level = hierarchy.Root.Level;
        var appender = new MemoryAppender();
        LoggingEvent[] FileEvents() => appender.GetEvents()
            .Where(e => e.RenderedMessage?.Contains(path, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        try
        {
            hierarchy.Configured = true;
            hierarchy.Root.Level = Level.Info;
            hierarchy.Root.AddAppender(appender);
            cache.Prepare(files, "Y");
            Assert.Empty(FileEvents());

            CalibrationJsonFileStore.Save(original, """{"a":2}""");
            Assert.Throws<IOException>(() => CalibrationJsonFileStore.Save(original, """{"a":3}"""));
            Assert.Equal(Level.Info, Assert.Single(FileEvents()).Level);
            appender.Clear();

            cache.Prepare(files, "Y");
            cache.Prepare(files, "Y");
            cache.Prepare([files[0] with { DisplayName = "renamed" }], "another template");
            var refresh = Assert.Single(FileEvents());
            Assert.Equal(Level.Info, refresh.Level);
            Assert.Contains(camera, refresh.RenderedMessage);
            appender.Clear();

            File.WriteAllText(path, "invalid calibration");
            Assert.Throws<InvalidOperationException>(() => cache.Prepare(files, "Y"));
            var failure = Assert.Single(FileEvents());
            Assert.Equal(Level.Error, failure.Level);
            Assert.Contains(camera, failure.RenderedMessage);
        }
        finally
        {
            hierarchy.Root.RemoveAppender(appender);
            appender.Close();
            hierarchy.Root.Level = level;
            hierarchy.Configured = configured;
        }
    }

    [Fact]
    public void ExternalSourceChangesAndSaveAsCollisionsNeverOverwriteFiles()
    {
        using var directory = new TemporaryDirectory();
        string source = Path.Combine(directory.Path, "source.json"), target = Path.Combine(directory.Path, "copy.json");
        File.WriteAllText(source, "{\"a\":1}");
        var snapshot = CalibrationJsonFileStore.Load(source);
        File.WriteAllText(target, "{\"vendor\":42}");
        Assert.Throws<IOException>(() => CalibrationJsonFileStore.SaveAs(target, "{\"a\":2}", snapshot));
        Assert.Equal("{\"vendor\":42}", File.ReadAllText(target));
        File.WriteAllText(source, "{\"a\":9}");
        Assert.Throws<IOException>(() => CalibrationJsonFileStore.Save(snapshot, "{\"a\":2}"));
        string newTarget = Path.Combine(directory.Path, "new.json");
        Assert.Throws<IOException>(() => CalibrationJsonFileStore.SaveAs(newTarget, "{\"a\":2}", snapshot));
        Assert.False(File.Exists(newTarget));
        Assert.Equal("{\"a\":9}", File.ReadAllText(source));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.bak"));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public void InvalidJsonOrLockedSourceCannotReplaceOriginal()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "source.json");
        File.WriteAllText(path, "{\"a\":1}");
        var snapshot = CalibrationJsonFileStore.Load(path);
        Assert.ThrowsAny<Exception>(() => CalibrationJsonFileStore.Save(snapshot, "{\"a\":1,\"a\":2}"));
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => CalibrationJsonFileStore.Save(snapshot, "{\"a\":2}"));
        Assert.Equal("{\"a\":1}", File.ReadAllText(path));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ColorVisionCalibrationTests", Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
