using ColorVision.Engine.Utilities;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

public enum FocusFitMode
{
    [LocalizedDescription("Focus_Edit_FitFullRange")]
    FullRangeQuadratic = 0,

    [LocalizedDescription("Focus_Edit_FitLocalFive")]
    LocalFivePointQuadratic = 1
}
