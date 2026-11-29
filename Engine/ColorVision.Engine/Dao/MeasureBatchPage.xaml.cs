#pragma warning disable CA1863
using ColorVision.Database;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Algorithm.Views;
using ColorVision.Engine.Services.Results;
using ColorVision.ImageEditor;
using ColorVision.UI;
using ColorVision.UI.Sorts;
using log4net;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine
{
    /// <summary>
    /// MeasureBatchPage.xaml 的交互逻辑
    /// </summary>
    public partial class MeasureBatchPage : Page, IDisposable
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(MeasureBatchPage));
        private const int PerItemNotificationLimit = 32;

        public Frame Frame { get; set; }
        public MeasureBatchModel MeasureBatchModel { get; set; }
        private CopilotDynamicContextSession? _copilotContextSession;
        private CopilotLoadedBatchResultsReader.Registration? _copilotLoadedResultsRegistration;
        private Window? _copilotHostWindow;
        private Window? _hostWindow;
        private bool _isDisposed;
        private bool _hasLoadedDetails;
        internal bool IsLoadedBatchResultSourceDisposed => _isDisposed;
        private string _lastSelectedResultKind = string.Empty;
        private readonly ObservableCollection<GridViewColumnVisibility> _algorithmDetailColumnVisibilitys = new();
        private readonly ResultImagePlaceholderCache _resultImagePlaceholderCache = new();
        private readonly AlgorithmResultPresenter _algorithmResultPresenter = new(clearImageOnSelection: true);
        private readonly ViewResultContext _algorithmResultContext;

        public MeasureBatchPage(Frame frame, MeasureBatchModel measureBatchModel)
        {
            Frame = frame;
            MeasureBatchModel = measureBatchModel;
            InitializeComponent();
            _algorithmResultContext = new ViewResultContext
            {
                ImageView = algorithmImagePreview,
                ListView = algorithmDetailListView,
                LeftGridViewColumnVisibilitys = _algorithmDetailColumnVisibilitys,
                SideTextBox = algorithmDetailTextBox
            };
            CommandBindings.Add(new CommandBinding(AlgorithmResultDataSaver.SaveCommand, SaveSideDataCommand_Executed, SaveSideDataCommand_CanExecute));
            Loaded += Page_Loaded;
        }

        public ObservableCollection<ViewResultImage> ViewResultImages { get; set; } = new BatchResultRows<ViewResultImage>();
        public ObservableCollection<ViewResultAlg> ViewResultAlgs { get; set; } = new BatchResultRows<ViewResultAlg>();


        private void Page_Initialized(object sender, EventArgs e)
        {
            
            Title = string.Format(Properties.Resources.Flow_MeasureBatch_BatchResultTitle, MeasureBatchModel.Code);

            listView1.ItemsSource = ViewResultImages;
            listView2.ItemsSource = ViewResultAlgs;

        }
        private void Page_LifetimeLoaded(object sender, RoutedEventArgs e)
        {
            if (_isDisposed)
                return;

            var window = Window.GetWindow(this);
            if (ReferenceEquals(_hostWindow, window))
                return;

            if (_hostWindow != null)
                _hostWindow.Closed -= HostWindow_Closed;
            _hostWindow = window;
            if (_hostWindow != null)
                _hostWindow.Closed += HostWindow_Closed;
        }

        private void HostWindow_Closed(object? sender, EventArgs e) => Dispose();

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isDisposed)
                return;

            _hasLoadedDetails = false;
            ViewResultImages.Clear();
            ViewResultAlgs.Clear();
            _hasLoadedDetails = LoadPersistedResults(MeasureBatchModel);

            if (ViewResultImages.Count > 0)
                listView1.SelectedIndex = 0;
            if (ViewResultAlgs.Count > 0)
                listView2.SelectedIndex = 0;

            ResultTabs.SelectedIndex = ViewResultImages.Count > 0 || ViewResultAlgs.Count == 0 ? 0 : 1;
            _lastSelectedResultKind = ResultTabs.SelectedIndex == 0 ? "image" : "algorithm";
            EnsureCopilotContextRegistered();
            PublishCopilotContext();
        }

        private bool LoadPersistedResults(MeasureBatchModel batch)
        {
            MySqlConnectedEndpoint? endpoint = batch.DatabaseEndpoint;
            if (endpoint == null)
            {
                endpoint = MySqlControl.GetInstance().ConnectedEndpoint;
                if (endpoint?.IsCurrent != true) return false;
                batch.DatabaseEndpoint = endpoint;
            }

            List<MeasureResultImgModel>? images;
            List<AlgResultMasterModel>? algorithms;
            int batchId = batch.Id;
            try
            {
                using var db = endpoint.CreateDbClient();
                images = ReadBatchRows<MeasureResultImgModel>(db, batchId);
                algorithms = ReadBatchRows<AlgResultMasterModel>(db, batchId);
            }
            catch (Exception error)
            {
                Log.Warn($"批次结果读取失败：batchId={batchId}", error);
                return false;
            }

            if (images != null)
                AppendResults(ViewResultImages, images, static item => new ViewResultImage(item));
            if (algorithms != null)
            {
                AppendResults(ViewResultAlgs, algorithms, item =>
                {
                    item.DatabaseEndpoint = endpoint;
                    return new ViewResultAlg(item, batch.Code);
                });
            }
            return images != null && algorithms != null;
        }

        private static void AppendResults<TModel, TView>(ObservableCollection<TView> destination,
            IReadOnlyList<TModel> rows, Func<TModel, TView> createView)
        {
            if (rows.Count > PerItemNotificationLimit && destination is BatchResultRows<TView> batchRows)
            {
                batchRows.AddRange(rows.Select(createView));
                return;
            }

            foreach (TModel row in rows)
                destination.Add(createView(row));
        }

        private sealed class BatchResultRows<T> : ObservableCollection<T>
        {
            internal void AddRange(IEnumerable<T> rows)
            {
                CheckReentrancy();
                int initialCount = Count;
                try
                {
                    foreach (T row in rows)
                        Items.Add(row);
                }
                finally
                {
                    if (Count != initialCount)
                    {
                        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                    }
                }
            }
        }

        private static List<T>? ReadBatchRows<T>(SqlSugarClient db, int batchId) where T : class, IEntity, new()
        {
            try
            {
                return db.Queryable<T>().Where("batch_id = @batchId", new { batchId }).ToList();
            }
            catch (Exception error)
            {
                Log.Warn($"批次结果读取失败：batchId={batchId}, table={typeof(T).Name}", error);
                return null;
            }
        }

        private void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_isDisposed)
                return;

            _hasLoadedDetails = false;
            imagePreview.Clear();
            _algorithmResultPresenter.Clear(_algorithmResultContext);
            ViewResultImages.Clear();
            ViewResultAlgs.Clear();
            ReleaseCopilotContext();
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            _hasLoadedDetails = false;
            Loaded -= Page_LifetimeLoaded;
            Loaded -= Page_Loaded;
            Unloaded -= Page_Unloaded;
            // Navigation unloads pages that the Frame may still retain for back/forward.
            // Keep the host-close subscription until then so every visited page is disposed.
            if (_hostWindow != null)
            {
                _hostWindow.Closed -= HostWindow_Closed;
                _hostWindow = null;
            }
            ReleaseCopilotContext();
            listView1.SelectionChanged -= listView1_SelectionChanged;
            listView2.SelectionChanged -= listView1_SelectionChanged;
            ResultTabs.SelectionChanged -= ResultTabs_SelectionChanged;
            listView1.ItemsSource = null;
            listView2.ItemsSource = null;
            ViewResultImages.Clear();
            ViewResultAlgs.Clear();
            _algorithmResultPresenter.Clear(_algorithmResultContext);
            imagePreview.Dispose();
            algorithmImagePreview.Dispose();
            AlgorithmView?.Dispose();
            AlgorithmView = null;
            CommandBindings.Clear();
            GC.SuppressFinalize(this);
        }

        private void listView1_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListView listView && listView.SelectedIndex > -1)
            {
                ViewResultImages[listView.SelectedIndex].Open();
            }
        }

        private void MenuItem_Delete_Click(object sender, RoutedEventArgs e)
        {

        }

        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {

        }

        private void listView1_PreviewKeyDown(object sender, KeyEventArgs e)
        {

        }

        private async void listView1_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isDisposed || !ReferenceEquals(e.Source, sender))
                return;

            Task presentation = Task.CompletedTask;
            if (ReferenceEquals(sender, listView1))
            {
                if (listView1.SelectedItem != null) _lastSelectedResultKind = "image";
                ShowSelectedImageResult();
            }
            else if (ReferenceEquals(sender, listView2) && _algorithmResultContext != null)
            {
                var result = listView2.SelectedItem as ViewResultAlg;
                if (result != null) _lastSelectedResultKind = "algorithm";
                presentation = _algorithmResultPresenter.ShowAsync(_algorithmResultContext, result, PrepareAlgorithmResultImageSurface);
            }
            _copilotContextSession?.Activate();
            PublishCopilotContext();
            await presentation;
        }

        private void ResultTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.Source, ResultTabs))
                return;

            _lastSelectedResultKind = ResultTabs.SelectedIndex == 0 ? "image" : "algorithm";
            _copilotContextSession?.Activate();
            PublishCopilotContext();
        }

        private void ShowSelectedImageResult()
        {
            imagePreview.Clear();
            if (listView1.SelectedItem is not ViewResultImage result)
                return;

            string? filePath = File.Exists(result.FileUrl)
                ? result.FileUrl
                : File.Exists(result.FilePath) ? result.FilePath : null;
            if (filePath != null)
                imagePreview.OpenImage(filePath);
        }

        private void PrepareAlgorithmResultImageSurface(ViewResultAlg result)
        {
            algorithmImagePreview.ImageShow.Clear();
            if (File.Exists(result.FilePath))
                return;

            if (!AlgorithmResultImageDimensions.TryRecoverFromMeasureResults(result, out int width, out int height))
                return;

            var placeholder = _resultImagePlaceholderCache.GetOrCreate(width, height);
            algorithmImagePreview.Config.SetImageMetadata(ImageViewPropertyKeys.Cols, width, nameof(MeasureBatchPage), "历史算法结果坐标空间宽度");
            algorithmImagePreview.Config.SetImageMetadata(ImageViewPropertyKeys.Rows, height, nameof(MeasureBatchPage), "历史算法结果坐标空间高度");
            algorithmImagePreview.Config.SetImageMetadata(ImageViewPropertyKeys.ImageWidth, width, nameof(MeasureBatchPage), "历史算法结果图像像素宽度");
            algorithmImagePreview.Config.SetImageMetadata(ImageViewPropertyKeys.ImageHeight, height, nameof(MeasureBatchPage), "历史算法结果图像像素高度");
            algorithmImagePreview.SetImageSource(placeholder, enableEditorImageServices: false, configureDefaultLayerController: false);
            algorithmImagePreview.UpdateZoomAndScale();
        }

        private void SaveSideDataCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = e.Parameter is ViewResultAlg result && AlgorithmResultDataSaver.CanSave(result);
            e.Handled = true;
        }

        private void SaveSideDataCommand_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is ViewResultAlg result)
                AlgorithmResultDataSaver.PromptAndSave(_algorithmResultContext, new[] { result });
            e.Handled = true;
        }

        private void AlgorithmResult_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (sender is ListViewItem { DataContext: ViewResultAlg result })
                AlgorithmResultDataSaver.EnsureContextMenu(result);
        }

        private void GridViewColumnSort(object sender, RoutedEventArgs e)
        {

        }

        AlgorithmView? AlgorithmView;
        private void listView2_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListView listView && listView.SelectedIndex > -1)
            {
                if (AlgorithmView == null)
                {
                    AlgorithmView = new AlgorithmView();
                    Window window = new Window() { Content = AlgorithmView ,Owner =Application.Current.GetActiveWindow() };
                    ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(window);
                    window.Closed += (s, args) =>
                    {
                        AlgorithmView?.Dispose();
                        AlgorithmView = null;
                    };
                    window.Show();
                }

                AlgorithmView.ViewResults.Clear();
                AlgorithmView.ViewResults.Add(ViewResultAlgs[listView.SelectedIndex]);
                AlgorithmView.RefreshResultListView();
            }
        }

        private void EnsureCopilotContextRegistered()
        {
            if (_copilotContextSession != null)
            {
                EnsureLoadedResultsRegistration();
                return;
            }

            try
            {
                _copilotContextSession = CopilotMeasurementResultContextHub.Shared.Register(
                    CaptureCopilotMeasurementResultSnapshotAsync,
                    typeof(MeasureBatchPage).Assembly.GetName().Version?.ToString());
                _copilotHostWindow = Window.GetWindow(this);
                if (_copilotHostWindow != null)
                {
                    _copilotHostWindow.Activated += CopilotHostWindow_Activated;
                    _copilotHostWindow.Closed += CopilotHostWindow_Closed;
                }
                _copilotContextSession.Activate();
                EnsureLoadedResultsRegistration();
            }
            catch (Exception ex)
            {
                Log.Warn("注册检测结果 Copilot 上下文失败，结果页面将继续运行", ex);
            }
        }

        private void CopilotHostWindow_Activated(object? sender, EventArgs e)
        {
            _copilotContextSession?.Activate();
            PublishCopilotContext();
        }

        private void CopilotHostWindow_Closed(object? sender, EventArgs e)
        {
            ReleaseCopilotContext();
        }

        private void ReleaseCopilotContext()
        {
            _copilotLoadedResultsRegistration?.Dispose();
            _copilotLoadedResultsRegistration = null;
            if (_copilotHostWindow != null)
            {
                _copilotHostWindow.Activated -= CopilotHostWindow_Activated;
                _copilotHostWindow.Closed -= CopilotHostWindow_Closed;
                _copilotHostWindow = null;
            }

            var wasCurrent = _copilotContextSession?.IsCurrent == true;
            _copilotContextSession?.Dispose();
            _copilotContextSession = null;
            if (wasCurrent)
                CopilotLiveContextRegistry.Clear(CopilotMeasurementResultAgentExtension.SourceId);
        }

        private void EnsureLoadedResultsRegistration()
        {
            if (_isDisposed || _copilotLoadedResultsRegistration?.IsCurrent == true) return;
            _copilotLoadedResultsRegistration?.Dispose();
            _copilotLoadedResultsRegistration = CopilotLoadedBatchResultsReader.Register(this);
        }

        private async Task<CopilotMeasurementResultContextSnapshot?> CaptureCopilotMeasurementResultSnapshotAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Dispatcher.CheckAccess())
            {
                return await Dispatcher.InvokeAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return CaptureCopilotMeasurementResultSnapshot();
                });
            }

            return CaptureCopilotMeasurementResultSnapshot();
        }

        private CopilotMeasurementResultContextSnapshot CaptureCopilotMeasurementResultSnapshot()
        {
            var loadedBatchScope = _copilotLoadedResultsRegistration?.ScopeReference;
            var selectedImage = _lastSelectedResultKind == "image" ? listView1.SelectedItem as ViewResultImage : null;
            var selectedAlgorithm = _lastSelectedResultKind == "algorithm" ? listView2.SelectedItem as ViewResultAlg : null;
            selectedImage ??= selectedAlgorithm == null ? listView1.SelectedItem as ViewResultImage : null;
            selectedAlgorithm ??= selectedImage == null ? listView2.SelectedItem as ViewResultAlg : null;
            var templateName = MeasureBatchModel.TId is int templateId
                ? Templates.Flow.TemplateFlow.Params.FirstOrDefault(item => item.Id == templateId)?.Key ?? string.Empty
                : string.Empty;

            return new CopilotMeasurementResultContextSnapshot
            {
                SourceId = CopilotMeasurementResultAgentExtension.SourceId,
                LoadedBatchSourceInstanceId = loadedBatchScope?.RegistryInstanceId ?? string.Empty,
                LoadedBatchSourceRef = loadedBatchScope?.SourceRef ?? string.Empty,
                Surface = "Measurement batch details",
                LoadedBatchCount = 1,
                LastQuerySucceeded = _hasLoadedDetails,
                BatchId = MeasureBatchModel.Id,
                TemplateId = MeasureBatchModel.TId,
                TemplateName = templateName,
                BatchStatus = MeasureBatchModel.FlowStatus.ToString(),
                CreatedAt = MeasureBatchModel.CreateDate?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                TotalTimeMilliseconds = MeasureBatchModel.TotalTime,
                ArchiveStatus = MeasureBatchModel.ArchiveStatus.ToString(),
                HasResultMessage = !string.IsNullOrWhiteSpace(MeasureBatchModel.Result),
                HasLoadedDetails = _hasLoadedDetails,
                ImageResultCount = ViewResultImages.Count,
                FailedImageResultCount = ViewResultImages.Count(result => result.ResultCode != 0),
                AlgorithmResultCount = ViewResultAlgs.Count,
                FailedAlgorithmResultCount = ViewResultAlgs.Count(result => result.ResultCode.HasValue && result.ResultCode.Value != 0),
                UnknownAlgorithmResultCount = ViewResultAlgs.Count(result => !result.ResultCode.HasValue),
                SelectedResultKind = selectedImage != null ? "Image measurement" : selectedAlgorithm != null ? "Algorithm result" : string.Empty,
                SelectedResultId = selectedImage?.Id ?? selectedAlgorithm?.Id,
                SelectedResultType = selectedImage?.FileType.ToString() ?? selectedAlgorithm?.ResultType.ToString() ?? string.Empty,
                SelectedResultTemplateName = selectedAlgorithm?.POITemplateName ?? string.Empty,
                SelectedResultCode = selectedImage?.ResultCode.ToString(CultureInfo.InvariantCulture)
                    ?? selectedAlgorithm?.ResultCode?.ToString(CultureInfo.InvariantCulture)
                    ?? string.Empty,
                SelectedResultDuration = selectedImage?.TotalTime
                    ?? (selectedAlgorithm != null ? $"{selectedAlgorithm.TotalTime.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty),
                SelectedResultCreatedAt = selectedImage?.CreateTime?.ToString("O", CultureInfo.InvariantCulture)
                    ?? selectedAlgorithm?.CreateTime?.ToString("O", CultureInfo.InvariantCulture)
                    ?? string.Empty,
                SelectedResultFileAvailable = selectedImage?.IsFileExists ?? selectedAlgorithm?.IsFileExists,
            };
        }

        private void PublishCopilotContext()
        {
            if (_copilotContextSession?.IsCurrent != true || _copilotHostWindow?.IsActive != true)
                return;

            var snapshot = CaptureCopilotMeasurementResultSnapshot();
            var item = CopilotBusinessContextBuilder.BuildMeasurementResultContextItem(snapshot);
            CopilotBusinessContextCoordinator.Publish(CopilotBusinessContextBundle.FromItem(
                CopilotMeasurementResultAgentExtension.SourceId,
                item));
        }
    }
}
