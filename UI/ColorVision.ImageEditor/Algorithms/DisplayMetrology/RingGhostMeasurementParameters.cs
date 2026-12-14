// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using System;
using System.ComponentModel;

namespace ColorVision.ImageEditor.Algorithms;

public enum RingGhostOrderMapping
{
    [Description("仅显示候选，不指定阶次")]
    Unconfirmed,
    [Description("外圈一阶，内圈二阶")]
    OuterIsFirst,
    [Description("内圈一阶，外圈二阶")]
    InnerIsFirst,
    [Description("较亮一阶，较暗二阶")]
    BrighterIsFirst = 3,
}

/// <summary>Detection scales and thresholds are estimated from the image, not operator tuning.</summary>
public sealed class RingGhostMeasurementParameters : DisplayMetrologyParameters
{
    [Category("测量口径"), DisplayName("鬼影阶次对应"), Description("半径顺序不能确定物理反射阶次。仅在客户已确认两个环的对应关系后选择；仅检出一个环时仍不自动赋阶。默认无需设置即可查看候选亮度比。")]
    public RingGhostOrderMapping OrderMapping { get; set; } = RingGhostOrderMapping.Unconfirmed;

    public static int FirstOrderIndex(RingGhostOrderMapping mapping, double outerMean, double innerMean) => mapping switch
    {
        RingGhostOrderMapping.OuterIsFirst => 0,
        RingGhostOrderMapping.InnerIsFirst => 1,
        RingGhostOrderMapping.BrighterIsFirst => outerMean >= innerMean ? 0 : 1,
        _ => throw new ArgumentOutOfRangeException(nameof(mapping)),
    };

    public override AlgorithmValidationResult Validate()
    {
        var result = base.Validate();
        if (!Enum.IsDefined(OrderMapping)) result.Add(nameof(OrderMapping), "invalid_order_mapping", "鬼影阶次对应无效。");
        return result;
    }
}
