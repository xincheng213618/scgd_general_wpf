#pragma warning disable CA1707
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ColorVision.UI.Tests
{
    public class STNodeCopyPasteTests
    {
        [Fact]
        public void CanvasLoad_UsesModelKeyWhenTypeGuidDoesNotMatch()
        {
            var original = new STNodeHub();
            original.Create();
            byte[] nodeData = original.GetSaveData();

            int guidLengthOffset = nodeData[0] + 1;
            int guidLength = nodeData[guidLengthOffset];
            byte[] replacementGuid = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString());
            Assert.Equal(guidLength, replacementGuid.Length);
            Array.Copy(replacementGuid, 0, nodeData, guidLengthOffset + 1, guidLength);

            var container = new CVNodeContainer();
            Assert.True(container.LoadAssembly(typeof(STNodeHub).Assembly));
            container.LoadCanvas(CreateCanvasData(nodeData));

            Assert.IsType<STNodeHub>(Assert.Single(container.Nodes.Cast<STNode>()));
        }

        [Fact]
        public void CanvasLoad_ResolvesMovedFullTypeNameBySuffix()
        {
            var original = new STNodeHub();
            original.Create();
            byte[] nodeData = ReplaceNodeIdentityForReadTest(
                original.GetSaveData(),
                "ST.Library.UI.dll|Legacy.Library.Nodes.STNodeHub",
                Guid.NewGuid().ToString());

            var container = new CVNodeContainer();
            Assert.True(container.LoadAssembly(typeof(STNodeHub).Assembly));
            container.LoadCanvas(CreateCanvasData(nodeData));

            Assert.IsType<STNodeHub>(Assert.Single(container.Nodes.Cast<STNode>()));
        }

        [Fact]
        public void CanvasLoad_StillReadsShortModelKey()
        {
            var original = new STNodeHub();
            original.Create();
            byte[] nodeData = ReplaceNodeIdentityForReadTest(
                original.GetSaveData(),
                "ST.Library.UI.dll|STNodeHub",
                Guid.NewGuid().ToString());

            var container = new CVNodeContainer();
            Assert.True(container.LoadAssembly(typeof(STNodeHub).Assembly));
            container.LoadCanvas(CreateCanvasData(nodeData));

            Assert.IsType<STNodeHub>(Assert.Single(container.Nodes.Cast<STNode>()));
        }

        [Fact]
        public void CanvasLoad_ReadsStreamsThatReturnPartialChunks()
        {
            var original = new STNodeHub();
            original.Create();
            byte[] canvas = CreateCanvasData(original.GetSaveData());
            var container = new CVNodeContainer();
            Assert.True(container.LoadAssembly(typeof(STNodeHub).Assembly));
            using var stream = new ChunkedReadStream(canvas, maximumChunkSize: 1);

            container.LoadCanvas(stream);

            Assert.IsType<STNodeHub>(Assert.Single(container.Nodes.Cast<STNode>()));
        }

        [Fact]
        public void CanvasLoad_DoesNotShiftOrdinalsForRepeatedEmptyOptions() => StaTest.Run(() =>
        {
            var source = new EmptyOptionFixtureNode();
            var target = new EmptyOptionFixtureNode();
            source.Create();
            target.Create();

            // The shared Empty option occupies index 0 once across all inputs and outputs.
            using var canvas = new MemoryStream();
            STNodeCanvasWriter.WriteRaw(canvas, [source.GetSaveData(), target.GetSaveData()], [(2L << 32) | 3], 0, 0, 1);

            using var container = new CVNodeContainer();
            Assert.True(container.LoadAssembly(typeof(EmptyOptionFixtureNode).Assembly));
            container.LoadCanvas(canvas.ToArray());

            var connection = Assert.Single(STNodeCanvasWriter.GetConnections(container.Nodes.Cast<STNode>()));
            Assert.Same(container.Nodes[0].GetAllOutputOptions()[1], connection.Output);
            Assert.Same(container.Nodes[1].GetAllInputOptions()[1], connection.Input);
        });

        [Fact]
        public void CanvasLoad_LateCorruptionDoesNotReplaceExistingContainerGraph()
        {
            var original = new STNodeHub();
            original.Create();
            var replacement = new STNodeInHub();
            replacement.Create();
            var container = new CVNodeContainer();
            Assert.True(container.LoadAssembly(typeof(STNodeHub).Assembly));
            container.LoadCanvas(CreateCanvasData(original.GetSaveData()));
            STNode existing = Assert.Single(container.Nodes.Cast<STNode>());
            byte[] replacementCanvas = CreateCanvasData(replacement.GetSaveData());
            Array.Resize(ref replacementCanvas, replacementCanvas.Length - 3);

            Assert.Throws<InvalidDataException>(() =>
                container.LoadCanvas(replacementCanvas));

            Assert.Single(container.Nodes.Cast<STNode>());
            Assert.Same(existing, container.Nodes[0]);
        }

        private static byte[] ReplaceNodeIdentityForReadTest(byte[] nodeData, string modelKey, string typeGuid)
        {
            int offset = 0;
            offset += nodeData[offset] + 1;
            offset += nodeData[offset] + 1;

            byte[] modelBytes = Encoding.UTF8.GetBytes(modelKey);
            byte[] guidBytes = Encoding.UTF8.GetBytes(typeGuid);
            Assert.True(modelBytes.Length <= byte.MaxValue);
            Assert.True(guidBytes.Length <= byte.MaxValue);

            using var stream = new MemoryStream();
            stream.WriteByte((byte)modelBytes.Length);
            stream.Write(modelBytes);
            stream.WriteByte((byte)guidBytes.Length);
            stream.Write(guidBytes);
            stream.Write(nodeData, offset, nodeData.Length - offset);
            return stream.ToArray();
        }

        private static byte[] CreateCanvasData(byte[] nodeData)
        {
            using var stream = new MemoryStream();
            stream.Write(STNodeConstant.NodeFlag);
            stream.WriteByte(STNodeConstant.Version);

            using (var gzip = new GZipStream(stream, CompressionMode.Compress, leaveOpen: true))
            {
                gzip.Write(BitConverter.GetBytes(0f));
                gzip.Write(BitConverter.GetBytes(0f));
                gzip.Write(BitConverter.GetBytes(1f));
                gzip.Write(BitConverter.GetBytes(1));
                gzip.Write(BitConverter.GetBytes(nodeData.Length));
                gzip.Write(nodeData);
                gzip.Write(BitConverter.GetBytes(0));
            }

            return stream.ToArray();
        }

        private sealed class ChunkedReadStream : Stream
        {
            private readonly MemoryStream inner;
            private readonly int maximumChunkSize;

            public ChunkedReadStream(byte[] data, int maximumChunkSize)
            {
                inner = new MemoryStream(data, writable: false);
                this.maximumChunkSize = maximumChunkSize;
            }

            public override bool CanRead => true;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position
            {
                get => inner.Position;
                set => inner.Position = value;
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return inner.Read(
                    buffer,
                    offset,
                    Math.Min(count, maximumChunkSize));
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                return inner.Seek(offset, origin);
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    inner.Dispose();
                base.Dispose(disposing);
            }
        }

        public sealed class EmptyOptionFixtureNode : STNode
        {
            protected override void OnCreate()
            {
                InputOptions.Add(STNodeOption.Empty);
                InputOptions.Add("Input", typeof(string), false);
                InputOptions.Add(STNodeOption.Empty);
                OutputOptions.Add(STNodeOption.Empty);
                OutputOptions.Add("Output", typeof(string), false);
                OutputOptions.Add(STNodeOption.Empty);
            }
        }

    }
}
