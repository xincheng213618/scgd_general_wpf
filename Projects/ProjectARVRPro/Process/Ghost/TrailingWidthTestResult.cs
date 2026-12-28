using Newtonsoft.Json;

namespace ProjectARVRPro.Process.Ghost;

public sealed record TrailingWidthPointResult(int Point, ObjectiveTestItem Top, ObjectiveTestItem Bottom,
    ObjectiveTestItem Left, ObjectiveTestItem Right);

public sealed record TrailingWidthTestResult(ObjectiveTestItem MaxTrailingWidth, List<TrailingWidthPointResult> Points)
{
    // 步骤快照和 CSV 保持原列序，标准回包只发送 MaxTrailingWidth 和 Points。
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<ObjectiveTestItem> Items
    {
        get
        {
            yield return MaxTrailingWidth;
            foreach (var point in Points)
            {
                yield return point.Left;
                yield return point.Right;
            }
            foreach (var point in Points)
            {
                yield return point.Top;
                yield return point.Bottom;
            }
        }
    }
}
