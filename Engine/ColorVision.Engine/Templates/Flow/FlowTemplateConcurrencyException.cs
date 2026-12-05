using System;

namespace ColorVision.Engine.Templates.Flow
{
    public sealed class FlowTemplateConcurrencyException :
        InvalidOperationException
    {
        public FlowTemplateConcurrencyException(
            string flowName,
            string expectedHash,
            string actualHash)
            : base(
                $"流程“{flowName}”的已保存版本与当前画布的编辑基线不同。"
                + "请先刷新核对已保存的版本。此次保存未覆盖数据库内容。")
        {
            FlowName = flowName;
            ExpectedHash = expectedHash;
            ActualHash = actualHash;
        }

        public string FlowName { get; }

        public string ExpectedHash { get; }

        public string ActualHash { get; }
    }
}
