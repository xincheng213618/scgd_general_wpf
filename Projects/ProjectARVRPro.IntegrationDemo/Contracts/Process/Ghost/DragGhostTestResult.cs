namespace ProjectARVRPro.Process.Ghost
{
    /// <summary>用于读取历史拖影亮度比结果。</summary>
    public class DragGhostTestResult
    {
        public ObjectiveTestItem CenterLuminance { get; set; }
        public ObjectiveTestItem UpperLuminance { get; set; }
        public ObjectiveTestItem LuminanceRatio { get; set; }
    }
}
