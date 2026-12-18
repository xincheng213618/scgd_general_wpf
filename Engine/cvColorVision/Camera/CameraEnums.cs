#pragma warning disable
using System.ComponentModel;

namespace cvColorVision
{
    /// <summary>
    /// 相机模式
    /// </summary>
    public enum CameraMode : int
    {
        CV_MODE,
        BV_MODE,
        LV_MODE,
        LVTOBV_MODE
    };

    public enum CameraModel : int
    {
        QHY_USB,
        HK_USB,
        HK_CARD,
        MIL_CL_CARD,
        MIL_CXP_CARD,
        NN_USB,
        TOUP_USB,
        HK_FG_CARD,
        IKAP_CARD
    }; 

    public enum CameraType
    {
        [Description("CV_Q")]
        CV_Q,
        [Description("LV_Q")]
        LV_Q,
        [Description("BV_Q")]    
        BV_Q,
        [Description("MIL_CL")]
        MIL_CL,
        [Description("MIL_CXP")]
        MIL_CXP,
        [Description("BV_H")]
        BV_H,
        [Description("LV_H")]
        LV_H,
        [Description("HK_CXP")]
        HK_CXP,
        [Description("LV_MIL_CL")]
        LV_MIL_CL,
        [Description("CV_MIL_CL")]
        CV_MIL_CL,
        [Description("BV_MIL_CXP")]
        BV_MIL_CXP,
        [Description("BV_HK_CARD")]
        BV_HK_CARD,
        [Description("LV_HK_CARD")]
        LV_HK_CARD,
        [Description("CV_HK_CARD")]
        CV_HK_CARD,
        [Description("CV_HK_USB")]
        CV_HK_USB,
        [Description("MIL_CXP_VIDEO")]
        MIL_CXP_VIDEO,
        [Description("CameraType_Total")]
        CameraType_Total,
    };

    public enum  FOCUS_COMMUN
    {
        VID_SERIAL = 0,
        CANON_SERIAL = 1,
        NED_SERIAL = 2,
        LONGFOOT_SERIAL = 3,
        TSM_SERIAL = 4,
        SV6100 = 5,
    };
    public enum ImageChannelType
    {
        CM_Unknown = -1,
        Gray_X = 0,
        Gray_Y = 1,
        Gray_Z = 2,
        Gray_N = 20,
        xCIE = 3,
        yCIE = 4,
        uCIE = 5,
        vCIE = 6,
        CIE_X = 7,
        CIE_Y = 8,
        CIE_Z = 9,
        CIE_LvCxCy = 10,
        LvCIE = 11,
    };

    public enum CalibrationType
    {
        DarkNoise = 0,
        DefectWPoint = 1,
        DefectBPoint = 2,
        DefectPoint = 3,
        DSNU = 4,
        Uniformity = 5,
        Luminance = 6,
        LumOneColor = 7,
        LumFourColor = 8,
        LumMultiColor = 9,
        LumColor = 10,
        Distortion = 11,
        ColorShift = 12,
        LineArity  =13,
        ColorDiff,
        AngleShift,
        Empty_Num,

    };

    public enum TakeImageMode
    {
        [Description("Measure_Normal")]
        Measure_Normal = 0,
        [Description("Live")]
        Live,
        [Description("Measure_Fast")]
        Measure_Fast,
        [Description("Measure_FastEx")]
        Measure_FastEx
    };


    public enum ImageChannel
    {
        [Description("1")]
        One = 1,
        [Description("3")]
        Three = 3
    }

    public enum ImageBpp
    {
        [Description("8bit")]
        bpp8 = 8,
        [Description("16bit")]
        bpp16 = 16,
    }

    public enum EvaFunc
    {
        Variance = 0,
        Tenengrad = 1,
        Laplace,
        CalResol,
    }

    public enum ConfigType : int
    {
        Cfg_Camera = 0,
        Cfg_ExpTime = 1,
        Cfg_Channels = 3,
        Cfg_SYSTEM = 4,
    }
}
