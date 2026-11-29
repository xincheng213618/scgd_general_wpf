using ST.Library.UI.NodeEditor;
using System;
using System.IO;
using System.Text;

namespace ColorVision.Engine.Templates.Flow;

/// <summary>Updates persisted type identities without constructing nodes or rewriting their properties.</summary>
internal static class FlowNodeIdentityNormalizer
{
    internal static string Normalize(string dataBase64, out int updatedNodes, out int unresolvedNodes)
    {
        updatedNodes = 0;
        unresolvedNodes = 0;
        if (dataBase64.Length > ((FlowPackageStnValidator.MaximumStndLength + 2L) / 3 * 4))
            throw new InvalidDataException("流程数据超过 STND 大小限制。");

        byte[] body = FlowPackageStnValidator.ValidateAndDecompress(Convert.FromBase64String(dataBase64));
        using var reader = new BinaryReader(new MemoryStream(body));
        float x = reader.ReadSingle(), y = reader.ReadSingle(), scale = reader.ReadSingle();
        int nodeCount = reader.ReadInt32();
        long firstNodeOffset = reader.BaseStream.Position;
        byte[][]? payloads = null;
        for (int i = 0; i < nodeCount; i++)
        {
            ReadOnlySpan<byte> payload = ReadValidatedNode(reader, body);
            int guidOffset = 1 + payload[0];
            int propertyOffset = guidOffset + 1 + payload[guidOffset];
            string model = Encoding.UTF8.GetString(payload.Slice(1, payload[0]));
            string guid = Encoding.UTF8.GetString(payload.Slice(guidOffset + 1, payload[guidOffset]));
            if (!STNodeTypeRegistry.TryGetNodeType(guid, model, out Type type))
            {
                unresolvedNodes++;
                continue;
            }

            string currentModel = STNodeTypeRegistry.GetModelByType(type);
            string currentGuid = type.GUID.ToString();
            if (model == currentModel && guid == currentGuid)
                continue;

            byte[] modelBytes = Encoding.UTF8.GetBytes(currentModel);
            byte[] guidBytes = Encoding.UTF8.GetBytes(currentGuid);
            if (modelBytes.Length > byte.MaxValue || guidBytes.Length > byte.MaxValue)
                throw new InvalidDataException("当前节点类型标识超过 STND v1 长度限制。");

            int newGuidOffset = 1 + modelBytes.Length;
            int newPropertyOffset = newGuidOffset + 1 + guidBytes.Length;
            byte[] replacement = new byte[newPropertyOffset + payload.Length - propertyOffset];
            replacement[0] = (byte)modelBytes.Length;
            modelBytes.CopyTo(replacement.AsSpan(1));
            replacement[newGuidOffset] = (byte)guidBytes.Length;
            guidBytes.CopyTo(replacement.AsSpan(newGuidOffset + 1));
            // Keep opaque plugin properties, node IDs and option order byte-for-byte.
            payload[propertyOffset..].CopyTo(replacement.AsSpan(newPropertyOffset));
            (payloads ??= new byte[nodeCount][])[i] = replacement;
            updatedNodes++;
        }

        if (payloads == null)
            return dataBase64;

        // Only materialize unchanged payloads when the canvas must be written again.
        reader.BaseStream.Position = firstNodeOffset;
        for (int i = 0; i < nodeCount; i++)
        {
            ReadOnlySpan<byte> payload = ReadValidatedNode(reader, body);
            payloads[i] ??= payload.ToArray();
        }

        int connectionCount = reader.ReadInt32();
        var connections = new long[connectionCount];
        for (int i = 0; i < connectionCount; i++)
            connections[i] = reader.ReadInt64();
        using var output = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(output, payloads, connections, x, y, scale);
        return output.TryGetBuffer(out ArraySegment<byte> encoded)
            ? Convert.ToBase64String(encoded.AsSpan())
            : Convert.ToBase64String(output.ToArray());
    }

    private static ReadOnlySpan<byte> ReadValidatedNode(BinaryReader reader, byte[] body)
    {
        int length = reader.ReadInt32();
        int offset = (int)reader.BaseStream.Position;
        reader.BaseStream.Position += length;
        return body.AsSpan(offset, length);
    }
}
