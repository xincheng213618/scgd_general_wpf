using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;

namespace ColorVision.Engine.FlowProcessing.Compilation;

/// <summary>
/// STND v1 codec used by compilation. It retains opaque node payloads and
/// materializes nodes only long enough to discover their default option schema.
/// Persisted hub counts expand that schema without loading node properties,
/// connecting options, or invoking OnEditorLoadCompleted.
/// </summary>
internal static class StnV1NeutralCodec
{
    private const int MaximumNodeDataLength = 16 * 1024 * 1024;
    private const long MaximumTotalNodeDataLength = 128L * 1024 * 1024;
    private const int MaximumCompressedLength = 160 * 1024 * 1024;
    private const int MaximumDecompressedLength = 160 * 1024 * 1024;
    private const int MaximumTotalPortCount = 1_000_000;
    private const int MaximumReusablePropertyNameCount = 256;
    private const int InflateChunkLength = 81_920;
    private const int MaximumPooledInflateLength = 8 * 1024 * 1024;
    private static readonly ConcurrentDictionary<Type, Lazy<NeutralNodeSchema>>
        SchemaCache = new();
    private static readonly ConcurrentDictionary<string, Type>
        NodeTypeCache = new(StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<Assembly, Type[]>
        AssemblyNodeTypeCache = new();

    internal static NeutralCanvas Decode(
        byte[] canvasData,
        StnV1CodecOptions options,
        bool allowMissingNodes = false)
    {
        ArgumentNullException.ThrowIfNull(canvasData);
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            return DecodeCore(canvasData, options, allowMissingNodes);
        }
        catch (FlowCompilationException)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is InvalidDataException
            or EndOfStreamException
            or IOException
            or ArgumentException)
        {
            throw new FlowCompilationException(
                FlowCompilationError.InvalidCanvas,
                "STND v1 流程数据无效。",
                ex);
        }
    }

    internal static byte[] Encode(
        NeutralCanvas canvas,
        StnV1CodecOptions options)
    {
        ValidateCounts(canvas, options);
        var nodeIndices = canvas.Nodes
            .Select((node, index) => (node, index))
            .ToDictionary(item => item.node, item => item.index);
        Dictionary<NeutralPort, long> optionIndices =
            BuildOptionIndices(canvas.Nodes);

        NeutralConnection[] connections = canvas.Connections
            .Distinct(NeutralConnectionComparer.Instance)
            .OrderBy(connection => nodeIndices[connection.Output.Node])
            .ThenBy(connection => connection.Output.LocalIndex)
            .ThenBy(connection => nodeIndices[connection.Input.Node])
            .ThenBy(connection => connection.Input.LocalIndex)
            .ToArray();
        var packedConnections = new long[connections.Length];
        for (int i = 0; i < connections.Length; i++)
        {
            NeutralConnection connection = connections[i];
            ValidateConnection(connection, nodeIndices);
            if (!optionIndices.TryGetValue(
                    connection.Output,
                    out long outputIndex)
                || !optionIndices.TryGetValue(
                    connection.Input,
                    out long inputIndex))
            {
                throw new FlowCompilationException(
                    FlowCompilationError.InvalidCanvas,
                    "流程连接引用了不存在的端口。");
            }

            packedConnections[i] =
                outputIndex << 32 | unchecked((uint)inputIndex);
        }

        using var output = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(
            output,
            canvas.Nodes.Select(node => node.Payload).ToArray(),
            packedConnections,
            canvas.CanvasOffsetX,
            canvas.CanvasOffsetY,
            canvas.CanvasScale);
        return output.ToArray();
    }

    internal static string ComputeHash(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    internal static Guid CreateDeterministicGuid(
        string rootHash,
        string logicalPath,
        Guid sourceNodeId)
    {
        using var stream = new MemoryStream();
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(rootHash));
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(logicalPath));
        WriteLengthPrefixed(stream, sourceNodeId.ToByteArray());
        byte[] hash = SHA256.HashData(stream.ToArray());
        Span<byte> guidBytes = stackalloc byte[16];
        hash.AsSpan(0, guidBytes.Length).CopyTo(guidBytes);
        return new Guid(guidBytes);
    }

    internal static void ValidateCounts(
        NeutralCanvas canvas,
        StnV1CodecOptions options)
    {
        if (canvas.Nodes.Count > options.MaximumNodeCount)
        {
            throw new FlowCompilationException(
                FlowCompilationError.NodeLimitExceeded,
                $"编译后节点数 {canvas.Nodes.Count} 超过限制 " +
                $"{options.MaximumNodeCount}。");
        }
        if (canvas.Connections.Count > options.MaximumConnectionCount)
        {
            throw new FlowCompilationException(
                FlowCompilationError.ConnectionLimitExceeded,
                $"编译后连接数 {canvas.Connections.Count} 超过限制 " +
                $"{options.MaximumConnectionCount}。");
        }
    }

    private static NeutralCanvas DecodeCore(
        byte[] canvasData,
        StnV1CodecOptions options,
        bool allowMissingNodes)
    {
        if (canvasData.Length > MaximumCompressedLength)
            throw new InvalidDataException("压缩流程数据超过限制。");

        using var input = new MemoryStream(canvasData, writable: false);
        byte[] header = ReadBytes(
            input,
            STNodeConstant.NodeFlag.Length + 1);
        if (!header.AsSpan(0, STNodeConstant.NodeFlag.Length)
                .SequenceEqual(STNodeConstant.NodeFlag)
            || header[^1] != STNodeConstant.Version)
        {
            throw new InvalidDataException("仅支持 STND v1 流程数据。");
        }

        using var gzip = new GZipStream(
            input,
            CompressionMode.Decompress,
            leaveOpen: true);
        uint sizeHint = BinaryPrimitives.ReadUInt32LittleEndian(canvasData.AsSpan(canvasData.Length - sizeof(uint)));
        byte[] decompressed = ReadBounded(gzip, MaximumDecompressedLength, sizeHint, out int length);
        try
        {
            if (input.Position != input.Length)
                throw new InvalidDataException("STND 包含未识别的尾部内容。");
            // Finish reading the gzip envelope before parsing can construct node defaults.
            using var body = new MemoryStream(decompressed, 0, length, writable: false);
            return DecodeBody(body, options, allowMissingNodes);
        }
        finally
        {
            ReleaseInflateBuffer(decompressed, length);
        }
    }

    private static NeutralCanvas DecodeBody(Stream body, StnV1CodecOptions options, bool allowMissingNodes)
    {
        var canvas = new NeutralCanvas(
            ReadSingle(body),
            ReadSingle(body),
            ReadSingle(body));
        if (!float.IsFinite(canvas.CanvasOffsetX)
            || !float.IsFinite(canvas.CanvasOffsetY)
            || !float.IsFinite(canvas.CanvasScale)
            || canvas.CanvasScale <= 0)
        {
            throw new InvalidDataException("画布视图参数无效。");
        }

        int nodeCount = ReadCount(
            body,
            options.MaximumNodeCount,
            "节点");
        long totalNodeDataLength = 0;
        int remainingPortCount = MaximumTotalPortCount;
        var nodeIds = new HashSet<Guid>();
        HashSet<string>? propertyNames = null;
        for (int i = 0; i < nodeCount; i++)
        {
            int payloadLength = ReadInt32(body);
            if (payloadLength <= 0
                || payloadLength > MaximumNodeDataLength)
            {
                throw new InvalidDataException(
                    $"第 {i + 1} 个节点数据长度无效：{payloadLength}。");
            }
            totalNodeDataLength += payloadLength;
            if (totalNodeDataLength > MaximumTotalNodeDataLength)
                throw new InvalidDataException("节点数据总长度超过限制。");

            NeutralNode node = ParseNode(
                ReadBytes(body, payloadLength),
                ref remainingPortCount, allowMissingNodes,
                propertyNames ??= new HashSet<string>(StringComparer.Ordinal));
            // Keep a single node with unusually many properties from growing every later clear.
            if (propertyNames.Count > MaximumReusablePropertyNameCount)
                propertyNames = null;
            else
                propertyNames.Clear();
            if (!nodeIds.Add(node.NodeId))
            {
                throw new InvalidDataException(
                    $"节点 ID 重复：{node.NodeId}。");
            }
            canvas.Nodes.Add(node);
        }

        int connectionCount = ReadCount(
            body,
            options.MaximumConnectionCount,
            "连接");
        var packedConnections = new HashSet<long>();
        bool skipLegacyConnections = allowMissingNodes
            && canvas.Nodes.Any(node => node.Schema.NodeType == typeof(STMissingNode)
                && STNodeSavedState.ReadPortLayout(STNodeSavedState.Parse(node.Payload).Properties) == null
                && !STNodeSavedState.Parse(node.Payload).Properties.ContainsKey(STNodeSavedState.LegacyPlaceholderKey))
            && !canvas.Nodes.Any(node => STNodeSavedState.Parse(node.Payload).Properties.ContainsKey("__STNode.LegacyConnections"));
        List<NeutralPort> optionsByIndex = connectionCount > 0 && !skipLegacyConnections
            ? BuildOptionsByIndex(canvas.Nodes)
            : [];
        for (int i = 0; i < connectionCount; i++)
        {
            long packed = ReadInt64(body);
            long outputIndex = packed >> 32;
            long inputIndex = unchecked((uint)packed);
            if (skipLegacyConnections)
            {
                if (outputIndex < 0 || outputIndex >= MaximumTotalPortCount || inputIndex >= MaximumTotalPortCount
                    || !packedConnections.Add(packed)) throw new InvalidDataException("旧流程连接编号无效或重复。");
                continue;
            }
            if (outputIndex < 0 || outputIndex >= optionsByIndex.Count || inputIndex >= optionsByIndex.Count)
            {
                throw new InvalidDataException(
                    $"第 {i + 1} 条连接引用了不存在的端口。");
            }
            var connection = new NeutralConnection(optionsByIndex[(int)outputIndex], optionsByIndex[(int)inputIndex]);
            ValidateConnection(connection, nodeIndices: null);
            if (!packedConnections.Add(packed))
            {
                throw new InvalidDataException(
                    $"第 {i + 1} 条连接重复。");
            }
            canvas.Connections.Add(connection);
        }
        if (body.ReadByte() != -1)
            throw new InvalidDataException("流程数据包含未识别的尾部内容。");

        return canvas;
    }

    private static NeutralNode ParseNode(
        byte[] payload, ref int remainingPortCount, bool allowMissingNodes, HashSet<string> propertyNames)
    {
        int offset = 0;
        string modelKey = ReadByteLengthString(
            payload,
            ref offset,
            "节点类型");
        string typeKey = ReadByteLengthString(
            payload,
            ref offset,
            "节点类型标识");
        int guidValueOffset = -1;
        Guid nodeId = Guid.Empty;
        ReadOnlySpan<byte> hubPortCount = default;
        while (offset < payload.Length)
        {
            int keyLength = ReadInt32(
                payload,
                ref offset,
                "属性名称长度");
            string propertyName = Encoding.UTF8.GetString(
                ReadBytes(
                    payload,
                    ref offset,
                    keyLength,
                    "属性名称"));
            if (!propertyNames.Add(propertyName))
            {
                throw new InvalidDataException(
                    $"节点数据包含重复属性：{propertyName}。");
            }
            int valueLength = ReadInt32(
                payload,
                ref offset,
                "属性值长度");
            int valueOffset = offset;
            ReadOnlySpan<byte> value = ReadBytes(
                payload,
                ref offset,
                valueLength,
                "属性值");
            if (string.Equals(
                    propertyName,
                    "Guid",
                    StringComparison.Ordinal))
            {
                if (value.Length != 16)
                    throw new InvalidDataException("节点 Guid 长度无效。");
                nodeId = new Guid(value);
                guidValueOffset = valueOffset;
            }
            if (string.Equals(propertyName, "count", StringComparison.Ordinal))
                hubPortCount = value;
        }
        if (guidValueOffset < 0 || nodeId == Guid.Empty)
            throw new InvalidDataException("节点缺少有效 Guid。");

        Type type;
        try { type = ResolveNodeType(typeKey, modelKey); }
        catch (FlowCompilationException ex) when (allowMissingNodes && ex.Error == FlowCompilationError.UnknownNodeType)
        {
            var layout = STNodeSavedState.ReadPortLayout(STNodeSavedState.Parse(payload).Properties);
            NeutralPortSchema[] MissingPorts(STNodeSavedPort[]? ports, bool input) => (ports ?? [])
                .Select((port, index) => new NeutralPortSchema(input, index, typeof(object), port.Name ?? string.Empty, port.IsEmpty)).ToArray();
            var missingSchema = new NeutralNodeSchema(typeof(STMissingNode), MissingPorts(layout?.Inputs, true),
                MissingPorts(layout?.Outputs, false), false, false, -1, -1);
            remainingPortCount -= missingSchema.Inputs.Length + missingSchema.Outputs.Length;
            if (remainingPortCount < 0) throw new InvalidDataException("流程端口总数量超过限制。");
            return new NeutralNode(payload, guidValueOffset, nodeId, modelKey, typeKey, missingSchema);
        }
        if (propertyNames.Contains(STNodeSavedState.LegacyPlaceholderKey))
        {
            if (!allowMissingNodes)
                throw new InvalidDataException("旧占位结点的组件已恢复，请在编辑器中打开并重新保存后再编译。");
            // These are the ports present in the saved graph, not the newly
            // available implementation's ports. The editor rebuilds them on save.
            var savedSchema = new NeutralNodeSchema(type, [], [], false, false, -1, -1);
            return new NeutralNode(payload, guidValueOffset, nodeId, modelKey, typeKey, savedSchema);
        }
        NeutralNodeSchema schema;
        try
        {
            schema = SchemaCache.GetOrAdd(
                type,
                key => new Lazy<NeutralNodeSchema>(
                    () => CreateSchema(key),
                    isThreadSafe: true)).Value;
        }
        catch (Exception ex)
        {
            throw new FlowCompilationException(
                FlowCompilationError.UnknownNodeType,
                $"无法读取节点端口结构：{type.FullName}。",
                ex);
        }
        schema = RestoreHubPortSchema(schema, hubPortCount, remainingPortCount);
        remainingPortCount -= schema.Inputs.Length + schema.Outputs.Length;
        return new NeutralNode(
            payload,
            guidValueOffset,
            nodeId,
            modelKey,
            typeKey,
            schema);
    }

    private static NeutralNodeSchema RestoreHubPortSchema(
        NeutralNodeSchema schema,
        ReadOnlySpan<byte> countData,
        int remainingPortCount)
    {
        bool pairedHub = typeof(ISTNodeHub).IsAssignableFrom(schema.NodeType);
        bool inputHub = typeof(STNodeInHub).IsAssignableFrom(schema.NodeType);
        bool outputHub = typeof(STNodeOutHub).IsAssignableFrom(schema.NodeType);
        int inputCount = schema.Inputs.Length;
        int outputCount = schema.Outputs.Length;
        if (pairedHub || inputHub || outputHub)
        {
            if (countData.Length != sizeof(int))
                throw new InvalidDataException("动态节点缺少有效的端口数量。");
            int count = BitConverter.ToInt32(countData);
            if (count < 1 || count > remainingPortCount)
                throw new InvalidDataException($"动态节点端口数量无效或超过限制：{count}。");

            // Match the hub loaders: append ports up to the saved count, never
            // remove constructor-defined ports. Paired hubs grow both sides.
            if (pairedHub)
            {
                int added = Math.Max(0, count - inputCount);
                inputCount += added;
                outputCount += added;
            }
            else if (inputHub)
            {
                inputCount = Math.Max(inputCount, count);
            }
            else
            {
                outputCount = Math.Max(outputCount, count);
            }
        }
        if ((long)inputCount + outputCount > remainingPortCount)
            throw new InvalidDataException("流程端口总数量超过限制。");
        if (inputCount == schema.Inputs.Length && outputCount == schema.Outputs.Length)
            return schema;

        // Cache only the default schema by type; each node owns its expanded
        // shape. Do not invoke OnLoadNode/property setters or connection events.
        return schema with
        {
            Inputs = AppendHubPorts(schema.Inputs, inputCount),
            Outputs = AppendHubPorts(schema.Outputs, outputCount),
        };
    }

    private static NeutralPortSchema[] AppendHubPorts(NeutralPortSchema[] ports, int count)
    {
        if (count == ports.Length)
            return ports;
        if (ports.Length == 0 || ports[0].IsEmpty)
            throw new InvalidDataException("动态节点缺少默认汇聚端口。");
        var expanded = new NeutralPortSchema[count];
        ports.CopyTo(expanded, 0);
        for (int i = ports.Length; i < count; i++)
            expanded[i] = ports[0] with { LocalIndex = i };
        return expanded;
    }

    private static Type ResolveNodeType(
        string typeKey,
        string modelKey)
    {
        string cacheKey = $"{typeKey}\0{modelKey}";
        return NodeTypeCache.GetOrAdd(
            cacheKey,
            _ => ResolveNodeTypeCore(typeKey, modelKey));
    }

    private static Type ResolveNodeTypeCore(
        string typeKey,
        string modelKey)
    {
        // The live editor already registers node GUIDs. Older aliases and types
        // unavailable to that registry still use the discovery path below.
        if (typeKey.Length == 36 && Guid.TryParseExact(typeKey, "D", out Guid nodeId)
            && STNodeTypeRegistry.TryGetNodeType(nodeId.ToString("D"), string.Empty, out Type registeredType)
            && registeredType.GUID == nodeId)
        {
            return registeredType;
        }

        Type[] candidates = AppDomain.CurrentDomain
            .GetAssemblies()
            .Where(assembly => !assembly.IsDynamic)
            .SelectMany(GetLoadableNodeTypes)
            .ToArray();

        Type? resolved = candidates.FirstOrDefault(type =>
            string.Equals(
                type.GUID.ToString(),
                typeKey,
                StringComparison.OrdinalIgnoreCase));
        resolved ??= candidates.FirstOrDefault(type =>
            string.Equals(
                $"{type.Module.Name}|{type.FullName}",
                modelKey,
                StringComparison.Ordinal)
            || string.Equals(
                $"{type.Module.Name}|{type.Name}",
                modelKey,
                StringComparison.Ordinal));
        if (resolved == null)
            STNodeTypeRegistry.TryGetNodeType(typeKey, modelKey, out resolved);
        if (resolved == null)
        {
            throw new FlowCompilationException(
                FlowCompilationError.UnknownNodeType,
                $"无法解析节点类型：{modelKey} ({typeKey})。请恢复组件或删除、替换缺失结点后再运行。");
        }
        return resolved;
    }

    private static Type[] GetLoadableNodeTypes(Assembly assembly)
    {
        if (AssemblyNodeTypeCache.TryGetValue(assembly, out Type[]? cached))
            return cached;
        Type[] types;
        bool complete = true;
        try
        {
            // Reflect outside the cache callback/lock; dependency loading can re-enter discovery.
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // A later dependency load can make the remaining types available.
            complete = false;
            types = ex.Types
                .Where(type => type != null)
                .Cast<Type>()
                .ToArray();
        }
        catch
        {
            return Array.Empty<Type>();
        }

        // Keep metadata failures in the predicate visible, as they were before caching.
        Type[] nodes = types.Where(type => type != null && type.IsClass && !type.IsAbstract && typeof(STNode).IsAssignableFrom(type)).ToArray();
        return complete ? AssemblyNodeTypeCache.GetValue(assembly, _ => nodes) : nodes;
    }

    private static NeutralNodeSchema CreateSchema(Type type)
    {
        STNode? node = null;
        try
        {
            node = (STNode?)Activator.CreateInstance(
                type,
                nonPublic: true);
            if (node == null)
                throw new InvalidOperationException("节点构造函数返回空。");
            node.Create();
            STNodeOption[] inputs = node.GetAllInputOptions();
            STNodeOption[] outputs = node.GetAllOutputOptions();
            int primaryStartOutputIndex = -1;
            int primaryEndInputIndex = -1;
            if (node is BaseStartNode start)
            {
                primaryStartOutputIndex = Array.FindIndex(
                    outputs,
                    option => ReferenceEquals(
                        option,
                        start.m_op_start));
            }
            if (node is CVEndNode end)
            {
                primaryEndInputIndex = Array.FindIndex(
                    inputs,
                    option => ReferenceEquals(
                        option,
                        end.m_in_start));
            }
            return new NeutralNodeSchema(
                type,
                inputs.Select((option, index) =>
                    new NeutralPortSchema(
                        IsInput: true,
                        index,
                        option.DataType,
                        option.Text,
                        ReferenceEquals(
                            option,
                            STNodeOption.Empty))).ToArray(),
                outputs.Select((option, index) =>
                    new NeutralPortSchema(
                        IsInput: false,
                        index,
                        option.DataType,
                        option.Text,
                        ReferenceEquals(
                            option,
                            STNodeOption.Empty))).ToArray(),
                typeof(BaseStartNode).IsAssignableFrom(type),
                typeof(CVEndNode).IsAssignableFrom(type),
                primaryStartOutputIndex,
                primaryEndInputIndex);
        }
        finally
        {
            if (node is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private static List<NeutralPort> BuildOptionsByIndex(
        IReadOnlyList<NeutralNode> nodes)
    {
        var options = new List<NeutralPort>();
        bool hasSharedEmpty = false;
        foreach (NeutralNode node in nodes)
        {
            AddPorts(node.Inputs);
            AddPorts(node.Outputs);
        }
        return options;

        void AddPorts(NeutralPort[] ports)
        {
            foreach (NeutralPort port in ports)
            {
                if (port.Schema.IsEmpty)
                {
                    if (hasSharedEmpty)
                        continue;
                    hasSharedEmpty = true;
                }
                options.Add(port);
            }
        }
    }

    private static Dictionary<NeutralPort, long> BuildOptionIndices(
        IReadOnlyList<NeutralNode> nodes)
    {
        var options = new Dictionary<NeutralPort, long>();
        long nextIndex = 0;
        long? sharedEmptyIndex = null;
        foreach (NeutralNode node in nodes)
        {
            foreach (NeutralPort port in node.Inputs.Concat(node.Outputs))
            {
                if (port.Schema.IsEmpty)
                {
                    sharedEmptyIndex ??= nextIndex++;
                    options.Add(port, sharedEmptyIndex.Value);
                }
                else
                {
                    options.Add(port, nextIndex++);
                }
            }
        }
        return options;
    }

    private static void ValidateConnection(
        NeutralConnection connection,
        Dictionary<NeutralNode, int>? nodeIndices)
    {
        if (connection.Output.IsInput
            || !connection.Input.IsInput
            || connection.Output.Schema.IsEmpty
            || connection.Input.Schema.IsEmpty
            || ReferenceEquals(
                connection.Output.Node,
                connection.Input.Node)
            || (nodeIndices != null
                && (!nodeIndices.ContainsKey(connection.Output.Node)
                    || !nodeIndices.ContainsKey(connection.Input.Node))))
        {
            throw new InvalidDataException("流程连接方向无效。");
        }
    }

    private static byte[] ReadBounded(Stream source, int maximumLength, uint sizeHint, out int length)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(InflateChunkLength);
        byte[]? spill = null;
        length = 0;
        try
        {
            while (true)
            {
                bool fits = buffer.Length - length >= InflateChunkLength;
                // Probe into scratch space when the next read might be EOF or fit without growing.
                byte[] destination = fits ? buffer : (spill ??= ArrayPool<byte>.Shared.Rent(InflateChunkLength));
                int read = source.Read(destination, fits ? length : 0, InflateChunkLength);
                if (read == 0)
                    return buffer;

                int requiredLength = length + read;
                if (requiredLength > maximumLength)
                    throw new InvalidDataException("解压后的流程数据超过限制。");

                if (!fits)
                {
                    if (requiredLength > buffer.Length)
                    {
                        int capacity = Math.Min(buffer.Length * 2, maximumLength);
                        // The footer can shrink an unpooled allocation once real bytes require it.
                        // It cannot increase capacity or change length validation.
                        if (buffer.Length >= MaximumPooledInflateLength && sizeHint >= requiredLength && sizeHint < capacity)
                            capacity = (int)sizeHint;
                        byte[] expanded = capacity <= MaximumPooledInflateLength
                            ? ArrayPool<byte>.Shared.Rent(capacity)
                            : GC.AllocateUninitializedArray<byte>(capacity);
                        buffer.AsSpan(0, length).CopyTo(expanded);
                        ReleaseInflateBuffer(buffer, length);
                        buffer = expanded;
                    }
                    destination.AsSpan(0, read).CopyTo(buffer.AsSpan(length));
                }
                length = requiredLength;
            }
        }
        catch
        {
            // A failed read can touch the destination before throwing.
            ReleaseInflateBuffer(buffer, Math.Min(length + InflateChunkLength, buffer.Length));
            throw;
        }
        finally
        {
            if (spill != null)
                ReleaseInflateBuffer(spill, InflateChunkLength);
        }
    }

    private static void ReleaseInflateBuffer(byte[] buffer, int length)
    {
        if (buffer.Length > MaximumPooledInflateLength)
            return;

        buffer.AsSpan(0, length).Clear();
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private static int ReadCount(
        Stream stream,
        int maximum,
        string name)
    {
        int value = ReadInt32(stream);
        if (value < 0 || value > maximum)
            throw new InvalidDataException($"{name}数量无效：{value}。");
        return value;
    }

    private static float ReadSingle(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[sizeof(float)];
        ReadBytes(stream, bytes);
        return BitConverter.ToSingle(bytes);
    }

    private static int ReadInt32(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        ReadBytes(stream, bytes);
        return BitConverter.ToInt32(bytes);
    }

    private static long ReadInt64(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        ReadBytes(stream, bytes);
        return BitConverter.ToInt64(bytes);
    }

    private static byte[] ReadBytes(Stream stream, int count)
    {
        byte[] value = new byte[count];
        ReadBytes(stream, value);
        return value;
    }

    private static void ReadBytes(Stream stream, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            int read = stream.Read(destination);
            if (read <= 0)
                throw new EndOfStreamException("流程数据意外结束。");
            destination = destination[read..];
        }
    }

    private static string ReadByteLengthString(
        byte[] data,
        ref int offset,
        string name)
    {
        if (offset >= data.Length)
            throw new InvalidDataException($"{name}缺失。");
        int length = data[offset++];
        return Encoding.UTF8.GetString(
            ReadBytes(data, ref offset, length, name));
    }

    private static int ReadInt32(
        byte[] data,
        ref int offset,
        string name)
    {
        return BitConverter.ToInt32(
            ReadBytes(
                data,
                ref offset,
                sizeof(int),
                name));
    }

    private static ReadOnlySpan<byte> ReadBytes(
        byte[] data,
        scoped ref int offset,
        int length,
        string name)
    {
        if (length < 0
            || offset < 0
            || offset > data.Length - length)
        {
            throw new InvalidDataException(
                $"{name}长度无效：{length}。");
        }
        ReadOnlySpan<byte> value = data.AsSpan(offset, length);
        offset += length;
        return value;
    }

    private static void WriteLengthPrefixed(
        Stream stream,
        byte[] value)
    {
        byte[] length = BitConverter.GetBytes(value.Length);
        stream.Write(length, 0, length.Length);
        stream.Write(value, 0, value.Length);
    }
}

internal sealed class NeutralCanvas
{
    public NeutralCanvas(
        float canvasOffsetX,
        float canvasOffsetY,
        float canvasScale)
    {
        CanvasOffsetX = canvasOffsetX;
        CanvasOffsetY = canvasOffsetY;
        CanvasScale = canvasScale;
    }

    public float CanvasOffsetX { get; }

    public float CanvasOffsetY { get; }

    public float CanvasScale { get; }

    public List<NeutralNode> Nodes { get; } = new();

    public List<NeutralConnection> Connections { get; } = new();
}

internal sealed class NeutralNode
{
    public NeutralNode(
        byte[] payload,
        int guidValueOffset,
        Guid nodeId,
        string modelKey,
        string typeKey,
        NeutralNodeSchema schema)
    {
        Payload = payload;
        GuidValueOffset = guidValueOffset;
        NodeId = nodeId;
        ModelKey = modelKey;
        TypeKey = typeKey;
        Schema = schema;
        Inputs = schema.Inputs
            .Select(port => new NeutralPort(this, port))
            .ToArray();
        Outputs = schema.Outputs
            .Select(port => new NeutralPort(this, port))
            .ToArray();
    }

    public byte[] Payload { get; }

    public int GuidValueOffset { get; }

    public Guid NodeId { get; }

    public string ModelKey { get; }

    public string TypeKey { get; }

    public NeutralNodeSchema Schema { get; }

    public NeutralPort[] Inputs { get; }

    public NeutralPort[] Outputs { get; }

    public NeutralNode WithNodeId(Guid nodeId)
    {
        byte[] payload = (byte[])Payload.Clone();
        nodeId.ToByteArray().CopyTo(payload, GuidValueOffset);
        return new NeutralNode(
            payload,
            GuidValueOffset,
            nodeId,
            ModelKey,
            TypeKey,
            Schema);
    }
}

internal sealed record NeutralNodeSchema(
    Type NodeType,
    NeutralPortSchema[] Inputs,
    NeutralPortSchema[] Outputs,
    bool IsStart,
    bool IsEnd,
    int PrimaryStartOutputIndex,
    int PrimaryEndInputIndex);

internal sealed record NeutralPortSchema(
    bool IsInput,
    int LocalIndex,
    Type DataType,
    string Text,
    bool IsEmpty)
{
    public bool IsLoop =>
        typeof(CVLoopCFC).IsAssignableFrom(DataType);
}

internal sealed class NeutralPort
{
    public NeutralPort(
        NeutralNode node,
        NeutralPortSchema schema)
    {
        Node = node;
        Schema = schema;
    }

    public NeutralNode Node { get; }

    public NeutralPortSchema Schema { get; }

    public bool IsInput => Schema.IsInput;

    public int LocalIndex => Schema.LocalIndex;

    public Type DataType => Schema.DataType;
}

internal sealed record NeutralConnection(
    NeutralPort Output,
    NeutralPort Input);

internal sealed class NeutralConnectionComparer :
    IEqualityComparer<NeutralConnection>
{
    public static NeutralConnectionComparer Instance { get; } = new();

    public bool Equals(
        NeutralConnection? x,
        NeutralConnection? y)
    {
        return x != null
            && y != null
            && ReferenceEquals(x.Output, y.Output)
            && ReferenceEquals(x.Input, y.Input);
    }

    public int GetHashCode(NeutralConnection obj)
    {
        return HashCode.Combine(obj.Output, obj.Input);
    }
}
