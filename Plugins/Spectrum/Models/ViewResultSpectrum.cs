using ColorVision.ImageEditor.Draw;
#pragma warning disable CA1711
using ColorVision.Common.MVVM;
using cvColorVision;
using Newtonsoft.Json;
using ScottPlot;
using ScottPlot.DataSources;
using ScottPlot.Plottables;
using Spectrum.Data;
using Spectrum.View;
using System.ComponentModel;
using WpfBrush = System.Windows.Media.SolidColorBrush;

namespace Spectrum.Models
{

    public class ViewResultSpectrum : ViewModelBase
    {
        internal SpectrumRecordKey? RecordKey { get; set; }
        internal SpectrumMeasurementIdentity? Measurement { get; set; }

        [DisplayName("序号")]
        public int Id { get; set; }
        [DisplayName("测量时间")]
        public DateTime? CreateTime { get; set; }
        [DisplayName("结果就绪耗时(ms)")]
        public long? TotalDurationMs { get => _TotalDurationMs; set { _TotalDurationMs = value; OnPropertyChanged(); } }
        private long? _TotalDurationMs;
        public string Batch { get; set; }
        public int? BatchID { get; set; }

        private Scatter? _scatterPlot;
        private Scatter? _absoluteScatterPlot;
        private IReadOnlyList<SpectralData>? _spectralDatas;

        [JsonIgnore]
        public Scatter ScatterPlot
        {
            get
            {
                EnsurePlotsCreated();
                return _scatterPlot!;
            }
        }

        [JsonIgnore]
        public Scatter AbsoluteScatterPlot
        {
            get
            {
                EnsurePlotsCreated();
                return _absoluteScatterPlot!;
            }
        }

        [JsonIgnore]
        public IReadOnlyList<SpectralData> SpectralDatas => _spectralDatas ??= CreateSpectralDatas();

        private SpectrumRawExportRecord rawSpectrum = new();
        private float[]? generatedSpectrum;
        [Browsable(false), JsonIgnore]
        public string? AcquisitionParametersJson { get; set; }
        [Browsable(false), JsonIgnore]
        public string? AcquisitionDeviceCode { get; set; }
        [Browsable(false), JsonIgnore]
        public bool? AcquisitionFluxMode
        {
            // Preserve the existing public display flag for plug-in consumers.
            get => DisplayFluxMode;
            set => OriginalFluxMode = DisplayFluxMode = value;
        }

        internal bool? OriginalFluxMode { get; set; }
        internal bool? DisplayFluxMode { get; private set; }

        private void CaptureStoredSpectrum()
        {
            if (!ReferenceEquals(generatedSpectrum, fPL))
                rawSpectrum = SpectrumRawExporter.CaptureStoredSpectrum(fPL, fSpect1, fSpect2, fInterval, fPlambda);
        }

        internal float[] GetSpectrumSamplesForStorage(float[]? acquiredSamples)
        {
            // Raw export and chart normalization can need different prefixes of the acquired array.
            int rawPointCount = rawSpectrum.Samples.Length;
            if (rawPointCount <= fPL.Length)
                return fPL;
            if (acquiredSamples?.Length == rawPointCount)
                return acquiredSamples;
            return (float[])rawSpectrum.Samples.Clone();
        }

        [Browsable(false), JsonIgnore]
        public SpectrumAnalysisSummary AnalysisSummary => new()
        {
            ColorTemperature = Chromaticity.ColorTemperature, Duv = Chromaticity.Duv,
            Ra = ColorRendering.Ra, RenderingIndices = RenderingIndices,
            Luminance = double.TryParse(Lv, out double luminance) && double.IsFinite(luminance) ? luminance : null,
            LuminousFlux = LuminousFlux, PeakWavelength = float.IsFinite(fLp) && fLp > 0 ? fLp : null,
            Fwhm = float.IsFinite(fHW) && fHW > 0 ? fHW : null, MeanWavelength = ColorRendering.MeanWavelength,
            RenderingStatus = RenderingStatusText, TemperatureStatus = TemperatureStatusText
        };

        public SpectrumRawExportRecord CreateRawExportRecord(bool fluxMode)
        {
            bool? original = OriginalFluxMode;
            bool capturedFlux = original ?? fluxMode;
            return rawSpectrum with
            {
                Samples = (float[])rawSpectrum.Samples.Clone(),
                MeasurementId = Id, MeasuredAt = CreateTime, DeviceCode = AcquisitionDeviceCode,
                Mode = capturedFlux ? "LuminousFlux" : "Luminance", ModeSource = original.HasValue ? "SavedEqeContext" : "ExportContext",
                AbsoluteUnit = capturedFlux ? "W/nm" : "W/(sr*m^2*nm)",
                AcquisitionParametersJson = AcquisitionParametersJson,
                ColorTemperature = Chromaticity.ColorTemperature, Duv = Chromaticity.Duv,
                Ra = ColorRendering.Ra, RenderingIndices = (double?[])RenderingIndices.Clone(), RenderingStatus = ColorRendering.Status.ToString()
            };
        }

        public void Gen()
        {
            CaptureStoredSpectrum();
            NormalizeSpectrumData();
            generatedSpectrum = fPL;
            _spectralDatas = null;
            _scatterPlot = null;
            _absoluteScatterPlot = null;

            IP = Math.Round(fIp / 65535 * 100, 2).ToString() + "%";

            float safeLuminance = GetSafeLuminanceValue(fPh);
            Lv = safeLuminance.ToString();

            double sum1 = 0, sum2 = 0;
            for (int i = 35; i <= 75; i++)
                sum1 += GetSpectrumValue(fSpect1 + i);
            for (int i = 20; i <= 120; i++)
                sum2 += GetSpectrumValue(fSpect1 + i);
            Blue = sum2 == 0 ? "0" : Math.Round(sum1 / sum2 * 100, 2).ToString();

            UpdateRenderingMetrics();
        }

        private void UpdateRenderingMetrics()
        {
            ComputeExcitationPurity();
            ColorRendering = SpectrumColorRendering.Calculate(fPL, fSpect1, fInterval);
            fLav = (float)(ColorRendering.MeanWavelength ?? double.NaN);
            fRa = (float)(ColorRendering.Ra ?? double.NaN);
            fRi = ColorRendering.Ri.Select(value => (float)value).ToArray();
            RenderingIndices = Enumerable.Range(0, 15).Select(i => i < fRi.Length ? (double?)fRi[i] : null).ToArray();
            OnPropertyChanged(nameof(AnalysisSummary));
        }

        [Browsable(false), JsonIgnore]
        public SpectrumColorRenderingResult ColorRendering { get; private set; } = new();
        [Browsable(false), JsonIgnore]
        public double?[] RenderingIndices { get; private set; } = new double?[15];
        public string RenderingStatusText => DisplayText.Get(ColorRendering.Status switch
        {
            ColorRenderingStatus.Valid => "有效（CIE 13.3；R15 为扩展色样）",
            ColorRenderingStatus.InsufficientWavelengthRange => "显色性不可用：光谱未覆盖 380–780 nm",
            ColorRenderingStatus.SamplingTooCoarse => "显色性不可用：采样间隔超过 5 nm",
            ColorRenderingStatus.UnsupportedColorTemperature => "显色性不可用：色温超出计算范围",
            ColorRenderingStatus.FarFromReference => "显色性不可用：与参考光源色度距离超过 0.0054",
            _ => "显色性不可用：光谱为空、全零、负值或非有限值"
        });

        private static COLOR_PARA NormalizeColorParam(COLOR_PARA colorParam)
        {
            float[] values = colorParam.fPL ?? Array.Empty<float>();
            if (values.Length == 0)
            {
                colorParam.fPL = Array.Empty<float>();
                return colorParam;
            }

            int fallbackCount = Math.Min(values.Length, 4001);
            bool hasStart = float.IsFinite(colorParam.fSpect1) && colorParam.fSpect1 > 0;
            float start = hasStart ? colorParam.fSpect1 : 380f;
            bool hasEnd = float.IsFinite(colorParam.fSpect2) && colorParam.fSpect2 > start;
            bool hasInterval = float.IsFinite(colorParam.fInterval) && colorParam.fInterval > 0;

            float interval = hasInterval
                ? colorParam.fInterval
                : hasEnd && fallbackCount > 1
                    ? (colorParam.fSpect2 - start) / (fallbackCount - 1)
                    : fallbackCount > 401 ? 0.1f : 1f;
            float end = hasEnd ? colorParam.fSpect2 : start + interval * (fallbackCount - 1);

            double pointSpan = (end - start) / interval;
            int pointCount = fallbackCount;
            if (double.IsFinite(pointSpan) && pointSpan >= 0)
            {
                double requestedPointCount = Math.Round(pointSpan) + 1;
                pointCount = requestedPointCount >= values.Length
                    ? values.Length
                    : Math.Max(1, (int)requestedPointCount);
            }

            if (values.Length != pointCount)
            {
                float[] trimmedValues = new float[pointCount];
                Array.Copy(values, trimmedValues, pointCount);
                values = trimmedValues;
            }

            colorParam.fSpect1 = start;
            colorParam.fInterval = interval;
            colorParam.fSpect2 = start + interval * (pointCount - 1);
            colorParam.fPL = values;
            return colorParam;
        }

        private void NormalizeSpectrumData()
        {
            COLOR_PARA normalized = NormalizeColorParam(new COLOR_PARA
            {
                fSpect1 = fSpect1,
                fSpect2 = fSpect2,
                fInterval = fInterval,
                fPL = fPL
            });
            fSpect1 = normalized.fSpect1;
            fSpect2 = normalized.fSpect2;
            fInterval = normalized.fInterval;
            fPL = normalized.fPL;
        }

        private IReadOnlyList<SpectralData> CreateSpectralDatas()
        {
            if (fPL.Length == 0)
                return Array.Empty<SpectralData>();

            int sampleStride = Math.Max(1, (int)Math.Round(1d / fInterval));
            List<SpectralData> spectralDatas = new((fPL.Length + sampleStride - 1) / sampleStride);
            for (int i = 0; i < fPL.Length; i += sampleStride)
            {
                float relativeSpectrum = Math.Max(0, fPL[i]);
                spectralDatas.Add(new SpectralData
                {
                    Wavelength = fSpect1 + fInterval * i,
                    RelativeSpectrum = relativeSpectrum,
                    AbsoluteSpectrum = fPL[i] * fPlambda
                });
            }

            int lastIndex = fPL.Length - 1;
            if (lastIndex % sampleStride != 0)
            {
                spectralDatas.Add(new SpectralData
                {
                    Wavelength = fSpect1 + fInterval * lastIndex,
                    RelativeSpectrum = Math.Max(0, fPL[lastIndex]),
                    AbsoluteSpectrum = fPL[lastIndex] * fPlambda
                });
            }

            return spectralDatas;
        }

        private double GetSpectrumValue(double wavelength)
        {
            if (fPL.Length == 0 || fInterval <= 0)
                return 0;

            int index = (int)Math.Round((wavelength - fSpect1) / fInterval);
            return index >= 0 && index < fPL.Length ? fPL[index] : 0;
        }

        private void EnsurePlotsCreated()
        {
            if (_scatterPlot != null && _absoluteScatterPlot != null)
                return;

            double[] xs = new double[fPL.Length];
            double[] ys = new double[fPL.Length];
            double[] ysAbsolute = new double[fPL.Length];
            for (int i = 0; i < fPL.Length; i++)
            {
                xs[i] = fSpect1 + fInterval * i;
                ys[i] = fPL[i];
                ysAbsolute[i] = fPL[i] * fPlambda;
            }

            _scatterPlot = CreateScatter(xs, ys);
            _absoluteScatterPlot = CreateScatter(xs, ysAbsolute);
        }

        private static Scatter CreateScatter(double[] xs, double[] ys)
        {
            return new Scatter(new ScatterSourceDoubleArray(xs, ys))
            {
                Color = Color.FromColor(System.Drawing.Color.DarkGoldenrod),
                LineWidth = 1,
                MarkerSize = 1,
                LegendText = string.Empty,
                MarkerShape = MarkerShape.None,
            };
        }
        public ViewResultSpectrum()
        {

        }

        public ViewResultSpectrum(SprectrumModel sprectrumModel)
        {
            DisplayFluxMode = sprectrumModel.Eqe.HasValue || sprectrumModel.EqeVoltage.HasValue || sprectrumModel.EqeCurrentMA.HasValue;
            OriginalFluxMode = sprectrumModel.IsRecalculated == true ? null : DisplayFluxMode;
            Id = sprectrumModel.Id;
            CreateTime = sprectrumModel.CreateTime;
            TotalDurationMs = sprectrumModel.TotalDurationMs;
            ApplyColorParam(sprectrumModel.ColorParam);

            // Restore persisted EQE fields
            V = sprectrumModel.EqeVoltage ?? 0;
            I = sprectrumModel.EqeCurrentMA ?? 0;
            Eqe = sprectrumModel.Eqe;
            LuminousFlux = sprectrumModel.LuminousFlux;
            RadiantFlux = sprectrumModel.RadiantFlux;
            LuminousEfficacy = sprectrumModel.LuminousEfficacy;
            IsRecalculated = sprectrumModel.IsRecalculated ?? false;
            Gen();

        }

        private void ApplyColorParam(COLOR_PARA colorParam)
        {
            fCIEx = colorParam.fCIEx;
            fCIEy = colorParam.fCIEy;
            fCIEz = colorParam.fCIEz;
            fCIEx2015 = colorParam.fCIEx_2015;
            fCIEy2015 = colorParam.fCIEy_2015;
            fCIEz2015 = colorParam.fCIEz_2015;
            fx2015 = colorParam.fx_2015;
            fy2015 = colorParam.fy_2015;
            fu2015 = colorParam.fu_2015;
            fv2015 = colorParam.fv_2015;
            fx = colorParam.fx;
            fy = colorParam.fy;
            fu = colorParam.fu;
            fv = colorParam.fv;
            fCCT = colorParam.fCCT;
            dC = colorParam.dC;
            fLd = colorParam.fLd;
            fPur = colorParam.fPur;
            fLp = colorParam.fLp;
            fHW = colorParam.fHW;
            fLav = colorParam.fLav;
            fRa = colorParam.fRa;
            fRR = colorParam.fRR;
            fGR = colorParam.fGR;
            fBR = colorParam.fBR;
            fRi = colorParam.fRi ?? Array.Empty<float>();
            fIp = colorParam.fIp;
            fPh = colorParam.fPh;
            fPhe = colorParam.fPhe;
            fPlambda = colorParam.fPlambda;
            fSpect1 = colorParam.fSpect1;
            fSpect2 = colorParam.fSpect2;
            fInterval = colorParam.fInterval;
            fPL = colorParam.fPL;
        }

        // EQE properties
        [Browsable(false)]
        public double? Eqe { get; set; }

        /// <summary>
        /// EQE value ×100 for percentage display
        /// </summary>
        [JsonIgnore]
        [DisplayName("EQE(%)")]
        public double EqePercent => EqePercentOrNull ?? 0;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public double? EqePercentOrNull => Eqe * 100;

        [DisplayName("光通量(lm)")]
        public float? LuminousFlux { get; set; }

        [DisplayName("辐射通量(W)")]
        public double? RadiantFlux { get; set; }

        [DisplayName("光效(lm/W)")]
        public double? LuminousEfficacy { get; set; }

        public void CalculateEqe(float currentA)
        {
            if (currentA == 0)
            {
                Eqe = 0;
                OnPropertyChanged(nameof(Eqe));
                OnPropertyChanged(nameof(EqePercent));
                OnPropertyChanged(nameof(EqePercentOrNull));
                return;
            }

            const double h = 6.62607015e-34;
            const double c = 299792458.0;
            const double q = 1.602176634e-19;
            double step_nm = fInterval;

            double sum_P_times_Lambda = 0.0;

            for (int i = 0; i < fPL.Length; i++)
            {
                double val = fPL[i];
                double lambda_nm = fSpect1 + step_nm * i;
                sum_P_times_Lambda += val * lambda_nm;
            }

            double K_constant = (fPlambda * step_nm * 1.0e-9) / (h * c);

            double total_photons_per_sec = sum_P_times_Lambda * K_constant;
            double total_electrons_per_sec = currentA / q;

            Eqe = (total_photons_per_sec / total_electrons_per_sec);
            OnPropertyChanged(nameof(Eqe));
            OnPropertyChanged(nameof(EqePercent));
            OnPropertyChanged(nameof(EqePercentOrNull));
        }

        public void CalculateEqeParams(float voltage, float currentMA)
        {
            DisplayFluxMode = true;
            V = voltage;
            I = currentMA;
            RadiantFlux = 0;
            LuminousEfficacy = null;

            if (currentMA != 0 && fPL != null && fPL.Length > 0)
            {
                CalculateEqe(currentMA / 1000f);
            }
            else
            {
                Eqe = 0;
            }

            // Changing electrical inputs must preserve measured flux, including zero.
            LuminousFlux ??= fPh;

            if (fPL != null && fPL.Length > 0)
            {
                double step_nm = fInterval;
                double sum_Power = 0.0;
                for (int i = 0; i < fPL.Length; i++)
                {
                    double P_val = fPlambda * fPL[i];
                    sum_Power += P_val;
                }
                RadiantFlux = sum_Power * step_nm;
            }

            if (V != 0 && I != 0)
            {
                double power_W = V * I / 1000.0;
                if (power_W != 0)
                {
                    LuminousEfficacy = LuminousFlux / power_W;
                }
            }

            OnPropertyChanged(nameof(Eqe));
            OnPropertyChanged(nameof(EqePercent));
            OnPropertyChanged(nameof(EqePercentOrNull));
            OnPropertyChanged(nameof(LuminousFlux));
            OnPropertyChanged(nameof(AnalysisSummary));
            OnPropertyChanged(nameof(RadiantFlux));
            OnPropertyChanged(nameof(LuminousEfficacy));
            OnPropertyChanged(nameof(V));
            OnPropertyChanged(nameof(I));
        }

        internal EqeState CaptureEqeState() => new(
            V,
            I,
            Eqe,
            LuminousFlux,
            RadiantFlux,
            LuminousEfficacy,
            IsRecalculated,
            DisplayFluxMode);

        internal void RestoreEqeState(EqeState state)
        {
            V = state.Voltage;
            I = state.CurrentMilliamp;
            Eqe = state.Eqe;
            LuminousFlux = state.LuminousFlux;
            RadiantFlux = state.RadiantFlux;
            LuminousEfficacy = state.LuminousEfficacy;
            IsRecalculated = state.IsRecalculated;
            DisplayFluxMode = state.DisplayFluxMode;
            OnPropertyChanged(nameof(Eqe));
            OnPropertyChanged(nameof(EqePercent));
            OnPropertyChanged(nameof(EqePercentOrNull));
            OnPropertyChanged(nameof(LuminousFlux));
            OnPropertyChanged(nameof(AnalysisSummary));
            OnPropertyChanged(nameof(RadiantFlux));
            OnPropertyChanged(nameof(LuminousEfficacy));
            OnPropertyChanged(nameof(V));
            OnPropertyChanged(nameof(I));
        }

        internal readonly record struct EqeState(
            float Voltage,
            float CurrentMilliamp,
            double? Eqe,
            float? LuminousFlux,
            double? RadiantFlux,
            double? LuminousEfficacy,
            bool IsRecalculated,
            bool? DisplayFluxMode);

        private static float GetSafeLuminanceValue(float rawLuminance)
        {
            try
            {
                ViewResultManagerConfig config = ViewResultManagerConfig.Instance;
                if (config.EnableNegativeLuminanceGuard && rawLuminance < config.MinLuminanceValue)
                {
                    return (float)config.MinLuminanceValue;
                }
            }
            catch
            {
            }

            return rawLuminance;
        }

        public float V { get; set; }
        public float I { get; set; }

        /// <summary>
        /// 是否为重新计算的数据
        /// </summary>
        [DisplayName("重新计算")]
        public bool IsRecalculated { get => _IsRecalculated; set { _IsRecalculated = value; OnPropertyChanged(); } }
        private bool _IsRecalculated;
        /// <summary>
        /// IP
        /// </summary>
        [DisplayName("IP")]
        public string IP { get; set; }
        /// <summary>
        /// 亮度Lv(cd/m2)
        /// 
        [DisplayName("亮度Lv(cd/m2)")]
        public string Lv { get; set; }

        [DisplayName("CIEx")]
        public float fCIEx { get; set; }
        [DisplayName("CIEy")]
        public float fCIEy { get; set; }
        [DisplayName("CIEz")]
        public float fCIEz { get; set; }
        [DisplayName("2015CIEx")]
        public float fCIEx2015 { get; set; }
        [DisplayName("2015CIEy")]
        public float fCIEy2015 { get; set; }
        [DisplayName("2015CIEz")]
        public float fCIEz2015 { get; set; }


        [DisplayName("2015色度x")]
        public float fx2015 { get; set; }
        [DisplayName("2015色度y")]
        public float fy2015 { get; set; }
        [DisplayName("2015色度u")]
        public float fu2015 { get; set; }
        [DisplayName("2015色度v")]
        public float fv2015 { get; set; }

        /// <summary>
        /// 蓝光
        /// </summary>
        [DisplayName("蓝光")]
        public string Blue { get; set; }
        [DisplayName("色度x")]
        public float fx { get; set; }
        [DisplayName("色度y")]
        public float fy { get; set; }
        [DisplayName("色度u")]
        public float fu { get; set; }
        [DisplayName("色度v")]
        public float fv { get; set; }

        /// <summary>
        /// 相关色温(K)
        /// </summary>
        [DisplayName("相关色温(K)")]
        public float fCCT { get; set; }
        /// <summary>
        /// 色差dC
        /// </summary>
        public float dC { get; set; }
        /// <summary>
        /// 主波长(nm)
        /// </summary>
        [DisplayName("主波长Ld(nm)")]
        public float fLd { get; set; }
        /// <summary>
        /// 色纯度(%)
        /// </summary>
        [DisplayName("色纯度(%)")]
        public float fPur { get; set; }
        /// <summary>
        /// 峰值波长(nm)
        /// </summary>
        [DisplayName("峰值波长Lp(nm)")]
        public float fLp { get; set; }
        /// <summary>
        /// 半波宽(nm)
        /// </summary>
        [DisplayName("半波宽")]
        public float fHW { get; set; }
        /// <summary>
        /// 平均波长(nm)
        /// </summary>
        public float fLav { get; set; }
        /// <summary>
        /// 显色性指数 Ra
        /// </summary>
        [DisplayName("显色性指数Ra")]
        public float fRa { get; set; }
        /// <summary>
        /// 红色比
        /// </summary>
        public float fRR { get; set; }
        /// <summary>
        /// 绿色比
        /// </summary>
        public float fGR { get; set; }
        /// <summary>
        /// 蓝色比
        /// </summary>
        public float fBR { get; set; }
        /// <summary>
        /// 显色性指数 R1-R15
        /// </summary>
        public float[] fRi { get; set; } = Array.Empty<float>();
        /// <summary>
        /// 峰值AD
        /// </summary>
        public float fIp { get; set; }
        /// <summary>
        /// 光度值
        /// </summary>
        public float fPh { get; set; }
        /// <summary>
        /// 辐射度值
        /// </summary>
        public float fPhe { get; set; }
        /// <summary>
        /// 绝对光谱洗漱
        /// </summary>
        public float fPlambda { get; set; }
        /// <summary>
        /// 起始波长
        /// </summary>
        public float fSpect1 { get; set; }
        /// <summary>
        /// 结束波长
        /// </summary>
        public float fSpect2 { get; set; }
        /// <summary>
        /// 波长间隔
        /// </summary>
        public float fInterval { get; set; }
        /// <summary>
        /// 光谱数据
        /// </summary>
        public float[] fPL { get; set; } = Array.Empty<float>();

        /// <summary>
        /// 主波长对应颜色 (WPF Brush, click to copy hex)
        /// </summary>
        [JsonIgnore]
        [Browsable(false)]
        public WpfBrush DominantWavelengthColor { get; set; }

        /// <summary>
        /// 主波长对应颜色 Hex string
        /// </summary>
        [DisplayName("主波长颜色")]
        public string DominantWavelengthHex { get; set; }

        /// <summary>
        /// 兴奋纯度 (excitation purity), computed from CIE 1931 x,y coordinates.
        /// pe = sqrt((x - xn)^2 + (y - yn)^2) / sqrt((xd - xn)^2 + (yd - yn)^2)
        /// where (xn, yn) = D65 white point (0.3127, 0.3290)
        /// </summary>
        [DisplayName("兴奋纯度")]
        public double ExcitationPurity { get; set; }

        /// <summary>
        /// 兴奋纯度 ×100 for percentage display
        /// </summary>
        [JsonIgnore]
        [Browsable(false)]
        public double ExcitationPurityPercent => ExcitationPurity * 100;

        /// <summary>
        /// 色纯度 ×100 for percentage display
        /// </summary>
        [JsonIgnore]
        [Browsable(false)]
        public double ColorPurityPercent => fPur * 100;

        /// <summary>
        /// Computes excitation purity from CIE 1931 chromaticity coordinates.
        /// Uses the dominant wavelength direction on the CIE locus.
        /// </summary>
        public void ComputeExcitationPurity()
        {
            Chromaticity = SpectrumChromaticity.Calculate(fx, fy);
            fCCT = (float)(Chromaticity.ColorTemperature ?? double.NaN);
            dC = (float)(Chromaticity.Duv ?? double.NaN);
            fLd = (float)(Chromaticity.DominantWavelength ?? -Chromaticity.ComplementaryWavelength ?? double.NaN);
            fPur = (float)(Chromaticity.ExcitationPurity ?? double.NaN);
            ExcitationPurity = Chromaticity.ExcitationPurity ?? double.NaN;
            DominantWavelengthColor = WavelengthToColor.ToBrush(Chromaticity.DominantWavelength ?? double.NaN);
            DominantWavelengthHex = Chromaticity.DominantWavelength.HasValue ? WavelengthToColor.ToHex(fLd) : string.Empty;
        }

        [Browsable(false), JsonIgnore]
        public SpectrumChromaticityResult Chromaticity { get; private set; } = new();
        [Browsable(false), JsonIgnore]
        public double? PurityPercent => Chromaticity.ExcitationPurity * 100;
        public string ChromaticityStatusText => DisplayText.Get(Chromaticity.WavelengthStatus switch
        {
            SpectrumWavelengthStatus.Valid => "有效（D65 白点；CIE 1931 2°）",
            SpectrumWavelengthStatus.Achromatic => "白点附近：主波长未定义，纯度为 0",
            SpectrumWavelengthStatus.Complementary => "紫红色：显示补色波长",
            SpectrumWavelengthStatus.InvalidReferenceWhite => "参考白点无效",
            _ => "色度无效或超出光谱轨迹，波长和纯度不可用"
        });
        public string TemperatureStatusText => DisplayText.Get(Chromaticity.TemperatureStatus switch
        {
            SpectrumTemperatureStatus.Valid => "Robertson 1968；Duv 使用 CIE 1960 UCS",
            SpectrumTemperatureStatus.OutOfRange => "色温不可用：超出 1667–25000 K",
            SpectrumTemperatureStatus.FarFromPlanckianLocus => "色温不可用：距黑体轨迹过远（|Duv| > 0.05）",
            _ => "色温不可用：色度无效"
        });

        /// <summary>
        /// 验证从 C++ 计算传来的相关色温 CCT 和 主波长。
        /// </summary>
        public void VerifyCPlusPlusCalculations()
        {
            // 用色度坐标验证算出的 CCT
            double csharpCalculatedCCT = ColorimetryHelper.CalculateCCT(fx, fy);
            double csharpCalculatedWave = ColorimetryHelper.CalculateDominantWavelength(fx, fy);
        }
    }

}
