using ColorVision.UI;
using ColorVision.UI.Sorts;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using ColorVision.Engine.Utilities;
using ColorVision.Engine.Properties;

namespace ColorVision.Engine.Services.Devices.Algorithm.Views
{
    [LocalizedDisplayName(nameof(Resources.AlgorithmViewConfig))]
    public class ViewAlgorithmConfig : ViewConfigBase, IConfig
    {
        public static ViewAlgorithmConfig Instance => ConfigService.Instance.GetRequiredService<ViewAlgorithmConfig>();

        [Browsable(false)]
        public ObservableCollection<GridViewColumnVisibility> GridViewColumnVisibilitys { get; set; } = [];

        [Browsable(false)]
        public bool IsShowListView { get; set => SetProperty(ref field, value); } = true;

        [Browsable(false)]
        public double Height { get; set => SetProperty(ref field, value); } = 200;

        [Browsable(false)]
        public bool IsShowSideListView { get; set => SetProperty(ref field, value); }

        [LocalizedDisplayName(nameof(Resources.DataColumSavePath)), PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
        public string SaveSideDataDirPath { get; set => SetProperty(ref field, value); } = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        [LocalizedDisplayName(nameof(Resources.AutoSaveDataColum))]
        public bool AutoSaveSideData { get; set => SetProperty(ref field, value); }
    }
}
