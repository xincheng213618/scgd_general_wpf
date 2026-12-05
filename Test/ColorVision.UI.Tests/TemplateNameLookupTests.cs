using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Jsons;
using System.Collections.ObjectModel;

namespace ColorVision.UI.Tests;

public sealed class TemplateNameLookupTests
{
    [Fact]
    public void JsonAndDetailTemplatesReturnTheFirstExactMatchInTheCurrentCollection() => WpfTestHost.Invoke(() =>
    {
        var json = new JsonLookupTemplate();
        var details = new DetailLookupTemplate();
        try
        {
            VerifyMatches(json, json.TemplateParams);
            VerifyMatches(details, details.TemplateParams);

            json.TemplateParams = new ReverseEnumeration<TemplateJsonParam>
            {
                new("first", new()),
                new("last", new()),
            };
            Assert.Equal(0, json.GetTemplateIndex("last"));
            Assert.Equal(1, json.GetTemplateIndex("first"));
        }
        finally
        {
            TemplateControl.ITemplateNames.Remove(json.Name);
            TemplateControl.ITemplateNames.Remove(details.Name);
        }
    });

    private static void VerifyMatches<T>(ITemplate template, ObservableCollection<TemplateModel<T>> rows) where T : ParamBase, new()
    {
        rows.Add(new("Sample", new()));
        rows.Add(new("sample", new()));
        rows.Add(new("Sample", new()));
        Assert.Equal(0, template.GetTemplateIndex("Sample"));
        Assert.Equal(1, template.GetTemplateIndex("sample"));
        Assert.Equal(-1, template.GetTemplateIndex("SAMPLE"));

        rows[0].Key = "Renamed";
        rows.Move(2, 1);
        Assert.Equal(0, template.GetTemplateIndex("Renamed"));
        Assert.Equal(1, template.GetTemplateIndex("Sample"));
        Assert.Equal(2, template.GetTemplateIndex("sample"));
    }

    private sealed class JsonLookupTemplate : ITemplateJson<TemplateJsonParam> { }
    private sealed class DetailLookupTemplate : ITemplate<ParamModBase> { }

    private sealed class ReverseEnumeration<T> : ObservableCollection<TemplateModel<T>>, IEnumerable<TemplateModel<T>> where T : ParamBase
    {
        IEnumerator<TemplateModel<T>> IEnumerable<TemplateModel<T>>.GetEnumerator() => Items.Reverse().GetEnumerator();
    }
}
