using ProjectARVRPro.Process.W255;

namespace ProjectARVRPro.Exports.Sz;

internal static class SzCsvSchema
{
    internal const string CenterU = "Center_CIE_1976Chromatic_Coordinates_u";
    internal const string CenterV = "Center_CIE_1976Chromatic_Coordinates_v";

    internal static readonly (string PropertyName, string Name, string Unit)[] WhiteFov =
    [
        ("HorizontalFieldOfViewAngle", "Horizontal_Field_Of_View_Angle", "degree"),
        ("VerticalFieldOfViewAngle", "Vertical_Field of_View_Angle", "degree"),
        ("DiagonalFieldOfViewAngle", "Diagonal_Field_of_View_Angle", "degree"),
    ];

    internal static readonly (string PropertyName, string Name, string Unit)[] White =
    [
        ("P1Lv", "P1(Lv)", "cd/m^2"),
        ("P1Cx", "P1(Cx)", ""),
        ("P1Cy", "P1(Cy)", ""),
        ("P1Cu", "P1(u)", ""),
        ("P1Cv", "P1(v)", ""),
        ("P2Lv", "P2(Lv)", "cd/m^2"),
        ("P2Cx", "P2(Cx)", ""),
        ("P2Cy", "P2(Cy)", ""),
        ("P2Cu", "P2(u)", ""),
        ("P2Cv", "P2(v)", ""),
        ("P3Lv", "P3(Lv)", "cd/m^2"),
        ("P3Cx", "P3(Cx)", ""),
        ("P3Cy", "P3(Cy)", ""),
        ("P3Cu", "P3(u)", ""),
        ("P3Cv", "P3(v)", ""),
        ("P4Lv", "P4(Lv)", "cd/m^2"),
        ("P4Cx", "P4(Cx)", ""),
        ("P4Cy", "P4(Cy)", ""),
        ("P4Cu", "P4(u)", ""),
        ("P4Cv", "P4(v)", ""),
        ("P5Lv", "P5(Lv)", "cd/m^2"),
        ("P5Cx", "P5(Cx)", ""),
        ("P5Cy", "P5(Cy)", ""),
        ("P5Cu", "P5(u)", ""),
        ("P5Cv", "P5(v)", ""),
        ("P6Lv", "P6(Lv)", "cd/m^2"),
        ("P6Cx", "P6(Cx)", ""),
        ("P6Cy", "P6(Cy)", ""),
        ("P6Cu", "P6(u)", ""),
        ("P6Cv", "P6(v)", ""),
        ("P7Lv", "P7(Lv)", "cd/m^2"),
        ("P7Cx", "P7(Cx)", ""),
        ("P7Cy", "P7(Cy)", ""),
        ("P7Cu", "P7(u)", ""),
        ("P7Cv", "P7(v)", ""),
        ("P8Lv", "P8(Lv)", "cd/m^2"),
        ("P8Cx", "P8(Cx)", ""),
        ("P8Cy", "P8(Cy)", ""),
        ("P8Cu", "P8(u)", ""),
        ("P8Cv", "P8(v)", ""),
        ("P9Lv", "P9(Lv)", "cd/m^2"),
        ("P9Cx", "P9(Cx)", ""),
        ("P9Cy", "P9(Cy)", ""),
        ("P9Cu", "P9(u)", ""),
        ("P9Cv", "P9(v)", ""),
        ("LuminanceUniformity", "Luminance_Uniformity(min_max_100)", "%"),
        ("ColorUniformity", "Color_Uniformity(uv_max)", ""),
        ("CenterLunimance", "Center_Luminance", "cd/m^2"),
        ("AverageLuminance", "Average_Luminance", "cd/m^2"),
        (nameof(W255TestResult.MaximumLuminance), "Maximum_Luminance", "cd/m^2"),
        (nameof(W255TestResult.MinimumLuminance), "Minimum_Luminance", "cd/m^2"),
        ("CenterCIE1931ChromaticCoordinatesx", "Center_CIE_1931Chromatic_Coordinates_x", ""),
        ("CenterCIE1931ChromaticCoordinatesy", "Center_CIE_1931Chromatic_Coordinates_y", ""),
        ("CenterCIE1976ChromaticCoordinatesu", CenterU, ""),
        ("CenterCIE1976ChromaticCoordinatesv", CenterV, ""),
        ("Center_Correlated_Color_Temperature", "Center_Correlated_Color_Temperature", "K"),
    ];
}
