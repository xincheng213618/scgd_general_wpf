using System.Collections.Generic;

namespace FlowEngineLib;

/// <summary>One controller's service directory. Publish a complete snapshot before dispatch.</summary>
internal sealed class FlowServiceManager
{
	private volatile Dictionary<(string Type, string Code), MQTTServiceInfo> snapshot = new();

	internal void Replace(List<MQTTServiceInfo> services)
	{
		var next = new Dictionary<(string, string), MQTTServiceInfo>(services.Count);
		foreach (var service in services)
		{
			if (!string.IsNullOrEmpty(service.ServiceCode))
				next.TryAdd((service.ServiceType, service.ServiceCode), service);
		}
		snapshot = next;
	}

	internal MQTTServiceInfo GetService(string type, string code) => snapshot.GetValueOrDefault((type, code));

	internal void Clear() => snapshot = new();
}
