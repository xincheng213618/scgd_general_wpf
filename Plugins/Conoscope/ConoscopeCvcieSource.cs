using ColorVision.FileIO;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Conoscope;

/// <summary>Reads the embedded XYZ planes from one verified CVCIE revision.</summary>
internal sealed partial class ConoscopeCvcieSource : IDisposable
{
    private readonly string path;
    private readonly FileRevision? revision;
    private readonly int rows;
    private readonly int cols;
    private readonly long planeBytes;
    private readonly long payloadStart;
    private FileStream? stream;

    public float[] Exposure { get; }

    public ConoscopeCvcieSource(string fileName)
    {
        path = Path.GetFullPath(fileName);
        FileStream source = File.OpenRead(path);
        try
        {
            revision = FileRevision.Read(source);
            int headerEnd = CVFileUtil.ReadCIEFileHeader(source, out CVCIEFile header);
            using (header)
            {
                if (headerEnd <= 0 || header.Rows <= 0 || header.Cols <= 0)
                    throw new InvalidDataException(Properties.Resources.CvcieInvalidHeader);
                if (header.Bpp != 32)
                    throw new InvalidDataException(string.Format(Properties.Resources.CvcieRequiresFloat32, header.Bpp));
                if (header.Channels < 3)
                    throw new InvalidDataException(string.Format(Properties.Resources.CvcieRequiresColorChannels, header.Channels));

                long pixels = (long)header.Rows * header.Cols;
                if (pixels > long.MaxValue / sizeof(float) / header.Channels)
                    throw new InvalidDataException(Properties.Resources.CvcieChannelDataTooLarge);
                long bytes = pixels * sizeof(float);
                source.Position = headerEnd;
                Span<byte> prefix = stackalloc byte[sizeof(long)];
                source.ReadExactly(prefix[..(header.Version == 2 ? sizeof(long) : sizeof(int))]);
                long declared = header.Version == 2 ? BinaryPrimitives.ReadInt64LittleEndian(prefix) : BinaryPrimitives.ReadInt32LittleEndian(prefix);
                if (declared < bytes * header.Channels || declared > source.Length - source.Position)
                    throw new InvalidDataException(Properties.Resources.CvcieIncompleteXyzData);

                rows = header.Rows;
                cols = header.Cols;
                planeBytes = bytes;
                payloadStart = source.Position;
                Exposure = header.Exp;
            }
            stream = source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public void ReleaseForPreview()
    {
        // Keep the original handle on volumes that cannot verify a reopened revision.
        if (revision == null) return;
        stream?.Dispose();
        stream = null;
    }

    public unsafe Mat ReadChannel(int channel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileStream source = stream ??= ReopenVerified();
        source.Position = checked(payloadStart + planeBytes * channel);
        Mat? plane = new(rows, cols, MatType.CV_32FC1);
        try
        {
            nint data = plane.Data;
            if (data == 0 || plane.Step() != (long)cols * sizeof(float))
                throw new InvalidOperationException(Properties.Resources.CvcieChannelBufferNotContiguous);
            int blockBytes = token.CanBeCanceled ? 81920 : 1024 * 1024;
            for (long offset = 0; offset < planeBytes;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(blockBytes, planeBytes - offset);
                source.ReadExactly(new Span<byte>((byte*)data + offset, count));
                offset += count;
            }
            token.ThrowIfCancellationRequested();
            Mat result = plane;
            plane = null;
            return result;
        }
        finally { plane?.Dispose(); }
    }

    private FileStream ReopenVerified()
    {
        FileStream? reopened = null;
        try
        {
            reopened = File.OpenRead(path);
            if (FileRevision.Read(reopened) != revision)
                throw new IOException(string.Format(Properties.Resources.CvcieFileChanged, path));
            return reopened;
        }
        catch
        {
            reopened?.Dispose();
            throw;
        }
    }

    public void Dispose() => stream?.Dispose();

    // Last-write timestamps can be preserved on replacement or restored after an edit.
    private readonly record struct FileRevision(ulong Volume, ulong IdLow, ulong IdHigh, long ChangeTime, long Length)
    {
        internal static unsafe FileRevision? Read(FileStream source)
        {
            SafeFileHandle handle = source.SafeFileHandle;
            return GetFileId(handle, 18 /* FileIdInfo */, out FileId id, (uint)sizeof(FileId))
                && GetBasicInfo(handle, 0 /* FileBasicInfo */, out FileBasicInfo info, (uint)sizeof(FileBasicInfo))
                && (id.Low != 0 || id.High != 0) && info.ChangeTime != 0
                ? new(id.Volume, id.Low, id.High, info.ChangeTime, source.Length)
                : null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId
    {
        public ulong Volume, Low, High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileId(SafeFileHandle handle, int infoClass, out FileId info, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetBasicInfo(SafeFileHandle handle, int infoClass, out FileBasicInfo info, uint size);
}
