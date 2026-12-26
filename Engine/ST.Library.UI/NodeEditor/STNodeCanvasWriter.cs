using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace ST.Library.UI.NodeEditor;

/// <summary>
/// Writes the version-1 STND canvas envelope shared by visual and headless
/// graph hosts.
/// </summary>
public static class STNodeCanvasWriter
{
	internal static void WriteFile(string path, Action<Stream> write)
	{
		string fullPath = Path.GetFullPath(path);
		string temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, $".stnd-{Guid.NewGuid():N}.tmp");
		var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
		try
		{
			using (output)
				write(output);
			File.Move(temporary, fullPath, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporary)) File.Delete(temporary);
		}
	}

	public static void Write(
		Stream stream,
		IEnumerable<STNode> nodes,
		IEnumerable<ConnectionInfo> connections,
		float canvasOffsetX,
		float canvasOffsetY,
		float canvasScale)
	{
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentNullException.ThrowIfNull(nodes);
		ArgumentNullException.ThrowIfNull(connections);
		if (!stream.CanWrite)
			throw new ArgumentException("The canvas stream must be writable.", nameof(stream));
		if (!float.IsFinite(canvasOffsetX)
			|| !float.IsFinite(canvasOffsetY)
			|| !float.IsFinite(canvasScale)
			|| canvasScale <= 0)
		{
			throw new ArgumentOutOfRangeException(
				nameof(canvasScale),
				"Canvas coordinates and scale must be finite, and scale must be positive.");
		}

		List<STNode> nodeList = nodes.ToList();
		if (nodeList.Count > STNodeConstant.MaximumNodeCount)
			throw new InvalidDataException("流程节点数量超过限制。");
		if (nodeList.Any(node => node == null))
			throw new ArgumentException("Canvas nodes cannot contain null.", nameof(nodes));
		if (nodeList.Distinct().Count() != nodeList.Count)
			throw new ArgumentException("Canvas nodes cannot contain duplicates.", nameof(nodes));

		var nodeIndices = nodeList
			.Select((node, index) => (node, index))
			.ToDictionary(item => item.node, item => item.index);
		var optionIndices = new Dictionary<STNodeOption, long>();
		var nodeData = new List<byte[]>(nodeList.Count);
		// V1 body: three view floats, two counts, a length per node and packed connections.
		long bodyLength = 3 * sizeof(float) + (2L + nodeList.Count) * sizeof(int);
		STNodeLegacyConnections legacyConnections = nodeList.OfType<STMissingNode>()
			.Select(node => node.LegacyConnections).FirstOrDefault(archive => archive != null);
		bool archiveWritten = false;
		foreach (STNode node in nodeList)
		{
			try
			{
				byte[] payload = node.GetSaveData();
				if (!archiveWritten && legacyConnections != null && node is STMissingNode)
				{
					STNodeSavedState saved = STNodeSavedState.Parse(payload);
					saved.Properties[STNodeSavedState.LegacyConnectionsKey] = legacyConnections.Serialize();
					payload = STNodeSavedState.Write(saved.ModelKey, saved.TypeKey, saved.Properties);
					archiveWritten = true;
				}
				bodyLength += payload.Length;
				nodeData.Add(payload);
				AddOptions(optionIndices, node.InputOptions);
				AddOptions(optionIndices, node.OutputOptions);
			}
			catch (Exception ex)
			{
				throw new InvalidDataException(
					$"Failed to serialize node '{node.Title}'.",
					ex);
			}
			if (bodyLength > STNodeConstant.MaximumCanvasBytes)
				throw new InvalidDataException("解压后的流程数据超过限制。");
		}

		var uniqueConnections = new HashSet<(STNodeOption Output, STNodeOption Input)>();
		ConnectionInfo[] orderedConnections = connections
			.Where(connection =>
				connection.Output != null
				&& connection.Input != null
				&& uniqueConnections.Add((connection.Output, connection.Input)))
			.OrderBy(connection => GetNodeIndex(nodeIndices, connection.Output.Owner))
			.ThenBy(connection => GetOptionIndex(connection.Output.Owner.OutputOptions, connection.Output))
			.ThenBy(connection => GetNodeIndex(nodeIndices, connection.Input.Owner))
			.ThenBy(connection => GetOptionIndex(connection.Input.Owner.InputOptions, connection.Input))
			.ToArray();
		if (orderedConnections.Length > STNodeConstant.MaximumConnectionCount)
			throw new InvalidDataException("流程连接数量超过限制。");
		if (bodyLength + (long)orderedConnections.Length * sizeof(long) > STNodeConstant.MaximumCanvasBytes)
			throw new InvalidDataException("解压后的流程数据超过限制。");
		var packedConnections = new long[orderedConnections.Length];
		for (int i = 0; i < orderedConnections.Length; i++)
		{
			ConnectionInfo connection = orderedConnections[i];
			ValidateConnection(nodeIndices, optionIndices, connection);
			packedConnections[i] =
				optionIndices[connection.Output] << 32
				| unchecked((uint)optionIndices[connection.Input]);
		}

		WriteRaw(
			stream,
			nodeData,
			packedConnections,
			canvasOffsetX,
			canvasOffsetY,
			canvasScale);
	}

	public static ConnectionInfo[] GetConnections(IEnumerable<STNode> nodes)
	{
		ArgumentNullException.ThrowIfNull(nodes);
		List<STNode> nodeList = nodes.ToList();
		var nodeSet = new HashSet<STNode>(nodeList);
		var connections = new List<ConnectionInfo>();
		var uniqueConnections = new HashSet<(STNodeOption Output, STNodeOption Input)>();
		foreach (STNode node in nodeList)
		{
			if (node == null)
				throw new ArgumentException("Canvas nodes cannot contain null.", nameof(nodes));
			foreach (STNodeOption output in node.GetAllOutputOptions())
			{
				if (output == null || ReferenceEquals(output, STNodeOption.Empty))
					continue;
				foreach (STNodeOption input in output.ConnectedOption)
				{
					if (input == null
						|| !input.IsInput
						|| input.Owner == null
						|| !nodeSet.Contains(input.Owner)
						|| !uniqueConnections.Add((output, input)))
					{
						continue;
					}
					connections.Add(new ConnectionInfo
					{
						Output = output,
						Input = input
					});
				}
			}
		}
		return connections.ToArray();
	}

	/// <summary>
	/// Writes already serialized node payloads and packed global option
	/// indices using the unchanged STND v1 envelope.
	/// </summary>
	public static void WriteRaw(
		Stream stream,
		IReadOnlyList<byte[]> nodeData,
		IReadOnlyList<long> packedConnections,
		float canvasOffsetX,
		float canvasOffsetY,
		float canvasScale)
	{
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentNullException.ThrowIfNull(nodeData);
		ArgumentNullException.ThrowIfNull(packedConnections);
		if (!stream.CanWrite)
			throw new ArgumentException("The canvas stream must be writable.", nameof(stream));

		using Stream output = stream;
		long start = output.CanSeek ? output.Position : 0;
		output.Write(STNodeConstant.NodeFlag, 0, STNodeConstant.NodeFlag.Length);
		output.WriteByte(STNodeConstant.Version);
		using (var writer = new BinaryWriter(new GZipStream(output, CompressionMode.Compress, leaveOpen: true)))
		{
			writer.Write(canvasOffsetX);
			writer.Write(canvasOffsetY);
			writer.Write(canvasScale);
			writer.Write(nodeData.Count);
			foreach (byte[] payload in nodeData)
			{
				if (payload == null || payload.Length == 0)
					throw new InvalidDataException("A serialized node payload is empty.");
				writer.Write(payload.Length);
				writer.Write(payload);
			}
			writer.Write(packedConnections.Count);
			foreach (long connection in packedConnections)
				writer.Write(connection);
		}
		if (output.CanSeek && output.Position - start > STNodeConstant.MaximumCanvasBytes)
			throw new InvalidDataException("压缩流程数据超过限制。");
	}

	private static void AddOptions(
		Dictionary<STNodeOption, long> optionIndices,
		STNodeOptionCollection options)
	{
		for (int i = 0; i < options.Count; i++)
		{
			STNodeOption option = options[i];
			if (option != null)
				optionIndices.TryAdd(option, optionIndices.Count);
		}
	}

	private static int GetNodeIndex(
		Dictionary<STNode, int> nodeIndices,
		STNode node)
	{
		if (node == null || !nodeIndices.TryGetValue(node, out int index))
			throw new InvalidDataException("A canvas connection references a node outside the canvas.");
		return index;
	}

	private static int GetOptionIndex(
		STNodeOptionCollection options,
		STNodeOption option)
	{
		for (int i = 0; i < options.Count; i++)
		{
			if (ReferenceEquals(options[i], option))
				return i;
		}
		throw new InvalidDataException("A canvas connection references an unknown node option.");
	}

	private static void ValidateConnection(
		Dictionary<STNode, int> nodeIndices,
		Dictionary<STNodeOption, long> optionIndices,
		ConnectionInfo connection)
	{
		if (connection.Output == null
			|| connection.Input == null
			|| connection.Output.IsInput
			|| !connection.Input.IsInput
			|| ReferenceEquals(connection.Output, STNodeOption.Empty)
			|| ReferenceEquals(connection.Input, STNodeOption.Empty)
			|| connection.Output.Owner == null
			|| connection.Input.Owner == null
			|| ReferenceEquals(connection.Output.Owner, connection.Input.Owner)
			|| !nodeIndices.ContainsKey(connection.Output.Owner)
			|| !nodeIndices.ContainsKey(connection.Input.Owner)
			|| !optionIndices.ContainsKey(connection.Output)
			|| !optionIndices.ContainsKey(connection.Input))
		{
			throw new InvalidDataException("The canvas contains an invalid connection.");
		}
	}

}
