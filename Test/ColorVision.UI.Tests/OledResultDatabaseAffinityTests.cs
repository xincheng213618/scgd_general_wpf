using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Templates.Jsons.LedCheck2;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.Themes;
using SqlSugar;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class OledResultDatabaseAffinityTests
{
    [Fact]
    public void TaggedOledResultUsesItsOriginalDetailsAndImageAfterAReconnect()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-oled-result-");
        try
        {
            WpfTestHost.Invoke(() =>
            {
                const int resultId = 17;
                string originalDbPath = Path.Combine(directory.FullName, "original.db");
                string replacementDbPath = Path.Combine(directory.FullName, "replacement.db");
                string originalImage = Path.Combine(directory.FullName, "original.tif");
                string replacementImage = Path.Combine(directory.FullName, "replacement.tif");
                Seed(originalDbPath, resultId, originalImage);
                Seed(replacementDbPath, resultId, replacementImage);

                MySqlConnectedEndpoint? active = null;
                bool originalAvailable = false;
                int replacementOpens = 0;
                var original = new MySqlConnectedEndpoint(candidate => ReferenceEquals(candidate, active), () =>
                    originalAvailable ? Open(originalDbPath) : throw new IOException("Original fixture database is unavailable."));
                var replacement = new MySqlConnectedEndpoint(candidate => ReferenceEquals(candidate, active), () =>
                {
                    replacementOpens++;
                    return Open(replacementDbPath);
                });
                active = original;
                var master = new AlgResultMasterModel
                {
                    Id = resultId, ImgFileType = ViewResultAlgType.OLED_FindDotsArrayMem, DatabaseEndpoint = original,
                };
                var result = new ViewResultAlg(master, "oled-fixture");
                var handler = new ResultOLED_RebuildPixelsMem();
                var context = new ViewResultContext();
                active = replacement;

                Assert.True(handler.CanHandle1(result));
                Assert.Throws<IOException>(() => handler.Load(context, result));
                Assert.Null(result.ViewResults);

                originalAvailable = true;
                handler.Load(context, result);

                var detail = Assert.IsType<AlgResultPoiCieFileModel>(Assert.Single(result.ViewResults));
                Assert.Equal(originalImage, detail.FileUrl);
                Assert.Equal(originalImage, result.FilePath);
                Assert.Equal(originalImage, master.ImgFile);
                Assert.Equal(0, replacementOpens);
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("detail")]
    [InlineData("result")]
    [InlineData("source")]
    [InlineData("unsupported-detail")]
    [InlineData("none")]
    public void DotsArrayOutFilePreviewUsesOnlyFilesRecordedForItsResultAfterReconnect(string available)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-oled-preview-");
        try
        {
            WpfTestHost.Invoke(() =>
            {
                const int resultId = 17;
                string originalDb = Path.Combine(directory.FullName, "original.db");
                string replacementDb = Path.Combine(directory.FullName, "replacement.db");
                string detailFile = Path.Combine(directory.FullName, available == "unsupported-detail" ? "original.csv" : "original.png");
                string resultFile = Path.Combine(directory.FullName, "recorded-result.png");
                string sourceFile = Path.Combine(directory.FullName, "recorded-source.png");
                string replacementFile = Path.Combine(directory.FullName, "replacement.png");
                if (available is "detail" or "unsupported-detail") File.WriteAllText(detailFile, "synthetic detail");
                if (available is "detail" or "result" or "unsupported-detail") File.WriteAllText(resultFile, "synthetic result");
                if (available != "none") File.WriteAllText(sourceFile, "synthetic source");
                File.WriteAllText(replacementFile, "synthetic replacement");
                Seed(originalDb, resultId, detailFile);
                Seed(replacementDb, resultId, replacementFile);

                MySqlConnectedEndpoint? active = null;
                int originalOpens = 0;
                int replacementOpens = 0;
                var original = new MySqlConnectedEndpoint(candidate => ReferenceEquals(candidate, active), () =>
                {
                    originalOpens++;
                    return Open(originalDb);
                });
                var replacement = new MySqlConnectedEndpoint(candidate => ReferenceEquals(candidate, active), () =>
                {
                    replacementOpens++;
                    return Open(replacementDb);
                });
                active = original;
                var master = new AlgResultMasterModel
                {
                    Id = resultId, ImgFileType = ViewResultAlgType.OLED_FindDotsArrayOutFile, DatabaseEndpoint = original,
                    ImgFile = sourceFile, ResultImagFile = resultFile,
                };
                var result = new ViewResultAlg(master, "oled-fixture");
                active = replacement;

                var resources = Application.Current.Resources.MergedDictionaries;
                var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                    .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
                foreach (var dictionary in dictionaries) resources.Add(dictionary);
                try
                {
                    using var imageView = new ImageView { EnableEditorImageServices = false };
                    var opener = new RecordingImageOpen();
                    imageView.IEditorToolFactory.IImageOpens[".png"] = opener;
                    imageView.IEditorToolFactory.IImageOpens[".tif"] = opener;
                    imageView.Presentation.Publish(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Gray8, null), null);
                    var context = new ViewResultContext
                    {
                        ImageView = imageView, ListView = new ListView { View = new GridView() }, LeftGridViewColumnVisibilitys = new(),
                    };
                    var handler = new ResultOLED_RebuildPixelsMem();
                    Assert.True(handler.CanHandle1(result));
                    handler.Load(context, result);
                    handler.Handle(context, result);

                    Assert.Equal(1, originalOpens);
                    Assert.Equal(0, replacementOpens);
                    Assert.Equal(detailFile, Assert.IsType<AlgResultPoiCieFileModel>(Assert.Single(result.ViewResults)).FileUrl);
                    Assert.Equal(sourceFile, result.FilePath);
                    Assert.Equal(sourceFile, master.ImgFile);
                    string? expected = available switch
                    {
                        "detail" => detailFile,
                        "result" or "unsupported-detail" => resultFile,
                        "source" => sourceFile,
                        _ => null,
                    };
                    if (expected == null)
                    {
                        Assert.Empty(opener.Paths);
                        Assert.Null(imageView.ViewBitmapSource);
                    }
                    else
                    {
                        Assert.Equal(expected, Assert.Single(opener.Paths));
                        Assert.True(imageView.ImageOpenCompletion.IsCompletedSuccessfully);
                    }
                }
                finally
                {
                    foreach (var dictionary in dictionaries) resources.Remove(dictionary);
                }
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private sealed class RecordingImageOpen : IImageOpen
    {
        internal List<string?> Paths { get; } = [];

        public void OpenImage(EditorContext context, string? filePath)
        {
            Paths.Add(filePath);
            var image = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null);
            context.ImageView.SetImageSource(image);
        }
    }

    private static void Seed(string path, int resultId, string image)
    {
        using var db = Open(path);
        db.CodeFirst.InitTables<AlgResultPoiCieFileModel>();
        db.Insertable(new AlgResultPoiCieFileModel
        {
            Pid = resultId, FileName = Path.GetFileName(image), FileUrl = image, FileType = Path.GetExtension(image).TrimStart('.'),
        }).ExecuteCommand();
    }

    private static SqlSugarClient Open(string path) => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite,
        InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
    });
}
