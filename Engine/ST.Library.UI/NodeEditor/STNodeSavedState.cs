using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ST.Library.UI.NodeEditor;

/// <summary>Opaque STND v1 node data, independent of the original node assembly.</summary>
public sealed class STNodeSavedState
{
    public const string PortLayoutKey = "__STNode.PortLayout";
    public const string LegacyPlaceholderKey = "__STNode.LegacyPlaceholder";
    public const string LegacyConnectionsKey = "__STNode.LegacyConnections";
    public string ModelKey { get; }
    public string TypeKey { get; }
    public Dictionary<string, byte[]> Properties { get; }

    private STNodeSavedState(string modelKey, string typeKey, Dictionary<string, byte[]> properties)
    {
        ModelKey = modelKey;
        TypeKey = typeKey;
        Properties = properties;
    }

    public static STNodeSavedState Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Parse(data.AsSpan());
    }

    internal static STNodeSavedState Parse(ReadOnlySpan<byte> data)
    {
        string model = ReadText(ref data, ReadLengthByte(ref data));
        string type = ReadText(ref data, ReadLengthByte(ref data));
        var properties = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        while (!data.IsEmpty)
        {
            string name = ReadText(ref data, ReadLengthInt32(ref data));
            byte[] value = ReadBytes(ref data, ReadLengthInt32(ref data)).ToArray();
            if (!properties.TryAdd(name, value))
                throw new InvalidDataException($"节点数据包含重复属性：{name}");
        }
        return new STNodeSavedState(model, type, properties);
    }

    private static string ReadText(ref ReadOnlySpan<byte> data, int length) =>
        Encoding.UTF8.GetString(ReadBytes(ref data, length));

    private static byte ReadLengthByte(ref ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            ThrowTruncatedLength();
        byte length = data[0];
        data = data[1..];
        return length;
    }

    private static int ReadLengthInt32(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < sizeof(int))
            ThrowTruncatedLength();
        int length = BinaryPrimitives.ReadInt32LittleEndian(data);
        data = data[sizeof(int)..];
        return length;
    }

    // ReadExactly supplies the same localized EOF exception as BinaryReader.
    private static void ThrowTruncatedLength() => Stream.Null.ReadExactly(stackalloc byte[1]);

    private static ReadOnlySpan<byte> ReadBytes(ref ReadOnlySpan<byte> data, int length)
    {
        if (length < 0 || length > data.Length)
            throw new InvalidDataException("节点属性长度无效。");
        ReadOnlySpan<byte> value = data[..length];
        data = data[length..];
        return value;
    }

    public static byte[] Write(string modelKey, string typeKey, IReadOnlyDictionary<string, byte[]> properties)
    {
        int modelLength = GetHeaderByteCount(modelKey);
        int typeLength = GetHeaderByteCount(typeKey);
        int payloadLength = 2 + modelLength + typeLength;
        foreach (var property in properties)
            payloadLength = checked(payloadLength + 2 * sizeof(int) + Encoding.UTF8.GetByteCount(property.Key) + property.Value.Length);

        byte[] data = GC.AllocateUninitializedArray<byte>(payloadLength);
        Span<byte> remaining = data;
        WriteHeader(ref remaining, modelKey, modelLength);
        WriteHeader(ref remaining, typeKey, typeLength);
        foreach (var property in properties)
        {
            int nameLength = Encoding.UTF8.GetBytes(property.Key, remaining[sizeof(int)..]);
            BinaryPrimitives.WriteInt32LittleEndian(remaining, nameLength);
            remaining = remaining[(sizeof(int) + nameLength)..];
            BinaryPrimitives.WriteInt32LittleEndian(remaining, property.Value.Length);
            property.Value.AsSpan().CopyTo(remaining[sizeof(int)..]);
            remaining = remaining[(sizeof(int) + property.Value.Length)..];
        }

        if (!remaining.IsEmpty)
            throw new InvalidOperationException("节点属性在保存过程中发生变化。");
        return data;
    }

    private static int GetHeaderByteCount(string text)
    {
        int length = Encoding.UTF8.GetByteCount(text);
        if (length > byte.MaxValue)
            throw new InvalidDataException("节点类型名称过长。");
        return length;
    }

    private static void WriteHeader(ref Span<byte> destination, string text, int length)
    {
        destination[0] = (byte)length;
        Encoding.UTF8.GetBytes(text, destination.Slice(1, length));
        destination = destination[(1 + length)..];
    }

    internal STNode CreateNode()
    {
        STNodeTypeRegistry.TryGetNodeType(TypeKey, ModelKey, out Type type);
        if (type == null)
            return new STMissingNode(this);
        var node = (STNode)Activator.CreateInstance(type);
        node.Create();
        node.OnLoadNode(Properties);
        return node;
    }

    // Some early copies kept the source instance ID. Raw STND wires address
    // ports by position, so only those copies need a new ID. An archive, on
    // the other hand, uses IDs as references and cannot be disambiguated.
    public static IEnumerable<(int Index, Guid NewId)> GetDuplicateIdRepairs(IEnumerable<Guid> ids, bool legacy)
    {
        var reserved = new HashSet<Guid>();
        List<(int Index, Guid Id)> duplicates = null;
        int index = 0;
        foreach (Guid id in ids)
        {
            if (!reserved.Add(id))
            {
                if (!legacy || id == Guid.Empty)
                    throw new InvalidDataException("流程中存在重复的结点标识。");
                (duplicates ??= new()).Add((index, id));
            }
            index++;
        }
        if (duplicates == null) yield break;

        // Reserve even the IDs after a duplicate. The editor, catalog and
        // subsequent reads of the same bytes must all agree on the new IDs.
        foreach (var duplicate in duplicates)
        {
            int attempt = 0;
            Guid replacement;
            do
            {
                replacement = DeriveInstanceId(duplicate.Id, duplicate.Index, attempt++);
            } while (replacement == Guid.Empty || !reserved.Add(replacement));
            yield return (duplicate.Index, replacement);
        }
    }

    private static Guid DeriveInstanceId(Guid id, int index, int attempt)
    {
        Span<byte> seed = stackalloc byte[24];
        id.TryWriteBytes(seed);
        BinaryPrimitives.WriteInt32LittleEndian(seed[16..], index);
        BinaryPrimitives.WriteInt32LittleEndian(seed[20..], attempt);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(seed, digest);
        return new Guid(digest[..16]);
    }

    public STNodePortLayout ReadPortLayout() =>
        ReadPortLayout(Properties) ?? STNodeTypeRegistry.GetLegacyPortLayout(ModelKey);

    public static STNodePortLayout ReadPortLayout(IReadOnlyDictionary<string, byte[]> properties)
    {
        if (!properties.TryGetValue(PortLayoutKey, out byte[] data))
            return null;
        try
        {
            var layout = JsonSerializer.Deserialize<STNodePortLayout>(data);
            if (layout == null || layout.Version != 1 || layout.Inputs == null || layout.Outputs == null
                || (long)layout.Inputs.Length + layout.Outputs.Length > 100_000
                || layout.Inputs.Concat(layout.Outputs).Any(port => port == null))
                throw new InvalidDataException("节点端口记录无效或超过限制。");
            return layout;
        }
        catch (JsonException ex) { throw new InvalidDataException("节点端口记录无效。", ex); }
    }

    internal static byte[] CapturePortLayout(STNode node) => JsonSerializer.SerializeToUtf8Bytes(new STNodePortLayout
    {
        Title = node.Title,
        Inputs = Capture(node.GetAllInputOptions()),
        Outputs = Capture(node.GetAllOutputOptions())
    });

    private static STNodeSavedPort[] Capture(STNodeOption[] ports) => ports.Select(port => new STNodeSavedPort
    {
        Name = port.Text,
        TypeName = port.DataType?.FullName,
        IsSingle = port.IsSingle,
        IsEmpty = ReferenceEquals(port, STNodeOption.Empty)
    }).ToArray();
}

public sealed class STNodePortLayout
{
    public int Version { get; init; } = 1;
    public string Title { get; init; }
    public STNodeSavedPort[] Inputs { get; init; }
    public STNodeSavedPort[] Outputs { get; init; }
}

public sealed class STNodeSavedPort
{
    public string Name { get; init; }
    public string TypeName { get; init; }
    public bool IsSingle { get; init; }
    public bool IsEmpty { get; init; }
}
