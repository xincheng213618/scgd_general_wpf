using ColorVision.Engine.FlowProcessing;
using Newtonsoft.Json;
using System.IO;

namespace ProjectARVRPro.Process;

internal sealed class FlowPickerGroupProvider : IFlowPickerGroupProvider
{
    public IReadOnlyList<FlowPickerGroup> GetGroups()
    {
        if (ProcessManager.Current is { } manager)
            return manager.ProcessGroups.Select(g => new FlowPickerGroup(g.Name, g == manager.ActiveGroup,
                g.ProcessMetas.Select(m => (m.Name, m.FlowTemplate)).ToArray())).ToArray();

        // Opening the host picker before the project window must not start ProcessManager,
        // migrate shared files, or instantiate process and recipe types from the file.
        if (!File.Exists(ProcessManager.GroupPersistFilePath)) return [];
        var shape = new { ActiveGroupIndex = 0, Groups = new[] {
            new { Name = "", Metas = new[] { new { Name = "", FlowTemplate = "" } } }
        } };
        var saved = JsonConvert.DeserializeAnonymousType(File.ReadAllText(ProcessManager.GroupPersistFilePath), shape,
            new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None });
        return saved?.Groups.Select((g, i) => new FlowPickerGroup(g.Name, i == saved.ActiveGroupIndex,
            g.Metas.Select(m => (m.Name, m.FlowTemplate)).ToArray())).ToArray() ?? [];
    }
}
