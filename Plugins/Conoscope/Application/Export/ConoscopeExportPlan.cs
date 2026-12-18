using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Conoscope.ApplicationServices.Export;

internal sealed record ConoscopeExportJob(string Path, Action<string, ConoscopeExportContext> Export);

/// <summary>
/// A confirmed batch contains values only. File selection and background execution
/// may run much later, after the settings object has been edited or replaced.
/// </summary>
internal sealed class ConoscopeExportPlan
{
    private readonly List<(string Stem, Action<string, ConoscopeExportContext> Write)> files = [];

    internal IReadOnlyList<ExportChannel> Channels { get; }
    internal int FileCount => files.Count;
    internal long SampleCount { get; }

    internal ConoscopeExportPlan(AdvancedExportSettings settings, string modelName, double maxAngle)
    {
        Channels = settings.Channels.ToArray();
        int digits = settings.DecimalPlaces;
        double azimuth = settings.AzimuthStep, radial = settings.RadialStep;
        double polar = settings.PolarStep, circumferential = settings.CircumferentialStep;
        double angle = settings.CrossSectionAngle;
        bool diameter = settings.CrossSectionType == CrossSectionType.Azimuth;
        var sectionOptions = new ConoscopeCrossSectionExportOptions
        {
            StepDegrees = diameter ? radial : circumferential, IncludeMetadata = true, DecimalPlaces = digits
        };

        long samples = 0;
        if (settings.ExportAzimuth) samples += ConoscopeExportService.EstimateMatrixSamples(maxAngle, azimuth, radial, false);
        if (settings.ExportPolar) samples += ConoscopeExportService.EstimateMatrixSamples(maxAngle, polar, circumferential, true);
        if (settings.EnableCrossSection)
        {
            if (!double.IsFinite(angle) || angle < 0 || angle > (diameter ? 180 : maxAngle))
                throw new ArgumentOutOfRangeException(nameof(settings), "The section is outside the measurement range.");
            samples += ConoscopeExportService.EstimateCrossSectionSamples(maxAngle, sectionOptions.StepDegrees, diameter);
        }
        SampleCount = samples * Channels.Count;

        string prefix = settings.FilePrefix;
        string model = string.IsNullOrEmpty(modelName) ? string.Empty : $"_{modelName}";
        foreach (ExportChannel channel in Channels)
        {
            if (settings.ExportAzimuth)
                files.Add(($"{prefix}_Azimuth_{channel}", (path, data) =>
                    ConoscopeExportService.ExportAzimuthWithStep(path, channel, data, azimuth, radial, digits)));
            if (settings.ExportPolar)
                files.Add(($"{prefix}_Polar_{channel}{model}", (path, data) =>
                    ConoscopeExportService.ExportPolarWithStep(path, channel, data, polar, circumferential, digits)));
            if (settings.EnableCrossSection)
            {
                string stem = FormattableString.Invariant($"{prefix}_CrossSection_{settings.CrossSectionType}_{angle}deg_{channel}");
                files.Add((stem, (path, data) =>
                {
                    if (diameter) ConoscopeExportService.ExportAzimuthCrossSection(path, channel, data, angle, sectionOptions);
                    else ConoscopeExportService.ExportPolarCrossSection(path, channel, data, angle, sectionOptions);
                }));
            }
        }
        if (files.Count == 0) throw new ArgumentException("Select a channel and an export mode.", nameof(settings));
    }

    internal string ExampleName(DateTime time) => FileName(files[0].Stem, time);

    internal IReadOnlyList<ConoscopeExportJob> CreateJobs(string folder, DateTime time) =>
        files.Select(file => new ConoscopeExportJob(Path.Combine(folder, FileName(file.Stem, time)), file.Write)).ToArray();

    private static string FileName(string stem, DateTime time) =>
        stem + "_" + time.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".csv";
}
