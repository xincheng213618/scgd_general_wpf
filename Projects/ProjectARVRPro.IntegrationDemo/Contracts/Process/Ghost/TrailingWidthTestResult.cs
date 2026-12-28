using System.Collections.Generic;

namespace ProjectARVRPro.Process.Ghost
{
    /// <summary>方块拖尾宽度（px）。四边与整体最大值共用严格上限，0 表示仅测量。缺测时 Points 为空。</summary>
    public class TrailingWidthTestResult
    {
        public ObjectiveTestItem MaxTrailingWidth { get; set; }
        public List<TrailingWidthPointResult> Points { get; set; } = new List<TrailingWidthPointResult>();
    }

    /// <summary>Point 从 1 起，按 Flow 的实际测量顺序编号。</summary>
    public class TrailingWidthPointResult
    {
        public int Point { get; set; }
        public ObjectiveTestItem Top { get; set; }
        public ObjectiveTestItem Bottom { get; set; }
        public ObjectiveTestItem Left { get; set; }
        public ObjectiveTestItem Right { get; set; }
    }
}
