using ColorVision.Common.MVVM;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Algorithm.Local;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.POI;
using ColorVision.UI;
using FlowEngineLib;
using log4net;
using MQTTMessageLib.FileServer;
using Newtonsoft.Json.Linq;
using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.Engine.Templates.Jsons.KB
{
    public class AlgorithmKBConfig : ViewModelBase, IConfig
    {
        public static AlgorithmKBConfig Instance =>ConfigService.Instance.GetRequiredService<AlgorithmKBConfig>();
    }

    public class KBDisplayAlgorithmConfig : SingleTemplateDisplayAlgorithmConfig
    {
        [CommandDisplay("编辑键盘点位")]
        public ICommand EditFirstTemplateCommand { get; }

        public KBDisplayAlgorithmConfig()
            : base(new DisplayAlgorithmTemplateSelection(
                "键盘检测模板",
                new TemplateKB(),
                "请先选择键盘检测模板"))
        {
            EditFirstTemplateCommand = new RelayCommand(_ => OpenFirstTemplate());
        }

        private void OpenFirstTemplate()
        {
            if (Template.TryGetValue(out TemplateJsonKBParam param))
            {
                new EditPoiParam1(param)
                {
                    Owner = Application.Current.GetActiveWindow(),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                }.Show();
            }
        }
    }

    // Keep the resource key stable so saved algorithm selections still resolve.
    [DisplayAlgorithm(98, "键盘检测1", "数据提取算法")]
    public class AlgorithmKB : JsonDisplayAlgorithmBase<KBDisplayAlgorithmConfig>
    {

        public DeviceAlgorithm Device { get; set; }
        public MQTTAlgorithm DService { get => Device.DService; }

        public AlgorithmKB(DeviceAlgorithm deviceAlgorithm)
            : base(new KBDisplayAlgorithmConfig())
        {
            Device = deviceAlgorithm;
        }

        public override MsgRecord SendCommand(TemplateJsonParam param, string deviceCode, string deviceType, string fileName, FileExtType fileExtType)
        {
            var device = Device;
            var service = device.DService;
            var target = device.CaptureConfigurationTarget();
            var endpoint = device.ResultDatabaseEndpoint;
            var requested = new CVTemplateParam { ID = param.Id, Name = param.Name };
            var request = new MsgSend
            {
                EventName = "KB", SerialNumber = string.Empty, MsgID = Guid.NewGuid().ToString("N"), DeviceCode = device.Code,
                Params = new { ImgFileName = fileName, FileType = fileExtType, DeviceCode = deviceCode, DeviceType = deviceType, TemplateParam = requested }
            };
            var record = new MsgRecord(completeWithoutDispatcher: true)
            {
                MsgID = request.MsgID, MsgSend = request, SendTime = DateTime.Now, MsgRecordState = MsgRecordState.Sended
            };
            _ = Task.Run(CalculateFile);
            return record;

            bool IsCurrent() => !device.IsDisposed && device.DService == service && target.IsCurrentResource(device)
                && device.ResultDatabaseEndpoint == endpoint && endpoint?.IsCurrent == true;

            void EnsureCurrent()
            {
                if (!IsCurrent())
                    throw new InvalidOperationException("KB 算法设备或结果数据库已失效，请重新选择设备并检查数据库连接。");
                if (service.DeviceStatus == DeviceStatusType.Unauthorized)
                    throw new InvalidOperationException(device.LicenseFailureText);
            }

            void CalculateFile()
            {
                var reply = new MsgReturn
                {
                    EventName = request.EventName, SerialNumber = request.SerialNumber, MsgID = request.MsgID, DeviceCode = request.DeviceCode
                };
                try
                {
                    EnsureCurrent();
                    using var frame = LocalFrameFileService.Load(fileName);
                    if (!KeyboardCalculation.Supports(frame))
                        throw new InvalidDataException("KB 需要 8 位或 16 位的单通道或三通道原始图像，请选择 CVRAW 或对应的图片文件。");
                    var template = KeyboardTemplate.Match(requested, endpoint, frame.Metadata)
                        ?? throw new InvalidDataException("请检查所选键盘模板是否已保存，且所有按键矩形均在图像范围内。");
                    var library = KeyboardAlgorithmLibrary.Open();
                    using var calculation = new KeyboardCalculation(frame, template, library, CancellationToken.None);
                    calculation.Execute();
                    EnsureCurrent();
                    var master = calculation.Persist(endpoint!, request.DeviceCode, frame.Metadata.SourceFilePath, null, reply.ZIndex);
                    reply.Code = master.ResultCode ?? -1;
                    reply.Message = calculation.Failure?.Message ?? "KB 本地计算完成。";
                    reply.Data = JObject.FromObject(new
                    {
                        MasterId = master.Id, MasterResultType = (int)master.ImgFileType, Backend = "Local",
                        TemplateName = template.Name, ImgFileName = master.ImgFile, ResultFileName = master.ResultImagFile,
                        ResultRawFile = calculation.RawFile, master.TotalTime, LibraryVersion = library.Version
                    });
                    // A committed result still belongs to the original database if the operator switched devices during the save.
                    if (IsCurrent())
                        ResultMessageBus.Default.PublishPersisted(ResultRoutes.Algorithm, ResultKinds.Algorithm, request.DeviceCode,
                            request.EventName, request.SerialNumber, string.Empty, reply.ZIndex, master.Id, (int)master.ImgFileType,
                            databaseEndpoint: endpoint, sourceDevice: device);
                }
                catch (Exception error)
                {
                    LogManager.GetLogger(typeof(AlgorithmKB)).Error("KB 本地计算失败。", error);
                    reply.Code = -1;
                    reply.Message = error.Message;
                }
                record.CompleteWithResponse(reply);
            }
        }

    }
}
