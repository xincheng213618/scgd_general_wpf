using ColorVision.Engine.FlowProcessing.Monitoring;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.IO;

namespace ColorVision.Engine.FlowProcessing.PostProcess.IVL;

internal sealed record IvlCameraResult(PoiResultCIExyuvData Poi, float? Voltage, float? Current);

internal static class IvlCameraResults
{
    internal static List<IvlCameraResult> Read(SqlSugarClient db, int batchId, IReadOnlyList<SMUResultModel> measurements)
    {
        var association = new LiveIvlData.SmuAssociation(batchId, measurements);
        var masters = db.Queryable<AlgResultMasterModel>()
            .Where(row => row.BatchId == batchId && row.ImgFileType == ViewResultAlgType.POI_XYZ
                && (row.ResultCode == null || row.ResultCode == 0))
            .OrderBy(row => row.Id).ToList();
        var results = new List<IvlCameraResult>();
        foreach (AlgResultMasterModel master in masters)
        {
            var (voltage, current, _) = association.Resolve(master.SMUDataID, master.VResult, master.IResult, master.CreateDate);
            var points = db.Queryable<PoiPointResultModel>().Where(point => point.Pid == master.Id)
                .OrderBy(point => point.Id).ToList();
            foreach (PoiPointResultModel point in points)
                results.Add(new IvlCameraResult(new PoiResultCIExyuvData(point), (float?)voltage, (float?)current));
        }
        return results;
    }

    internal static void SaveToCsv(IReadOnlyList<IvlCameraResult> results, string path)
    {
        var rows = new List<string> { "Time,Meas_id,PoiName,Voltage(V),Current(mA),Lv(cd/m2),X,Y,Z,cx,cy,u',v',CCT(K),Dominant Wavelength" };
        string date = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        for (int index = 0; index < results.Count; index++)
        {
            IvlCameraResult result = results[index];
            PoiResultCIExyuvData poi = result.Poi;
            rows.Add($"{date},{index + 1},{poi.POIPointResultModel.PoiName},{result.Voltage},{result.Current},{poi.Y},{poi.X},{poi.Y},{poi.Z},{poi.x},{poi.y},{poi.u},{poi.v},{poi.CCT},{poi.Wave}");
        }
        File.WriteAllLines(path, rows);
    }
}
