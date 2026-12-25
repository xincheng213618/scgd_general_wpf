using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Blank;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.MTF.MTF07.MTFH;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.POI;
using System.Collections.ObjectModel;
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
            string code = ProcessResultCodeExporter.Generate(process);
            return CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.CSharp9), type.Name + ".cs");
        });
        Assembly[] dependencies = [typeof(object).Assembly, Assembly.Load("System.Runtime"),
            typeof(ObservableCollection<>).Assembly, typeof(JsonConvert).Assembly];
        var compilation = CSharpCompilation.Create("Receiver", sources,
            dependencies.Select(assembly => MetadataReference.CreateFromFile(assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(errors);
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
