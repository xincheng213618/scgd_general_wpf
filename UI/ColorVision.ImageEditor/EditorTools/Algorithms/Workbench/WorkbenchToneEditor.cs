using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Properties;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Keeps each slider and numeric box in sync without adding WPF metadata to the algorithm contract.</summary>
internal sealed class WorkbenchToneEditor(BasicAdjustmentParameters draft) : ViewModelBase
{
    [Display(Name = nameof(Resources.Algorithm_Exposure), ResourceType = typeof(Resources))]
    [Range(-5d, 5d), PropertyEditorType(typeof(SliderPropertiesEditor))]
    public double Exposure
    {
        get => draft.Exposure;
        set { if (draft.Exposure != value) { draft.Exposure = value; OnPropertyChanged(); } }
    }

    [Display(Name = nameof(Resources.Algorithm_Brightness), ResourceType = typeof(Resources))]
    [Range(-100d, 100d), PropertyEditorType(typeof(SliderPropertiesEditor))]
    public double Brightness
    {
        get => draft.Brightness;
        set { if (draft.Brightness != value) { draft.Brightness = value; OnPropertyChanged(); } }
    }

    [Display(Name = nameof(Resources.Algorithm_Contrast), ResourceType = typeof(Resources))]
    [Range(-100d, 100d), PropertyEditorType(typeof(SliderPropertiesEditor))]
    public double Contrast
    {
        get => draft.Contrast;
        set { if (draft.Contrast != value) { draft.Contrast = value; OnPropertyChanged(); } }
    }

    [DisplayName("Gamma")]
    [Range(0.1d, 5d), PropertyEditorType(typeof(SliderPropertiesEditor))]
    public double Gamma
    {
        get => draft.Gamma;
        set { if (draft.Gamma != value) { draft.Gamma = value; OnPropertyChanged(); } }
    }
}
