using ColorVision.Common.MVVM;
using MQTTMessageLib.Sensor;
using System;

namespace ColorVision.Engine.Services.Devices.Sensor.Templates;

public partial class SensorCommand
{
    private EchoEdit? requestEchoEdit;
    private EchoEdit? responseEchoEdit;
    private RelayCommand? showEchoCommand;
    private RelayCommand? applyEchoCommand;

    public string RequestEcho
    {
        get => requestEchoEdit?.Text ?? FormatEcho(Request);
        set
        {
            if (value != RequestEcho)
                requestEchoEdit = new EchoEdit(value, requestEchoEdit?.Encoding ?? SensorCmdType);
        }
    }

    public string ResponseEcho
    {
        get => responseEchoEdit?.Text ?? FormatEcho(Response);
        set
        {
            if (value != ResponseEcho)
                responseEchoEdit = new EchoEdit(value, responseEchoEdit?.Encoding ?? SensorCmdType);
        }
    }

    public RelayCommand ShowEchoCommand => showEchoCommand ??= new RelayCommand(value =>
    {
        bool isRequest = Equals(value, nameof(Request));
        ResetEcho(isRequest);
        ConvertStatus = isRequest ? Properties.Resources.Sensor_RequestEchoed : Properties.Resources.Sensor_ResponseEchoed;
    });

    public RelayCommand ApplyEchoCommand => applyEchoCommand ??= new RelayCommand(value => TryApplyEcho(Equals(value, nameof(Request))));

    internal bool TryApplyEchoEdits() => TryApplyEcho(isRequest: true) && TryApplyEcho(isRequest: false);

    private bool TryApplyEcho(bool isRequest)
    {
        EchoEdit? edit = isRequest ? requestEchoEdit : responseEchoEdit;
        if (edit == null) return true;

        try
        {
            string hex = SensorCommandTextFormatter.EditableEchoToHex(edit.Text, edit.Encoding);
            string text = hex;
            if (SensorCmdType == SensorCmdType.Hex || TryDecodeEcho(hex, out text))
            {
                if (isRequest) Request = text;
                else Response = text;
            }
            else
            {
                // Both fields share one encoding. Preserve the other field's wire bytes when switching to Hex.
                string other = ExpandEchoEscapes(isRequest ? Response : Request);
                string otherHex = SensorCommandTextFormatter.ConvertEncoding(other, SensorCmdType, SensorCmdType.Hex);
                _isLoading = true;
                try
                {
                    Request = isRequest ? hex : otherHex;
                    Response = isRequest ? otherHex : hex;
                    SensorCmdType = SensorCmdType.Hex;
                }
                finally { _isLoading = false; }
                GenerateRequestString();
            }

            ResetEcho(isRequest);
            ConvertStatus = isRequest ? Properties.Resources.Sensor_ConvertedToRequest : Properties.Resources.Sensor_ConvertedToResponse;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            ConvertStatus = string.Format(Properties.Resources.Sensor_ConversionFailed, SensorCmdType);
            return false;
        }
    }

    private bool TryDecodeEcho(string hex, out string text)
    {
        try
        {
            text = SensorCommandTextFormatter.ConvertEncoding(hex, SensorCmdType.Hex, SensorCmdType);
            return !text.Contains(',') && ExpandEchoEscapes(text) == text;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            text = string.Empty;
            return false;
        }
    }

    private string FormatEcho(string text) => SensorCommandTextFormatter.ToEditableEcho(
        SensorCmdType == SensorCmdType.Hex ? text : ExpandEchoEscapes(text), SensorCmdType);

    private static string ExpandEchoEscapes(string text) => text.Replace("\\r", "\r").Replace("\\n", "\n").Replace("\\t", "\t");

    private void ResetEcho(bool isRequest)
    {
        if (isRequest) requestEchoEdit = null;
        else responseEchoEdit = null;
        OnPropertyChanged(isRequest ? nameof(RequestEcho) : nameof(ResponseEcho));
    }

    private sealed record EchoEdit(string Text, SensorCmdType Encoding);
}
