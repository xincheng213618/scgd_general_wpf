using ColorVision.Engine;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;
using System.IO;

namespace ProjectARVRPro.Process.MTF;

internal readonly struct MtfRecipeCorrection
{
    private readonly MtfScale inputScale;
    private readonly bool percentageRecipe;
    private readonly bool validateInput;
    private readonly ILog? log;
    private readonly int? batchId;
    private readonly int masterId;

    public MtfRecipeCorrection(AlgResultMasterModel master, ILog log, MTFProcessConfig? flatConfig = null)
    {
        this.log = log;
        batchId = master.BatchId;
        masterId = master.Id;
        validateInput = flatConfig != null;
        inputScale = flatConfig?.InputScale ?? MtfScale.Auto;
        if (inputScale == MtfScale.Auto)
            inputScale = ReadScale(master.Params, useServiceDefault: validateInput);
        if (flatConfig == null)
        {
            // Fixed, grouped and partition recipes historically use the producer's units.
            percentageRecipe = inputScale == MtfScale.Percent;
            return;
        }

        var recipe = flatConfig.RecipeConfig.UnifiedRecipe;
        percentageRecipe = flatConfig.RecipeScale switch
        {
            MtfScale.Auto => recipe.Min > 1 || recipe.Max > 1,
            MtfScale.Percent => true,
            MtfScale.Ratio => false,
            _ => throw new InvalidDataException("MTF 配方单位无效。")
        };
        if (!double.IsFinite(recipe.Min) || !double.IsFinite(recipe.Max) ||
            recipe.Min < 0 || recipe.Max < 0 || ToRatio(recipe.Min) > 1 || ToRatio(recipe.Max) > 1)
            throw new InvalidDataException($"MTF 配方限值与单位不一致，Min={recipe.Min}，Max={recipe.Max}。");
    }

    private static MtfScale ReadScale(string? resultParameters, bool useServiceDefault)
    {
        if (string.IsNullOrWhiteSpace(resultParameters)) return MtfScale.Auto;
        try
        {
            var snapshot = JObject.Parse(resultParameters);
            bool local = snapshot["Algorithm"] is JValue { Value: "StripeMtf" };
            if (!local && !JToken.DeepEquals(snapshot["CalcMethod"], new JValue(0))) return MtfScale.Auto;
            JObject? parameters = local ? snapshot["Parameters"] as JObject : snapshot;
            return parameters?["PercentageDisplay"] switch
            {
                JValue { Value: true } => MtfScale.Percent,
                JValue { Value: false } => MtfScale.Ratio,
                // MTF2/MTF.schema.json defaults to true. Local StripeMtf has a different default.
                null when useServiceDefault && !local => MtfScale.Percent,
                _ => MtfScale.Auto
            };
        }
        catch (JsonException)
        {
            return MtfScale.Auto;
        }
    }

    public double Apply(double rawValue, RecipeBase recipe, string pointName)
    {
        double input = rawValue;
        if (validateInput)
        {
            bool percent = inputScale == MtfScale.Percent;
            if (!Enum.IsDefined(inputScale) || !double.IsFinite(rawValue) || rawValue < 0 || rawValue > (percent ? 100 : 1))
                throw new InvalidDataException($"MTF 结果 ID {masterId} 点位 [{pointName}] 原值={rawValue:R}，超出范围，请核对算法原值单位和 PercentageDisplay（{inputScale}）。");
            if (percent != percentageRecipe)
                input = percent ? rawValue / 100 : rawValue * 100;
        }
        double value = recipe.Apply(input);
        if (!double.IsFinite(value))
            throw new InvalidOperationException($"MTF 修正值无效 [{pointName}]，原值={rawValue}，修正值={value}，Fix={recipe.Fix}，B={recipe.B}。");

        double ratio = ToRatio(value);
        double limited = Math.Clamp(ratio, 0, 1);
        if (limited != ratio)
            log?.Warn(FormattableString.Invariant($"MTF 修正越界 [{pointName}]，批次ID={batchId}，结果ID={masterId}，原值={rawValue:R}，Fix={recipe.Fix:R}，B={recipe.B:R}，修正值={value:R}，修正比例={ratio:R}，限幅后={limited:R}。"));
        return limited;
    }

    public double ToRatio(double value) => percentageRecipe ? value / 100 : value;
}
