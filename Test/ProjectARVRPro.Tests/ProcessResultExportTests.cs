using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Blank;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.MTF.MTF07.MTFH;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.POI;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;

namespace ProjectARVRPro.Tests;

public sealed class ProcessResultExportTests
{
    [Fact]
    public void EverySelectableMeasurementCompilesWithOnlyFrameworkTypesAndJsonNet()
    {
        var types = typeof(IProcess).Assembly.GetTypes().Where(type =>
            typeof(IProcess).IsAssignableFrom(type) && !type.IsAbstract &&
            !ProcessTypeCatalog.IsHistoryOnly(type) && type != typeof(BlankProcess));

        var sources = types.Select(type =>
        {
            var process = (IProcess)Activator.CreateInstance(type)!;
            return (type.Name, ProcessResultCodeExporter.Generate(process));
        });
        var errors = Compile(sources).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(errors);
    }

    private static CSharpCompilation Compile(IEnumerable<(string Name, string Code)> sources)
    {
        Assembly[] dependencies = [typeof(object).Assembly, Assembly.Load("System.Runtime"),
            typeof(ObservableCollection<>).Assembly, typeof(JsonConvert).Assembly];
        var options = new CSharpParseOptions(LanguageVersion.CSharp9);
        return CSharpCompilation.Create("Receiver",
            sources.Select(source => CSharpSyntaxTree.ParseText(source.Code, options, source.Name + ".cs")),
            dependencies.Select(assembly => MetadataReference.CreateFromFile(assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    [Fact]
    public void CustomMtfReceiverParsesMultipleScreensThroughTheirConfiguredTypes()
    {
        var vertical = new CustomMTFConfig
        {
            OutputKey = "Near-A", ResultClassName = "NearResult", Direction = "V",
            Fields = [new() { Radius = 0.55m, Right = true }]
        };
        string code = ProcessResultCodeExporter.GenerateCustomMtf(
            [new(), new() { OutputKey = "MTF_Blue" }, vertical]);
        const string client = """
            using ArvrResults.CustomMTFProcess;
            public static class Client
            {
                public static double[] Read(string json)
                {
                    var screens = ProjectARVRResult.Parse(json).Data.CustomMTFTestResults;
                    MTFLionTestResult lion = screens.MTF_Lion;
                    MTFLionTestResult blue = screens.MTF_Blue;
                    NearResult near = screens.Near_A;
                    return new[] { lion.MTF_H_Left_0_65F.Value, blue.MTF_V_RightUp_0_8F.Value, near.MTF_V_Right_0_55F.Value };
                }
            }
            """;
        using var image = new MemoryStream();
        var compilation = Compile([("Mtf", code), ("Client", client)]).Emit(image);
        Assert.True(compilation.Success, string.Join(Environment.NewLine, compilation.Diagnostics));
        var read = Assembly.Load(image.ToArray()).GetType("Client")!.GetMethod("Read")!.CreateDelegate<Func<string, double[]>>();

        var result = new ObjectiveTestResult
        {
            CustomMTFTestResults = new()
            {
                ["MTF_Lion"] = new() { ["MTF_H_Left_0_65F"] = new() { Value = 0.62 } },
                ["MTF_Blue"] = new() { ["MTF_V_RightUp_0_8F"] = new() { Value = 0.47 } },
                ["Near-A"] = new() { ["MTF_V_Right_0_55F"] = new() { Value = 0.71 } }
            }
        };
        string json = JsonConvert.SerializeObject(new { EventName = "ProjectARVRResult", Data = result });
        Assert.Equal(new[] { 0.62, 0.47, 0.71 }, read(json));
    }

    [Fact]
    public void TrailingWidthReceiverReadsNumberedPointsAndDirectionLimitsWithoutItemNames()
    {
        var process = new TrailingWidthProcess();
        process.Config.OutputKey = " Near ";
        string code = ProcessResultCodeExporter.Generate(process);
        Assert.Contains("\"Near\"", code);
        Assert.DoesNotContain("DynamicTestResults", code);
        const string client = """
            using ArvrResults.TrailingWidthProcess;
            public static class Client
            {
                public static bool Read(string json)
                {
                    var result = ProjectARVRResult.Parse(json).Data.TrailingWidthTestResults["Near"];
                    var p = result.Points[0];
                    return result.Points.Count == 1 && p.Point == 1 && p.Top.Value == 5 && p.Top.UpLimit == 5 &&
                        !p.Top.TestResult && p.Bottom.TestResult && p.Left.Value == 1 && p.Right.Value == 2 &&
                        !result.MaxTrailingWidth.TestResult;
                }
            }
            """;
        using var image = new MemoryStream();
        var compilation = Compile([("Width", code), ("Client", client)]).Emit(image);
        Assert.True(compilation.Success, string.Join(Environment.NewLine, compilation.Diagnostics));
        var read = Assembly.Load(image.ToArray()).GetType("Client")!.GetMethod("Read")!.CreateDelegate<Func<string, bool>>();
        ObjectiveTestItem Item(double width) => new() { Value = width, UpLimit = 5, ExclusiveUpperLimit = true };
        var data = new ObjectiveTestResult();
        data.TrailingWidthTestResults["Near"] = new(Item(5), [new(1, Item(5), Item(3), Item(1), Item(2))]);
        Assert.True(read(JsonConvert.SerializeObject(new { EventName = "ProjectARVRResult", Data = data })));
    }

    [Fact]
    public void LuminanceIncludesNestedTypesAndEscapesTheActualScreenKey()
    {
        var process = new LuminanceChromaticityProcess();
        const string key = "Green.\"left\"\\row\n2";
        process.Config.Key = $" {key} ";

        string code = ProcessResultCodeExporter.Generate(process);

        Assert.Contains("Newtonsoft.Json", code);
        Assert.Contains(JsonConvert.ToString(key), code);
        Assert.Matches(@"Dictionary<string,\s*LuminanceChromaticityTestResult>\??\s+LuminanceChromaticityTestResults\b", code);
        Assert.Contains("class LuminanceChromaticityTestResult", code);
        Assert.Contains("AverageLuminance", code);
        Assert.Contains("class ObjectiveTestItem", code);
        Assert.Contains("class PoixyuvData", code);
        Assert.Matches(@"\bdouble\??\s+X\b", code);
        Assert.Matches(@"\bdouble\??\s+x\b", code);
        Assert.DoesNotContain("ViewPoixyuvDatas", code);
        Assert.DoesNotContain("W255TestResult", code);
    }

    [Fact]
    public void CombinedStepUsesBothScreenKeysAndOnlyApplicableCompatibilityFields()
    {
        var process = new FieldOfViewCrossProcess();
        process.Config.CenterKey = " Center_R ";

        string code = ProcessResultCodeExporter.Generate(process);

        Assert.Contains("FieldOfViewTestResults", code);
        Assert.Contains("\"W51\"", code);
        Assert.Contains("W51TestResult", code);
        Assert.Contains("OpticCenterTestResults", code);
        Assert.Contains("\"Center_R\"", code);
        Assert.DoesNotMatch(@"\bOpticCenterTestResult\s*\{\s*get\b", code);
    }

    [Fact]
    public void Mtf058SwitchesFromListToKeyedDictionaryWhenNamed()
    {
        var process = new MTFHV058Process();
        process.Config.Name = " ";
        string list = ProcessResultCodeExporter.Generate(process);
        Assert.Contains("MTFHV058TestResults", list);
        Assert.DoesNotContain("DynamicMTFHV058TestResults", list);

        process.Config.Name = " Near ";
        string keyed = ProcessResultCodeExporter.Generate(process);
        Assert.Contains("DynamicMTFHV058TestResults", keyed);
        Assert.Contains("\"Near\"", keyed);
        Assert.DoesNotMatch(@"\bMTFHV058TestResults\b", keyed);
    }

    [Fact]
    public void DuplicateMtfStepExportsTheEffectiveDynamicKey()
    {
        ProcessMeta[] group = [
            new() { Process = new MTFProcess { Config = new() { Name = "Panel" } } },
            new() { Process = new MTFProcess { Config = new() { Name = "Panel" } } }];
        string code = ProcessResultCodeExporter.Generate(group[0].GetProcessForExecution(group)!);

        Assert.Contains("DynamicTestResults", code);
        Assert.Contains("\"Panel_Step1\"", code);
        Assert.Contains("class ObjectiveTestItem", code);
    }

    [Fact]
    public void Mtf07ExcludesTheIgnoredItemProjection()
    {
        string code = ProcessResultCodeExporter.Generate(new MTFH07Process());

        Assert.Contains("MTF_H_Center_0F", code);
        Assert.DoesNotMatch(@"\bItems\b", code);
    }

    [Fact]
    public void StrayLightShowsEachConfiguredPoiKeyWithOneSharedDictionary()
    {
        var process = new StrayLightProcess();
        process.Config.Name = "Panel";
        process.Config.BackgroundLightTemplateName = "";
        process.Config.BackgroundLightPoiNames = "";
        Assert.DoesNotContain("Panel_BackgroundLight", ProcessResultCodeExporter.Generate(process));
        process.Config.BackgroundLightTemplateName = "Background";
        var code = ProcessResultCodeExporter.Generate(process);
        Assert.Contains("\"Panel_MainImage\"", code);
        Assert.Contains("\"Panel_BackgroundLight\"", code);
        Assert.Contains("\"Panel_Signal\"", code);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(code, @"\bDynamicPoixyuvDatas\s*\{\s*get\b"));
    }

    [Fact]
    public void BlankStepHasNoMeasurementToExport() =>
        Assert.Throws<InvalidOperationException>(() => ProcessResultCodeExporter.Generate(new BlankProcess()));
}
