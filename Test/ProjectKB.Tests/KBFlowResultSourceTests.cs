using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ProjectKB;
using SqlSugar;
using System.IO;
using System.Text.Json;
using Xunit;

namespace ProjectKB.Tests;

public sealed class KBFlowResultSourceTests
{
    [Fact]
    public void LiveBatchReadsOriginalTemplatePointsAndImageAfterTheActiveDatabaseChanges()
    {
        using var original = new BatchDatabase("original");
        using var replacement = new BatchDatabase("replacement");
        Assert.Equal(original.BatchId, replacement.BatchId);
        Assert.Equal(original.PointMasterId, replacement.PointMasterId);

        BatchDatabase active = original;
        var source = new KBFlowResultSource(active.OpenDatabase, original.BatchId, original.Code);
        active = replacement;

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());
        Assert.Equal("original-keyboard.png", measurements.Keyboard.ResultImagFile);
        Assert.Equal("{\"source\":\"original\"}", measurements.TemplateJson);
        var (type, point) = Assert.Single(measurements.Points);
        Assert.Equal(ViewResultAlgType.POI_Y, type);
        Assert.Equal("original", point.PoiName);
        Assert.Equal("original-photo.png", Assert.Single(source.GetImages(original.BatchId)).FileUrl);

        var unrelated = new KBFlowResultSource(active.OpenDatabase, original.BatchId, original.Code);
        Assert.Null(unrelated.ReadMeasurements());
        Assert.Empty(unrelated.GetImages(original.BatchId));
        Assert.Empty(source.GetImages(original.BatchId + 1));
    }

    [Fact]
    public void RecordedIdSelectsTheRenamedTemplateEvenWhenTheOldNameIsReused()
    {
        using var batch = new BatchDatabase("replacement-with-original-name");
        int recordedId = batch.AddTemplate("renamed-template", 150, "{\"source\":\"recorded-by-id\"}");
        batch.RecordKeyboardTemplateId(recordedId);
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());

        Assert.Equal(recordedId, measurements.Keyboard.TId);
        Assert.Equal("shared-template", measurements.Keyboard.TName);
        Assert.Equal("{\"source\":\"recorded-by-id\"}", measurements.TemplateJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrWrongDictionaryIdCannotUseAReplacementWithTheSameName(bool wrongDictionary)
    {
        using var batch = new BatchDatabase("legacy-name-match");
        int recordedId = wrongDictionary ? batch.AddTemplate("shared-template", 151, "{}") : int.MaxValue;
        batch.RecordKeyboardTemplateId(recordedId);
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());

        Assert.Equal(recordedId, measurements.Keyboard.TId);
        Assert.Null(measurements.TemplateJson);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    public void LegacyTemplateIdsContinueToUseTheRecordedName(int? legacyId)
    {
        using var batch = new BatchDatabase("legacy");
        batch.RecordKeyboardTemplateId(legacyId);
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());

        Assert.Equal("{\"source\":\"legacy\"}", measurements.TemplateJson);
    }

    [Theory]
    [InlineData(ViewResultAlgType.KB, 0)]
    [InlineData(ViewResultAlgType.KB, null)]
    [InlineData(ViewResultAlgType.KB_Raw, 0)]
    [InlineData(ViewResultAlgType.KB_Raw, null)]
    public void AUniqueUsableKeyboardBindsItsTemplateAndImage(ViewResultAlgType type, int? status)
    {
        using var batch = new BatchDatabase("unique", type, status);
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());

        Assert.Equal(batch.KeyboardMasterId, measurements.Keyboard.Id);
        Assert.Equal(type, measurements.Keyboard.ImgFileType);
        Assert.Equal(status, measurements.Keyboard.ResultCode);
        Assert.Equal("unique-keyboard.png", measurements.Keyboard.ResultImagFile);
        Assert.Equal("{\"source\":\"unique\"}", measurements.TemplateJson);
    }

    [Theory]
    [InlineData(ViewResultAlgType.KB, ViewResultAlgType.KB_Raw)]
    [InlineData(ViewResultAlgType.KB_Raw, ViewResultAlgType.KB)]
    [InlineData(ViewResultAlgType.KB, ViewResultAlgType.KB)]
    public void TwoUsableLayoutMastersAreAmbiguousRegardlessOfResultType(ViewResultAlgType firstType, ViewResultAlgType secondType)
    {
        using var batch = new BatchDatabase("first", firstType, status: 0);
        batch.AddTemplate("second-template", 150, "{\"source\":\"second\"}");
        int second = batch.AddKeyboardResult(secondType, null, "second-template", "second-keyboard.png");
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var failure = Assert.Throws<InvalidDataException>(() => source.ReadMeasurements());

        Assert.Contains("无法唯一确定键位模板及结果图", failure.Message);
        Assert.Contains(batch.KeyboardMasterId.ToString(), failure.Message);
        Assert.Contains(second.ToString(), failure.Message);
    }

    [Fact]
    public void FailedKeyboardCannotSupplyItsLayoutAndDoesNotDisplaceTheOnlySuccessfulRecord()
    {
        using var batch = new BatchDatabase("failed", ViewResultAlgType.KB, status: -1);
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var failure = Assert.Throws<InvalidDataException>(() => source.ReadMeasurements());
        Assert.Contains("ResultCode=-1", failure.Message);

        batch.AddTemplate("success-template", 150, "{\"source\":\"successful\"}");
        int successful = batch.AddKeyboardResult(ViewResultAlgType.KB_Raw, 0, "success-template", "success-keyboard.png");
        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());
        Assert.Equal(successful, measurements.Keyboard.Id);
        Assert.Equal("success-keyboard.png", measurements.Keyboard.ResultImagFile);
        Assert.Equal("{\"source\":\"successful\"}", measurements.TemplateJson);
    }

    [Fact]
    public void OnlySuccessfulOrLegacyPoiMastersContributeBrightnessCandidates()
    {
        using var batch = new BatchDatabase("A");
        int knownGood = batch.AddPointResult(ViewResultAlgType.POI_Y_V2, 0, """[{"Y":3},null]""");
        batch.AddPointResult(ViewResultAlgType.POI_Y, 7, """{"Y":99}""");
        batch.AddPointResult(ViewResultAlgType.POI_Y_V2, -1, """[{"Y":98},null]""");
        int detailQueries = 0;
        var source = new KBFlowResultSource(OpenTracedDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());
        Assert.Equal(1, detailQueries);
        Assert.Collection(measurements.Points,
            candidate =>
            {
                Assert.Equal(ViewResultAlgType.POI_Y, candidate.Type);
                Assert.Equal(batch.PointMasterId, candidate.Point.Pid);
                Assert.Equal(1, candidate.Point.PoiId);
                Assert.Equal(batch.Code, candidate.Point.PoiName);
            },
            candidate =>
            {
                Assert.Equal(ViewResultAlgType.POI_Y_V2, candidate.Type);
                Assert.Equal(knownGood, candidate.Point.Pid);
                Assert.Equal(1, candidate.Point.PoiId);
                Assert.Equal(batch.Code, candidate.Point.PoiName);
            });

        var key = new KBItem { Name = batch.Code, KBKeyRect = new KBKeyRect { Width = 4, KBKey = new KBKey() } };
        var luminance = KBMeasurementResults.ApplyLuminance([key], measurements.Points, luminanceScale: 1);
        Assert.Empty(luminance.UnmeasuredKeys);
        Assert.Empty(luminance.ConflictingKeys);
        Assert.Equal(3, key.Lv);

        SqlSugarClient OpenTracedDatabase()
        {
            SqlSugarClient db = batch.OpenDatabase();
            db.Aop.OnLogExecuting = (sql, _) =>
            {
                if (sql.Contains("t_scgd_algorithm_result_detail_poi_mtf", StringComparison.Ordinal))
                    detailQueries++;
            };
            return db;
        }
    }

    [Fact]
    public void PoiFromAnotherKeyboardLayoutCannotFillMissingBrightness()
    {
        using var batch = new BatchDatabase("A", imageFile: "original.cvraw");
        int otherKeyboard = batch.AddKeyboardResult(ViewResultAlgType.KB, 7, "other-template", "other-keyboard.png");
        int foreignPoi = batch.AddPointResult(ViewResultAlgType.POI_Y, 0, """{"Y":99}""",
            parameters: JsonSerializer.Serialize(new { CieMasterId = 42, POISourceMasterId = otherKeyboard }), imageFile: "other.cvcie", pointName: "B");
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());
        Assert.Equal(batch.KeyboardMasterId, measurements.Keyboard.Id);
        Assert.DoesNotContain(measurements.Points, item => item.Point.Pid == foreignPoi);

        var key = new KBItem { Name = "B", KBKeyRect = new KBKeyRect { Width = 4, KBKey = new KBKey() } };
        var luminance = KBMeasurementResults.ApplyLuminance([key], measurements.Points, luminanceScale: 1);
        Assert.Same(key, Assert.Single(luminance.UnmeasuredKeys));
        Assert.Empty(luminance.ConflictingKeys);
    }

    [Theory]
    [InlineData("calibrated.cvcie", true)]
    [InlineData("A-keyboard.png", true)]
    [InlineData("calibrated.cvcie", false)]
    [InlineData("calibrated.cvcie", null)]
    public void PoiUsingSelectedOrIndependentLayoutCanMeasureADifferentImagePath(string imageFile, bool? usesSelectedLayout)
    {
        using var batch = new BatchDatabase("A", imageFile: "original.cvraw");
        int otherKeyboard = batch.AddKeyboardResult(ViewResultAlgType.KB, 7, "other-template", "other-keyboard.png");
        int? sourceLayoutId = usesSelectedLayout switch
        {
            true => batch.KeyboardMasterId,
            false => batch.PointMasterId,
            null => null,
        };
        string parameters = JsonSerializer.Serialize(new { CieMasterId = otherKeyboard, POISourceMasterId = sourceLayoutId });
        int pointMaster = batch.AddPointResult(ViewResultAlgType.POI_Y, 0, """{"Y":8}""",
            parameters: parameters, imageFile: imageFile, pointName: "B");
        var source = new KBFlowResultSource(batch.OpenDatabase, batch.BatchId, batch.Code);

        var measurements = Assert.IsType<KBFlowMeasurements>(source.ReadMeasurements());
        Assert.Contains(measurements.Points, item => item.Point.Pid == pointMaster);
        Assert.Contains(measurements.Points, item => item.Point.Pid == batch.PointMasterId);

        var key = new KBItem { Name = "B", KBKeyRect = new KBKeyRect { Width = 4, KBKey = new KBKey() } };
        var luminance = KBMeasurementResults.ApplyLuminance([key], measurements.Points, luminanceScale: 1);
        Assert.Empty(luminance.UnmeasuredKeys);
        Assert.Empty(luminance.ConflictingKeys);
        Assert.Equal(8, key.Lv);
    }

    private sealed class BatchDatabase : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-kb-flow-results-{Guid.NewGuid():N}.db");

        public BatchDatabase(string code, ViewResultAlgType keyboardType = ViewResultAlgType.KB_Raw, int? status = null, string? imageFile = null)
        {
            Code = code;
            using var db = OpenDatabase();
            db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(AlgResultMasterModel), typeof(ModMasterModel),
                typeof(PoiPointResultModel), typeof(MeasureResultImgModel));
            BatchId = db.Insertable(new MeasureBatchModel { Code = Code, Name = Code, CreateDate = DateTime.Now }).ExecuteReturnIdentity();
            KeyboardMasterId = db.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, TName = "shared-template", ImgFileType = keyboardType, ResultCode = status,
                ImgFile = imageFile, ResultImagFile = $"{code}-keyboard.png", CreateDate = DateTime.Now,
            }).ExecuteReturnIdentity();
            db.Insertable(new ModMasterModel { Name = "shared-template", Pid = 150, JsonVal = $"{{\"source\":\"{code}\"}}" }).ExecuteCommand();
            PointMasterId = db.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = ViewResultAlgType.POI_Y, CreateDate = DateTime.Now,
            }).ExecuteReturnIdentity();
            db.Insertable(new PoiPointResultModel
            {
                Pid = PointMasterId, PoiId = 1, PoiName = code, PoiX = 0, PoiY = 0, PoiWidth = 4, PoiHeight = 4,
                Value = "{\"Y\":3}",
            }).ExecuteCommand();
            db.Insertable(new MeasureResultImgModel { BatchId = BatchId, FileUrl = $"{code}-photo.png" }).ExecuteCommand();
        }

        public string Code { get; }
        public int BatchId { get; }
        public int KeyboardMasterId { get; }
        public int PointMasterId { get; }

        public SqlSugarClient OpenDatabase() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={_path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        internal int AddTemplate(string name, int dictionaryId, string json)
        {
            using var db = OpenDatabase();
            return db.Insertable(new ModMasterModel { Name = name, Pid = dictionaryId, JsonVal = json }).ExecuteReturnIdentity();
        }

        internal void RecordKeyboardTemplateId(int? templateId)
        {
            using var db = OpenDatabase();
            var keyboard = db.Queryable<AlgResultMasterModel>().First(row => row.Id == KeyboardMasterId);
            keyboard.TId = templateId;
            db.Updateable(keyboard).ExecuteCommand();
        }

        internal int AddKeyboardResult(ViewResultAlgType resultType, int? status, string templateName, string resultImage)
        {
            using var db = OpenDatabase();
            return db.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, TName = templateName, ImgFileType = resultType, ResultCode = status, ResultImagFile = resultImage,
                CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
        }

        internal int AddPointResult(ViewResultAlgType resultType, int status, string value, string? parameters = null,
            string? imageFile = null, string? pointName = null)
        {
            using var db = OpenDatabase();
            int masterId = db.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = resultType, ResultCode = status, Params = parameters, ImgFile = imageFile,
                CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            db.Insertable(new PoiPointResultModel
            {
                Pid = masterId, PoiId = 1, PoiName = pointName ?? Code, PoiX = 0, PoiY = 0, PoiWidth = 4, PoiHeight = 4, Value = value,
            }).ExecuteCommand();
            return masterId;
        }

        public void Dispose() => File.Delete(_path);
    }
}
