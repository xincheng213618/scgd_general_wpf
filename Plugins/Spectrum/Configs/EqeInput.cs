namespace Spectrum;

/// <summary>One atomic set of the three persisted electrical inputs for a measurement.</summary>
internal sealed record EqeInput(bool Enabled, float Voltage, float CurrentMA);
