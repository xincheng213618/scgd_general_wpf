using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class FlowViewPreferenceStoreTests
{

    [Fact]
    public void ServerTemplatePrefersTheResourceIdentityWhenOrderingChangesItsRowId()
    {
        var flow = new FlowParam { Id = 2, ResourceId = 45 };
        string? key = FlowViewPreferenceStore.TemplateKey(flow);
        Assert.NotNull(key);
        flow.Id = 22;
        Assert.Equal(key, FlowViewPreferenceStore.TemplateKey(flow));
    }
}
