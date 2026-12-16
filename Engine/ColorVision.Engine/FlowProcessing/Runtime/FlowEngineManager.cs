#pragma warning disable CS8602
using ColorVision.Common.MVVM;
using ColorVision.Engine.FlowProcessing.Integration;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.Services.Logging;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI.LogImp;
using FlowEngineLib;
using FlowEngineLib.Base;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.FlowProcessing;

/// <summary>Workspace validation or preparation rejected a run before graph execution.</summary>
public sealed class FlowStartRejectedException(string message) : InvalidOperationException(message);

public sealed class FlowEngineManager : ViewModelBase
{
    private static readonly object SyncRoot = new();
    private static FlowEngineManager? _instance;
    private MeasureBatchModel? _batch;
    private FlowParam? _selectedFlowParam;
    private double _batchProgress;

    public static FlowEngineManager? Current
    {
        get
        {
            lock (SyncRoot)
                return _instance;
        }
    }

    public static FlowEngineManager GetInstance()
    {
        lock (SyncRoot)
            return _instance ??= new FlowEngineManager();
    }

    public static FlowEngineConfig Config => FlowEngineConfig.Instance;

    public ObservableCollection<TemplateModel<FlowParam>> FlowParams { get; } = TemplateFlow.Params;
    public ContextMenu ContextMenu { get; }
    public RelayCommand EditTemplateFlowCommand { get; }
    public RelayCommand OpenCameraLogCommand { get; }
    public RelayCommand AskCopilotFlowCommand { get; }
    public ViewFlow View { get; }
    public FlowEngineControl FlowEngineControl { get; }
    public ServiceConfig ServiceConfig { get; }
    public ObservableCollection<CVBaseServerNode> CVBaseServerNodes { get; } = [];
    public WindowsServiceBase WindowsServiceX64 { get; }
    public WindowsServiceBase WindowsServiceDev { get; }
    public WindowsServiceBase WindowsServiceReg { get; }
    public FlowCopilotService Copilot { get; }
    public DisplayFlow DisplayFlow { get; }
    internal Func<TemplateFlow> CreateFlowTemplate { get; }

    public int TemplateFlowParamsIndex
    {
        get => Config.TemplateFlowParamsIndex;
        set
        {
            Config.TemplateFlowParamsIndex = value;
            OnPropertyChanged();
        }
    }

    public MeasureBatchModel? Batch
    {
        get => _batch;
        set
        {
            _batch = value;
            OnPropertyChanged();
            if (value != null)
                BatchRecord?.Invoke(this, value);
        }
    }

    public event EventHandler<MeasureBatchModel>? BatchRecord;

    public FlowParam? SelectedFlowParam
    {
        get => _selectedFlowParam;
        set
        {
            _selectedFlowParam = value;
            OnPropertyChanged();
        }
    }

    public double BatchProgress
    {
        get => _batchProgress;
        set
        {
            _batchProgress = value;
            OnPropertyChanged();
        }
    }

    public Version ServiceVersion =>
        Version.TryParse(ServiceConfig.RegistrationCenterServiceInfo.FileVersion, out Version? version)
            ? version
            : new Version();

    /// <summary>Returns the finalized run, or null for a busy workspace or cancellation before dispatch.</summary>
    /// <exception cref="FlowStartRejectedException">Validation or preparation failed. No dialog is opened.</exception>
    public Task<FlowRunFinalizedData?> RunFlowAsync(TemplateModel<FlowParam>? flowTemplate = null,
        TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default) =>
        View.RunFlowAsync(flowTemplate, executionTimeout, cancellationToken);

    public Task RefreshFlowAsync()
    {
        return View.RefreshRuntimeAsync();
    }

    internal FlowEngineManager(Func<TemplateFlow>? createFlowTemplate = null)
    {
        CreateFlowTemplate = createFlowTemplate ?? (() => new TemplateFlow());
        FlowEngineControl = new FlowEngineControl(false);
        View = new ViewFlow(this);
        Copilot = new FlowCopilotService(this);

        ServiceConfig = ServiceConfig.Instance;
        WindowsServiceX64 = new WindowsServiceBase(ServiceConfig.CVMainService_x64Info);
        WindowsServiceDev = new WindowsServiceBase(ServiceConfig.CVMainService_devInfo);
        WindowsServiceReg = new WindowsServiceBase(ServiceConfig.RegistrationCenterServiceInfo);

        EditTemplateFlowCommand = new RelayCommand(_ => EditSelectedFlowTemplate());
        AskCopilotFlowCommand = new RelayCommand(_ => Copilot.AskAboutCurrentFlow());
        OpenCameraLogCommand = new RelayCommand(_ => OpenCameraLog());

        ContextMenu = new ContextMenu();
        ContextMenu.Items.Add(new MenuItem { Header = Properties.Resources.Flow_AskAiAnalyzeCurrentFlow, Command = AskCopilotFlowCommand });
        // The picker can bind its saved index before the workspace loads the remembered ID.
        if (TemplateFlow.IsUnavailableLocalTemplate(Config.LastSelectFlow))
            Config.TemplateFlowParamsIndex = -1;
        DisplayFlow = new DisplayFlow(this);
    }

    private void OpenCameraLog()
    {
        string? baseDirectory = Path.GetDirectoryName(ServiceConfig.CVMainService_x64);
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return;

        string? latestLogPath = ServiceLogFileLocator.GetMostRecentLogFile(
            Path.Combine(baseDirectory, "log"),
            "CVMainWindowsService_x64_camera");
        if (!string.IsNullOrEmpty(latestLogPath))
            new WindowLogLocal(latestLogPath, Encoding.GetEncoding("GB2312")).Show();
    }

    private void EditSelectedFlowTemplate()
    {
        new FlowTemplateManagerWindow(CreateFlowTemplate(), TemplateFlowParamsIndex)
        {
            Owner = Application.Current.GetActiveWindow(),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        }.ShowDialog();
        _ = View.ReconcileTemplatesAsync();
    }
}
