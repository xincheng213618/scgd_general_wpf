using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons.MTF2;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.MTF.MTF07;
using ProjectARVRPro.Process.MTF.MTF07.MTFH;
using ProjectARVRPro.Process.MTF.MTF07.MTFV;
using ProjectARVRPro.Recipe;

namespace ProjectARVRPro.Tests;

public sealed class MTF07DynamicResultBuilderTests
{
    [Fact]
    public void ProcessConfigs_MapOnlyTheirConfiguredStripePoints()
    {
        var h = new MTFH07ProcessConfig();
        var v = new MTFV07ProcessConfig();

        Assert.True(h.TryGetItemName("Center_0F_H", out string hCenter));
        Assert.Equal(nameof(MTFH07TestResult.MTF_H_Center_0F), hCenter);
        Assert.True(v.TryGetItemName("LeftUp_0.7F_V", out string vLeftUp));
        Assert.Equal(nameof(MTFV07TestResult.MTF_V_LeftUp_0_7F), vLeftUp);
        Assert.False(h.TryGetItemName("Center_0F_V", out _));
        Assert.False(v.TryGetItemName("Center_0F_H", out _));
        Assert.False(h.TryGetItemName("Unconfigured_H", out _));
    }

    [Fact]
    public void PopulateItem_AppliesTheRecipeForThatPoint()
    {
        var item = new ObjectiveTestItem { Name = nameof(MTFH07TestResult.MTF_H_LeftUp_0_7F) };
        var source = new MTFItem { name = "LeftUp_0.7F_H", mtfValue = 0.3 };
        var recipe = new RecipeBase(0.5, 0.9, 2, 0.1);

        var correction = default(MtfRecipeCorrection);
        MTF07DynamicResultBuilder.PopulateItem(item, source, recipe, "F3", "%", correction);

        Assert.Equal(0.7, item.Value, 10);
        Assert.Equal("0.700", item.TestValue);
        Assert.Equal(0.5, item.LowLimit);
        Assert.Equal(0.9, item.UpLimit);
        Assert.Equal("%", item.Unit);
    }

    [Theory]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"PercentageDisplay":false}}""", 0.5, 0.5, 1, false)]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"PercentageDisplay":false}}""", 0.5, 0.6, 1, true)]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"PercentageDisplay":true}}""", 50, 10, 0.6, false)]
    [InlineData("""{"CalcMethod":0,"PercentageDisplay":true}""", 50, 51, 1, true)]
    [InlineData("""{"CalcMethod":0,"PercentageDisplay":false}""", 0.5, -0.5, 0, false)]
    [InlineData("""{"CalcMethod":0,"PercentageDisplay":false}""", 0.5, -0.6, 0, true)]
    [InlineData("""{"CalcMethod":1,"PercentageDisplay":false}""", 2, 1, 1, true)]
    [InlineData(null, 2, 1, 1, true)]
    public void PopulateItem_LimitsTheCorrectedRatioAndLogsOutOfRangeValues(string? parameters, double rawValue, double offset, double expected, bool warns)
    {
        var repository = new Hierarchy { Configured = true };
        var appender = new MemoryAppender();
        repository.Root.AddAppender(appender);
        var log = new LogImpl(repository.GetLogger(nameof(MTF07DynamicResultBuilderTests)));
        var master = new AlgResultMasterModel { Id = 23, BatchId = 41, Params = parameters };
        var item = new ObjectiveTestItem();
        var source = new MTFItem { name = "Center_0F_H", mtfValue = rawValue };
        var recipe = new RecipeBase(0, 0, 1, offset);
        var correction = new MtfRecipeCorrection(master, log);

        MTF07DynamicResultBuilder.PopulateItem(item, source, recipe, "F3", "%", correction);
        Assert.Equal(expected, item.Value, 10);
        if (warns)
        {
            var entry = Assert.Single(appender.GetEvents());
            Assert.Equal(Level.Warn, entry.Level);
            Assert.Contains("MTF 修正越界 [Center_0F_H]，批次ID=41，结果ID=23", entry.RenderedMessage);
            Assert.Contains(FormattableString.Invariant($"原值={rawValue:R}，Fix=1，B={offset:R}，修正值={rawValue + offset:R}"), entry.RenderedMessage);
            Assert.Contains(FormattableString.Invariant($"限幅后={expected:R}"), entry.RenderedMessage);
        }
        else
            Assert.Empty(appender.GetEvents());
    }

    [Fact]
    public void PopulateItem_NormalizesPercentageRecipeLimitsForJudgment()
    {
        var item = new ObjectiveTestItem();
        var source = new MTFItem { name = "Center_0F_H", mtfValue = 50 };
        var master = new AlgResultMasterModel { Params = """{"CalcMethod":0,"PercentageDisplay":true}""" };
        var log = new LogImpl(new Hierarchy().GetLogger(nameof(MTF07DynamicResultBuilderTests)));
        var correction = new MtfRecipeCorrection(master, log);

        MTF07DynamicResultBuilder.PopulateItem(item, source, new RecipeBase(55, 65, 1, 10), "F3", "%", correction);

        Assert.Equal(0.6, item.Value);
        Assert.Equal(0.55, item.LowLimit);
        Assert.Equal(0.65, item.UpLimit);
        Assert.True(item.TestResult);
    }

    [Fact]
    public void PopulateItem_RejectsNonFiniteCorrections()
    {
        var item = new ObjectiveTestItem();
        var source = new MTFItem { name = "Center_0F_H", mtfValue = 2 };
        var recipe = new RecipeBase(0, 0, 1, double.PositiveInfinity);

        var error = Assert.Throws<InvalidOperationException>(() => MTF07DynamicResultBuilder.PopulateItem(item, source, recipe, "F3", "%", default));

        Assert.Contains("MTF 修正值无效 [Center_0F_H]", error.Message);
        Assert.Null(item.TestValue);
    }

    [Fact]
    public void ProcessConfigs_HaveIndependentKeysAndPointRecipes()
    {
        var h = new MTFH07ProcessConfig { Key = " MTFH071 " };
        var v = new MTFV07ProcessConfig { Key = " MTFV071 " };
        h.RecipeConfig.MTF_H_Center_0F.Min = 0.6;

        Assert.Equal("MTFH071", h.GetOutputKey());
        Assert.Equal("MTFV071", v.GetOutputKey());
        Assert.Equal("MTFH07", new MTFH07ProcessConfig().GetOutputKey());
        Assert.Equal("MTFV07", new MTFV07ProcessConfig().GetOutputKey());
        Assert.Equal(0.6, h.RecipeConfig.MTF_H_Center_0F.Min);
        Assert.Equal(0.5, h.RecipeConfig.MTF_H_LeftUp_0_7F.Min);
        Assert.Equal(0.5, v.RecipeConfig.MTF_V_Center_0F.Min);
        Assert.NotSame(h.RecipeConfig.MTF_H_Center_0F, h.RecipeConfig.MTF_H_LeftUp_0_7F);
    }

    [Fact]
    public void PerPointRecipes_RoundTripWithoutUnifiedRecipe()
    {
        const string json = """
            {
              "RecipeConfig": {
                "MTF_H_Center_0F": { "Min": 0.65, "Max": 0.9, "Fix": 1, "B": 0 },
                "MTF_H_LeftUp_0_7F": { "Min": 0.7, "Max": 0.95, "Fix": 1, "B": 0 }
              }
            }
            """;

        var config = JsonConvert.DeserializeObject<MTFH07ProcessConfig>(json);
        string serialized = JsonConvert.SerializeObject(config);

        Assert.NotNull(config);
        Assert.Equal(0.65, config.RecipeConfig.MTF_H_Center_0F.Min);
        Assert.Equal(0.7, config.RecipeConfig.MTF_H_LeftUp_0_7F.Min);
        Assert.DoesNotContain("UnifiedRecipe", serialized);
    }

    [Fact]
    public void KeyedWriter_StoresStandardTypedTestResults()
    {
        var destination = new ObjectiveTestResult();
        var h = new MTFH07TestResult();
        var replacement = new MTFH07TestResult
        {
            MTF_H_Center_0F = new ObjectiveTestItem { Name = "MTF_H_Center_0F", Value = 0.8 }
        };
        var v = new MTFV07TestResult();

        KeyedTestResultWriter.Write(destination, "MTFH07", h);
        KeyedTestResultWriter.Write(destination, "mtfh07", replacement);
        KeyedTestResultWriter.Write(destination, "MTFV07", v);

        Assert.Single(destination.MTFH07TestResults);
        Assert.Same(replacement, destination.MTFH07TestResults["MTFH07"]);
        Assert.Same(v, destination.MTFV07TestResults["MTFV07"]);

        JObject json = JObject.Parse(JsonConvert.SerializeObject(destination));
        Assert.Equal(0.8, json["MTFH07TestResults"]?["MTFH07"]?["MTF_H_Center_0F"]?["Value"]?.Value<double>());
        Assert.Null(json["MTFH07TestResults"]?["MTFH07"]?["Items"]);
    }
}
