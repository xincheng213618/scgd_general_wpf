#pragma warning disable CS8601
using log4net;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ColorVision.Engine.Templates.Jsons.Ghost2
{
    public class VOtherConfig
    {
        public bool Debug { get; set; }
        public string debugPath { get; set; }
        public float showMinGain { get; set; }
        public float showMaxGain { get; set; }
    }

    public class BrightConfig
    {
        public int thresholdMin { get; set; }
        public int thresholdMax { get; set; }
        public int thresholdStep { get; set; }
        public int brightNumX { get; set; }
        public int brightNumY { get; set; }
        public int patternType { get; set; }
        public int outRectSizeMin { get; set; }
        public float outRectSizeRate { get; set; }
        public int erodeKernel { get; set; }
    }

    public class GhostConfig
    {
        public List<bool> ingoreCheckMixBright { get; set; }
        public int thresholdMin { get; set; }
        public int thresholdMax { get; set; }
        public int thresholdStep { get; set; }
        public int outRectSizeMin { get; set; }
        public float outRectSizeRate { get; set; }
        public int minGary { get; set; }
        public float garyRate { get; set; }
        public int erodeKernel { get; set; }
        public int erodeTime { get; set; }
        public int distanceToBright { get; set; }
    }


    public class GhostView : IViewResult
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(GhostView));

        public GhostView(DetailCommonModel detail)
        {
            if (string.IsNullOrWhiteSpace(detail.ResultJson)) return;

            try
            {
                ResultFileName = JsonConvert.DeserializeObject<ResultFile>(detail.ResultJson)?.ResultFileName;
                if (string.IsNullOrWhiteSpace(ResultFileName)) return;

                string json = File.ReadAllText(ResultFileName);
                ValidateResultJson(json, detail.PId);
                GhostReslut = JsonConvert.DeserializeObject<GhostReslut>(json);
                Result = json;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException
                or Newtonsoft.Json.JsonException or System.Text.Json.JsonException)
            {
                Log.Warn($"鬼影结果 {detail.PId} 的明细文件不可用：{ResultFileName}", error);
            }
        }

        internal static void ValidateResultJson(string json, int resultId)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"鬼影结果 {resultId} 的明细必须是一个 JSON 对象。");
        }

        public string Result { get; set; }
        public string? ResultFileName { get; set; }
        public GhostReslut GhostReslut { get; set; }
    }








}
