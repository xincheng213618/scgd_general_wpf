namespace FlowEngineLib.Node.Spectrum;

public class SpectrumParamData
{
	public float IntegralTime { get; set; }

	public int NumberOfAverage { get; set; }

	public bool AutoIntegration { get; set; }

	public bool SelfAdaptionInitDark { get; set; }

	public bool AutoInitDark { get; set; }

	public bool IsWithND { get; set; }

	// The legacy loop editor stores this same type in templates. Suppress ND only
	// on the execution copy serialized for MQTT, keeping it available to local capture.
	private bool isRequest;

	public bool ShouldSerializeIsWithND() => !isRequest;

	internal SpectrumParamData AsRequest()
	{
		var request = (SpectrumParamData)MemberwiseClone();
		request.isRequest = true;
		return request;
	}

	public string OutputDataFilename { get; set; }

	public SMUResultData SMUData { get; set; }
}
