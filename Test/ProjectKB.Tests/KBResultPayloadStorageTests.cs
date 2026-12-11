using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.FlowProcessing;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using SqlSugar;
using System.Collections.ObjectModel;
using System.Data;
using System.IO;
using Xunit;

namespace ProjectKB.Tests;

public class KBResultPayloadStorageTests
{
    [Fact]
    public void GzipTextReadsAllMembersAndOversizedUnicodePayloads()
    {
        string first = new string('键', 4_000) + "🎹";
        const string last = "尾";
        byte[] members = [.. KBResultPayloadStorage.Compress(first)!, .. KBResultPayloadStorage.Compress(last)!];
        Assert.Equal(first + last, KBResultPayloadStorage.Decompress(members));

        string large = new string('盘', 90_000) + "🎹";
        Assert.Equal(large, KBResultPayloadStorage.Decompress(KBResultPayloadStorage.Compress(large)));
    }

    [Fact]
    public void GzipTextStillRejectsCorruptChecksum()
    {
        byte[] payload = KBResultPayloadStorage.Compress(new string('键', 4_000))!;
        payload[^8] ^= 1;

        Assert.Throws<InvalidDataException>(() => KBResultPayloadStorage.Decompress(payload));
    }

    [Theory]
    [InlineData("auto-refresh", 0, true)]
    [InlineData("replace", 0, true)]
    [InlineData("remove", 0, true)]
    [InlineData("auto-refresh", 0, false)]
    [InlineData("auto-refresh", -1, true)]
    [InlineData("auto-refresh", 2, true)]
    public void CsvExportKeepsTheSelectionCapturedBeforeAuthorization(string listChange, int selectedIndex, bool authorized)
    {
        string databasePath = CreateDatabasePath();
        string csvPath = Path.ChangeExtension(databasePath, ".csv");
        try
        {
            using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = true }, CreateDbClient(databasePath));
            KBItemMaster original = CreateResult("SN-REQUESTED");
            KBItemMaster later = CreateResult("SN-AFTER-AUTH");
            manager.Save(original);
            manager.ViewReslutsSelectedIndex = selectedIndex;

            int authorizationCalls = 0;
            KBItemMaster? selected = manager.CaptureAuthorizedCsvSelection(() =>
            {
                authorizationCalls++;
                switch (listChange)
                {
                    case "replace":
                        later.Id = original.Id;
                        later.IsResultPayloadLoaded = true;
                        manager.Save(later);
                        break;
                    case "remove":
                        manager.ViewResluts.RemoveAt(0);
                        break;
                    default:
                        manager.Save(later);
                        break;
                }
                return authorized;
            });

            Assert.Equal(1, authorizationCalls);
            if (listChange == "remove")
                Assert.Empty(manager.ViewResluts);
            else
                Assert.Same(later, manager.ViewResluts[0]);
            if (!authorized || selectedIndex != 0)
            {
                Assert.Null(selected);
                Assert.False(File.Exists(csvPath));
                return;
            }

            Assert.NotNull(selected);
            Assert.Same(original, selected);
            manager.LoadCsvExportPayload(selected);
            selected.SaveCsv(csvPath, KBCsvDataType.Lv);
            Assert.Equal(original.SN, File.ReadAllLines(csvPath)[1].Split(',')[2]);
        }
        finally
        {
            File.Delete(csvPath);
            DeleteDatabase(databasePath);
        }

        static KBItemMaster CreateResult(string serialNumber) => new()
        {
            Model = "MODEL-A", SN = serialNumber, FlowStatus = FlowStatus.Completed, Result = true,
            Items = [new() { Name = "A", Lv = 5, Lc = 0.1 }],
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoredNullKeyRowIsRejectedAndCanBeRetriedAfterRepair(bool compressed)
    {
        string databasePath = CreateDatabasePath();
        string csvPath = Path.ChangeExtension(databasePath, ".csv");
        try
        {
            using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, CreateDbClient(databasePath));
            using SqlSugarClient db = CreateDbClient(databasePath);
            var result = new KBItemMaster
            {
                SN = "REPAIRED", FlowStatus = FlowStatus.Completed, Result = true, Items = [new() { Name = "A", Lv = 0 }],
            };
            manager.Save(result);
            result.SaveCsv(csvPath, KBCsvDataType.Lv);
            byte[] originalCsv = File.ReadAllBytes(csvPath);

            if (compressed)
            {
                byte[] malformed = KBResultPayloadStorage.Compress("""{"SchemaVersion":1,"Items":[null]}""")!;
                db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ResultPayloadGzip = @payload WHERE Id = @id;",
                    new SugarParameter("@payload", malformed, System.Data.DbType.Binary), new SugarParameter("@id", result.Id));
            }
            else
            {
                db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ResultPayloadGzip = NULL, ItemsJson = '[null]' WHERE Id = @id;",
                    new SugarParameter("@id", result.Id));
            }
            manager.LoadAll();
            KBItemMaster selected = Assert.Single(manager.ViewResluts);

            Assert.Throws<InvalidDataException>(() => manager.LoadResultPayload(selected));
            Assert.False(selected.IsResultPayloadLoaded);
            Assert.Empty(selected.Items);
            Assert.Throws<InvalidDataException>(() => manager.LoadCsvExportPayload(selected));
            Assert.Equal(originalCsv, File.ReadAllBytes(csvPath));

            if (compressed)
                KBResultPayloadStorage.SaveResult(db, result);
            else
                db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ItemsJson = @items WHERE Id = @id;",
                    new SugarParameter("@items", JsonConvert.SerializeObject(result.Items)), new SugarParameter("@id", result.Id));

            manager.LoadCsvExportPayload(selected);
            Assert.True(selected.IsResultPayloadLoaded);
            Assert.Equal(0, Assert.Single(selected.Items).Lv);
            selected.SaveCsv(csvPath, KBCsvDataType.Lv);
            Assert.Equal(3, File.ReadAllLines(csvPath).Length);
        }
        finally
        {
            File.Delete(csvPath);
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void DirectCsvExportWithNullKeyRowLeavesExistingOrMissingTargetsIntact()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-NullKeyExport-");
        string existing = Path.Combine(directory.FullName, "existing.csv");
        string missing = Path.Combine(directory.FullName, "missing.csv");
        try
        {
            var result = new KBItemMaster { FlowStatus = FlowStatus.Completed, Items = [new() { Name = "A", Lv = 5 }] };
            result.SaveCsv(existing, KBCsvDataType.Lv);
            byte[] original = File.ReadAllBytes(existing);
            result.Items.Add(null!);

            Assert.Throws<InvalidDataException>(() => result.SaveCsv(existing, KBCsvDataType.Lv));
            Assert.Equal(original, File.ReadAllBytes(existing));
            Assert.Throws<InvalidDataException>(() => result.SaveCsv(missing, KBCsvDataType.Lc));
            Assert.False(File.Exists(missing));
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(false, KBCsvDataType.Lv)]
    [InlineData(false, KBCsvDataType.Lc)]
    [InlineData(true, KBCsvDataType.Lv)]
    [InlineData(true, KBCsvDataType.Lc)]
    public void MissingStoredKeyMeasurementCannotBecomeZeroOnExport(bool compressed, KBCsvDataType missingMeasurement)
    {
        string databasePath = CreateDatabasePath();
        string csvPath = Path.ChangeExtension(databasePath, ".csv");
        try
        {
            using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, CreateDbClient(databasePath));
            using SqlSugarClient db = CreateDbClient(databasePath);
            var original = new KBItemMaster
            {
                SN = "EXPLICIT-ZERO", FlowStatus = FlowStatus.Completed, Result = true, Items = [new() { Name = "A", Lv = 0, Lc = 0 }],
            };
            manager.Save(original);
            original.SaveCsv(csvPath, missingMeasurement);
            byte[] originalCsv = File.ReadAllBytes(csvPath);

            WriteStoredItems(missingMeasurement == KBCsvDataType.Lv ? """[{"Name":"A","Lc":0}]""" : """[{"Name":"A","Lv":0}]""");
            manager.LoadAll();
            KBItemMaster selected = Assert.Single(manager.ViewResluts);

            var error = Assert.Throws<InvalidDataException>(() => manager.LoadCsvExportPayload(selected));
            Assert.Contains(missingMeasurement.ToString(), error.Message, StringComparison.Ordinal);
            Assert.False(selected.IsResultPayloadLoaded);
            Assert.Empty(selected.Items);
            Assert.Equal(originalCsv, File.ReadAllBytes(csvPath));

            WriteStoredItems("""[{"Name":"A","lv":"0","Lc":0}]""");
            manager.LoadCsvExportPayload(selected);
            Assert.True(selected.IsResultPayloadLoaded);
            KBItem measured = Assert.Single(selected.Items);
            Assert.Equal(0, measured.Lv);
            Assert.Equal(0, measured.Lc);
            selected.SaveCsv(csvPath, missingMeasurement);
            string[] rows = File.ReadAllLines(csvPath);
            Assert.Equal(3, rows.Length);
            Assert.Equal("0.00", rows[2].Split(',')[Array.IndexOf(rows[0].Split(','), "A")]);

            void WriteStoredItems(string itemsJson)
            {
                if (compressed)
                {
                    byte[] payload = KBResultPayloadStorage.Compress("{\"SchemaVersion\":1,\"Items\":" + itemsJson + "}")!;
                    db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ResultPayloadGzip = @payload WHERE Id = @id;",
                        new SugarParameter("@payload", payload, System.Data.DbType.Binary), new SugarParameter("@id", original.Id));
                }
                else
                {
                    db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ResultPayloadGzip = NULL, ItemsJson = @items WHERE Id = @id;",
                        new SugarParameter("@items", itemsJson), new SugarParameter("@id", original.Id));
                }
            }
        }
        finally
        {
            File.Delete(csvPath);
            DeleteDatabase(databasePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedResultWithoutKeyDetailsCannotExportAndCanRetryAfterRepair(bool hasEmptyCompressedPayload)
    {
        string databasePath = CreateDatabasePath();
        string csvPath = Path.ChangeExtension(databasePath, ".csv");
        try
        {
            using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, CreateDbClient(databasePath));
            using SqlSugarClient db = CreateDbClient(databasePath);
            var result = new KBItemMaster { SN = "RESTORED", FlowStatus = FlowStatus.Completed, Result = true };
            result.Id = db.Insertable(result).ExecuteReturnIdentity();
            if (hasEmptyCompressedPayload)
                KBResultPayloadStorage.SaveResult(db, result);
            manager.LoadAll();
            KBItemMaster selected = Assert.Single(manager.ViewResluts);

            manager.LoadResultPayload(selected);
            Assert.Empty(selected.Items);
            Assert.True(selected.IsResultPayloadLoaded);
            Assert.Throws<InvalidDataException>(() => manager.LoadCsvExportPayload(selected));
            Assert.False(selected.IsResultPayloadLoaded);

            var existing = new KBItemMaster { SN = "EXISTING", Items = [new KBItem { Name = "A", Lv = 5 }] };
            existing.SaveCsv(csvPath, KBCsvDataType.Lv, appendFalloutSummary: true);
            byte[] original = File.ReadAllBytes(csvPath);
            Assert.Throws<InvalidDataException>(() => selected.SaveCsv(csvPath, KBCsvDataType.Lv, appendFalloutSummary: true));
            Assert.Equal(original, File.ReadAllBytes(csvPath));

            result.Items.Add(new KBItem { Name = "A", Lv = 0, Lc = 0 });
            KBResultPayloadStorage.SaveResult(db, result);
            manager.LoadCsvExportPayload(selected);
            Assert.True(selected.IsResultPayloadLoaded);
            selected.SaveCsv(csvPath, KBCsvDataType.Lv, appendFalloutSummary: true);

            string[] rows = File.ReadAllLines(csvPath);
            string[] repaired = rows[2].Split(',');
            Assert.Equal("RESTORED", repaired[2]);
            Assert.Equal("0.00", repaired[Array.IndexOf(rows[0].Split(','), "A")]);
            Assert.Equal("Fallout=,50.00% (1/2)", rows[3]);
        }
        finally
        {
            File.Delete(csvPath);
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void ResultAndRecipePayloadsRoundTripWithoutBeingSelectedByListQueries()
    {
        Assert.Equal("ResultPayloadGzip", KBResultPayloadStorage.ResultPayloadColumnName);
        Assert.Equal("RecipeSnapshotGzip", KBResultPayloadStorage.RecipeSnapshotColumnName);

        string databasePath = CreateDatabasePath();
        try
        {
            string keyName = new string('键', 4_097) + "🎹 \"A\"\r\n";
            using SqlSugarClient db = CreateDbClient(databasePath);
            db.CodeFirst.InitTables<KBItemMaster>();
            KBResultPayloadStorage.EnsureSchema(db);

            var result = new KBItemMaster
            {
                Model = "MODEL-A",
                SN = "SN-1",
                ImageWidth = 9680,
                ImageHeight = 5460,
                Items = new ObservableCollection<KBItem>
                {
                    new() { Name = keyName, Lv = 12.5, Lc = 0.18, Result = false },
                },
                RecipeSnapshot = KBRecipeSnapshot.Capture("配方 🎹", new KBRecipeConfig
                {
                    MinKeyLv = 10,
                    MaxKeyLv = 20,
                    MinKeyLc = 5,
                    MaxKeyLc = 30,
                }),
                IsResultPayloadLoaded = true,
            };
            result.Id = db.Insertable(result).ExecuteReturnIdentity();
            KBResultPayloadStorage.SaveResult(db, result);

            string listSql = db.Queryable<KBItemMaster>().ToSqlString();
            Assert.Contains("NULL AS", listSql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(KBResultPayloadStorage.ResultPayloadColumnName, listSql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(KBResultPayloadStorage.RecipeSnapshotColumnName, listSql, StringComparison.OrdinalIgnoreCase);

            KBItemMaster metadata = db.Queryable<KBItemMaster>().Where(item => item.Id == result.Id).Single();
            Assert.Empty(metadata.Items);
            Assert.Null(metadata.RecipeSnapshot);
            Assert.False(metadata.IsResultPayloadLoaded);
            Assert.Equal(9680, metadata.ImageWidth);
            Assert.Equal(5460, metadata.ImageHeight);

            KBResultPayloadStorage.LoadResult(db, metadata);

            KBItem restoredItem = Assert.Single(metadata.Items);
            Assert.Equal(keyName, restoredItem.Name);
            Assert.Equal(12.5, restoredItem.Lv);
            Assert.NotNull(metadata.RecipeSnapshot);
            Assert.Equal(KBRecipeSnapshotOrigin.CapturedAtRun, metadata.RecipeSnapshot!.Origin);
            Assert.Equal(10, metadata.RecipeSnapshot.Recipe.MinKeyLv);

            DataTable payloads = db.Ado.GetDataTable(
                $"SELECT \"{KBResultPayloadStorage.ResultPayloadColumnName}\" AS ResultBytes, " +
                $"\"{KBResultPayloadStorage.RecipeSnapshotColumnName}\" AS RecipeBytes, " +
                $"\"{KBResultPayloadStorage.LegacyItemsColumnName}\" AS Legacy " +
                $"FROM \"{KBResultPayloadStorage.TableName}\" WHERE \"Id\" = {result.Id};");
            Assert.Equal(KBResultPayloadStorage.SerializeResultPayload(result.Items),
                KBResultPayloadStorage.Decompress(Assert.IsType<byte[]>(payloads.Rows[0]["ResultBytes"])));
            Assert.Equal(JsonConvert.SerializeObject(result.RecipeSnapshot),
                KBResultPayloadStorage.Decompress(Assert.IsType<byte[]>(payloads.Rows[0]["RecipeBytes"])));
            Assert.Equal(string.Empty, Convert.ToString(payloads.Rows[0]["Legacy"]));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void LegacyRecipeRebuildUsesExactModelNamesAndLeavesAmbiguousFallbacksEmpty()
    {
        static KBRecipeSnapshot? LoadSnapshot(SqlSugarClient db, int id)
        {
            var result = new KBItemMaster { Id = id };
            KBResultPayloadStorage.LoadResult(db, result);
            return result.RecipeSnapshot;
        }

        string databasePath = CreateDatabasePath();
        try
        {
            using (var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                using SqliteCommand seed = connection.CreateCommand();
                seed.CommandText = """
                    CREATE TABLE KBItemMaster (Id INTEGER PRIMARY KEY, Model TEXT COLLATE NOCASE, ItemsJson TEXT);
                    INSERT INTO KBItemMaster (Id, Model) VALUES
                        (1, 'MODEL-A'), (2, 'model-a'), (3, ' Model-a '), (4, ' MODEL-B ');
                    """;
                seed.ExecuteNonQuery();
            }

            var recipes = new Dictionary<string, KBRecipeConfig>(StringComparer.Ordinal)
            {
                ["MODEL-A"] = new() { MinKeyLv = 2 },
                ["model-a"] = new() { MinKeyLv = 8 },
                ["model-b"] = new() { MinKeyLv = 11 },
            };
            LegacyKbResultMigrationReport first = LegacyKbResultMigration.Execute(databasePath, recipes);
            Assert.Equal(3, first.RecipeSnapshotsRebuilt);
            Assert.Equal(1, first.RecipeSnapshotsUnavailable);

            using (SqlSugarClient db = CreateDbClient(databasePath))
            {
                Assert.Equal(2, LoadSnapshot(db, 1)!.Recipe.MinKeyLv);
                Assert.Equal(8, LoadSnapshot(db, 2)!.Recipe.MinKeyLv);
                Assert.Null(LoadSnapshot(db, 3));
                Assert.Equal(11, LoadSnapshot(db, 4)!.Recipe.MinKeyLv);
            }

            recipes["MODEL-A"].MinKeyLv = 20;
            recipes[" Model-a "] = new() { MinKeyLv = 15 };
            LegacyKbResultMigrationReport second = LegacyKbResultMigration.Execute(databasePath, recipes);
            Assert.Equal(1, second.RecipeSnapshotsRebuilt);
            Assert.Equal(0, second.RecipeSnapshotsUnavailable);

            using SqlSugarClient verified = CreateDbClient(databasePath);
            Assert.Equal(2, LoadSnapshot(verified, 1)!.Recipe.MinKeyLv);
            var rebuilt = Assert.IsType<KBRecipeSnapshot>(LoadSnapshot(verified, 3));
            Assert.Equal(15, rebuilt.Recipe.MinKeyLv);
            Assert.Equal(KBRecipeSnapshotOrigin.RebuiltFromCurrentRecipe, rebuilt.Origin);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void LegacyMigrationKeepsOriginalItemsWhenAStoredMeasurementIsMissing()
    {
        const string incompleteItems = """[{"Name":"A","Lv":0}]""";
        string databasePath = CreateDatabasePath();
        try
        {
            using SqlSugarClient db = CreateDbClient(databasePath);
            db.CodeFirst.InitTables<KBItemMaster>();
            int id = db.Insertable(new KBItemMaster { SN = "OLD", LegacyItemsJson = incompleteItems }).ExecuteReturnIdentity();
            var recipes = new Dictionary<string, KBRecipeConfig>();

            var error = Assert.Throws<InvalidDataException>(() => LegacyKbResultMigration.Execute(databasePath, recipes));
            Assert.Contains("Lc", error.Message, StringComparison.Ordinal);
            DataRow row = Assert.Single(db.Ado.GetDataTable("SELECT ItemsJson, ResultPayloadGzip FROM KBItemMaster;").Rows.Cast<DataRow>());
            Assert.Equal(incompleteItems, row["ItemsJson"]);
            Assert.True(row.IsNull("ResultPayloadGzip"));

            db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ItemsJson = @items WHERE Id = @id;",
                new SugarParameter("@items", """[{"Name":"A","Lv":0,"Lc":0}]"""), new SugarParameter("@id", id));
            Assert.Equal(1, LegacyKbResultMigration.Execute(databasePath, recipes).ItemsRowsMigrated);
            var restored = new KBItemMaster { Id = id };
            KBResultPayloadStorage.LoadResult(db, restored);
            KBItem item = Assert.Single(restored.Items);
            Assert.Equal(0, item.Lv);
            Assert.Equal(0, item.Lc);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void LegacyMigrationCompressesItemsRebuildsMatchingRecipeAndIsIdempotent()
    {
        string databasePath = CreateDatabasePath();
        try
        {
            int matchingId;
            int unknownId;
            using (SqlSugarClient db = CreateDbClient(databasePath))
            {
                db.CodeFirst.InitTables<KBItemMaster>();
                string itemsJson = JsonConvert.SerializeObject(new[]
                {
                    new KBItem { Name = "A", Lv = 8.5, Lc = 0.12, Result = true },
                });
                matchingId = db.Insertable(new KBItemMaster
                {
                    Model = " MODEL-A ",
                    SN = "SN-MATCH",
                    LegacyItemsJson = itemsJson,
                }).ExecuteReturnIdentity();
                unknownId = db.Insertable(new KBItemMaster
                {
                    Model = "UNKNOWN",
                    SN = "SN-UNKNOWN",
                    LegacyItemsJson = itemsJson,
                }).ExecuteReturnIdentity();
            }

            var recipes = new Dictionary<string, KBRecipeConfig>(StringComparer.OrdinalIgnoreCase)
            {
                [" model-a "] = new KBRecipeConfig { MinKeyLv = 7, MaxKeyLv = 15 },
            };

            LegacyKbResultMigrationReport first = LegacyKbResultMigration.Execute(databasePath, recipes);

            Assert.Equal(2, first.ItemsRowsMigrated);
            Assert.Equal(1, first.RecipeSnapshotsRebuilt);
            Assert.Equal(1, first.RecipeSnapshotsUnavailable);
            Assert.Equal("ok", first.IntegrityCheck, ignoreCase: true);

            using (SqlSugarClient db = CreateDbClient(databasePath))
            {
                KBResultPayloadStorage.EnsureSchema(db);
                KBItemMaster matching = db.Queryable<KBItemMaster>().Where(item => item.Id == matchingId).Single();
                KBResultPayloadStorage.LoadResult(db, matching);
                Assert.Single(matching.Items);
                Assert.NotNull(matching.RecipeSnapshot);
                Assert.Equal(KBRecipeSnapshotOrigin.RebuiltFromCurrentRecipe, matching.RecipeSnapshot!.Origin);
                Assert.Equal(7, matching.RecipeSnapshot.Recipe.MinKeyLv);

                KBItemMaster unknown = db.Queryable<KBItemMaster>().Where(item => item.Id == unknownId).Single();
                KBResultPayloadStorage.LoadResult(db, unknown);
                Assert.Single(unknown.Items);
                Assert.Null(unknown.RecipeSnapshot);

                DataTable legacy = db.Ado.GetDataTable(
                    $"SELECT COUNT(*) AS Count FROM \"{KBResultPayloadStorage.TableName}\" " +
                    $"WHERE \"{KBResultPayloadStorage.LegacyItemsColumnName}\" <> '';" );
                Assert.Equal(0L, Convert.ToInt64(legacy.Rows[0]["Count"]));
            }

            recipes["UNKNOWN"] = new KBRecipeConfig { MinKeyLv = 3, MaxKeyLv = 12 };
            LegacyKbResultMigrationReport second = LegacyKbResultMigration.Execute(databasePath, recipes);
            Assert.Equal(0, second.ItemsRowsMigrated);
            Assert.Equal(1, second.RecipeSnapshotsRebuilt);
            Assert.Equal(0, second.RecipeSnapshotsUnavailable);

            using (SqlSugarClient db = CreateDbClient(databasePath))
            {
                KBItemMaster unknown = db.Queryable<KBItemMaster>().Where(item => item.Id == unknownId).Single();
                KBResultPayloadStorage.LoadResult(db, unknown);
                Assert.Equal(KBRecipeSnapshotOrigin.RebuiltFromCurrentRecipe, unknown.RecipeSnapshot!.Origin);
                Assert.Equal(3, unknown.RecipeSnapshot.Recipe.MinKeyLv);
            }

            LegacyKbResultMigrationReport third = LegacyKbResultMigration.Execute(databasePath, recipes);
            Assert.Equal(0, third.ItemsRowsMigrated);
            Assert.Equal(0, third.RecipeSnapshotsRebuilt);
            Assert.Equal(0, third.RecipeSnapshotsUnavailable);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void FullCleanupKeepsResultIdsMonotonicAndPreservesTodaysOpenSession()
    {
        string databasePath = CreateDatabasePath();
        try
        {
            using var manager = new ViewResultManager(new ViewResultManagerConfig(), CreateDbClient(databasePath));
            using SqlSugarClient db = CreateDbClient(databasePath);

            DateTime today = DateTime.Today;
            int currentSessionId = db.Insertable(new KBProductionSession { StartTime = today }).ExecuteReturnIdentity();
            db.Insertable(new KBProductionSession { StartTime = today, EndTime = today.AddHours(1) }).ExecuteCommand();
            db.Insertable(new KBProductionSession { StartTime = today.AddDays(-1) }).ExecuteCommand();
            var original = new KBItemMaster { SN = "old", Items = [new KBItem { Name = "old key" }] };
            manager.Save(original);
            KBItemMaster stale = db.Queryable<KBItemMaster>().Single();

            new KbSqliteCleanupProvider(databasePath).CleanupAll();

            Assert.Empty(db.Queryable<KBItemMaster>().ToList());
            Assert.Equal(currentSessionId, db.Queryable<KBProductionSession>().Single().Id);
            manager.LoadAll();
            var replacement = new KBItemMaster { SN = "new", Items = [new KBItem { Name = "new key" }] };
            manager.Save(replacement);

            Assert.True(replacement.Id > original.Id);
            KBResultPayloadStorage.LoadResult(db, stale);
            Assert.Equal("old", stale.SN);
            Assert.Empty(stale.Items);
            manager.Save(stale);
            Assert.False(manager.UpdateImageDimensions(stale, 1920, 1080));
            Assert.Null(stale.ImageWidth);
            Assert.Null(stale.ImageHeight);
            Assert.Same(replacement, Assert.Single(manager.ViewResluts));

            KBItemMaster current = db.Queryable<KBItemMaster>().Single();
            KBResultPayloadStorage.LoadResult(db, current);
            Assert.Equal("new", current.SN);
            Assert.Equal("new key", Assert.Single(current.Items).Name);
            Assert.Null(current.ImageWidth);
            Assert.Null(current.ImageHeight);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void HistoryCleanupPreservesOriginalSessionUntilItsLastRetainedResultExpires()
    {
        string databasePath = CreateDatabasePath();
        try
        {
            using SqlSugarClient db = CreateDbClient(databasePath);
            db.CodeFirst.InitTables<KBItemMaster, KBProductionSession>();
            DateTime cutoff = DateTime.Now.AddMonths(-3);
            DateTime old = cutoff.AddDays(-1);
            DateTime retained = cutoff.AddDays(1);
            int retainedSessionId = db.Insertable(new KBProductionSession
            {
                StartTime = old, EndTime = retained.AddHours(1), Model = "MODEL-A", Stage = "FOCUS", TargetProduction = 120,
            }).ExecuteReturnIdentity();
            int expiredSessionId = db.Insertable(new KBProductionSession
            {
                StartTime = old, EndTime = old.AddHours(2), Model = "MODEL-B",
            }).ExecuteReturnIdentity();
            db.Insertable(new[]
            {
                new KBItemMaster { SN = "EXPIRED-RESULT", CreateTime = old, ProductionSessionId = retainedSessionId },
                new KBItemMaster { SN = "EXPIRED-SESSION", CreateTime = old, ProductionSessionId = expiredSessionId },
                new KBItemMaster
                {
                    SN = "RETAINED", CreateTime = retained, ProductionSessionId = retainedSessionId, Model = "MODEL-A",
                    FlowStatus = FlowStatus.Completed, Result = true,
                },
                new KBItemMaster { SN = "UNLINKED", CreateTime = retained },
            }).ExecuteCommand();

            var provider = new KbSqliteCleanupProvider(databasePath);
            provider.CleanupHistory(3);

            Assert.Equal(retainedSessionId, Assert.Single(db.Queryable<KBProductionSession>().ToList()).Id);
            Assert.Equal(2, db.Queryable<KBItemMaster>().Count());
            var store = new KBProductionDataStore(databasePath);
            KBProductionStatistics report = store.QueryStatisticsPage(new KBProductionQuery
            {
                From = retained.Date, ToExclusive = retained.Date.AddDays(1), Model = "MODEL-A",
            }, retained).Statistics;
            KBProductionSessionRow row = Assert.Single(report.SessionRows);
            Assert.Equal(retainedSessionId, row.SessionId);
            Assert.Equal("FOCUS", row.Stage);
            Assert.Equal(1, row.GoodCount);
            Assert.Equal(0, report.TargetProduction);

            provider.CleanupHistory(1);

            Assert.Empty(db.Queryable<KBItemMaster>().ToList());
            Assert.Empty(db.Queryable<KBProductionSession>().ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void HistoryCleanupStillWorksWithoutTheSessionLinkColumn()
    {
        string databasePath = CreateDatabasePath();
        try
        {
            using SqlSugarClient db = CreateDbClient(databasePath);
            db.CodeFirst.InitTables<KBItemMaster, KBProductionSession>();
            DateTime old = DateTime.Today.AddYears(-1);
            db.Insertable(new KBItemMaster { CreateTime = old }).ExecuteCommand();
            db.Insertable(new KBProductionSession { StartTime = old, EndTime = old.AddHours(1) }).ExecuteCommand();
            db.Ado.ExecuteCommand("ALTER TABLE \"KBItemMaster\" DROP COLUMN \"ProductionSessionId\";");

            new KbSqliteCleanupProvider(databasePath).CleanupHistory(3);

            Assert.Equal(0, db.Ado.GetInt("SELECT COUNT(*) FROM \"KBItemMaster\";"));
            Assert.Empty(db.Queryable<KBProductionSession>().ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionDeleteFailureRollsBackResultDelete(bool historyOnly)
    {
        string databasePath = CreateDatabasePath();
        try
        {
            using SqlSugarClient db = CreateDbClient(databasePath);
            db.CodeFirst.InitTables<KBItemMaster, KBProductionSession>();
            DateTime old = DateTime.Today.AddYears(-1);
            int sessionId = db.Insertable(new KBProductionSession { StartTime = old, EndTime = old.AddHours(1) }).ExecuteReturnIdentity();
            int resultId = db.Insertable(new KBItemMaster { SN = "retained", CreateTime = old, ProductionSessionId = sessionId }).ExecuteReturnIdentity();
            db.Ado.ExecuteCommand("""
                CREATE TRIGGER reject_session_delete BEFORE DELETE ON "KBProductionSession"
                BEGIN
                    SELECT RAISE(ABORT, 'KB session delete rejected');
                END;
                """);
            var provider = new KbSqliteCleanupProvider(databasePath);

            void Cleanup()
            {
                if (historyOnly)
                    provider.CleanupHistory(3);
                else
                    provider.CleanupAll();
            }

            Exception failure = Assert.ThrowsAny<Exception>(Cleanup);
            Assert.Contains("KB session delete rejected", failure.ToString(), StringComparison.Ordinal);
            Assert.Equal(resultId, db.Queryable<KBItemMaster>().Single().Id);
            Assert.Equal(sessionId, db.Queryable<KBProductionSession>().Single().Id);

            db.Ado.ExecuteCommand("DROP TRIGGER reject_session_delete;");
            Cleanup();
            Assert.Empty(db.Queryable<KBItemMaster>().ToList());
            Assert.Empty(db.Queryable<KBProductionSession>().ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void BackupsAtTheSameTimestampPreserveEarlierSnapshotsAndFailedAttemptsLeaveNoFiles()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-Backup-");
        string sourcePath = Path.Combine(directory.FullName, "ProjectKB.db");
        string backupDirectory = Path.Combine(directory.FullName, "ProjectKB.Backups");
        var clock = new BackupClock();
        try
        {
            using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Pooling = false }.ToString());
            source.Open();
            using var command = source.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE Result (Sn TEXT); INSERT INTO Result VALUES ('FIRST');";
            command.ExecuteNonQuery();
            Assert.True(File.Exists(sourcePath + "-wal"));

            var first = new KbSqliteCleanupProvider(sourcePath, clock).CreateBackup();
            byte[] firstBytes = File.ReadAllBytes(first.FilePath);
            command.CommandText = "UPDATE Result SET Sn = 'SECOND';";
            command.ExecuteNonQuery();

            var second = new KbSqliteCleanupProvider(sourcePath, clock).CreateBackup();
            Assert.NotEqual(first.FilePath, second.FilePath);
            Assert.Equal(firstBytes, File.ReadAllBytes(first.FilePath));
            Assert.Equal("FIRST", ReadBackedUpSerial(first.FilePath));
            Assert.Equal("SECOND", ReadBackedUpSerial(second.FilePath));
            byte[] secondBytes = File.ReadAllBytes(second.FilePath);

            string invalidPath = Path.Combine(directory.FullName, "invalid.db");
            File.WriteAllText(invalidPath, new string('x', 1024));
            bool cleanupInvoked = false;
            var invalid = new KbSqliteCleanupProvider(invalidPath, clock);
            Assert.Throws<SqliteException>(() => invalid.ExecuteCleanupWithBackup(() =>
            {
                cleanupInvoked = true;
                return new();
            }));

            Assert.False(cleanupInvoked);
            Assert.Equal(firstBytes, File.ReadAllBytes(first.FilePath));
            Assert.Equal(secondBytes, File.ReadAllBytes(second.FilePath));
            Assert.Equal(new[] { first.FilePath, second.FilePath }.Order(), Directory.EnumerateFileSystemEntries(backupDirectory).Order());
        }
        finally
        {
            if (Directory.Exists(backupDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(backupDirectory))
                    File.Delete(file);
                Directory.Delete(backupDirectory);
            }
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }

        static string? ReadBackedUpSerial(string path)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            backup.Open();
            using var command = backup.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("delete", command.ExecuteScalar());
            command.CommandText = "SELECT Sn FROM Result;";
            return command.ExecuteScalar() as string;
        }
    }

    private sealed class BackupClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    }

    private static string CreateDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), $"ProjectKB-Payload-{Guid.NewGuid():N}.db");
    }

    private static SqlSugarClient CreateDbClient(string databasePath)
    {
        return new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath};Pooling=False;Default Timeout=5",
            DbType = SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            string path = databasePath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
