using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ColorVision.Engine.Services.Devices.Spectrum.Views
{
    public static class SpectrumCsvExportHelper
    {
        private const int StartWavelength = 380;
        private const int EndWavelength = 780;

        public static void ExportLuminanceMode(string filePath, IEnumerable<ViewResultSpectrum> results)
        {
            List<string> headers = new()
            {
                "No",
                "Lot",
                "IP",
                "Luminace（Lv）(cd/m²)",
                "Blue Light Intensity",
                "Cx",
                "Cy",
                "u'",
                "v'",
                "Correlated Color Temperature(CCT)（K）",
                "DW（λd）（nm）",
                "Color Purity(%)",
                "Peak Wavelength(λp)(nm)",
                "Color Rendering (Ra)",
                "FWHM",
                "Excitation Purity",
                "Dominant Wavelength Color"
            };

            AddRenderingHeaders(headers, includeRa: false);
            AddSpectrumHeaders(headers);

            StringBuilder csvBuilder = new();
            AppendCsvLine(csvBuilder, headers);

            foreach (ViewResultSpectrum result in results)
            {
                List<string> row = new()
                {
                    result.Id.ToString(CultureInfo.InvariantCulture),
                    result.BatchID?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.IP ?? string.Empty,
                    result.Lv ?? string.Empty,
                    result.Blue ?? string.Empty,
                    result.fx.ToString(CultureInfo.InvariantCulture),
                    result.fy.ToString(CultureInfo.InvariantCulture),
                    result.fu.ToString(CultureInfo.InvariantCulture),
                    result.fv.ToString(CultureInfo.InvariantCulture),
                    result.Chromaticity.ColorTemperature?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.Chromaticity.DominantWavelength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.PurityPercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.fLp.ToString(CultureInfo.InvariantCulture),
                    result.ColorRendering.Ra?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.fHW.ToString(CultureInfo.InvariantCulture),
                    result.Chromaticity.ExcitationPurity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.DominantWavelengthHex ?? string.Empty,
                };

                AddRenderingValues(row, result, includeRa: false);
                AddSpectrumValues(row, result);
                AppendCsvLine(csvBuilder, row);
            }

            File.WriteAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }

        public static void ExportLuminousFluxMode(string filePath, IEnumerable<ViewResultSpectrum> results)
        {
            var rows = results as IReadOnlyList<ViewResultSpectrum> ?? results.ToArray();
            bool mixed = rows.Any(r => r.AcquisitionFluxMode == false) && rows.Any(r => r.AcquisitionFluxMode != false);
            List<string> headers = new()
            {
                "No",
                "Lot",
                "IP",
                "EQE(%)",
                "LuminousFlux(lm)",
                "RadiantFlux(W)",
                "LuminousEfficacy(lm/W)",
                "Cx",
                "Cy",
                "Correlated Color Temperature(CCT)（K）",
                "Peak Wavelength(λp)(nm)",
                "Excitation Purity",
                "Dominant Wavelength Color",
                "Voltgage(V) (V)",
                "Current(I) (mA)"
            };

            AddRenderingHeaders(headers, includeRa: true);
            if (mixed)
                headers.AddRange(["Result Mode", "Absolute Spectrum Unit", "Luminance(Lv)(cd/m2)", "Blue Light Intensity", "u'", "v'", "FWHM"]);
            AddSpectrumHeaders(headers);

            StringBuilder csvBuilder = new();
            AppendCsvLine(csvBuilder, headers);

            foreach (ViewResultSpectrum result in rows)
            {
                bool normal = result.AcquisitionFluxMode == false;
                List<string> row = new()
                {
                    result.Id.ToString(CultureInfo.InvariantCulture),
                    result.BatchID?.ToString(CultureInfo.InvariantCulture) ?? "-1",
                    result.IP ?? string.Empty,
                    normal ? string.Empty : result.EqePercentOrNull?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    normal ? string.Empty : result.LuminousFlux?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    normal ? string.Empty : result.RadiantFlux?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    normal ? string.Empty : result.LuminousEfficacy?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.fx.ToString(CultureInfo.InvariantCulture),
                    result.fy.ToString(CultureInfo.InvariantCulture),
                    result.Chromaticity.ColorTemperature?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.fLp.ToString(CultureInfo.InvariantCulture),
                    result.Chromaticity.ExcitationPurity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    result.DominantWavelengthHex ?? string.Empty,
                    normal ? string.Empty : result.V?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    normal ? string.Empty : result.I?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                };

                AddRenderingValues(row, result, includeRa: true);
                if (mixed)
                {
                    row.Add(normal ? "Luminance" : "LuminousFlux");
                    row.Add(normal ? "W/(sr*m^2*nm)" : "W/nm");
                    row.Add(normal ? result.Lv ?? string.Empty : string.Empty);
                    row.Add(result.Blue ?? string.Empty);
                    row.Add(result.fu.ToString(CultureInfo.InvariantCulture));
                    row.Add(result.fv.ToString(CultureInfo.InvariantCulture));
                    row.Add(result.fHW.ToString(CultureInfo.InvariantCulture));
                }
                AddSpectrumValues(row, result);
                AppendCsvLine(csvBuilder, row);
            }

            File.WriteAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }

        private static void AddRenderingHeaders(List<string> headers, bool includeRa)
        {
            if (includeRa) headers.Add("Color Rendering (Ra)");
            headers.Add("Mean Wavelength(nm)");
            headers.AddRange(Enumerable.Range(1, 15).Select(index => $"R{index}"));
            headers.Add("Color Rendering Status");
            headers.AddRange(new[] { "Duv", "Complementary Wavelength(nm)", "Wavelength Status", "Temperature Status", "Purity Reference White" });
            if (includeRa) headers.AddRange(new[] { "DW(Ld)(nm)", "Color Purity(%)" });
        }

        private static void AddRenderingValues(List<string> row, ViewResultSpectrum result, bool includeRa)
        {
            if (includeRa) row.Add(result.ColorRendering.Ra?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            row.Add(result.ColorRendering.MeanWavelength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            row.AddRange(result.RenderingIndices.Select(value => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty));
            row.Add(result.ColorRendering.Status.ToString());
            row.Add(result.Chromaticity.Duv?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            row.Add(result.Chromaticity.ComplementaryWavelength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            row.Add(result.Chromaticity.WavelengthStatus.ToString());
            row.Add(result.Chromaticity.TemperatureStatus.ToString());
            row.Add("D65 (0.3127; 0.3290)");
            if (includeRa)
            {
                row.Add(result.Chromaticity.DominantWavelength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
                row.Add(result.PurityPercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            }
        }

        private static void AddSpectrumHeaders(List<string> headers)
        {
            for (int wl = StartWavelength; wl <= EndWavelength; wl++)
            {
                headers.Add(wl.ToString(CultureInfo.InvariantCulture));
            }

            for (int wl = StartWavelength; wl <= EndWavelength; wl++)
            {
                headers.Add("sp" + wl);
            }
        }

        private static void AddSpectrumValues(List<string> row, ViewResultSpectrum result)
        {
            var relativeValues = new string[EndWavelength - StartWavelength + 1];
            for (int column = 0; column < relativeValues.Length; column++)
            {
                float? sample = ReadMeasuredSample(result, StartWavelength + column);
                if (sample is float value)
                {
                    row.Add(((double)(value * result.fPlambda)).ToString(CultureInfo.InvariantCulture));
                    relativeValues[column] = ((double)(value > 0 ? value : 0)).ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    row.Add(string.Empty);
                    relativeValues[column] = string.Empty;
                }
            }
            row.AddRange(relativeValues);
        }

        private static float? ReadMeasuredSample(ViewResultSpectrum result, int wavelength)
        {
            const double wavelengthTolerance = 0.001;
            if (result.fPL is not { Length: > 0 } samples || !float.IsFinite(result.fSpect1)
                || !float.IsFinite(result.fInterval) || result.fInterval <= 0)
                return null;
            if (float.IsFinite(result.fSpect2) && result.fSpect2 >= result.fSpect1
                && wavelength > (double)result.fSpect2 + wavelengthTolerance)
                return null;

            double index = Math.Round((wavelength - (double)result.fSpect1) / result.fInterval);
            // Allow rounding of the stored float grid without filling unmeasured wavelength columns.
            if (index < 0 || index >= samples.Length || Math.Abs(result.fSpect1 + index * result.fInterval - wavelength) > wavelengthTolerance)
                return null;
            return samples[(int)index];
        }

        private static void AppendCsvLine(StringBuilder csvBuilder, List<string> values)
        {
            csvBuilder.AppendLine(string.Join(",", values.Select(value => value.IndexOfAny(['"', ',', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value)));
        }
    }
}
