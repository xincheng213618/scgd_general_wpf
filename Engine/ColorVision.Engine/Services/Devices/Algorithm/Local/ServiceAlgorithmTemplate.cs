using ColorVision.Database;
using ColorVision.Engine.Templates.Jsons.FindCross;
using ColorVision.Engine.Templates.Jsons.MTF2;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

internal sealed record ServiceAlgorithmTemplate(ViewResultAlgType Type, string Version, string Name, string Json)
{
    // Match the service's JSON dictionary and version. In particular the unversioned MTF operator has another ABI.
    internal static ServiceAlgorithmTemplate? Match(Algorithm2Type algorithm, CVTemplateParam? requested, MySqlConnectedEndpoint? endpoint)
    {
        if (requested == null || (requested.ID <= 0 && string.IsNullOrWhiteSpace(requested.Name))) return null;
        (ViewResultAlgType type, string version) = algorithm switch
        {
            Algorithm2Type.MTF => (ViewResultAlgType.MTF, "2.0"),
            Algorithm2Type.十字计算 => (ViewResultAlgType.FindCross, "1.0"),
            _ => (ViewResultAlgType.None, string.Empty)
        };
        if (type == ViewResultAlgType.None) return null;

        IEnumerable<ModMasterModel> matches;
        if (endpoint != null)
        {
            string code = type.ToString();
            using var db = endpoint.CreateDbClient();
            var query = db.Queryable<ModMasterModel>()
                .InnerJoin<SysDictionaryModModel>((m, d) => m.Pid == d.Id)
                .Where((m, d) => d.Code == code && d.Ptype == 1 && d.Version == version && !m.IsDelete && !d.IsDelete);
            query = requested.ID > 0
                ? query.Where((m, d) => m.Id == requested.ID)
                : query.Where((m, d) => m.Name == requested.Name);
            matches = query.Select((m, d) => m).Take(2).ToList();
        }
        else
        {
            IEnumerable<ModMasterModel> templates = type == ViewResultAlgType.MTF
                ? TemplateMTF2.Params.Select(item => item.Value.TemplateJsonModel)
                : TemplateFindCross.Params.Select(item => item.Value.TemplateJsonModel);
            matches = templates.Where(m => !m.IsDelete && (requested.ID > 0 ? m.Id == requested.ID : m.Name == requested.Name));
        }
        ModMasterModel[] candidates = matches.Take(2).ToArray();
        if (candidates.Length != 1 || candidates[0] is not { Name: { Length: > 0 } name, JsonVal: { Length: > 0 } json }) return null;
        try { _ = JObject.Parse(json); }
        catch (JsonException) { return null; }
        return new(type, version, name, json);
    }
}
