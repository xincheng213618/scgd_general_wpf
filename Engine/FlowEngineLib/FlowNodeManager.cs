using System;
using System.Collections.Generic;
using System.Linq;

namespace FlowEngineLib;

public class FlowNodeManager
{
	protected static FlowNodeManager _Instance;

	private Dictionary<string, List<DeviceNode>> NodeDevices;

	private Dictionary<string, List<DeviceNode>> AnonymousNodeDevices;

	private readonly object deviceLock = new object();
	private DeviceRegistrations registrationSnapshot;
	private int removalDepth;

	private sealed record DeviceRegistrations(Dictionary<string, DeviceNode[]> Named, Dictionary<string, DeviceNode[]> Anonymous);

	public static FlowNodeManager Instance
	{
		get
		{
			if (_Instance == null)
			{
				_Instance = new FlowNodeManager();
			}
			return _Instance;
		}
	}

	public FlowNodeManager()
	{
		NodeDevices = new Dictionary<string, List<DeviceNode>>();
		AnonymousNodeDevices = new Dictionary<string, List<DeviceNode>>();
	}

	public void AddDevice(DeviceNode device)
	{
		lock (deviceLock)
		{
			string key = device.GetKey();
			Dictionary<string, List<DeviceNode>> registry = NodeDevices;
			if (string.IsNullOrEmpty(key))
			{
				key = device.DeviceType;
				if (string.IsNullOrEmpty(key)) return;
				registry = AnonymousNodeDevices;
			}
			if (!registry.TryGetValue(key, out List<DeviceNode> registered))
				registry.Add(key, registered = new List<DeviceNode>());
			registered.Add(device);
			registrationSnapshot = null;
		}
	}

	public bool RemoveDevice(DeviceNode device)
	{
		if (device == null)
		{
			return false;
		}
		lock (deviceLock)
		{
			removalDepth++;
			try
			{
				bool removedNamed = RemoveDevice(NodeDevices, device);
				return RemoveDevice(AnonymousNodeDevices, device) || removedNamed;
			}
			finally
			{
				registrationSnapshot = null;
				removalDepth--;
			}
		}
	}

	internal void RemoveDevices(DeviceNode[] devices)
	{
		if (devices.Length == 0)
			return;
		if (devices.Length == 1)
		{
			RemoveDevice(devices[0]);
			return;
		}

		// Match the registered devices even when discovery updated their service or device codes.
		var removedDevices = new HashSet<DeviceNode>(devices);
		Predicate<DeviceNode> shouldRemove = removedDevices.Contains;
		lock (deviceLock)
		{
			removalDepth++;
			try
			{
				RemoveDevices(NodeDevices, shouldRemove);
				RemoveDevices(AnonymousNodeDevices, shouldRemove);
			}
			finally
			{
				registrationSnapshot = null;
				removalDepth--;
			}
		}
	}

	private static void RemoveDevices(Dictionary<string, List<DeviceNode>> registry, Predicate<DeviceNode> shouldRemove)
	{
		foreach (string key in registry.Keys.ToArray())
		{
			List<DeviceNode> registered = registry[key];
			registered.RemoveAll(shouldRemove);
			if (registered.Count == 0)
				registry.Remove(key);
		}
	}

	private static bool RemoveDevice(Dictionary<string, List<DeviceNode>> devices, DeviceNode device)
	{
		bool removed = false;
		foreach (string key in devices.Keys.ToArray())
		{
			List<DeviceNode> registeredDevices = devices[key];
			while (registeredDevices.Remove(device))
			{
				removed = true;
			}
			if (registeredDevices.Count == 0)
			{
				devices.Remove(key);
			}
		}
		return removed;
	}

	public void UpdateDevice(Dictionary<string, Dictionary<string, DeviceNode>> devices)
	{
		DeviceRegistrations snapshot = GetDeviceRegistrations();
		foreach (KeyValuePair<string, DeviceNode[]> anonymousNodeDevice in snapshot.Anonymous)
		{
			if (!devices.ContainsKey(anonymousNodeDevice.Key) || devices[anonymousNodeDevice.Key].Count != 1)
			{
				continue;
			}
			DeviceNode value = devices[anonymousNodeDevice.Key].First().Value;
			foreach (DeviceNode item in anonymousNodeDevice.Value)
			{
				item.Update(value);
			}
		}
		foreach (KeyValuePair<string, Dictionary<string, DeviceNode>> device in devices)
		{
			foreach (KeyValuePair<string, DeviceNode> item2 in device.Value)
			{
				if (!snapshot.Named.TryGetValue(item2.Key, out DeviceNode[] registered))
				{
					continue;
				}
				foreach (DeviceNode item3 in registered)
				{
					item3.Update(item2.Value);
				}
			}
		}
	}

	public void UpdateDevice(List<MQTTServiceInfo> services)
	{
		if (services == null)
		{
			return;
		}
		Dictionary<string, Dictionary<string, MQTTDeviceInfo>> dictionary = new Dictionary<string, Dictionary<string, MQTTDeviceInfo>>();
		foreach (MQTTServiceInfo service in services)
		{
			if (!dictionary.TryGetValue(service.ServiceType, out Dictionary<string, MQTTDeviceInfo> serviceDevices))
			{
				serviceDevices = new Dictionary<string, MQTTDeviceInfo>();
				dictionary.Add(service.ServiceType, serviceDevices);
			}
			string serviceKey = ServiceInfo.GetKey(service.ServiceType, service.ServiceCode);
			foreach (MQTTDeviceInfo device in service.Devices.Values)
			{
				string key = DeviceNode.GetKey(serviceKey, device.DeviceCode);
				if (!string.IsNullOrEmpty(key))
				{
					serviceDevices.TryAdd(key, device);
				}
			}
		}
		UpdateDevice(dictionary);
	}

	public void UpdateDevice(Dictionary<string, Dictionary<string, MQTTDeviceInfo>> devices)
	{
		DeviceRegistrations snapshot = GetDeviceRegistrations();
		foreach (KeyValuePair<string, DeviceNode[]> anonymousNodeDevice in snapshot.Anonymous)
		{
			if (!devices.ContainsKey(anonymousNodeDevice.Key) || devices[anonymousNodeDevice.Key].Count != 1)
			{
				continue;
			}
			MQTTDeviceInfo value = devices[anonymousNodeDevice.Key].First().Value;
			foreach (DeviceNode item in anonymousNodeDevice.Value)
			{
				item.Update(value);
			}
		}
		foreach (KeyValuePair<string, Dictionary<string, MQTTDeviceInfo>> device in devices)
		{
			foreach (KeyValuePair<string, MQTTDeviceInfo> item2 in device.Value)
			{
				if (!snapshot.Named.TryGetValue(item2.Key, out DeviceNode[] registered))
				{
					continue;
				}
				foreach (DeviceNode item3 in registered)
				{
					item3.Update(item2.Value);
				}
			}
		}
	}

	public void ClearDevice()
	{
		lock (deviceLock)
		{
			AnonymousNodeDevices.Clear();
			NodeDevices.Clear();
			registrationSnapshot = null;
		}
	}

	private DeviceRegistrations GetDeviceRegistrations()
	{
		lock (deviceLock)
		{
			// Device equality can reenter during removal. A partial view must never be cached.
			if (removalDepth != 0) return CopyDeviceRegistrations();
			return registrationSnapshot ??= CopyDeviceRegistrations();
		}
	}

	private DeviceRegistrations CopyDeviceRegistrations() => new(
		NodeDevices.ToDictionary(item => item.Key, item => item.Value.ToArray()),
		AnonymousNodeDevices.ToDictionary(item => item.Key, item => item.Value.ToArray()));
}
