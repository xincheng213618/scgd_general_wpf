using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Text;
using System.Threading;

namespace ColorVision.Engine.FlowProcessing.Nodes;

internal static class LocalAlgorithmJsonFile
{
    // Existing result readers follow DetailCommonModel.ResultFileName. Keep the SDK's original numeric text.
    internal static (int MasterId, string ResultFilePath) Save(AlgResultMasterModel master, string json, string directory,
        Func<ILocalFlowResultTransaction<DetailCommonModel>> transactionFactory, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{master.ImgFileType}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.json");
        string temporary = path + ".tmp";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new(stream, new UTF8Encoding(false))) writer.Write(json);
            File.Move(temporary, path);
            int masterId = LocalFlowResultPersistence.SaveAlgorithmResultWithDetailsCore(master, master.ImgFileType,
                id => new[] { new DetailCommonModel { PId = id, ResultJson = JsonConvert.SerializeObject(new { ResultFileName = path }) } },
                transactionFactory, stop);
            return (masterId, path);
        }
        catch (Exception saveException)
        {
            try { File.Delete(temporary); File.Delete(path); }
            catch (Exception cleanupException)
            {
                throw new AggregateException($"保存 {master.ImgFileType} 结果失败，且清理结果文件失败。", saveException, cleanupException);
            }
            throw;
        }
    }
}
