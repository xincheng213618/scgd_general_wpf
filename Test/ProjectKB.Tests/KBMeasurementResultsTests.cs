using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Xunit;

namespace ProjectKB.Tests;

public sealed class KBMeasurementResultsTests
{
    [Fact]
    public void AppliesLegacyAndPairReadingsAndKeepsObservedZero()
    {
        KBItem first = MakeKey("Shift", 30);
        first.KBKeyRect.KBKey.Area = 2;
        first.KBKeyRect.KBKey.KeyScale = 1.5;
        KBItem second = MakeKey("Shift", 45);
        KBItem third = MakeKey("Space", 65);
        (ViewResultAlgType Type, PoiPointResultModel Point)[] points =
        [
            (ViewResultAlgType.POI_Y, MakePoint("Shift", 30, """{"Y":3,"PixNumber":"4"}""")),
            (ViewResultAlgType.POI_Y_V2, MakePoint("Shift", 45, """[{"Y":0,"PixNumber":4.0},null]""")),
            (ViewResultAlgType.POI_Y, MakePoint("Space", 65, """{"Y":"5"}""")),
            (ViewResultAlgType.POI_Y, MakePoint("Unrelated", 25, "invalid JSON")),
        ];

        var result = KBMeasurementResults.ApplyLuminance([first, second, third], points, luminanceScale: 2);
        Assert.Empty(result.UnmeasuredKeys);
        Assert.Empty(result.ConflictingKeys);
        Assert.Equal(18, first.Lv);
        Assert.Equal(0, second.Lv);
        Assert.Equal(10, third.Lv);
    }

    [Theory]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":0,\"y\":0.42}", 0)]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[{\"Y\":3,\"y\":0.42,\"pixNumber\":2},null]", 6)]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":0.125,\"PixNumber\":2147483647}", 268435455.875)]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[{\"y\":0.42,\"Y\":2.125},{\"Y\":5,\"PixNumber\":2}]", 2.125)]
    [InlineData(ViewResultAlgType.POI_Y, "{\"$id\":\"measurement\",\"Y\":3,\"PixNumber\":2}", 6)]
    [InlineData(ViewResultAlgType.POI_Y, "{\"y\":\"5\"}", 5)]
    public void CanonicalLuminanceWinsOverChromaticityAndLegacyLowercaseStillWorks(ViewResultAlgType type, string payload, double expected)
    {
        KBItem key = MakeKey("A", 30);

        var result = KBMeasurementResults.ApplyLuminance([key], [(type, MakePoint("A", 30, payload))], luminanceScale: 1);

        Assert.Empty(result.UnmeasuredKeys);
        Assert.Equal(expected, key.Lv);
    }

    [Theory]
    [InlineData(ViewResultAlgType.POI_Y, "{}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":null}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":null,\"y\":0.42}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":2,\"Y\":9}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":2,\"PixNumber\":3,\"PixNumber\":9}")]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[{\"Y\":2,\"PixNumber\":3,\"pixNumber\":9},null]")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":\"NaN\"}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":true}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":3,\"PixNumber\":true}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":3,\"PixNumber\":1.5}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":3,\"pixNumber\":\"1.5\"}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":0,\"PixNumber\":0}")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"Y\":3,\"PixNumber\":-1}")]
    [InlineData(ViewResultAlgType.POI_Y, "invalid JSON")]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[{\"Y\":0}]")]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[null,{\"Y\":0}]")]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[{\"Y\":3},{\"Y\":2,\"Y\":9}]")]
    [InlineData(ViewResultAlgType.POI_Y_V2, "[{\"Y\":3},null,null]")]
    [InlineData(ViewResultAlgType.POI_Y, "{\"$ref\":\"missing\",\"Y\":3}")]
    public void MissingOrMalformedBrightnessRemainsUnmeasured(ViewResultAlgType type, string payload)
    {
        KBItem key = MakeKey("A", 30);
        PoiPointResultModel point = MakePoint("A", 30, payload);

        var result = KBMeasurementResults.ApplyLuminance([key], [(type, point)], luminanceScale: 1);
        Assert.Same(key, Assert.Single(result.UnmeasuredKeys));
        Assert.Empty(result.ConflictingKeys);
        Assert.Equal(0, key.Lv);
    }

    [Fact]
    public void UnrelatedReadingsAndDuplicateTemplateKeysRemainUnmeasured()
    {
        KBItem first = MakeKey("A", 30);
        KBItem duplicateIdentity = MakeKey("A", 30);
        KBItem missing = MakeKey("B", 31);
        (ViewResultAlgType Type, PoiPointResultModel Point)[] points =
        [
            (ViewResultAlgType.POI_Y, MakePoint("A", 30, """{"Y":1}""")),
            (ViewResultAlgType.POI_Y, MakePoint("A", 30, """{"Y":1}""")),
            (ViewResultAlgType.POI_Y, MakePoint("B", 30, """{"Y":2}""")),
        ];

        var result = KBMeasurementResults.ApplyLuminance([first, duplicateIdentity, missing], points, luminanceScale: 1);
        Assert.Equal([duplicateIdentity, missing], result.UnmeasuredKeys);
        Assert.Empty(result.ConflictingKeys);
        Assert.Equal(1, first.Lv);
        Assert.Equal([first, duplicateIdentity, missing],
            KBMeasurementResults.ApplyLuminance([first, duplicateIdentity, missing], [], luminanceScale: 1).UnmeasuredKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConflictingReadingsAreUnmeasuredInEitherOrder(bool reverse)
    {
        KBItem conflicted = MakeKey("A", 30);
        KBItem otherWidth = MakeKey("A", 31);
        (ViewResultAlgType Type, PoiPointResultModel Point)[] points =
        [
            (ViewResultAlgType.POI_Y, MakePoint("A", 30, """{"Y":2}""")),
            (ViewResultAlgType.POI_Y_V2, MakePoint("A", 30, """[{"Y":9},null]""")),
            (ViewResultAlgType.POI_Y, MakePoint("A", 30, """{"Y":9}""")),
            (ViewResultAlgType.POI_Y, MakePoint("A", 31, """{"Y":6}""")),
        ];
        if (reverse) Array.Reverse(points);

        var result = KBMeasurementResults.ApplyLuminance([conflicted, otherWidth], points, luminanceScale: 1);

        Assert.Same(conflicted, Assert.Single(result.UnmeasuredKeys));
        Assert.Same(conflicted, Assert.Single(result.ConflictingKeys));
        Assert.Equal(0, conflicted.Lv);
        Assert.Equal(6, otherWidth.Lv);
    }

    [Fact]
    public void EqualMeasuredZeroFromBothSourcesRemainsValid()
    {
        KBItem key = MakeKey("A", 30);
        (ViewResultAlgType Type, PoiPointResultModel Point)[] points =
        [
            (ViewResultAlgType.POI_Y, MakePoint("A", 30, """{"Y":0}""")),
            (ViewResultAlgType.POI_Y_V2, MakePoint("A", 30, """[{"Y":0,"PixNumber":4},null]""")),
        ];

        var result = KBMeasurementResults.ApplyLuminance([key], points, luminanceScale: 1);

        Assert.Empty(result.UnmeasuredKeys);
        Assert.Empty(result.ConflictingKeys);
        Assert.Equal(0, key.Lv);
    }

    private static KBItem MakeKey(string name, int width)
        => new() { Name = name, KBKeyRect = new KBKeyRect { Width = width, KBKey = new KBKey() } };

    private static PoiPointResultModel MakePoint(string name, int width, string payload)
        => new() { PoiName = name, PoiWidth = width, Value = payload };
}
