using Conoscope.Core;
using Conoscope.Presentation.Ribbon;
using System.Globalization;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeRibbonStateTests
{
    [Fact]
    public Task CommitPreservesUneditedPrecisionAndRejectsTheWholePairOnInvalidInput() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            view.RefreshRenderingFromConfig();
            using var ribbon = new ConoscopeRibbonState(view);
            ribbon.IsAzimuth = true;
            ribbon.CommitReference("27.123456");
            Assert.Equal("27.12", ribbon.ReferenceText);
            ribbon.CommitReference(ribbon.ReferenceText);
            ribbon.CommitReference("NaN");
            Assert.Equal(27.123456, view.State.CoordinateAxis.ReferenceAngle);

            ribbon.ColorDifferenceReferenceMode = ColorDifferenceReferenceMode.Custom;
            Assert.True(ribbon.ShowCustomUv);
            Assert.True(ribbon.TryCommitCustomUv("0.19783456", "0.46841234"));
            Assert.Equal("0.1978", ribbon.CustomUText);
            Assert.Equal("0.4684", ribbon.CustomVText);
            Assert.True(ribbon.TryCommitCustomUv("0.21234", ribbon.CustomVText));
            Assert.Equal(0.46841234, view.State.ColorDifferenceCustomV);
            Assert.True(ribbon.TryCommitCustomUv(ribbon.CustomUText, "0.44567"));
            Assert.False(ribbon.TryCommitCustomUv("0.25", "Infinity"));
            Assert.False(ribbon.TryCommitCustomUv("", "0.4"));
            Assert.Equal(0.21234, view.State.ColorDifferenceCustomU);
            Assert.Equal(0.44567, view.State.ColorDifferenceCustomV);

            ribbon.ColorDifferenceReferenceMode = ColorDifferenceReferenceMode.D65;
            Assert.False(ribbon.ShowCustomUv);
            Assert.True(ribbon.TryCommitCustomUv("0.11", "0.44"));
            Assert.Equal(0.21234, view.State.ColorDifferenceCustomU);
            Assert.Equal(0.44567, view.State.ColorDifferenceCustomV);
        });

    [Fact]
    public Task InactiveOrLoadingTabsCannotReceiveLateWrites() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            using var old = new ConoscopeRibbonState(view);
            old.DisplayChannel = ExportChannel.X;
            Assert.Equal(ExportChannel.Y, view.State.DisplayChannel);
            view.RefreshRenderingFromConfig();
            old.IsAzimuth = true;
            old.CommitReference("11.11223");
            old.Dispose();
            List<string?> stale = [];
            old.PropertyChanged += (_, e) => stale.Add(e.PropertyName);
            using var current = new ConoscopeRibbonState(view);
            current.DisplayChannel = ExportChannel.Z;
            current.CommitReference("12.34567");
            old.CommitReference("40");
            old.DisplayChannel = ExportChannel.X;
            old.IsCircle = true;
            old.ColorDifferenceReferenceMode = ColorDifferenceReferenceMode.Custom;
            Assert.Equal(12.34567, view.State.CoordinateAxis.ReferenceAngle);
            Assert.Equal(ExportChannel.Z, view.State.DisplayChannel);
            Assert.True(current.IsAzimuth);
            Assert.False(current.ShowCustomUv);
            Assert.Empty(stale);
        });
}
