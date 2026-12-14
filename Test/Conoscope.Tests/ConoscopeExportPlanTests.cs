using Conoscope.ApplicationServices.Export;
using Conoscope.Core;
using System.Globalization;
using System.IO;

namespace Conoscope.Tests;

public sealed class ConoscopeExportPlanTests
{
    [Theory]
    [InlineData(CrossSectionType.Azimuth)]
    [InlineData(CrossSectionType.Polar)]
    public void JobsUseConfirmedNamesAndNumbersEvenIfSavedSettingsChange(CrossSectionType type)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        string folder = Directory.CreateTempSubdirectory("conoscope-plan-").FullName;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var settings = new AdvancedExportSettings
            {
                FilePrefix = "A", Channels = [ExportChannel.Y, ExportChannel.X],
                ExportAzimuth = true, ExportPolar = true, EnableCrossSection = true,
                AzimuthStep = 90, RadialStep = 40, PolarStep = 30, CircumferentialStep = 90,
                CrossSectionType = type, CrossSectionAzimuthAngle = 25.5, CrossSectionPolarAngle = 12.25,
                DecimalPlaces = 6
            };
            var plan = new ConoscopeExportPlan(settings, "VA60", 60);
            var time = new DateTime(2026, 12, 14, 10, 23, 15);
            settings.Channels.Clear();
            settings.FilePrefix = "Changed";
            settings.ExportPolar = settings.ExportAzimuth = settings.EnableCrossSection = false;
            settings.DecimalPlaces = 2;
            settings.AzimuthStep = settings.RadialStep = settings.PolarStep = settings.CircumferentialStep = 15;
            settings.CrossSectionAzimuthAngle = settings.CrossSectionPolarAngle = 0;

            var jobs = plan.CreateJobs(folder, time);
            Assert.Equal(6, plan.FileCount);
            Assert.Equal(new[] { ExportChannel.Y, ExportChannel.X }, plan.Channels);
            Assert.Equal(plan.ExampleName(time), Path.GetFileName(jobs[0].Path));
            var data = new ConoscopeExportContext
            {
                ModelName = "VA60", MaxAngle = 60, ImageWidth = 241, ImageHeight = 241,
                Center = new(120, 120), PixelsPerDegree = 2,
                ReadXyz = (x, y) => new(x + .1234567, y + .2345678, 3)
            };
            bool diameter = type == CrossSectionType.Azimuth;
            long samples = 0;
            foreach (var job in jobs)
            {
                job.Export(job.Path, data);
                var lines = File.ReadAllLines(job.Path);
                samples += lines.Where(line => line.Length > 0 && !line.StartsWith('#')).Skip(1).Sum(line => line.Count(c => c == ','));
            }
            Assert.Equal(2 * (2 * 4 + 3 * 5 + (diameter ? 4 : 5)), plan.SampleCount);
            Assert.Equal(plan.SampleCount, samples);
            string angle = diameter ? "25.5" : "12.25";
            foreach (var channel in plan.Channels)
            {
                string actual(string name) => Path.Combine(folder, $"A_{name}_20261214_102315.csv");
                var reference = Path.Combine(folder, "expected.csv");
                ConoscopeExportService.ExportAzimuthWithStep(reference, channel, data, 90, 40, 6);
                SameCsv(reference, actual($"Azimuth_{channel}"));
                ConoscopeExportService.ExportPolarWithStep(reference, channel, data, 30, 90, 6);
                SameCsv(reference, actual($"Polar_{channel}_VA60"));
                var options = new ConoscopeCrossSectionExportOptions { StepDegrees = diameter ? 40 : 90, DecimalPlaces = 6 };
                if (diameter) ConoscopeExportService.ExportAzimuthCrossSection(reference, channel, data, 25.5, options);
                else ConoscopeExportService.ExportPolarCrossSection(reference, channel, data, 12.25, options);
                SameCsv(reference, actual($"CrossSection_{type}_{angle}deg_{channel}"));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            foreach (var path in Directory.EnumerateFiles(folder)) File.Delete(path);
            Directory.Delete(folder);
        }
    }

    private static void SameCsv(string expected, string actual)
    {
        static IEnumerable<string> Rows(string path) => File.ReadLines(path).Where(line => !line.StartsWith("# Export Time: ", StringComparison.Ordinal));
        Assert.Equal(Rows(expected), Rows(actual));
    }
}
