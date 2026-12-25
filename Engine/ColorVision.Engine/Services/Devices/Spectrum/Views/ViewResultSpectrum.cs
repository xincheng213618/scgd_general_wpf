using ColorVision.ImageEditor.Draw;
#pragma warning disable
using ColorVision.Common.MVVM;
using LocalizedText = global::ColorVision.Engine.EngineLocalization;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Results;
using cvColorVision;
using Newtonsoft.Json;
using ScottPlot.Plottables;
using System;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using WpfBrush = System.Windows.Media.SolidColorBrush;

namespace ColorVision.Engine.Services.Devices.Spectrum.Views
{
    public class cieData
    {
        public string? AcquisitionParametersJson { get; set; }
        public double fCIEx { get; set; }
        public double fCIEy { get; set; }
        public double fCIEz { get; set; }
        public double fu_2015 { get; set; }
        public double fv_2015 { get; set; }
        public double fx_2015 { get; set; }
        public double fy_2015 { get; set; }
        public double fCIEx_2015 { get; set; }
        public double fCIEy_2015 { get; set; }
        public double fCIEz_2015 { get; set; }
    }


    public class ViewResultSpectrum : ViewModelBase
    {
        private static int nextLiveResultId;
        public ContextMenu ContextMenu { get; set; }

        [DisplayName("SerialNumber1")]
        public int Id { get; set; }

        [DisplayName("CreateTime")]
        public DateTime? CreateTime { get; set; } = DateTime.Now;
        public string? Batch { get; set; }
        public int? BatchID { get; set; }

        [Browsable(false), JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string? Failure { get; private set; }

        // The history grid and the chart use the original samples. Only IVL and older
        // consumers need one object for each displayed wavelength.
        private ObservableCollection<SpectralData>? spectralDatas;
        private IEnumerable<SpectralData>? pendingSamples;
        public ObservableCollection<SpectralData> SpectralDatas
        {
            get
            {
                if (spectralDatas == null)
                {
                    spectralDatas = pendingSamples == null ? [] : new(pendingSamples);
                    pendingSamples = null;
                }
                return spectralDatas;
            }
            set { spectralDatas = value; pendingSamples = null; }
        }

        private static IEnumerable<SpectralData> DisplaySamples(float[] samples, int length, float start, float interval, float scale)
        {
            int step = Math.Max(1, (int)Math.Round(1d / interval));
            for (int i = 0; i < length; i += step)
                yield return new SpectralData
                {
                    Wavelength = start + i * interval,
                    RelativeSpectrum = samples[i] > 0 ? samples[i] : 0,
                    AbsoluteSpectrum = samples[i] * scale
                };
        }

        internal int SpectrumRevision { get; private set; }

        // Existing compiled extensions may still use these members. The host view owns its own series.
        private Scatter? legacyRelative;
        private Scatter? legacyAbsolute;
        private SpectrumPlotData CurveData => new(fPL, fSpect1, fInterval, fPlambda, AcquisitionFluxMode == true);
        [JsonIgnore, Browsable(false)]
        public Scatter ScatterPlot
        {
            get => fPL is { Length: > 0 } ? legacyRelative ??= CurveData.CreateCurve(false) : null;
            set => legacyRelative = value;
        }
        [JsonIgnore, Browsable(false)]
        public Scatter AbsoluteScatterPlot
        {
            get => fPL is { Length: > 0 } ? legacyAbsolute ??= CurveData.CreateCurve(true) : null;
            set => legacyAbsolute = value;
        }

        // ==========================================
        // 1. Added New Properties
        // ==========================================

        /// <summary>
        /// External Quantum Efficiency as a raw ratio.
        /// Requires Current (I) to calculate.
        /// </summary>
        [Browsable(false)]
        public double? Eqe { get; set; }

        [DisplayName("EQE(%)")]
        public double EqePercent => EqePercentOrNull ?? 0;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public double? EqePercentOrNull => Eqe * 100;

        /// <summary>
        /// Measured luminous flux (lm), including the acquisition AFactor.
        /// </summary>
        [DisplayName("Luminous Flux (lm)")]
        public float? LuminousFlux { get; set; }

        /// <summary>
        /// Radiant Flux (W) - Often mapped from fPhe
        /// </summary>
        [DisplayName("Radiant Flux (W)")]
        public double? RadiantFlux { get; set; }

        /// <summary>
        /// Luminous Efficacy (lm/W)
        /// </summary>
        [DisplayName("Luminous Efficacy (lm/W)")]
        public double? LuminousEfficacy { get; set; }

        private SpectrumRawExportRecord rawSpectrum = new();
        private float[]? generatedSpectrum;
        [Browsable(false), JsonIgnore]
        public string? AcquisitionParametersJson { get; set; }
        [Browsable(false), JsonIgnore]
        public string? AcquisitionDeviceCode { get; set; }
        [Browsable(false), JsonIgnore]
        public bool? AcquisitionFluxMode { get; set; }

        private void CaptureStoredSpectrum()
        {
            if (!ReferenceEquals(generatedSpectrum, fPL))
                rawSpectrum = SpectrumRawExporter.CaptureStoredSpectrum(fPL, fSpect1, fSpect2, fInterval, fPlambda);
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
            if (NeedsHistoryDetails) throw new InvalidOperationException(HistoryDetailError ?? LocalizedText.Get("等待加载光谱"));
            bool capturedFlux = AcquisitionFluxMode ?? fluxMode;
            return rawSpectrum with
            {
                Samples = (float[])rawSpectrum.Samples.Clone(),
                MeasurementId = Id, MeasuredAt = CreateTime, DeviceCode = AcquisitionDeviceCode,
                Mode = capturedFlux ? "LuminousFlux" : "Luminance", ModeSource = AcquisitionFluxMode.HasValue ? "MeasurementRecord" : "ExportContext",
                AbsoluteUnit = capturedFlux ? "W/nm" : "W/(sr*m^2*nm)",
                AcquisitionParametersJson = AcquisitionParametersJson,
                ColorTemperature = Chromaticity.ColorTemperature, Duv = Chromaticity.Duv,
                Ra = ColorRendering.Ra, RenderingIndices = (double?[])RenderingIndices.Clone(), RenderingStatus = ColorRendering.Status.ToString()
            };
        }

        public void Gen() => Gen(GetMinimumLuminance());

        private void SetPhotometry(double? minimumLuminance)
        {
            IP = RoundedIpPercent.ToString() + "%";
            float safeLuminance = minimumLuminance is double minimum && fPh < minimum ? (float)minimum : fPh;
            Lv = safeLuminance.ToString();
        }

        private void Gen(double? minimumLuminance, bool fromStorage = false)
        {
            CaptureStoredSpectrum();
            try
            {
                SpectrumRevision++;
                legacyRelative = legacyAbsolute = null;
                SetPhotometry(minimumLuminance);
                pendingSamples = null;
                spectralDatas?.Clear();
                if (fPL == null || fPL.Length == 0)
                {
                    Blue = "0";
                    UpdateRenderingMetrics();
                    return;
                }
                if (!float.IsFinite(fSpect1) || !float.IsFinite(fSpect2) || !float.IsFinite(fInterval)
                    || fSpect2 <= fSpect1 || fInterval <= 0)
                {
                    fSpect1 = 380; fSpect2 = 780; fInterval = fPL.Length >= 4001 ? 0.1f : 1f;
                }
                int length = (int)Math.Min(fPL.Length, Math.Round((fSpect2 - fSpect1) / (double)fInterval) + 1);
                if (!fromStorage || fPL.Length != length) fPL = fPL.Take(length).ToArray();
                generatedSpectrum = fPL;
                UpdateRenderingMetrics();
                if (fromStorage && spectralDatas == null && rawSpectrum.Samples.Length >= length)
                    pendingSamples = DisplaySamples(rawSpectrum.Samples, length, fSpect1, fInterval, fPlambda);
                else
                    foreach (var sample in DisplaySamples(fPL, length, fSpect1, fInterval, fPlambda))
                        SpectralDatas.Add(sample);

                Blue = SpectrumBlueLight.CalculatePercent(fPL, fSpect1, fInterval).ToString();
            }
            catch (Exception ex)
            {
                log4net.LogManager.GetLogger(typeof(ViewResultSpectrum)).Warn($"无法生成光谱结果 #{Id}", ex);
            }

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
        public string RenderingStatusText => Failure ?? HistoryDetailError ?? (NeedsHistoryDetails
            ? LocalizedText.Get("等待加载光谱")
            : LocalizedText.Get(ColorRendering.Status switch
        {
            ColorRenderingStatus.Valid => "有效（CIE 13.3；R15 为扩展色样）",
            ColorRenderingStatus.InsufficientWavelengthRange => "显色性不可用：光谱未覆盖 380–780 nm",
            ColorRenderingStatus.SamplingTooCoarse => "显色性不可用：采样间隔超过 5 nm",
            ColorRenderingStatus.UnsupportedColorTemperature => "显色性不可用：色温超出计算范围",
            ColorRenderingStatus.FarFromReference => "显色性不可用：与参考光源色度距离超过 0.0054",
            _ => "显色性不可用：光谱为空、全零、负值或非有限值"
        }));

        internal static double? GetMinimumLuminance()
        {
            var config = global::ColorVision.UI.ConfigService.Instance?.GetRequiredService<ViewSpectrumConfig>();
            return config?.EnableNegativeLuminanceGuard == true ? config.MinLuminanceValue : null;
        }


        // ==========================================
        // 2. Logic to Calculate EQE
        // ==========================================
        /// <summary>
        /// Recalculates EQE based on the provided Current (Amps)
        /// Call this method from your Right-Click Menu Command.
        /// </summary>
        /// <param name="currentA">Current in Amps</param>
        public void CalculateEqe(float currentA)
        {
            if (currentA == 0)
            {
                Eqe = 0;
                return;
            }

            // Constants
            const double h = 6.62607015e-34;
            const double c = 299792458.0;
            const double q = 1.602176634e-19; // Elementary charge
            double step_nm = fInterval;

            double sum_P_times_Lambda = 0.0;

            // 使用 fPL.Length 防止数组越界，不要写死 4001
            for (int i = 0; i < fPL.Length; i++)
            {
                double val = fPL[i];

                // 当前波长
                double lambda_nm = fSpect1 + step_nm * i;

                // 积分累加项：归一化光谱 * 波长
                sum_P_times_Lambda += val * lambda_nm;
            }

            // 提取公共常数计算
            // 公式推导: TotalPhotons = Sum(P * step * lambda_m / hc)
            // P = val * fPlambda
            // lambda_m = lambda_nm * 1e-9
            // 组合: (val * fPlambda) * step_nm * (lambda_nm * 1e-9) / (hc)

            double divisor = 1;

            // 【修复 2】: 将 Divisor 应用到 fPlambda
            // 公式: TotalPhotons = Sum(P * step * lambda_m / hc)
            // 系数 K = (fPlambda * Divisor * step_nm * 1.0e-9) / (h * c)
            double K_constant = (fPlambda * divisor * step_nm * 1.0e-9) / (h * c);

            double total_photons_per_sec = sum_P_times_Lambda * K_constant;
            double total_electrons_per_sec = currentA / q;

            if (total_electrons_per_sec != 0)
            {
                // 【注意单位】: 
                // 如果您希望和 C++ 结果完全一致（比率），请去掉 * 100.0
                // 如果您希望显示百分比（通常 UI 显示都是百分比），请保留 * 100.0，但需知悉 C++ 算出的是比率。
                Eqe = (total_photons_per_sec / total_electrons_per_sec);
            }
            else
            {
                Eqe = 0;
            }

            OnPropertyChanged(nameof(Eqe));
            OnPropertyChanged(nameof(EqePercent));
            OnPropertyChanged(nameof(EqePercentOrNull));
        }

        public float? IntTime { get; set; }

        public ViewResultSpectrum()
        {

        }

        public ViewResultSpectrum(SpectumResultEntity item) : this(item, GetMinimumLuminance()) { }

        internal bool NeedsHistoryDetails { get; private set; }
        internal string? HistoryDetailError { get; private set; }

        internal static ViewResultSpectrum CreateHistoryRow(SpectumResultEntity item, double? minimumLuminance,
            SpectrumMeasurementFileRoots? fileRoots, string? failure = null)
        {
            if (failure == null && item.ResultCode is null or 0)
                return new ViewResultSpectrum(item, minimumLuminance, fileRoots);

            return CreateHistorySummary(item, minimumLuminance, failure);
        }

        internal static ViewResultSpectrum CreateHistorySummary(SpectumResultEntity item, double? minimumLuminance, string? failure = null)
        {
            var result = new ViewResultSpectrum { Blue = "…", fPL = [] };
            result.SetStoredValues(item);
            result.Failure = failure ?? MeasurementFailure.Describe(item.ResultCode);
            if (result.Failure != null)
            {
                // Failed acquisitions can have a master row without usable samples or a spectrum file.
                result.fRi = [];
                result.Blue = result.IP = result.Lv = "—";
                return result;
            }
            result.NeedsHistoryDetails = true;
            result.SetPhotometry(minimumLuminance);
            result.ComputeExcitationPurity();
            return result;
        }

        internal void SetHistoryDetailError(string message)
        {
            HistoryDetailError = message;
            Blue = "—";
            OnPropertyChanged(nameof(RenderingStatusText));
            OnPropertyChanged(nameof(Blue));
        }

        // Keep the bound row and its selection. Publish the completed snapshot on the UI thread.
        internal void ApplyHistoryDetails(ViewResultSpectrum detail)
        {
            fPL = generatedSpectrum = detail.fPL;
            rawSpectrum = detail.rawSpectrum;
            if (spectralDatas == null)
            {
                pendingSamples = detail.pendingSamples;
                spectralDatas = detail.spectralDatas;
            }
            else
            {
                spectralDatas.Clear();
                foreach (var sample in detail.SpectralDatas) spectralDatas.Add(sample);
            }
            SpectrumRevision++;
            fSpect1 = detail.fSpect1;
            fSpect2 = detail.fSpect2;
            fInterval = detail.fInterval;
            fPlambda = detail.fPlambda;
            AcquisitionParametersJson = detail.AcquisitionParametersJson;
            LuminousEfficacy = detail.LuminousEfficacy;
            Blue = detail.Blue;
            ColorRendering = detail.ColorRendering;
            RenderingIndices = detail.RenderingIndices;
            fRa = detail.fRa;
            fRi = detail.fRi;
            fLav = detail.fLav;
            fCIEx = detail.fCIEx;
            fCIEy = detail.fCIEy;
            fCIEz = detail.fCIEz;
            fu_2015 = detail.fu_2015;
            fv_2015 = detail.fv_2015;
            fx_2015 = detail.fx_2015;
            fy_2015 = detail.fy_2015;
            fCIEx_2015 = detail.fCIEx_2015;
            fCIEy_2015 = detail.fCIEy_2015;
            fCIEz_2015 = detail.fCIEz_2015;
            HistoryDetailError = null;
            NeedsHistoryDetails = false;
            OnPropertyChanged(string.Empty);
        }

        private void SetStoredValues(SpectumResultEntity item)
        {
            Id = item.Id;
            BatchID = item.BatchId;
            CreateTime = item.CreateDate;
            V = item.VResult;
            I = item.IResult;
            IntTime = item.IntTime;
            AcquisitionFluxMode = item.DataType;
            AcquisitionDeviceCode = item.DeviceCode;
            fx = item.fx ?? 0;
            fy = item.fy ?? 0;
            fu = item.fu ?? 0;
            fv = item.fv ?? 0;
            fCCT = item.fCCT ?? 0;
            dC = item.dC ?? 0;
            fLd = item.fLd ?? 0;
            fPur = item.fPur ?? 0;
            fLp = item.fLp ?? 0;
            fHW = item.fHW ?? 0;
            fLav = item.fLav ?? 0;
            fRa = item.fRa ?? 0;
            fRR = item.fRR ?? 0;
            fGR = item.fGR ?? 0;
            fBR = item.fBR ?? 0;
            _peakAd = item.fIp;
            fPh = item.fPh ?? 0;
            fPhe = item.fPhe ?? 0;
            fPlambda = item.fPlambda ?? 0;
            fSpect1 = item.fSpect1 ?? 0;
            fSpect2 = item.fSpect2 ?? 0;
            fInterval = item.fInterval ?? 0;

            // EQE-specific fields
            Eqe = item.Eqe;
            LuminousFlux = item.LuminousFlux;
            RadiantFlux = item.RadiantFlux;
            LuminousEfficacy = item.LuminousEfficacy;
        }

        internal ViewResultSpectrum(SpectumResultEntity item, double? minimumLuminance, SpectrumMeasurementFileRoots? fileRoots = null)
        {
            SetStoredValues(item);
            AcquisitionParametersJson = JsonConvert.SerializeObject(new
            {
                item.IntTime, item.iAveNum, item.AutoIntegration, item.AutoInitDark, item.SelfAdaptionInitDark,
                item.AFactor, StoredParameters = item.Params
            });
            LuminousEfficacy = ReadLuminousEfficacy(item);
            fPL = SpectrumResultFiles.ReadSamples(item, fileRoots);

            fRi = SpectrumStoredJson.ReadSamples(item.fRi) ?? Array.Empty<float>();

            cieData cieData = SpectrumStoredJson.Read<cieData>(item.CieDataEx) ?? new cieData();


            if (!string.IsNullOrWhiteSpace(cieData.AcquisitionParametersJson)) AcquisitionParametersJson = cieData.AcquisitionParametersJson;
            fCIEx = cieData.fCIEx;
            fCIEy = cieData.fCIEy;
            fCIEz = cieData.fCIEz;
            fu_2015 = cieData.fu_2015;
            fv_2015 = cieData.fv_2015;
            fx_2015 = cieData.fx_2015;
            fy_2015 = cieData.fy_2015;
            fCIEx_2015 = cieData.fCIEx_2015;
            fCIEy_2015 = cieData.fCIEy_2015;
            fCIEz_2015 = cieData.fCIEz_2015;

            Gen(minimumLuminance, fromStorage: true);
        }

        private static double? ReadLuminousEfficacy(SpectumResultEntity item)
        {
            if (item.LuminousEfficacy is double stored)
                return double.IsFinite(stored) ? stored : null;

            // The historical local writer omitted this column but persisted the actual V/A inputs.
            // Service Params use a different contract, and their missing values stay missing.
            if (!item.DataType || item.LuminousFlux is not float flux) return null;
            try
            {
                var parameters = SpectrumStoredJson.Read<JObject>(item.Params);
                if (parameters?["Eqe"]?.Type != JTokenType.Boolean || parameters.Value<bool>("Eqe") != true
                    || parameters["Voltage"] is not { Type: JTokenType.Float or JTokenType.Integer } voltage
                    || parameters["Current"] is not { Type: JTokenType.Float or JTokenType.Integer } current)
                    return null;
                return SpectrumLuminousEfficacy.Calculate(flux, voltage.Value<double>(), current.Value<double>());
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private void CalculateEqe()
        {
            string input = Microsoft.VisualBasic.Interaction.InputBox(Properties.Resources.EnterCurrentMA, Properties.Resources.CalculateEQE, "1");
            if (float.TryParse(input, out float currentA))
            {
                // 更新 ViewModel 中的电流属性（可选）
                I = currentA;
                // 调用我们在 ViewModel 中新加的方法
                CalculateEqe((currentA / 1000));
            }
            else
            {
                MessageBox.Show(Properties.Resources.EnterValidCurrent);
                return;
            }
            string input1 = Microsoft.VisualBasic.Interaction.InputBox(Properties.Resources.EnterVoltageV, Properties.Resources.LuminousEfficiency, "5");
            if (float.TryParse(input1, out float v))
            {
                V=v;
                LuminousEfficacy = SpectrumLuminousEfficacy.Calculate(LuminousFlux, v, currentA / 1000d);
                OnPropertyChanged(nameof(LuminousEfficacy));
            }
            else
            {
                MessageBox.Show(Properties.Resources.EnterValidVoltage);
            }


        }


        public ViewResultSpectrum(COLOR_PARA item)
        {
            Id = Interlocked.Increment(ref nextLiveResultId);
            fx = item.fx;
            fy = item.fy;
            fu = item.fu;
            fv = item.fv;
            fCCT = item.fCCT;
            dC = item.dC;
            fLd = item.fLd;
            fPur = item.fPur;
            fLp = item.fLp;
            fHW = item.fHW;
            fLav = item.fLav;
            dC = item.dC;
            fRa = item.fRa;
            fRR = item.fRR;
            fGR = item.fGR;
            fBR = item.fBR;
            fRi = item.fRi;
            fIp = item.fIp;
            fPh = item.fPh;
            fPhe = item.fPhe;
            fPlambda = item.fPlambda;
            fSpect1 = item.fSpect1;
            fSpect2 = item.fSpect2;
            fInterval = item.fInterval;
            fPL = item.fPL;
            fCIEx  = item.fCIEx;
            fCIEy  = item.fCIEy;
            fCIEz  = item.fCIEz;
            fu_2015  = item.fu_2015;
            fv_2015  = item.fv_2015;
            fx_2015  = item.fx_2015;
            fy_2015 = item.fy_2015;
            fCIEx_2015  = item.fCIEx_2015;
            fCIEy_2015 = item.fCIEy_2015;
            fCIEz_2015 = item.fCIEz_2015;


            //LuminousFlux = (float)(fCIEy * ViewSpectrumConfig.Instance.Divisor);

            //if (fPL.Length > 0)
            //{
            //    double step_nm = 0.1;
            //    double sum_Power = 0.0;

            //    for (int i = 0; i < 4001; i++)
            //    {
            //        double P_val = fPlambda * fPL[i]; // 绝对功率 (W/nm)
            //        sum_Power += P_val;
            //    }
            //    RadiantFlux = sum_Power * step_nm;
            //}

            Gen();
        }

        public double fCIEx { get; set; }
        public double fCIEy { get; set; }
        public double fCIEz { get; set; }
        public double fu_2015 { get; set; }
        public double fv_2015 { get; set; }
        public double fx_2015 { get; set; }
        public double fy_2015 { get; set; }
        public double fCIEx_2015 { get; set; }
        public double fCIEy_2015 { get; set; }
        public double fCIEz_2015 { get; set; }

        public float? V { get; set; }
        public float? I { get => _I; set { _I = value; OnPropertyChanged(); } }
        private float? _I;

        /// <summary>
        /// IP
        /// </summary>
        public string IP { get; set; }

        // Use the displayed precision for threshold comparisons. A missing peak is distinct from a measured zero.
        private double RoundedIpPercent => Math.Round(fIp / 65535 * 100, 2);
        internal double? IpPercent => Failure == null && _peakAd.HasValue && float.IsFinite(fIp) ? RoundedIpPercent : null;
        /// <summary>
        /// 亮度Lv(cd/m2)
        /// </summary>
        public string Lv { get; set; }

        /// <summary>
        /// 蓝光
        /// </summary>
        public string Blue { get; set; }

        public float fx { get; set; }
        public float fy { get; set; }
        public float fu { get; set; }
        public float fv { get; set; }

        /// <summary>
        /// 相关色温(K)
        /// </summary>
        public float fCCT { get; set; }
        /// <summary>
        /// 色差dC
        /// </summary>
        public float dC { get; set; }
        /// <summary>
        /// 主波长(nm)
        /// </summary>
        public float fLd { get; set; }
        /// <summary>
        /// 色纯度(%)
        /// </summary>
        public float fPur { get; set; }
        /// <summary>
        /// 峰值波长(nm)
        /// </summary>
        public float fLp { get; set; }
        /// <summary>
        /// 半波宽(nm)
        /// </summary>
        public float fHW { get; set; }
        /// <summary>
        /// 平均波长(nm)
        /// </summary>
        public float fLav { get; set; }
        /// <summary>
        /// 显色性指数 Ra
        /// </summary>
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
        public float[] fRi { get; set; }
        /// <summary>
        /// 峰值AD
        /// </summary>
        public float fIp { get => _peakAd ?? 0; set => _peakAd = value; }
        private float? _peakAd;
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
        public float[] fPL { get; set; }

        /// <summary>
        /// 主波长对应颜色 (WPF Brush)
        /// </summary>
        [JsonIgnore]
        [Browsable(false)]
        public WpfBrush DominantWavelengthColor { get; set; }

        /// <summary>
        /// 主波长对应颜色 Hex string
        /// </summary>
        [DisplayName("DominantWavelengthColor")]
        public string DominantWavelengthHex { get; set; }

        /// <summary>
        /// 兴奋纯度 (excitation purity), computed from CIE 1931 x,y coordinates.
        /// </summary>
        [DisplayName("ExcitationPurity")]
        public double ExcitationPurity { get; set; }

        /// <summary>
        /// Computes excitation purity and dominant wavelength color from CIE 1931 chromaticity coordinates.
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
        public string ChromaticityStatusText => LocalizedText.Get(Chromaticity.WavelengthStatus switch
        {
            SpectrumWavelengthStatus.Valid => "有效（D65 白点；CIE 1931 2°）",
            SpectrumWavelengthStatus.Achromatic => "白点附近：主波长未定义，纯度为 0",
            SpectrumWavelengthStatus.Complementary => "紫红色：显示补色波长",
            SpectrumWavelengthStatus.InvalidReferenceWhite => "参考白点无效",
            _ => "色度无效或超出光谱轨迹，波长和纯度不可用"
        });
        public string TemperatureStatusText => LocalizedText.Get(Chromaticity.TemperatureStatus switch
        {
            SpectrumTemperatureStatus.Valid => "Robertson 1968；Duv 使用 CIE 1960 UCS",
            SpectrumTemperatureStatus.OutOfRange => "色温不可用：超出 1667–25000 K",
            SpectrumTemperatureStatus.FarFromPlanckianLocus => "色温不可用：距黑体轨迹过远（|Duv| > 0.05）",
            _ => "色温不可用：色度无效"
        });
    }

}
