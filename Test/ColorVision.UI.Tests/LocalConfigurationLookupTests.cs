using ColorVision.Database;
using ColorVision.Engine.Services;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class LocalConfigurationLookupTests : IDisposable
{
    private const string Kind = "configuration-lookup-fixture";
    private readonly string directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ColorVision-configuration-lookup-tests", Guid.NewGuid().ToString("N")));
    private LocalTemplateStore Store => new(Path.Combine(directory, "config.db"));

    [Fact]
    public void ExactLookupPreservesKindLocalIdentityAndMissingDocumentSemantics()
    {
        LocalTemplateStore store = Store;
        bool connected = false;
        var dao = new LookupDao(Kind, store, () => connected);
        int id = store.Save(Kind, null, "first", 1, """{"Id":42,"Name":"first"}""");
        int localId = -id - 1;

        Assert.Equal(localId, dao.GetById(localId)!.Id);
        connected = true;
        store.Save(Kind, id, "updated", 1, """{"Id":42,"Name":"updated"}""");
        Assert.Equal("updated", dao.GetById(localId)!.Name);
        Assert.Null(new LookupDao("another-kind", store, () => connected).GetById(localId));
        Assert.Null(store.Find("another-kind", id));
        Assert.Throws<InvalidDataException>(() => store.Read("another-kind", id));
        Assert.Equal(store.Read(Kind, id), store.Find(Kind, id));
        store.Delete(Kind, id);
        Assert.Null(dao.GetById(localId));
        Assert.Null(store.Find(Kind, id));
        Assert.Throws<InvalidDataException>(() => store.Read(Kind, id));
        connected = false;
        Assert.Null(dao.GetById(null));
        Assert.Null(dao.GetById(-1));
        Assert.Null(dao.GetById(0));
        Assert.Null(dao.GetById(42));
    }

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ColorVision-configuration-lookup-tests"));
        Assert.StartsWith(parent + Path.DirectorySeparatorChar, directory, StringComparison.OrdinalIgnoreCase);
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class LookupDao(string kind, LocalTemplateStore store, Func<bool> connected) : LocalConfigurationDao<LookupModel>(kind, store, connected);

    public sealed class LookupModel : IEntity
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }
}
