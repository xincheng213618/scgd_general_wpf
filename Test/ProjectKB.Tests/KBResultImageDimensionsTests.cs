using ColorVision.Engine;
using SqlSugar;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

namespace ProjectKB.Tests;

public sealed class KBResultImageDimensionsTests
{
    [Fact]
    public void TryPopulateReadsAndStoresExistingImageDimensions()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-Dimensions-{Guid.NewGuid():N}.png");
        try
        {
            SavePng(filePath, width: 17, height: 11);
            KBItemMaster result = new() { ResultImagFile = filePath };
            int databaseReads = 0;

            bool populated = KBResultImageDimensions.TryPopulate(result, _ =>
            {
                databaseReads++;
                return [];
            });

            Assert.True(populated);
            Assert.Equal(17, result.ImageWidth);
            Assert.Equal(11, result.ImageHeight);
            Assert.Equal(0, databaseReads);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public void SaveUsesTheExplicitImageReaderAndLeavesMissingScopedDimensionsUnset()
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("ProjectKB-ScopedDimensions-");
        const int batchId = 31;
        string missingImage = Path.Combine(files.FullName, "capture.cvcie");
        try
        {
            using var original = Open("original");
            using var replacement = Open("replacement");
            int originalId = Seed(original, """{"width":17,"height":11}""");
            int replacementId = Seed(replacement, """{"width":53,"height":31}""");
            Assert.Equal(originalId, replacementId);
            var config = new ViewResultManagerConfig { AutoRefresh = false };
            using var manager = new ViewResultManager(config, Open("kb-results"));
            KBItemMaster first = NewResult("scoped-original");
            int originalReads = 0;
            manager.Save(first, readMeasureResults: requestedBatch =>
            {
                Assert.Equal(batchId, requestedBatch);
                originalReads++;
                return original.Queryable<MeasureResultImgModel>().Where(image => image.BatchId == requestedBatch).ToList();
            });
            manager.Save(NewResult("empty-scoped"), readMeasureResults: _ => []);
            manager.Save(NewResult("failed-scoped"), readMeasureResults: _ => throw new InvalidOperationException("Fixture reader unavailable."));

            manager.LoadAll();

            Assert.Equal(1, originalReads);
            var saved = manager.ViewResluts.Single(row => row.SN == "scoped-original");
            Assert.Equal(first.Id, saved.Id);
            Assert.Equal(17, saved.ImageWidth);
            Assert.Equal(11, saved.ImageHeight);
            Assert.All(manager.ViewResluts.Where(row => row.Id != first.Id), row =>
            {
                Assert.Null(row.ImageWidth);
                Assert.Null(row.ImageHeight);
            });
            Assert.Equal(3, manager.ViewResluts.Count);
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles())
                file.Delete();
            files.Delete();
        }

        KBItemMaster NewResult(string serialNumber) => new() { BatchId = batchId, SN = serialNumber, ResultImagFile = missingImage };

        SqlSugarClient Open(string name) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(files.FullName, name + ".db")};Pooling=False;Default Timeout=5",
            DbType = SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute
        });

        int Seed(SqlSugarClient database, string metadata)
        {
            database.CodeFirst.InitTables<MeasureResultImgModel>();
            return database.Insertable(new MeasureResultImgModel
            {
                BatchId = batchId, FileUrl = missingImage, ImgFrameInfo = metadata, CreateDate = DateTime.Now
            }).ExecuteReturnIdentity();
        }
    }

    [Fact]
    public void HistoricalPreviewOnlyRecoversAndPersistsDimensionsForTheExactBatch()
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("ProjectKB-HistoryDimensions-");
        const string recordedCode = "original-run";
        string missingImage = Path.Combine(files.FullName, "annotation.png");
        try
        {
            int batchId = Seed("original", recordedCode, """{"width":17,"height":11}""");
            int replacementId = Seed("replacement", "Original-run", """{"width":53,"height":31}""");
            Assert.Equal(batchId, replacementId);

            using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, Open("kb-results"));
            manager.Save(new KBItemMaster { BatchId = batchId, Code = recordedCode, ResultImagFile = missingImage }, readMeasureResults: _ => []);
            manager.LoadAll();
            KBItemMaster history = Assert.Single(manager.ViewResluts);

            var unowned = ProjectKBWindow.LoadResultImagePresentation(history, readMeasureResults: null, openHistoricalDatabase: () => Open("replacement"));
            Assert.Null(unowned.Bitmap);
            Assert.Equal((0, 0), (unowned.Width, unowned.Height));
            Assert.False(manager.UpdateImageDimensions(history, unowned.Width, unowned.Height));
            manager.LoadAll();
            history = Assert.Single(manager.ViewResluts);
            Assert.Null(history.ImageWidth);
            Assert.Null(history.ImageHeight);

            int opens = 0;
            var owned = ProjectKBWindow.LoadResultImagePresentation(history, readMeasureResults: null,
                openHistoricalDatabase: () => Open(++opens == 1 ? "original" : "replacement"));
            Assert.Equal(1, opens);
            Assert.Null(owned.Bitmap);
            Assert.Equal((17, 11), (owned.Width, owned.Height));
            Assert.True(manager.UpdateImageDimensions(history, owned.Width, owned.Height));

            manager.LoadAll();
            KBItemMaster recovered = Assert.Single(manager.ViewResluts);
            Assert.Equal(17, recovered.ImageWidth);
            Assert.Equal(11, recovered.ImageHeight);
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }

        SqlSugarClient Open(string name) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(files.FullName, name + ".db")};Pooling=False;Default Timeout=5",
            DbType = SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        int Seed(string databaseName, string batchCode, string metadata)
        {
            using var db = Open(databaseName);
            db.CodeFirst.InitTables<MeasureBatchModel>();
            db.CodeFirst.InitTables<MeasureResultImgModel>();
            int id = db.Insertable(new MeasureBatchModel { Code = batchCode, Name = batchCode }).ExecuteReturnIdentity();
            db.Insertable(new MeasureResultImgModel
            {
                BatchId = id, FileUrl = missingImage, ImgFrameInfo = metadata, CreateDate = DateTime.Now,
            }).ExecuteCommand();
            return id;
        }
    }

    [Theory]
    [InlineData("{\"width\":0,\"height\":11}", 71, 43)]
    [InlineData("{\"width\":13,\"height\":11}", 0, 0)]
    [InlineData("{\"width\":71,\"height\":43}", 71, 43)]
    public void HistoricalPreviewAndSaveRequireOneValidSizeForTheExactFile(string firstMetadata, int expectedWidth, int expectedHeight)
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("ProjectKB-DuplicateImageDimensions-");
        string exactPath = Path.Combine(files.FullName, "annotation.png");
        const string batchCode = "same-batch";
        try
        {
            int batchId;
            using (SqlSugarClient db = Open("images"))
            {
                db.CodeFirst.InitTables<MeasureBatchModel, MeasureResultImgModel>();
                batchId = db.Insertable(new MeasureBatchModel { Code = batchCode, Name = batchCode }).ExecuteReturnIdentity();
                db.Insertable(new[]
                {
                    new MeasureResultImgModel { BatchId = batchId, FileUrl = exactPath, ImgFrameInfo = firstMetadata },
                    new MeasureResultImgModel { BatchId = batchId, FileUrl = Path.Combine(files.FullName, ".", "annotation.png"), ImgFrameInfo = """{"width":71,"height":43}""" },
                    new MeasureResultImgModel { BatchId = batchId, FileUrl = Path.Combine(files.FullName, "other.png"), ImgFrameInfo = """{"width":23,"height":29}""" }
                }).ExecuteCommand();
            }

            var stored = new KBItemMaster { BatchId = batchId, Code = batchCode, ResultImagFile = exactPath };
            var presentation = ProjectKBWindow.LoadResultImagePresentation(stored, readMeasureResults: null, openHistoricalDatabase: () => Open("images"));
            Assert.Null(presentation.Bitmap);
            Assert.Equal((expectedWidth, expectedHeight), (presentation.Width, presentation.Height));

            var source = new KBFlowResultSource(() => Open("images"), batchId, batchCode);
            using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, Open("results"));
            manager.Save(stored, source.GetImages);
            manager.LoadAll();
            KBItemMaster actual = Assert.Single(manager.ViewResluts);
            Assert.Equal(expectedWidth == 0 ? null : expectedWidth, actual.ImageWidth);
            Assert.Equal(expectedHeight == 0 ? null : expectedHeight, actual.ImageHeight);
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles())
                file.Delete();
            files.Delete();
        }

        SqlSugarClient Open(string name) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(files.FullName, name + ".db")};Pooling=False;Default Timeout=5",
            DbType = SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void HistoricalPreviewWithoutBatchCodeDoesNotOpenTheCurrentDatabase(string? code)
    {
        var history = new KBItemMaster { BatchId = 31, Code = code! };
        int opens = 0;
        var presentation = ProjectKBWindow.LoadResultImagePresentation(history, readMeasureResults: null, openHistoricalDatabase: () =>
        {
            opens++;
            throw new InvalidOperationException("Historical database should not be opened.");
        });

        Assert.Equal(0, opens);
        Assert.Equal((0, 0), (presentation.Width, presentation.Height));
        Assert.Null(presentation.Bitmap);
    }

    [Fact]
    public void TryPopulatePreservesPersistedDimensionsAfterImageDeletion()
    {
        KBItemMaster result = new()
        {
            ResultImagFile = @"Z:\deleted\historical.png",
            ImageWidth = 9680,
            ImageHeight = 5460,
        };

        bool populated = KBResultImageDimensions.TryPopulate(result);

        Assert.False(populated);
        Assert.Equal(9680, result.ImageWidth);
        Assert.Equal(5460, result.ImageHeight);
    }

    [Fact]
    public void TryLoadResultBitmapAllowsConcurrentReadersAndReleasesSourceFile()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-SharedImage-{Guid.NewGuid():N}.png");
        try
        {
            SavePng(filePath, width: 17, height: 11);
            WriteableBitmap? bitmap;

            using (FileStream concurrentReader = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                bitmap = ProjectKBWindow.TryLoadResultBitmap(filePath);
                File.Delete(filePath);
            }

            Assert.NotNull(bitmap);
            Assert.Equal(17, bitmap.PixelWidth);
            Assert.Equal(11, bitmap.PixelHeight);
            Assert.False(File.Exists(filePath));
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public async Task TryLoadResultBitmapRetriesUntilExclusiveWriterReleasesSourceFile()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-LockedImage-{Guid.NewGuid():N}.png");
        try
        {
            SavePng(filePath, width: 19, height: 13);
            TaskCompletionSource<bool> loadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<WriteableBitmap?> loadTask;

            using (FileStream exclusiveWriter = new(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                loadTask = Task.Run(() =>
                {
                    loadStarted.TrySetResult(true);
                    return ProjectKBWindow.TryLoadResultBitmap(filePath);
                });
                await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Task.Delay(250);
                Assert.False(loadTask.IsCompleted);
            }

            WriteableBitmap? bitmap = await loadTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(bitmap);
            Assert.Equal(19, bitmap.PixelWidth);
            Assert.Equal(13, bitmap.PixelHeight);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public async Task TryLoadResultBitmapWaitsForSharedWriterAndLoadsCompletePng()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-SharedWriter-{Guid.NewGuid():N}.png");
        byte[] png = CreatePng(width: 23, height: 15);
        try
        {
            TaskCompletionSource<bool> loadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<WriteableBitmap?> loadTask;

            using (FileStream writer = new(filePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                int firstPartLength = png.Length / 2;
                writer.Write(png, 0, firstPartLength);
                writer.Flush(flushToDisk: true);
                loadTask = Task.Run(() =>
                {
                    loadStarted.TrySetResult(true);
                    return ProjectKBWindow.TryLoadResultBitmap(filePath);
                });

                await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Task.Delay(250);
                Assert.False(loadTask.IsCompleted);

                writer.Write(png, firstPartLength, png.Length - firstPartLength);
                writer.Flush(flushToDisk: true);
            }

            WriteableBitmap? bitmap = await loadTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(bitmap);
            Assert.Equal(23, bitmap.PixelWidth);
            Assert.Equal(15, bitmap.PixelHeight);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public async Task TryLoadResultBitmapRetriesIncompletePngBetweenWriterHandles()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-IncompleteImage-{Guid.NewGuid():N}.png");
        byte[] png = CreatePng(width: 29, height: 17);
        try
        {
            File.WriteAllBytes(filePath, png[..(png.Length / 2)]);
            Task<WriteableBitmap?> loadTask = Task.Run(() => ProjectKBWindow.TryLoadResultBitmap(filePath));

            await Task.Delay(250);
            Assert.False(loadTask.IsCompleted);
            File.WriteAllBytes(filePath, png);

            WriteableBitmap? bitmap = await loadTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(bitmap);
            Assert.Equal(29, bitmap.PixelWidth);
            Assert.Equal(17, bitmap.PixelHeight);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Theory]
    [InlineData("png")]
    [InlineData("tiff")]
    public async Task TryLoadResultBitmapKeepsFirstFramePixelsAfterSourceDeletion(string extension)
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-PixelCopy-{Guid.NewGuid():N}.{extension}");
        const int width = 2;
        const int height = 2;
        const int stride = width * 3;
        byte[] expectedPixels = [10, 30, 50, 70, 90, 110, 130, 150, 170, 190, 210, 230];
        try
        {
            BitmapEncoder encoder = extension == "png" ? new PngBitmapEncoder() : new TiffBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 144, 120, PixelFormats.Bgr24, null, expectedPixels, stride)));
            if (encoder is TiffBitmapEncoder)
            {
                byte[] secondFramePixels = new byte[expectedPixels.Length];
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 144, 120, PixelFormats.Bgr24, null, secondFramePixels, stride)));
            }

            using (FileStream output = new(filePath, FileMode.CreateNew))
                encoder.Save(output);

            WriteableBitmap? bitmap = await Task.Run(() => ProjectKBWindow.TryLoadResultBitmap(filePath));
            File.Delete(filePath);

            Assert.NotNull(bitmap);
            Assert.True(bitmap.IsFrozen);
            Assert.Equal(width, bitmap.PixelWidth);
            Assert.Equal(height, bitmap.PixelHeight);
            Assert.Equal(PixelFormats.Bgr24, bitmap.Format);
            Assert.InRange(bitmap.DpiX, 143.9, 144.1);
            Assert.InRange(bitmap.DpiY, 119.9, 120.1);

            byte[] actualPixels = new byte[expectedPixels.Length];
            bitmap.CopyPixels(actualPixels, stride, 0);
            Assert.Equal(expectedPixels, actualPixels);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    private static void SavePng(string filePath, int width, int height)
    {
        File.WriteAllBytes(filePath, CreatePng(width, height));
    }

    private static byte[] CreatePng(int width, int height)
    {
        BitmapSource source = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Gray8,
            null,
            new byte[width * height],
            width);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using MemoryStream stream = new();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
