using System.Collections.Generic;

namespace ProjectARVRPro.Process.MTF.MTFHV0478_5
{
    public class MTFHV0478_5TestResult
    {
        /// <summary>按 Name 区分点位和 H/V 方向，MeasurementUnavailable 为 true 时缺测。</summary>
        public List<ObjectiveTestItem> Items { get; set; } = new List<ObjectiveTestItem>();
    }
}
