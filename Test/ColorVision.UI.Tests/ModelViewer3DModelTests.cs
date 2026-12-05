using ColorVision.ImageEditor.EditorTools.ThreeD;
using HelixToolkit.SharpDX.Assimp;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public class ModelViewer3DModelTests
{
    [Fact]
    public async Task ExportScope_UsesOriginalMaterialsAndRestoresTheDisplayedMode()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"ColorVision.ModelViewer.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string modelPath = Path.Combine(directory, "triangle.obj");
        string materialPath = Path.Combine(directory, "triangle.mtl");

        try
        {
            await File.WriteAllTextAsync(materialPath, "newmtl Red\nKd 1.0 0.0 0.0\n");
            await File.WriteAllTextAsync(modelPath, "mtllib triangle.mtl\no Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl Red\nf 1 2 3\n");

            using ModelViewer3DModel model = await ModelViewer3DLoader.LoadAsync(modelPath, CancellationToken.None);
            var mesh = Assert.Single(model.Meshes);
            var originalMaterial = mesh.Material;
            Assert.NotNull(originalMaterial);

            model.ApplyRenderMode(ModelViewerRenderMode.Solid);
            Assert.NotSame(originalMaterial, mesh.Material);

            bool originalWasVisibleToExporter = model.WithOriginalMaterials(
                ModelViewerRenderMode.Solid,
                _ => ReferenceEquals(originalMaterial, mesh.Material));

            Assert.True(originalWasVisibleToExporter);
            Assert.NotSame(originalMaterial, mesh.Material);

            model.ApplyRenderMode(ModelViewerRenderMode.Textured);
            Assert.Same(originalMaterial, mesh.Material);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("stl")]
    [InlineData("obj")]
    public async Task ExportAsync_ReimportsTheSourceAndWritesAReadableModel(string format)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"ColorVision.ModelViewer.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string modelPath = Path.Combine(directory, "triangle.obj");
        string exportPath = Path.Combine(directory, $"result.{format}");

        try
        {
            await File.WriteAllTextAsync(modelPath, "o Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");

            ErrorCode result = await ModelViewer3DLoader.ExportAsync(modelPath, exportPath, format, CancellationToken.None);

            Assert.True(result.HasFlag(ErrorCode.Succeed));
            if (format == "obj")
            {
                Assert.Contains("mtllib result.mtl", File.ReadAllLines(exportPath));
                Assert.True(File.Exists(Path.Combine(directory, "result.mtl")));
            }

            using ModelViewer3DModel exported = await ModelViewer3DLoader.LoadAsync(exportPath, CancellationToken.None);
            Assert.Single(exported.Meshes);
            Assert.Empty(Directory.EnumerateDirectories(directory));
        }
        finally
        {
            foreach (string path in Directory.EnumerateFiles(directory)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task ObjExportRebasesExternalTextureFromNestedMaterialToTheFinalDirectory()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("ColorVision-ModelTexture-");
        DirectoryInfo source = root.CreateSubdirectory("source");
        DirectoryInfo materials = source.CreateSubdirectory("materials");
        DirectoryInfo output = root.CreateSubdirectory("output");
        string sourcePath = Path.Combine(source.FullName, "triangle.obj");
        string outputPath = Path.Combine(output.FullName, "result.obj");
        try
        {
            await File.WriteAllTextAsync(sourcePath, "mtllib materials/paint.mtl\no Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\n"
                + "vt 0 0\nvt 1 0\nvt 0 1\nusemtl Paint\nf 1/1 2/2 3/3\n");
            await File.WriteAllTextAsync(Path.Combine(materials.FullName, "paint.mtl"), "newmtl Paint\nKd 1 1 1\nmap_Kd texture.png\n");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 8, 16, 32, 255 }, 4)));
            using (FileStream texture = File.Create(Path.Combine(materials.FullName, "texture.png"))) encoder.Save(texture);
            using ModelViewer3DModel original = await ModelViewer3DLoader.LoadAsync(sourcePath, CancellationToken.None);
            Assert.Equal(1, original.Statistics.TextureCount);
            Assert.Empty(original.Statistics.MissingTexturePaths);

            ErrorCode status = await ModelViewer3DLoader.ExportAsync(sourcePath, outputPath, "obj", CancellationToken.None);

            Assert.True(status.HasFlag(ErrorCode.Succeed));
            Assert.Contains("map_Kd ../source/materials/texture.png", File.ReadAllLines(Path.Combine(output.FullName, "result.mtl")));
            using ModelViewer3DModel exported = await ModelViewer3DLoader.LoadAsync(outputPath, CancellationToken.None);
            Assert.Equal(1, exported.Statistics.TextureCount);
            Assert.Empty(exported.Statistics.MissingTexturePaths);
            Assert.Equal(original.Statistics.TriangleCount, exported.Statistics.TriangleCount);
        }
        finally
        {
            foreach (DirectoryInfo directory in new[] { output, materials, source, root })
            {
                foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
                directory.Delete();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObjExportFailurePreservesThePreviousFile(bool blockModel)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-ModelExport-");
        string source = Path.Combine(directory.FullName, "triangle.obj");
        string destination = Path.Combine(directory.FullName, "result.obj");
        string previousFile = blockModel ? Path.Combine(directory.FullName, "result.mtl") : destination;
        DirectoryInfo blockedTarget = directory.CreateSubdirectory(blockModel ? "result.obj" : "result.mtl");
        try
        {
            await File.WriteAllTextAsync(source, "o Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            await File.WriteAllTextAsync(previousFile, "previous export");

            ErrorCode? status = null;
            Exception? error = await Record.ExceptionAsync(async () =>
            {
                status = await ModelViewer3DLoader.ExportAsync(source, destination, "obj", CancellationToken.None);
            });

            Assert.Equal("previous export", await File.ReadAllTextAsync(previousFile));
            Assert.True(error is IOException or UnauthorizedAccessException
                || status is ErrorCode result && !result.HasFlag(ErrorCode.Succeed), error?.ToString());
            Assert.Equal(new[] { blockedTarget.FullName }, Directory.EnumerateDirectories(directory.FullName));
            Assert.Equal(new[] { previousFile, source }.Order(), Directory.EnumerateFiles(directory.FullName).Order());
        }
        finally
        {
            blockedTarget.Delete();
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
