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
using System.IO;
using System.Linq;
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
        private Window? _hostWindow;
        private bool _isDisposed;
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

            ViewResultImages.Clear();
            ViewResultAlgs.Clear();
            LoadPersistedResults(MeasureBatchModel);

            if (ViewResultImages.Count > 0)
                listView1.SelectedIndex = 0;
            if (ViewResultAlgs.Count > 0)
                listView2.SelectedIndex = 0;

            ResultTabs.SelectedIndex = ViewResultImages.Count > 0 || ViewResultAlgs.Count == 0 ? 0 : 1;
        }

        private void LoadPersistedResults(MeasureBatchModel batch)
        {
            MySqlConnectedEndpoint? endpoint = batch.DatabaseEndpoint;
            if (endpoint == null)
            {
                endpoint = MySqlControl.GetInstance().ConnectedEndpoint;
                if (endpoint?.IsCurrent != true) return;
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
                return;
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

            imagePreview.Clear();
            _algorithmResultPresenter.Clear(_algorithmResultContext);
            ViewResultImages.Clear();
            ViewResultAlgs.Clear();
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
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
            listView1.SelectionChanged -= listView1_SelectionChanged;
            listView2.SelectionChanged -= listView1_SelectionChanged;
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

            if (ReferenceEquals(sender, listView1))
            {
                ShowSelectedImageResult();
            }
            else if (ReferenceEquals(sender, listView2) && _algorithmResultContext != null)
            {
                var result = listView2.SelectedItem as ViewResultAlg;
                await _algorithmResultPresenter.ShowAsync(_algorithmResultContext, result, PrepareAlgorithmResultImageSurface);
            }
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
    }
}
