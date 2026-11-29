#pragma warning disable CA1707,CS8601,CS8602
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Templates.Jsons.FOV2
{
    public class CameraFOV
    {
        public double D_Fov { get; set; }
        public double H_Fov { get; set; }
        public double V_FOV { get; set; }
        public double ClolorVisionH_Fov { get; set; }
        public double ClolorVisionV_Fov { get; set; }
        public double LeftDownToRightUp { get; set; }
        public double LeftUpToRightDown { get; set; }
    }
    public class ResDFov
    {
        public CameraFOV result { get; set; }
    }

    public class DFovView : IViewResult
    {
        internal static readonly string[] AngleColumns =
        [
            nameof(D_Fov), nameof(H_Fov), nameof(V_FOV), nameof(ClolorVisionH_Fov), nameof(ClolorVisionV_Fov),
            nameof(LeftDownToRightUp), nameof(LeftUpToRightDown),
        ];

        private double?[]? _recordedAngles;
        internal IReadOnlyList<double?> RecordedAngles => _recordedAngles ??
            [D_Fov, H_Fov, V_FOV, ClolorVisionH_Fov, ClolorVisionV_Fov, LeftDownToRightUp, LeftUpToRightDown];

        public DFovView()
        {

        }

        public DFovView(DetailCommonModel detail)
        {
            var restfile = JsonConvert.DeserializeObject<ResultFile>(detail.ResultJson);
            if (restfile != null)
            {
                if (File.Exists(restfile.ResultFileName))
                {
                    string json = File.ReadAllText(restfile.ResultFileName);
                    SetResult(JsonConvert.DeserializeObject<ResDFov>(json));
                }
            }


        }

        internal static DFovView ReadHistory(string resultFile)
        {
            JObject root = JObject.Parse(File.ReadAllText(resultFile),
                new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (FindField(root, nameof(ResDFov.result)) is not JObject payload)
                throw new InvalidDataException("视场角结果缺少 result 对象。");

            var recordedAngles = new double?[AngleColumns.Length];
            var typedAngles = new JObject();
            for (int index = 0; index < AngleColumns.Length; index++)
            {
                string field = AngleColumns[index];
                var token = FindField(payload, field);
                if (token == null || token.Type == JTokenType.Null) continue;

                double? angle = token.Type switch
                {
                    JTokenType.Float or JTokenType.Integer => token.Value<double>(),
                    JTokenType.String when double.TryParse(token.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
                    _ => null,
                };
                if (angle is not double value || !double.IsFinite(value))
                    throw new InvalidDataException($"视场角结果中的 {field} 不是有效的测量数值。");

                recordedAngles[index] = value;
                typedAngles[field] = value;
            }
            if (!recordedAngles.Any(value => value.HasValue))
                throw new InvalidDataException("视场角结果没有实测角度。");

            var view = new DFovView { _recordedAngles = recordedAngles };
            view.SetResult(new ResDFov { result = typedAngles.ToObject<CameraFOV>() });
            return view;
        }

        private static JToken? FindField(JObject payload, string field)
        {
            JProperty[] matches = payload.Properties().Where(property => string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length > 1)
                throw new InvalidDataException($"视场角结果包含重复字段 {field}。");
            return matches.FirstOrDefault()?.Value;
        }

        private void SetResult(ResDFov result)
        {
            Result = result;
            D_Fov = result.result.D_Fov;
            H_Fov = result.result.H_Fov;
            V_FOV = result.result.V_FOV;
            ClolorVisionH_Fov = result.result.ClolorVisionH_Fov;
            ClolorVisionV_Fov = result.result.ClolorVisionV_Fov;
            LeftDownToRightUp = result.result.LeftDownToRightUp;
            LeftUpToRightDown = result.result.LeftUpToRightDown;
        }

        public ResDFov Result { get; set; }

        public double D_Fov { get; set; }
        public double H_Fov { get; set; }
        public double V_FOV { get; set; }
        public double ClolorVisionH_Fov { get; set; }
        public double ClolorVisionV_Fov { get; set; }
        public double LeftDownToRightUp { get; set; }
        public double LeftUpToRightDown { get; set; }


    }



}
