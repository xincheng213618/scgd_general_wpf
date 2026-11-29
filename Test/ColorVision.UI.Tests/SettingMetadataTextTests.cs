using ColorVision.UI.Desktop.Settings;
using System.Globalization;

namespace ColorVision.UI.Tests;

public sealed class SettingMetadataTextTests
{
    [Theory]
    [InlineData("NetworkRpc", "network-R.P.C.", "Network RPC", "")]
    [InlineData("Local_Archive-Url", "Directory for exported data", "Local Archive URL", "Directory for exported data")]
    [InlineData("Étage ID", "étage-id!", "Étage ID", "")]
    [InlineData("Settings", "...", "Settings", "...")]
    public void PreservesFriendlyNamesAndDescriptionSuppression(
        string name, string description, string expectedTitle, string expectedDescription)
    {
        SettingEntry entry = Project(new()
        {
            Type = ConfigSettingType.TabItem,
            Name = name,
            Description = description
        });

        Assert.Equal(expectedTitle, entry.Title);
        Assert.Equal(expectedDescription, entry.Description);
    }

    [Fact]
    public void LongMetadataUsesTheSameComparisonAndRemainsSearchable()
    {
        string title = new('A', 600);
        string duplicate = new string('a', 600) + "!!!";
        string different = new string('a', 599) + "B!";
        var metadata = new ConfigSettingMetadata { Type = ConfigSettingType.TabItem, Name = title, Description = duplicate };

        Assert.Empty(Project(metadata).Description);

        metadata.Description = different;
        SettingEntry entry = Project(metadata);
        Assert.Equal(different, entry.Description);
        Assert.Contains(different.ToLowerInvariant(), entry.SearchText, StringComparison.Ordinal);
    }

    [Fact]
    public void ReprojectsTheSameMetadataAfterTheUiCultureChanges()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        var metadata = new ConfigSettingMetadata
        {
            Type = ConfigSettingType.TabItem,
            Name = "相机 设置",
            Description = "相机设置",
            BindingName = "CameraUrl"
        };
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            SettingEntry chinese = Project(metadata);

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            SettingEntry english = Project(metadata);

            Assert.Equal("相机 设置", chinese.Title);
            Assert.Equal("Camera URL", english.Title);
            Assert.Empty(chinese.Description);
            Assert.Empty(english.Description);
            Assert.Equal(chinese.Id, english.Id);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static SettingEntry Project(ConfigSettingMetadata metadata) =>
        Assert.Single(SettingEntryCatalog.Create([metadata]));
}
