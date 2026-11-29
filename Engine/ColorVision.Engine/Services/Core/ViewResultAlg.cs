#pragma warning disable CS8601,CS8629
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Engine.Media;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.Solution.Editor.AvalonEditor;
using ColorVision.Themes.Controls;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services
{



    public class ViewResultAlg : ViewModelBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewResultAlg));
        private static readonly RelayCommand<string> SelectResultFileCommand = new(PlatformHelper.OpenFolderAndSelectFile, File.Exists);
        private static readonly RelayCommand<string> OpenResultFileCommand = new(path =>
        {
            var editor = new AvalonEditWindow(path) { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
            editor.ShowDialog();
        }, File.Exists);

        public ObservableCollection<IViewResult> ViewResults { get; set; }

        private ContextMenu? _contextMenu;
        private RelayCommand? _exportCVCIECommand, _copyToCommand, _openContainingFolderCommand, _exportToPoiCommand;
        private RelayCommand? _openInNewWindowCommand;
        public ContextMenu ContextMenu { get => _contextMenu ??= CreateContextMenu(); set => _contextMenu = value; }
        public RelayCommand OpenInNewWindowCommand => _openInNewWindowCommand ??= new RelayCommand(
            async _ => await ImageViewWindow.OpenFileAsync(FindAvailableImagePath()), _ => FindAvailableImagePath() != null);
        public RelayCommand ExportCVCIECommand { get => _exportCVCIECommand ??= new RelayCommand(a => Export(), a => File.Exists(FilePath)); set => _exportCVCIECommand = value; }
        public RelayCommand CopyToCommand { get => _copyToCommand ??= new RelayCommand(a => CopyTo(), a => File.Exists(FilePath)); set => _copyToCommand = value; }
        public RelayCommand OpenContainingFolderCommand { get => _openContainingFolderCommand ??= new RelayCommand(a => OpenContainingFolder()); set => _openContainingFolderCommand = value; }
        public RelayCommand ExportToPoiCommand { get => _exportToPoiCommand ??= new RelayCommand(a => ExportToPoi(), a => ViewResults?.ToSpecificViewResults<PoiResultData>().Count != 0 || ViewResults?.ToSpecificViewResults<PoiPointResultModel>().Count != 0); set => _exportToPoiCommand = value; }

        private ContextMenu CreateContextMenu()
        {
            ContextMenu menu = new();
            menu.Items.Add(new MenuItem { Header = ImageViewWindow.OpenInNewWindowText, Command = OpenInNewWindowCommand });
            menu.Items.Add(new MenuItem { Header = Properties.Resources.Selected, Command = OpenContainingFolderCommand });
            menu.Items.Add(new MenuItem { Header = Properties.Resources.Export, Command = ExportCVCIECommand });
            menu.Items.Add(new MenuItem { Header = Properties.Resources.CreateToPOI, Command = ExportToPoiCommand });
            menu.Closed += static (sender, _) => ((ContextMenu)sender).ClearValue(ContextMenu.PlacementTargetProperty);
            return menu;
        }

        internal void SetResultFileCommands(string? filePath, string selectHeader, string openHeader)
        {
            bool hasPath = !string.IsNullOrWhiteSpace(filePath);
            ContextMenu? menu = hasPath ? ContextMenu : _contextMenu;
            if (menu == null) return;

            SetCommand(SelectResultFileCommand, selectHeader);
            SetCommand(OpenResultFileCommand, openHeader);

            void SetCommand(RelayCommand<string> command, string header)
            {
                var item = menu.Items.OfType<MenuItem>().FirstOrDefault(entry => ReferenceEquals(entry.Command, command));
                if (!hasPath)
                {
                    if (item != null) menu.Items.Remove(item);
                    return;
                }
                if (item == null)
                {
                    menu.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = filePath });
                    return;
                }
                item.Header = header;
                item.CommandParameter = filePath;
            }
        }

        private string? FindAvailableImagePath()
        {
            if (ImageViewWindow.CanOpenFile(FilePath)) return FilePath;
            return ImageViewWindow.CanOpenFile(ResultImagFile) ? ResultImagFile : null;
        }

        public ViewResultAlg()
        {

        }
        public AlgResultMasterModel AlgResultMasterModel { get; set; }

        internal List<T> ReadPersistedDetails<T>(BaseTableDao<T> dao) where T : class, IEntity, new()
        {
            if (AlgResultMasterModel?.DatabaseEndpoint is not { } endpoint) return dao.GetAllByPid(Id);

            using var db = endpoint.CreateDbClient();
            return db.Queryable<T>().Where("pid = @pid", new { pid = Id }).ToList();
        }

        internal bool TryReadPersistedDetails<T>(BaseTableDao<T> dao, [NotNullWhen(true)] out List<T>? details) where T : class, IEntity, new()
        {
            if (AlgResultMasterModel?.DatabaseEndpoint == null) return dao.TryGetAllByPid(Id, out details);
            try
            {
                details = ReadPersistedDetails(dao);
                return true;
            }
            catch (Exception error)
            {
                log.Warn($"算法结果明细读取失败：resultId={Id}", error);
                details = null;
                return false;
            }
        }

        public ViewResultAlg(AlgResultMasterModel item) : this(item, ReadBatchCode(item))
        {
        }

        private static string? ReadBatchCode(AlgResultMasterModel item)
        {
            if (item.BatchId is not > 0) return null;
            if (item.DatabaseEndpoint is not { } endpoint) return BatchResultMasterDao.Instance.GetById(item.BatchId)?.Code;

            try
            {
                using var db = endpoint.CreateDbClient();
                return db.Queryable<MeasureBatchModel>().Where(batch => batch.Id == item.BatchId).Select(batch => batch.Code).First();
            }
            catch (Exception error)
            {
                log.Warn($"算法结果批次编号读取失败：batchId={item.BatchId}", error);
                return null;
            }
        }

        /// <summary>Uses the supplied batch code, including null, without querying batch metadata.</summary>
        public ViewResultAlg(AlgResultMasterModel item, string? batchCode)
        {
            AlgResultMasterModel = item;
            Id = item.Id;
            Batch = batchCode;
            FilePath = item.ImgFile;
            POITemplateName = item.TName;
            CreateTime = item.CreateDate;
            ResultType = item.ImgFileType;
            ResultCode = item.ResultCode;
            TotalTime = item.TotalTime;
            ResultDesc = item.Result;
            ResultImagFile = item.ResultImagFile;
            Version = item.version;

            Task.Run(() =>
            {
                bool exists = !string.IsNullOrEmpty(FilePath) && File.Exists(FilePath);
                if (!exists)
                {
                    //var parts = FilePath.Split([';'], StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToArray();
                    //if (parts.Length >= 2)
                    //{
                    //    exists = true;
                    //}
                }

                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    IsFileExists = exists;
                });
            });

        }





        public bool IsFileExists { get => _IsFileExists; set { if (_IsFileExists == value) return; _IsFileExists = value; OnPropertyChanged(); } }
        private bool _IsFileExists = true;

        public string? Version { get; set; }
        public void OpenContainingFolder()
        {
            PlatformHelper.OpenFolderAndSelectFile(FilePath);
        }


        public void ExportToPoi()
        {
            var list = ViewResults?.ToSpecificViewResults<PoiResultData>();
            if (list == null) return;
            if (list.Count ==0 )
            {
                var list1 = ViewResults?.ToSpecificViewResults<PoiPointResultModel>();
                if (list1 == null)
                    return;

                int old1 = TemplatePoi.Params.Count;
                TemplatePoi templatePoi1 = new TemplatePoi();
                templatePoi1.ImportTemp = new PoiParam() { Name = templatePoi1.NewCreateFileName("poi") };
                templatePoi1.ImportTemp.Height = 400;
                templatePoi1.ImportTemp.Width = 300;
                templatePoi1.ImportTemp.PoiConfig.BackgroundFilePath = FilePath;
                foreach (var item in list1)
                {
                    PoiPoint poiPoint = new PoiPoint()
                    {
                        Name = item.PoiName,
                        PixX = (double)item.PoiX,
                        PixY = (double)item.PoiY,
                        PixHeight = (double)item.PoiHeight,
                        PixWidth = (double)item.PoiWidth,
                        PointType = item.PoiType.ToPoiShape(),
                        Id = -1
                    };
                    templatePoi1.ImportTemp.PoiPoints.Add(poiPoint);
                }


                templatePoi1.OpenCreate();
                int next1 = TemplatePoi.Params.Count;
                if (next1 == old1 + 1)
                {
                    new EditPoiParam(TemplatePoi.Params[next1 - 1].Value).ShowDialog();
                }
                return;
            }


            int old = TemplatePoi.Params.Count;
            TemplatePoi templatePoi = new TemplatePoi();
            templatePoi.ImportTemp = new PoiParam() {  Name = templatePoi.NewCreateFileName("poi")};
            templatePoi.ImportTemp.Height = 400;
            templatePoi.ImportTemp.Width = 300;
            templatePoi.ImportTemp.PoiConfig.BackgroundFilePath = FilePath;
            foreach (var item in list)
            {
                PoiPoint poiPoint = new PoiPoint() {
                    Name = item.Name, 
                    PixX = item.Point.PixelX, 
                    PixY = item.Point.PixelY,
                    PixHeight = item.Point.Height,
                    PixWidth = item.Point.Width,    
                    PointType = item.Point.PointType,
                    Id =-1
                };
                templatePoi.ImportTemp.PoiPoints.Add(poiPoint);
            }


            templatePoi.OpenCreate();
            int next = TemplatePoi.Params.Count;
            if (next ==old + 1)
            {
                new EditPoiParam(TemplatePoi.Params[next-1].Value).ShowDialog();
            }

        }

        public void CopyTo()
        {
            if (File.Exists(FilePath))
            {
                if (CVFileUtil.IsCIEFile(FilePath))
                {
                    int index = CVFileUtil.ReadCIEFileHeader(FilePath, out var meta);
                    if (index > 0)
                    {
                        if (meta.SrcFileName != null && !File.Exists(meta.SrcFileName))
                        {
                            meta.SrcFileName = Path.Combine(Path.GetDirectoryName(FilePath) ?? string.Empty, meta.SrcFileName);

                        }
                        else
                        {
                            meta.SrcFileName = string.Empty;
                        }
                    }

                    System.Windows.Forms.FolderBrowserDialog dialog = new();
                    dialog.UseDescriptionForTitle = true;
                    dialog.Description = ColorVision.Engine.Properties.Resources.SelectSaveLocation;
                    if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    {
                        if (string.IsNullOrEmpty(dialog.SelectedPath))
                        {
                            MessageBox.Show(ColorVision.Engine.Properties.Resources.FolderPathCannotBeEmpty, ColorVision.Engine.Properties.Resources.Hint);
                            return;
                        }
                        string savePath = dialog.SelectedPath;
                        // Copy the file to the new location
                        string newFilePath = Path.Combine(savePath, Path.GetFileName(FilePath));
                        File.Copy(FilePath, newFilePath, true);

                        // If SrcFileName exists, copy it to the new location as well
                        if (File.Exists(meta.SrcFileName))
                        {
                            string newSrcFilePath = Path.Combine(savePath, Path.GetFileName(meta.SrcFileName));
                            File.Copy(meta.SrcFileName, newSrcFilePath, true);
                        }
                    }

                }
                else
                {
                    MessageBox1.Show(WindowHelpers.GetActiveWindow(), ColorVision.Engine.Properties.Resources.CurrentlySupportsCvRawImages, "ColorVision");
                }
            }
            else
            {
                MessageBox1.Show(WindowHelpers.GetActiveWindow(),ColorVision.Engine.Properties.Resources.OriginalFileNotFound, "ColorVision");
            }
        }


        public void Export()
        {

            if (FilePath != null)
            {
                if (!CVFileUtil.IsCIEFile(FilePath))
                {
                    MessageBox.Show(WindowHelpers.GetActiveWindow(), ColorVision.Engine.Properties.Resources.ExportSupportsCieFilesOnly, "ColorVision");
                    return;
                }
                ExportCVCIE exportCVCIE = new ExportCVCIE(FilePath);
                exportCVCIE.Owner = Application.Current.GetActiveWindow();
                exportCVCIE.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                exportCVCIE.ShowDialog();
            }

        }




        [DisplayName("SerialNumber1")]
        public int Id { get => _Id; set { _Id = value; OnPropertyChanged(); } }
        private int _Id;
        [DisplayName("BatchNumber")]
        public string? Batch { get { return _Batch; } set { _Batch = value; OnPropertyChanged(); } }
        private string? _Batch;
        [DisplayName("File")]
        public string? FilePath { get { return _FilePath; } set { _FilePath = value; OnPropertyChanged(); } }
        private string? _FilePath;
        [DisplayName("Template")]
        public string POITemplateName { get { return _POITemplateName; } set { _POITemplateName = value; OnPropertyChanged(); } }
        private string _POITemplateName;
        [DisplayName("CreateTime")]
        public DateTime? CreateTime { get { return _CreateTime; } set { _CreateTime = value; OnPropertyChanged(); } }
        private DateTime? _CreateTime;

        [DisplayName("ResultType")]
        public ViewResultAlgType ResultType {get=> _ResultType; set { _ResultType = value; OnPropertyChanged(); } }
        private ViewResultAlgType _ResultType;

        [DisplayName("ResultDesc")]
        public string ResultDesc { get { return _ResultDesc; } set { _ResultDesc = value; OnPropertyChanged(); } }
        private string _ResultDesc;
        [DisplayName("img_result")]
        public string ResultImagFile { get; set; }
        [DisplayName("Duration")]
        public long TotalTime { get => _TotalTime; set { _TotalTime = value; OnPropertyChanged(); } }
        private long _TotalTime;

        public int? ResultCode { get { return _ResultCode; } set { _ResultCode = value; OnPropertyChanged(); } }
        private int? _ResultCode;


    }
}
