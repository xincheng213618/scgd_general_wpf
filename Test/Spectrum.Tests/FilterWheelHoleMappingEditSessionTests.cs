using Newtonsoft.Json;
using Spectrum.Configs;
using Spectrum.PropertyEditor;
using System.Collections.ObjectModel;

namespace Spectrum.Tests;

public sealed class FilterWheelHoleMappingEditSessionTests
{
    [Fact]
    public void FiveHoleLayoutDoesNotGainAnUnmappedSixthTarget()
    {
        var fresh = new FilterWheelConfig();
        Assert.Equal(FilterWheelPorts.Six, fresh.Ports);
        Assert.True(fresh.IsValidPosition(5));
        Assert.False(fresh.IsMappedPosition(5));
        Assert.Equal(Enumerable.Range(0, 5), fresh.MappedPositions.Select(p => p.Key));
        var legacy = JsonConvert.DeserializeObject<FilterWheelConfig>("""
            {"Ports":6,"HoleMapping":[{"HoleIndex":0},{"HoleIndex":1},{"HoleIndex":2},{"HoleIndex":3},{"HoleIndex":4}]}
            """)!;
        Assert.Equal(FilterWheelPorts.Six, legacy.Ports);
        Assert.True(legacy.IsValidPosition(5));
        Assert.False(legacy.IsMappedPosition(5));
        Assert.Equal(Enumerable.Range(0, 5), legacy.MappedPositions.Select(p => p.Key));
    }

    [Fact]
    public void MappedPositionsUseTheOriginalIndicesAndKeepNamesOutsideTheActiveRange()
    {
        var config = JsonConvert.DeserializeObject<FilterWheelConfig>("""
            {"Ports":12,"HoleMapping":[{"HoleIndex":10,"HoleName":"ND64"},{"HoleIndex":1,"HoleName":"Nd8"}]}
            """)!;
        Assert.Equal(FilterWheelPorts.Twelve, config.Ports);
        Assert.Equal(new[] { 1, 10 }, config.MappedPositions.Select(p => p.Key));
        Assert.Equal("10: ND64", config.MappedPositions.Last().Value);
        config.Ports = FilterWheelPorts.Six;
        config = JsonConvert.DeserializeObject<FilterWheelConfig>(JsonConvert.SerializeObject(config))!;
        Assert.Equal("5", config.Positions.Last().Value);
        Assert.Equal("1: Nd8", Assert.Single(config.MappedPositions).Value);
        Assert.False(config.IsMappedPosition(10));
        Assert.Equal("ND64", config.GetHoleName(10));
        config.Ports = FilterWheelPorts.Twelve;
        Assert.True(config.IsMappedPosition(10));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(12)]
    public void ConfiguredPositionsMatchTheAcceptedReplies(int count)
    {
        var config = new FilterWheelConfig { Ports = (FilterWheelPorts)count };
        Assert.Equal(Enumerable.Range(0, count), config.Positions.Select(p => p.Key));
        const string codes = "0123456789:;";
        for (int position = 0; position < codes.Length; position++)
        {
            string command = codes[position].ToString();
            if (position < count) Assert.Equal(command, FilterWheelController.PositionCommand(position));
            Assert.Equal(position < count ? position : -1, FilterWheelController.DecodePosition(command, config));
        }
        foreach (string? reply in new[] { "/", "<", "10", "11", "", null })
            Assert.Equal(-1, FilterWheelController.DecodePosition(reply, config));
    }

    [Fact]
    public void DiscardingEditedSessionLeavesOriginalCollectionAndRowsUnchanged()
    {
        var config = new FilterWheelConfig();
        var original = config.HoleMapping;
        var first = original[0];
        first.CalibrationGroupName = "ND reference";
        var session = new FilterWheelHoleMappingEditSession(original);

        session.Rows[0].IndexText = "12";
        session.Rows[0].Hole.HoleName = "Changed";
        session.Rows.RemoveAt(1);
        session.AddRow();

        Assert.Same(original, config.HoleMapping);
        Assert.Same(first, original[0]);
        Assert.Equal(5, original.Count);
        Assert.Equal(0, first.HoleIndex);
        Assert.Equal("ND0", first.HoleName);
        Assert.Equal("ND10", original[1].HoleName);
        Assert.Equal("ND reference", first.CalibrationGroupName);
    }

    [Fact]
    public void ValidatedCommitReplacesMappingWithDetachedRowsAndPreservesCalibration()
    {
        var config = new FilterWheelConfig();
        var original = config.HoleMapping;
        original[0].CalibrationGroupName = "  Legacy calibration  ";
        var session = new FilterWheelHoleMappingEditSession(original);
        session.Rows[0].IndexText = "12";
        session.Rows[0].Hole.HoleName = "ND8";
        session.Rows.RemoveAt(1);

        Assert.True(session.TryCreateMapping(out var result, out string error), error);
        Assert.Same(original, config.HoleMapping);
        Assert.NotNull(result);
        config.HoleMapping = result;

        Assert.NotSame(original, config.HoleMapping);
        Assert.Equal(new[] { 12, 2, 3, 4 }, result.Select(h => h.HoleIndex));
        Assert.Equal(new[] { 2, 3, 4 }, config.MappedPositions.Select(p => p.Key));
        Assert.Equal("ND8", result[0].HoleName);
        Assert.Equal("  Legacy calibration  ", result[0].CalibrationGroupName);
        Assert.NotSame(session.Rows[0].Hole, result[0]);
        session.Rows[0].Hole.HoleName = "After commit";
        Assert.Equal("ND8", result[0].HoleName);
        Assert.Equal("ND0", original[0].HoleName);
    }

    [Fact]
    public void DuplicateNumericIndexIsRejectedUntilCorrected()
    {
        var session = new FilterWheelHoleMappingEditSession(new FilterWheelConfig().HoleMapping);
        session.Rows[1].IndexText = " +0 ";
        Assert.False(session.TryCreateMapping(out var result, out string error));
        Assert.Null(result);
        Assert.Contains("第 2 行", error);
        Assert.Contains("重复", error);
        session.Rows[1].IndexText = "6";
        Assert.True(session.TryCreateMapping(out result, out error), error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    public void InvalidIndexNeverCommitsThePreviousNumericValue(string input)
    {
        var original = new FilterWheelConfig().HoleMapping;
        var session = new FilterWheelHoleMappingEditSession(original);
        session.Rows[0].IndexText = input;
        Assert.False(session.TryCreateMapping(out var result, out string error));
        Assert.Null(result);
        Assert.Contains("第 1 行", error);
        Assert.Contains("有效整数", error);
        Assert.Equal(0, original[0].HoleIndex);
    }

    [Fact]
    public void ExistingIntRangeAndBlankOrRepeatedNamesAreNotRestricted()
    {
        var original = new ObservableCollection<FilterWheelHoleMap>
        {
            new() { HoleIndex = int.MinValue, HoleName = "", CalibrationGroupName = "legacy" },
            new() { HoleIndex = int.MaxValue, HoleName = "" },
            new() { HoleIndex = 12, HoleName = "same" },
            new() { HoleIndex = 15, HoleName = "same" }
        };
        var session = new FilterWheelHoleMappingEditSession(original);
        Assert.True(session.TryCreateMapping(out var result, out string error), error);
        Assert.NotNull(result);
        Assert.Equal(original.Select(h => h.HoleIndex), result.Select(h => h.HoleIndex));
        Assert.Equal(original.Select(h => h.HoleName), result.Select(h => h.HoleName));
        Assert.Equal("legacy", result[0].CalibrationGroupName);
        Assert.Equal("0", session.AddRow().IndexText);
    }

    [Fact]
    public void EmptyMappingCanBeCommittedAndNullMappingCanBeEdited()
    {
        var session = new FilterWheelHoleMappingEditSession(null);
        Assert.True(session.TryCreateMapping(out var result, out string error), error);
        Assert.Empty(result!);
        Assert.Equal("0", session.AddRow().IndexText);
    }
}
