using ColorVision.Engine;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;

namespace ProjectARVRPro.Process.MTF;

internal readonly struct MtfRecipeCorrection
{
    private readonly bool percentage;
    private readonly ILog? log;
    private readonly int? batchId;
    private readonly int masterId;

    public MtfRecipeCorrection(AlgResultMasterModel master, ILog log)
    {
        this.log = log;
        batchId = master.BatchId;
        masterId = master.Id;
        string? resultParameters = master.Params;
        if (string.IsNullOrWhiteSpace(resultParameters)) return;

        try
        {
            var snapshot = JObject.Parse(resultParameters);
            // Local MTF records its effective parameters. A legacy snapshot must explicitly identify ratio mode.
            JObject? parameters = snapshot["Algorithm"] is JValue { Value: "StripeMtf" }
                ? snapshot["Parameters"] as JObject : snapshot;
            if (ReferenceEquals(parameters, snapshot) && !JToken.DeepEquals(snapshot["CalcMethod"], new JValue(0))) return;
            percentage = parameters?["PercentageDisplay"] is JValue { Value: true };
        }
        catch (JsonException)
        {
            // Historical or vendor results may lack a usable parameter snapshot.
        }
    }

    public double Apply(double rawValue, RecipeBase recipe, string pointName)
    {
        double value = recipe.Apply(rawValue);
        if (!double.IsFinite(value))
            throw new InvalidOperationException($"MTF 修正值无效 [{pointName}]，原值={rawValue}，修正值={value}，Fix={recipe.Fix}，B={recipe.B}。");

        double ratio = ToRatio(value);
        double limited = Math.Clamp(ratio, 0, 1);
        if (limited != ratio)
            log?.Warn(FormattableString.Invariant($"MTF 修正越界 [{pointName}]，批次ID={batchId}，结果ID={masterId}，原值={rawValue:R}，Fix={recipe.Fix:R}，B={recipe.B:R}，修正值={value:R}，修正比例={ratio:R}，限幅后={limited:R}。"));
        return limited;
    }

    public double ToRatio(double value) => percentage ? value / 100 : value;
}
