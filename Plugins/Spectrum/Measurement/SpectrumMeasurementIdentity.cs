using Spectrum.Data;
using Spectrum.Models;

namespace Spectrum;

/// <summary>The source of a successful measurement in this application session, independent of selection.</summary>
internal sealed record SpectrumMeasurementIdentity(
    SpectrumRecordKey Record, Guid ConnectionId, string SerialNumber, SpectrumCalibrationSnapshot Calibration)
{
    internal bool TryResolve(SpectrometerManager device, IEnumerable<ViewResultSpectrum> visible,
        out ViewResultSpectrum? result, out string error)
    {
        result = null;
        if (!Record.IsCurrent)
        {
            error = "测量后光谱数据库已更换，请重新测量后再校正。";
            return false;
        }
        if (!device.IsConnected || device.Session.Id != ConnectionId || device.SerialNumber != SerialNumber)
        {
            error = "测量后设备已断开或连接已更换，请重新测量后再校正。";
            return false;
        }
        if (!device.Calibration.CheckReady(Calibration, out error)) return false;
        result = visible.FirstOrDefault(item => item.RecordKey == Record && item.Id == Record.Id);
        if (result == null)
        {
            error = "本窗口最近一次测量结果已不在列表中，请重新测量后再校正。";
            return false;
        }

        // A normal re-query creates a new view object for the same record.
        result.Measurement = this;
        return true;
    }
}
