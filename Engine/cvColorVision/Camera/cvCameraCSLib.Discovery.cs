#pragma warning disable
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.IO;
using log4net;
using log4net.Appender;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace cvColorVision
{
    public partial class cvCameraCSLib
    {
        private static readonly ILog DiscoveryLog = LogManager.GetLogger(typeof(cvCameraCSLib));

        public class CameraDiscoverySummary
        {
            public TimeSpan Elapsed { get; set; }
            public List<CameraDiscoveryModelResult> Models { get; set; } = new List<CameraDiscoveryModelResult>();
            public List<CameraDiscoveryItem> Cameras { get; set; } = new List<CameraDiscoveryItem>();
        }

        public class CameraDiscoveryModelResult
        {
            public CameraModel CameraModel { get; set; }
            public bool Success { get; set; }
            public bool Complete { get; set; } = true;
            public int? NativeResult { get; set; }
            public TimeSpan Elapsed { get; set; }
            public int CameraCount { get; set; }
            public string ErrorMessage { get; set; } = string.Empty;
            public bool RestartRequired { get; set; }
        }

        public class CameraDiscoveryItem
        {
            public CameraModel CameraModel { get; set; }
            public string CameraId { get; set; } = string.Empty;
            public string MD5Id { get; set; } = string.Empty;
            public string? Transport { get; set; }
            public int? UsbVersion { get; set; }
            public string? TransportDisplay => (Transport, UsbVersion) switch
            {
                ("USB", 2) => "USB 2.0",
                ("USB", 3) => "USB 3.0",
                _ => Transport
            };
            public TimeSpan SearchElapsed { get; set; }
        }

        public static IReadOnlyList<CameraModel> DefaultFastSearchCameraModels { get; } = new[]
        {
            CameraModel.QHY_USB,
            CameraModel.HK_USB,
            CameraModel.HK_CARD,
            CameraModel.HK_FG_CARD
        };

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_GetChannels",
            CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int CM_GetChannels(IntPtr handle, ref uint nChl);


        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_SetCameraID",
            CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int CM_SetCameraID(IntPtr handle, string szCameraId);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_GetErrorMessage",
            CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int CM_GetErrorMessage(int nErr, StringBuilder szMsg, ref int len);

        public static int CM_GetErrorMessage(int nErr, ref string szMsg)
        {
            StringBuilder builder = new StringBuilder(1024);
            int nLen = 1024;

            int result = CM_GetErrorMessage(nErr, builder, ref nLen);
            if (result == cvErrorDefine.CV_ERR_SUCCESS)
            {
                szMsg = builder.ToString();
            }
            return result;
        }


        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Reset",
            CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int CM_Reset(IntPtr handle, int delayTimeMs);


        public const string NativeLogDirectoryEnvironmentVariable = "COLORVISION_NATIVE_LOG_DIRECTORY";

        public static void ConfigureOptionalCameraRuntimeDownload(Uri serviceBaseUri) =>
            OptionalCameraRuntime.Configure(serviceBaseUri);

        public static void InitResource(IntPtr CallBackFunc, IntPtr hOperate_data)
        {
            // An explicit process setting takes precedence over the host's log4net directory.
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(NativeLogDirectoryEnvironmentVariable)))
            {
                FileAppender fileAppender = LogManager.GetRepository().GetAppenders().OfType<FileAppender>()
                    .FirstOrDefault(appender => !string.IsNullOrWhiteSpace(appender.File));
                if (fileAppender != null)
                {
                    string directory = Path.GetDirectoryName(Path.GetFullPath(fileAppender.File));
                    Environment.SetEnvironmentVariable(NativeLogDirectoryEnvironmentVariable, directory);
                }
            }

            int result = InitResourceNative(CallBackFunc, hOperate_data);
            if (result != cvErrorDefine.CV_ERR_SUCCESS)
                throw new InvalidOperationException($"Native resource initialization failed ({result}); check {NativeLogDirectoryEnvironmentVariable}.");
        }

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "InitResource", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        private static extern int InitResourceNative(IntPtr CallBackFunc, IntPtr hOperate_data);
        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "ReleaseResource", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int ReleaseResource();
        // Null or empty selects the native defaults; explicit files remain supported for compatibility.
        public static IntPtr CM_CreatCameraManagerV1(CameraModel eMdl, CameraMode eMode, string cfgFilename) =>
            OptionalCameraRuntime.Invoke(eMdl, () => CreateCameraManagerV1Native(eMdl, eMode, cfgFilename));

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_CreatCameraManagerV1", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        private static extern IntPtr CreateCameraManagerV1Native(CameraModel eMdl, CameraMode eMode, string cfgFilename);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_GetCameraIDV1",  CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        private static extern int GetAllCameraIDV1Native(CameraModel eMdl, StringBuilder sn, int len);

        // A second MVS enumeration can invalidate the SDK-owned device list before it is copied.
        private static readonly object HikDeviceListGate = new();

        public static T WithHikDeviceList<T>(Func<T> operation)
        {
            lock (HikDeviceListGate) return operation();
        }

        private static int GetAllCameraIDV1(CameraModel model, StringBuilder buffer, int capacity, bool allowDownload = true, CancellationToken cancellationToken = default)
        {
            int Discover() => GetAllCameraIDV1Native(model, buffer, capacity);
            return OptionalCameraRuntime.Invoke(model, () => model == CameraModel.HK_USB ? WithHikDeviceList(Discover) : Discover(), allowDownload, cancellationToken);
        }
      
        public static int GetAllCameraIDV1(CameraModel eMdl, ref string szText)
        {
            StringBuilder builder = new StringBuilder(1024);

            int result = GetAllCameraIDV1(eMdl, builder, 1024);
            if (result == cvErrorDefine.CV_ERR_SUCCESS)
            {
                szText = builder.ToString();
            }
            return result;
        }

        public static CameraDiscoverySummary SearchCameraIds(IEnumerable<CameraModel> cameraModels, int bufferSize = 10240) =>
            SearchCameraIds(cameraModels, CancellationToken.None, bufferSize);

        public static CameraDiscoverySummary SearchCameraIds(IEnumerable<CameraModel> cameraModels, CancellationToken cancellationToken, int bufferSize = 10240)
        {
            if (cameraModels == null)
            {
                throw new ArgumentNullException(nameof(cameraModels));
            }

            var summary = new CameraDiscoverySummary();
            var totalStopwatch = Stopwatch.StartNew();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CameraModel[] models = cameraModels.Distinct().ToArray();
            var preparationFailures = OptionalCameraRuntime.PrepareForScan(models, cancellationToken);

            foreach (CameraModel cameraModel in models)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var modelResult = new CameraDiscoveryModelResult { CameraModel = cameraModel };
                var modelStopwatch = Stopwatch.StartNew();

                try
                {
                    DiscoveryLog.Info($"Local camera discovery started: model={cameraModel}.");
                    if (preparationFailures.TryGetValue(cameraModel, out var preparationError))
                        throw preparationError;

                    StringBuilder builder = new StringBuilder(bufferSize);
                    int ret = GetAllCameraIDV1(cameraModel, builder, bufferSize, cancellationToken: cancellationToken);
                    modelResult.NativeResult = ret;
                    // Native discovery uses CV_ERR_CAM_SCAN when no devices are present.
                    // An empty result is a completed search, not a discovery failure.
                    modelResult.Success = ret == cvErrorDefine.CV_ERR_SUCCESS || ret == cvErrorDefine.CV_ERR_CAM_SCAN;

                    if (ret == cvErrorDefine.CV_ERR_SUCCESS)
                    {
                        JObject? payload = ParseCameraDiscovery(builder.ToString());
                        modelResult.Complete = payload?["Complete"] is not JValue { Value: false };
                        string? modelTransport = cameraModel is CameraModel.QHY_USB or CameraModel.NN_USB or CameraModel.TOUP_USB ? "USB" : null;
                        foreach ((string rawCameraId, string? transport, int? usbVersion) in ExtractCameraIds(payload))
                        {
                            string cameraId = rawCameraId.Trim();
                            if (string.IsNullOrWhiteSpace(cameraId))
                                continue;

                            string key = $"{cameraModel}:{cameraId}";
                            if (!seenKeys.Add(key))
                            {
                                continue;
                            }

                            string? resolvedTransport = transport ?? modelTransport;
                            summary.Cameras.Add(new CameraDiscoveryItem
                            {
                                CameraModel = cameraModel,
                                CameraId = cameraId,
                                MD5Id = GetMD5(cameraId).ToUpperInvariant(),
                                Transport = resolvedTransport,
                                UsbVersion = resolvedTransport == "USB" ? usbVersion : null,
                                SearchElapsed = modelStopwatch.Elapsed
                            });
                        }
                    }
                    else if (!modelResult.Success)
                    {
                        modelResult.ErrorMessage = $"CM_GetCameraIDV1 returned {ret}";
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    modelResult.Success = false;
                    modelResult.ErrorMessage = ex.Message;
                    modelResult.RestartRequired = ex is CameraRuntimeRestartRequiredException;
                }
                finally
                {
                    modelStopwatch.Stop();
                    modelResult.Elapsed = modelStopwatch.Elapsed;
                    modelResult.CameraCount = summary.Cameras.Count(a => a.CameraModel == cameraModel);
                    summary.Models.Add(modelResult);
                    DiscoveryLog.Info($"Local camera discovery finished: model={cameraModel}, result={modelResult.NativeResult}, cameras={modelResult.CameraCount}, elapsedMs={modelResult.Elapsed.TotalMilliseconds:F0}.");
                }
            }

            totalStopwatch.Stop();
            summary.Elapsed = totalStopwatch.Elapsed;
            return summary;
        }

        public static string? SearchCameraLicenseIds()
        {
            // Hex keys preserve the byte order of the native std::map and deduplicate across models.
            var cameras = new SortedDictionary<string, (string Id, string Md5)>(StringComparer.Ordinal);
            var builder = new StringBuilder(10240);
            var settings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };
            foreach (CameraModel model in Enum.GetValues<CameraModel>())
            {
                try
                {
                    builder.Clear();
                    int result = GetAllCameraIDV1(model, builder, builder.Capacity, allowDownload: false);
                    if (result == cvErrorDefine.CV_ERR_SUCCESS)
                    {
                        foreach ((string cameraId, _, _) in ExtractCameraIds(ParseCameraDiscovery(builder.ToString(), settings)))
                        {
                            byte[] bytes = Encoding.UTF8.GetBytes(cameraId);
                            cameras.TryAdd(Convert.ToHexString(bytes), (cameraId, Convert.ToHexString(MD5.HashData(bytes))));
                        }
                    }
                    else if (result != cvErrorDefine.CV_ERR_CAM_SCAN)
                    {
                        DiscoveryLog.Warn($"CM_GetCameraIDV1 failed for {model}: {result}");
                    }
                }
                catch (Exception ex)
                {
                    DiscoveryLog.Warn($"Camera license discovery failed for {model}", ex);
                }
            }

            if (cameras.Count == 0)
                return null;

            // Preserve the layout of the JSON users copy from the license dialog.
            var json = new StringBuilder();
            json.Append("{\n\t\"CameraID\" : \n\t[\n\t\t");
            json.AppendJoin(",\n\t\t", cameras.Values.Select(camera => JsonConvert.ToString(camera.Id, '"', StringEscapeHandling.EscapeNonAscii)));
            json.Append("\n\t],\n\t\"MD5ID\" : \n\t[\n\t\t");
            json.AppendJoin(",\n\t\t", cameras.Values.Select(camera => JsonConvert.ToString(camera.Md5)));
            json.Append("\n\t],\n\t\"number\" : ").Append(cameras.Count.ToString(CultureInfo.InvariantCulture)).Append("\n}\n");
            return json.ToString();
        }

        private static JObject? ParseCameraDiscovery(string json, JsonSerializerSettings? settings = null) =>
            string.IsNullOrWhiteSpace(json) ? null : JsonConvert.DeserializeObject<JObject>(json, settings);

        private static IEnumerable<(string Id, string? Transport, int? UsbVersion)> ExtractCameraIds(JObject? payload)
        {
            if (payload?["ID"] is not JToken idToken)
                yield break;

            JArray? transports = GetParallelDiscoveryValues(payload, idToken, "Transport");
            JArray? usbVersions = GetParallelDiscoveryValues(payload, idToken, "UsbVersion");
            int index = 0;
            foreach (JToken token in idToken.Children())
            {
                string? transport = (transports?[index] as JValue)?.Value as string;
                int? usbVersion = usbVersions?[index] switch
                {
                    JValue { Value: 2L } => 2,
                    JValue { Value: 3L } => 3,
                    _ => null
                };
                index++;
                yield return (token.ToString(), transport is "USB" or "GigE" ? transport : null, usbVersion);
            }
        }

        private static JArray? GetParallelDiscoveryValues(JObject payload, JToken ids, string name) =>
            payload[name] is JArray values && ids is JArray idArray && values.Count == idArray.Count ? values : null;

        private static string GetMD5(string value)
        {
            using( MD5 md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(value));
                StringBuilder builder = new StringBuilder(32);
                foreach (byte item in hash)
                {
                    builder.Append(item.ToString("x2"));
                }
                return builder.ToString();
            }

        }
    }
}
