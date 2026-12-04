using System;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;

namespace ColorVision.Engine.Services.Devices.Camera;

public sealed class CameraAcquisitionInputExtension(string property) : MarkupExtension
{
    public UpdateSourceTrigger UpdateSourceTrigger { get; set; } = UpdateSourceTrigger.LostFocus;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"{nameof(DeviceCamera.DisplayConfig)}.{property}")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger,
            StringFormat = "F2"
        };
        binding.ValidationRules.Add(new AcquisitionRangeRule(property == nameof(DisplayCameraConfig.Gain)));
        return binding.ProvideValue(serviceProvider);
    }

    private sealed class AcquisitionRangeRule(bool isGain) : ValidationRule(ValidationStep.ConvertedProposedValue, false)
    {
        public override ValidationResult Validate(object value, CultureInfo cultureInfo) => ValidationResult.ValidResult;

        public override ValidationResult Validate(object value, CultureInfo cultureInfo, BindingExpressionBase owner)
        {
            if (owner is not BindingExpression { DataItem: DeviceCamera device }) return ValidationResult.ValidResult;

            var config = device.Config;
            double minimum = isGain ? config.GainRange.Minimum : config.ExpTimeMin;
            double maximum = isGain ? config.GainRange.Maximum : config.ExpTimeMax;
            double number = value switch { float gain => gain, double exposure => exposure, _ => double.NaN };
            return double.IsFinite(number) && number >= minimum && number <= maximum
                ? ValidationResult.ValidResult
                : new ValidationResult(false, string.Format(cultureInfo, EngineLocalization.Get("CameraParameter_ValueOutOfRange"), minimum, maximum));
        }
    }
}
