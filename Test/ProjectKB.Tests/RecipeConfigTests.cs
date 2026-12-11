using ColorVision.Engine.FlowProcessing;
using System.IO;
using Xunit;

namespace ProjectKB.Tests;

public class RecipeConfigTests
{
    [Fact]
    public void NonFiniteStoredBacklightSettingsLeaveMeasuredValuesExportable()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-Backlight-");
        string recipePath = Path.Combine(directory.FullName, "recipes.json");
        string csvPath = Path.Combine(directory.FullName, "result.csv");
        try
        {
            File.WriteAllText(recipePath, """
                {
                  "MODEL-A": {
                    "EnableBacklightAutotune": true,
                    "BacklightAutotuneSteepness": "Infinity",
                    "BacklightAutotuneAvgLvQ1": 5,
                    "BacklightAutotuneAvgLvQ3": "Infinity",
                    "BacklightAutotuneMinLvQ1": 2,
                    "BacklightAutotuneMinLvQ3": 10,
                    "BacklightAutotuneUniformityQ1": "NaN",
                    "BacklightAutotuneUniformityQ3": 90
                  }
                }
                """);
            KBRecipeConfig recipe = RecipeManager.LoadFromFile(recipePath)!["MODEL-A"];
            Assert.True(double.IsPositiveInfinity(recipe.BacklightAutotuneAvgLvQ3));
            var result = new KBItemMaster
            {
                Model = "MODEL-A", AvgLv = 10, MinLv = 4, LvUniformity = 0.5, Result = true,
                FlowStatus = FlowStatus.Completed, RecipeSnapshot = KBRecipeSnapshot.Capture("MODEL-A", recipe),
                Items = [new KBItem { Name = "A", Lv = 10 }],
            };

            BacklightAutotuneService.Apply(result, result.RecipeSnapshot.Recipe);

            Assert.True(result.BacklightAutotuneApplied);
            Assert.Equal(5, result.BacklightAutotuneSteepness);
            Assert.Equal(10, result.AvgLv);
            Assert.Equal(10, result.AvgLvAdjusted);
            Assert.Equal(-1, result.AvgLvQ3);
            Assert.Equal(0.5, result.LvUniformity);
            Assert.Equal(0.5, result.LvUniformityAdjusted);
            Assert.Equal(-1, result.UniformityQ1);
            Assert.Equal(3.78, Math.Round(result.MinLv, 2));
            Assert.Equal(4, BacklightAutotuneService.GetOriginalMinLv(result));
            Assert.True(double.IsPositiveInfinity(result.RecipeSnapshot.Recipe.BacklightAutotuneAvgLvQ3));

            result.SaveCsv(csvPath, KBCsvDataType.Lv);
            string row = File.ReadAllLines(csvPath)[1];
            string[] fields = row.Split(',');
            Assert.Equal("10.00", fields[4]);
            Assert.Equal("3.78", fields[5]);
            Assert.DoesNotContain("NaN", row);
            Assert.DoesNotContain("Infinity", row);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(0d, 1e-300, double.MaxValue)]
    [InlineData(1.2e308, 1.6e308, 5d)]
    public void FiniteQuartilesKeepTheirMidpointUnderExtremeScaling(double q1, double q3, double steepness)
    {
        double midpoint = q1 / 2 + q3 / 2;
        var result = new KBItemMaster { AvgLv = midpoint };
        BacklightAutotuneService.Apply(result, new KBRecipeConfig
        {
            EnableBacklightAutotune = true,
            BacklightAutotuneAvgLvQ1 = q1,
            BacklightAutotuneAvgLvQ3 = q3,
            BacklightAutotuneSteepness = steepness
        });
        Assert.True(result.BacklightAutotuneApplied);
        Assert.Equal(midpoint, result.AvgLvAdjusted);
    }

    [Fact]
    public void CopyFromCopiesValuesAndPreservesTargetNotifications()
    {
        KBRecipeConfig source = new()
        {
            EnableKeyLvLimit = false,
            MinKeyLv = 1.1,
            MaxKeyLv = 2.2,
            EnableAvgLvLimit = false,
            MaxAvgLv = 3.3,
            MinAvgLv = 1.2,
            EnableUniformityLimit = false,
            MinUniformity = 85,
            EnableKeyLcLimit = false,
            MinKeyLc = 12,
            MaxKeyLc = 115,
            KeyLcNeighborhoodRadiusMm = 45,
            KeyLcPixelsPerMillimeter = 12,
            EnableBacklightAutotune = true,
            BacklightAutotuneSteepness = 7,
            BacklightAutotuneAvgLvQ1 = 1,
            BacklightAutotuneAvgLvQ3 = 2,
            BacklightAutotuneMinLvQ1 = 3,
            BacklightAutotuneMinLvQ3 = 4,
            BacklightAutotuneUniformityQ1 = 5,
            BacklightAutotuneUniformityQ3 = 6
        };
        KBRecipeConfig target = new();
        List<string?> changedProperties = [];
        target.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        target.CopyFrom(source);

        foreach (var property in typeof(KBRecipeConfig).GetProperties().Where(property => property.CanRead && property.CanWrite))
        {
            Assert.Equal(property.GetValue(source), property.GetValue(target));
        }
        Assert.Contains(nameof(KBRecipeConfig.MinKeyLv), changedProperties);

        int notificationCount = changedProperties.Count;
        target.MinKeyLv = 9.9;
        Assert.True(changedProperties.Count > notificationCount);
    }
}
