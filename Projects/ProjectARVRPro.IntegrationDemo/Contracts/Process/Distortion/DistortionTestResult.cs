using ColorVision.Common.MVVM;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace ProjectARVRPro.Process.Distortion
{
    /// <summary>
    /// 畸变测试结果，包含 TV 畸变、光学畸变、九点畸变和梯形畸变。
    /// </summary>
    public class DistortionTestResult : ViewModelBase
    {
        /// <summary>水平 TV 畸变，表示水平方向几何畸变比例，单位 %。</summary>
        public ObjectiveTestItem HorizontalTVDistortion { get; set; }
        /// <summary>垂直 TV 畸变，表示垂直方向几何畸变比例，单位 %。</summary>
        public ObjectiveTestItem VerticalTVDistortion { get; set; }
        /// <summary>光学畸变（%）。</summary>
        public ObjectiveTestItem OpticDistortion { get; set; }
        /// <summary>九点法上边畸变，单位 %。</summary>
        public ObjectiveTestItem DistortionTop { get; set; }
        /// <summary>九点法下边畸变，单位 %。</summary>
        public ObjectiveTestItem DistortionBottom { get; set; }
        /// <summary>九点法左边畸变，单位 %。</summary>
        public ObjectiveTestItem DistortionLeft { get; set; }
        /// <summary>九点法右边畸变，单位 %。</summary>
        public ObjectiveTestItem DistortionRight { get; set; }
        /// <summary>水平梯形畸变，表示画面左右宽度差异导致的梯形误差，单位 %。</summary>
        public ObjectiveTestItem KeystoneHoriz { get; set; }
        /// <summary>垂直梯形畸变，表示画面上下高度差异导致的梯形误差，单位 %。</summary>
        public ObjectiveTestItem KeystoneVert { get; set; }

        /// <summary>四边最大倾斜角（°）。</summary>
        public ObjectiveTestItem MaximumTiltDegrees { get; set; }
        /// <summary>最大对边长度差比例（%）。</summary>
        public ObjectiveTestItem MaximumEdgeLengthDifferencePercent { get; set; }

        /// <summary>兼容旧报文。两个名称同时存在时优先采用 OpticDistortion。</summary>
        [ScriptIgnore]
        public ObjectiveTestItem Optic_Distortion
        {
            get { return OpticDistortion; }
            set { if (OpticDistortion == null) OpticDistortion = value; }
        }

        /// <summary>按原图逐行排列的实测点和四边明细，仅供读取，不参与判定。</summary>
        public List<DistortionPointResult> Points { get; set; } = new List<DistortionPointResult>();
        public DistortionEdgeResult Top { get; set; }
        public DistortionEdgeResult Bottom { get; set; }
        public DistortionEdgeResult Left { get; set; }
        public DistortionEdgeResult Right { get; set; }
    }

    /// <summary>点号、行、列从 1 开始。X/Y 为原图像素坐标，D 为有符号的径向偏差百分比，中心点为 0，其他点缺测时为空。</summary>
    public sealed class DistortionPointResult
    {
        public int Point { get; set; }
        public int? Row { get; set; }
        public int? Column { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double? D { get; set; }
    }

    /// <summary>原始边长（px）、倾斜角（°）和九点畸变（%），缺测为空。</summary>
    public sealed class DistortionEdgeResult
    {
        public double? Length { get; set; }
        public double? Angle { get; set; }
        public double? Distortion { get; set; }
    }
}
