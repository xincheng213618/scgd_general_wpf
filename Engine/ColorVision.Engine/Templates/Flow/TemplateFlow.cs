using LocalizedText = global::ColorVision.Engine.EngineLocalization;
using ColorVision.Engine.Templates.Browser;
#pragma warning disable CA1822,CA1863
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Compilation;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow.Search;
using ColorVision.Engine.Templates.Flow.Versioning;
using ColorVision.Engine.Templates.Menus;
using ColorVision.UI.Extension;
using ColorVision.UI.Menus;
using log4net;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Threading.Tasks;

namespace ColorVision.Engine.Templates.Flow
{
    public class MenuTemplateFlow : MenuItemBase
    {
        public override string OwnerGuid => nameof(MenuTemplate);
        public override int Order => 0;
        public override string Header => Properties.Resources.MenuFlow;
        public override void Execute()
        {
            new FlowTemplateManagerWindow(new TemplateFlow()) { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }
    }

    public class TemplateFlow : ITemplate<FlowParam>, IAsyncTemplateLoad
    {
        public override bool UseCatalogCreateSources => true;

        private static readonly ILog log = LogManager.GetLogger(typeof(TemplateFlow));
        private const long SlowSaveMilliseconds = 250;

        private static ObservableCollection<TemplateModel<FlowParam>> parameters = [];
        public static ObservableCollection<TemplateModel<FlowParam>> Params
        {
            get => parameters;
            set
            {
                parameters = value;
                UnavailableLocalTemplates = [];
            }
        }

        internal static IReadOnlyList<UnavailableLocalFlowTemplate> UnavailableLocalTemplates { get; private set; } = [];
        internal static bool IsUnavailableLocalTemplate(int id) => UnavailableLocalTemplates.Any(template => template.Id == id);

        public static FlowParam? GetParamOrDefault(int index) => Params.ElementAtOrDefault(index)?.Value;

        private readonly LocalFlowTemplateStorage localStorage;
        private readonly TemplateStorageSource source;
        private PreparedFlowPackage? preparedPackage;
        private bool UseLocalStorage => source.UseLocal;

        public TemplateFlow() : this(LocalFlowTemplateStorage.Default) { }

        public override Window CreateManagerWindow(int selectedIndex = 0) => new FlowTemplateManagerWindow(this, selectedIndex);

        public TemplateFlow(LocalFlowTemplateStorage localStorage, Func<bool>? isMySqlConnected = null, Func<SqlSugarClient>? openMySql = null)
        {
            this.localStorage = localStorage;
            source = isMySqlConnected == null && openMySql == null
                ? TemplateStorageSource.Workstation : new TemplateStorageSource(isMySqlConnected, openMySql);
            IsSideHide = false;
            IsUserControl = true;
            Title = ColorVision.Engine.Properties.Resources.WorkflowEngineTemplateManagement;
            Code = "flow";
            TemplateParams = Params;
        }

        public override void PreviewMouseDoubleClick(int index)
        {
            if (index < 0 || index >= TemplateParams.Count) return;
            new FlowEngineToolWindow(TemplateParams[index].Value) { Owner = Application.Current.GetActiveWindow() }.Show();
        }
        public override bool ExitsTemplateName(string templateName)
        {
            return Params.Any(a => a.Key.Equals(templateName, StringComparison.OrdinalIgnoreCase))
                || IsUnavailableLocalName(templateName);
        }

        public override void Load() => ApplyValues(ReadValues());

        public async Task LoadAsync()
        {
            // Only detached parameters and storage reads run on the worker. Collection
            // publication, bindings and template registration stay on the UI thread.
            FlowTemplateLoadResult result = await Task.Run(ReadValues).ConfigureAwait(false);
            await Application.Current.Dispatcher.InvokeAsync(() => ApplyValues(result));
        }

        private FlowTemplateLoadResult ReadValues()
        {
            IReadOnlyList<FlowParam> values;
            IReadOnlyList<UnavailableLocalFlowTemplate> unavailable = [];
            bool isLocal = UseLocalStorage;
            TemplateDatabase? database = isLocal ? null : source.CaptureDatabase();
            if (database == null) (values, unavailable) = localStorage.LoadAvailable();
            else values = LoadMySql(database);

            foreach (FlowParam value in values)
                TryAttachCatalogRevision(value);
            foreach (UnavailableLocalFlowTemplate item in unavailable)
                log.Warn($"Local flow template '{item.Name}' ({item.Id}) could not be loaded.", item.Error);
            return new FlowTemplateLoadResult(values, unavailable, database);
        }

        private void ApplyValues(FlowTemplateLoadResult result)
        {
            if (result.Database is { IsCurrent: false }) return;
            UnavailableLocalTemplates = result.Unavailable;
            IReadOnlyList<FlowParam> values = result.Values;
            var ids = values.Select(value => value.Id).ToHashSet();
            foreach (var removed in TemplateParams.Where(item => !ids.Contains(item.Id)).ToList()) TemplateParams.Remove(removed);
            for (int index = 0; index < values.Count; index++)
            {
                FlowParam value = values[index];
                var existing = TemplateParams.FirstOrDefault(item => item.Id == value.Id);
                if (existing == null) TemplateParams.Insert(index, new TemplateModel<FlowParam>(value.Name, value));
                else
                {
                    existing.Value = value;
                    existing.Key = value.Name;
                    int oldIndex = TemplateParams.IndexOf(existing);
                    // WPF clears ComboBox selection when the selected item is moved to its own index.
                    if (oldIndex != index) TemplateParams.Move(oldIndex, index);
                }
            }
            Title = Properties.Resources.WorkflowEngineTemplateManagement + (result.Database == null ? LocalizedText.Get(" · 本地") : " · MySQL");
            SaveIndex.Clear();
        }

        private sealed record FlowTemplateLoadResult(
            IReadOnlyList<FlowParam> Values,
            IReadOnlyList<UnavailableLocalFlowTemplate> Unavailable,
            TemplateDatabase? Database);

        internal static FlowParam? ReadLatestSavedFlow(FlowParam current)
        {
            if (LocalFlowTemplateStorage.IsLocalId(current.Id) && current.LocalStorage is { } local)
            {
                FlowParam? saved = local.Find(current.Id);
                if (saved == null || !MatchesFlowKey(current, saved)) return null;
                TryAttachCatalogRevision(saved);
                return saved;
            }

            if (current.Id <= 0 || current.Database is not { } database) return current;

            using var db = database.Open();
            ModMasterModel? master = QueryMySqlFlows(db).First(item => item.Id == current.Id);
            FlowParam? latest = master == null ? null : ReadMySqlFlows(db, [master], database).Single();
            if (!database.IsCurrent) throw TemplateDatabase.Unavailable();
            // Template-manager reconciliation owns ID changes after a sort. A
            // focused read cannot safely adopt a different row as a save target.
            if (latest == null || !MatchesFlowKey(current, latest)) return null;
            TryAttachCatalogRevision(latest);
            return latest;
        }

        private static bool MatchesFlowKey(FlowParam current, FlowParam candidate)
            => string.Equals(current.FlowKey, candidate.FlowKey, StringComparison.Ordinal);

        private static IReadOnlyList<FlowParam> LoadMySql(TemplateDatabase database)
        {
            using var db = database.Open();
            var masters = QueryMySqlFlows(db).OrderBy(item => item.Id).ToList();
            return ReadMySqlFlows(db, masters, database).ToList();
        }

        private static ISugarQueryable<ModMasterModel> QueryMySqlFlows(SqlSugarClient db)
            => db.Queryable<ModMasterModel>().Where(item => item.Pid == 11 && item.TenantId == 0 && !item.IsDelete);

        private static IEnumerable<FlowParam> ReadMySqlFlows(SqlSugarClient db, IEnumerable<ModMasterModel> masters, TemplateDatabase database)
        {
            foreach (var (master, details, resourceId, code) in ReadFlowRows(db, masters))
            {
                yield return new FlowParam(master, details)
                {
                    Database = database,
                    ResourceId = resourceId,
                    ResourceCode = code,
                    FlowKey = FlowTemplateIdentity.Create(master.Id, resourceId, code)
                };
            }
        }

        internal static IEnumerable<(ModMasterModel Master, List<ModDetailModel> Details, int? ResourceId, string? Code)>
            ReadFlowRows(SqlSugarClient db, IEnumerable<ModMasterModel> masters)
        {
            foreach (var batch in masters.Chunk(TemplateDetailReader.ParentsPerBatch))
            {
                int[] ids = batch.Select(master => master.Id).ToArray();
                var details = ids.Length == 1
                    ? ReadSingle(ids[0])
                    : ProjectDetails(db.Queryable<ModDetailModel>().Where(item => ids.Contains(item.Pid)));
                var groups = details.ToLookup(item => item.Pid);
                var rows = new List<(ModMasterModel Master, List<ModDetailModel> Details, int? ResourceId)>(batch.Length);
                foreach (var master in batch)
                {
                    var group = groups[master.Id].ToList();
                    // The first detail owns the canvas and identity. An IN query need not
                    // return legacy multi-detail templates in the original per-parent order.
                    if (ids.Length > 1 && group.Count > 1) group = ReadSingle(master.Id);
                    rows.Add((master, group, GetResourceId(group)));
                }

                int[] resourceIds = rows.Select(row => row.ResourceId.GetValueOrDefault()).Where(id => id > 0).Distinct().ToArray();
                Dictionary<int, string?> codes = resourceIds.Length == 0 ? [] :
                    db.Queryable<SysResourceModel>().Where(resource => resourceIds.Contains(resource.Id))
                        .Select(resource => new { resource.Id, resource.Code }).ToList()
                        .ToDictionary(resource => resource.Id, resource => resource.Code);
                foreach (var row in rows)
                    yield return (row.Master, row.Details, row.ResourceId, row.ResourceId is int id ? codes.GetValueOrDefault(id) : null);
            }

            List<ModDetailModel> ReadSingle(int id) =>
                ProjectDetails(db.Queryable<ModDetailModel>().Where(item => item.Pid == id));
        }

        private static List<ModDetailModel> ProjectDetails(ISugarQueryable<ModDetailModel> query) =>
            query.Select(it => new ModDetailModel
            {
                SysPid = it.SysPid,
                Pid = it.Pid,
                ValueA = it.ValueA,
                ValueB = it.ValueB,
                IsEnable = it.IsEnable,
                IsDelete = it.IsDelete,
                Value = SqlFunc.Subqueryable<SysResourceModel>()
                    .Where(resource => resource.Id == SqlFunc.ToInt32(it.ValueA))
                    .Select(resource => resource.Value)
            }).ToList();

        public override void Delete(int index) => DeleteTemplates(GetMarkedTemplatesOrCurrent(index));

        internal override void DeleteTemplates(IReadOnlyList<TemplateBase> targets)
        {
            foreach (var template in targets.Cast<TemplateModel<FlowParam>>()) DeleteTemplate(template);
        }

        internal TemplateModel<FlowParam>? FindSavedTemplate(int id, string? flowKey)
            => TemplateParams.FirstOrDefault(template => template.Id == id && string.Equals(template.Value.FlowKey, flowKey, StringComparison.Ordinal));

        internal void DeleteTemplate(TemplateModel<FlowParam> template)
        {
            FlowParam value = template.Value;
            int id = value.Id;
            if (LocalFlowTemplateStorage.IsLocalId(id))
            {
                (value.LocalStorage ?? localStorage).Delete(id);
            }
            else
            {
                using var Db = (value.Database ?? source.CaptureDatabase()).Open();
                List<ModDetailModel> de = Db.Queryable<ModDetailModel>().Where(x => x.Pid == id).ToList();
                Db.Deleteable<ModMasterModel>().Where(x => x.Id == id).ExecuteCommand();

                Db.Deleteable<ModDetailModel>().Where(x => x.Pid == id).ExecuteCommand();
                foreach (ModDetailModel model in de)
                {
                    if (int.TryParse(model.ValueA, out int resourceId))
                        Db.Deleteable<SysResourceModel>().Where(x => x.Id == resourceId).ExecuteCommand();
                }
            }
            TemplateParams.Remove(template);
        }

        public override void Save()
        {
            if (SaveIndex.Count == 0) return;

            foreach (var index in SaveIndex)
            {
                if (index > -1 && index < TemplateParams.Count)
                {
                    var item = TemplateParams[index];
                    Save(item);
                }
            }
            SaveIndex.Clear();
        }

        public override void Save(TemplateModel<FlowParam> item)
        {
            if (LocalFlowTemplateStorage.IsLocalId(item.Id) && IsUnavailableLocalName(item.Key))
            {
                string attemptedName = item.Key;
                item.Key = (item.Value.LocalStorage ?? localStorage).Read(item.Id).Name;
                ThrowIfUnavailableLocalName(attemptedName);
            }
            Save2DB(item.Value);
        }

        private static bool IsUnavailableLocalName(string name)
            => UnavailableLocalTemplates.Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        private static void ThrowIfUnavailableLocalName(string name)
        {
            if (IsUnavailableLocalName(name))
                throw new InvalidOperationException(LocalizedText.Format($"名称 {name} 已被无法读取的本地流程占用。"));
        }

        public static void Save2DB(
            FlowParam flowParam,
            FlowTemplateSaveCondition? condition = null)
        {
            ArgumentNullException.ThrowIfNull(flowParam);
            var saveTimer = Stopwatch.StartNew();
            if (LocalFlowTemplateStorage.IsLocalId(flowParam.Id))
            {
                (flowParam.LocalStorage ?? LocalFlowTemplateStorage.Default).Save(flowParam, condition);
                long catalogStartedAt = saveTimer.ElapsedMilliseconds;
                TryRecordCatalogRevision(flowParam);
                long totalMilliseconds = saveTimer.ElapsedMilliseconds;
                if (totalMilliseconds >= SlowSaveMilliseconds)
                    log.Info($"Save2DB: 本地流程慢保存 {totalMilliseconds} ms，模板写入 {catalogStartedAt} ms，版本与索引 {totalMilliseconds - catalogStartedAt} ms");
                return;
            }
            string? expectedContentHash =
                ResolveExpectedContentHash(flowParam, condition);
            log.Info($"Save2DB: 开始保存, FlowParam.Id={flowParam.Id}, Name={flowParam.Name}, DataBase64长度={flowParam.DataBase64?.Length ?? 0}");
            try
            {
                using var Db = (flowParam.Database ?? TemplateStorageSource.Workstation.CaptureDatabase()).Open();
                SysResourceModel? savedResource = null;
                long detailMilliseconds = 0;
                long commitMilliseconds;
                Db.Ado.BeginTran();
                try
                {
                    flowParam.ModMaster.Name = flowParam.Name;
                    int masterResult = Db.Updateable(flowParam.ModMaster).ExecuteCommand();
                    log.Debug($"Save2DB: 更新ModMaster结果={masterResult}");

                    List<ModDetailModel> details = new();
                    flowParam.GetDetail(details);
                    log.Debug($"Save2DB: details数量={details.Count}");
                    if (details.Count > 0)
                    {
                        var model = details[0];
                        SysResourceModel? res = null;
                        int id = 0;
                        bool hasId = int.TryParse(model.ValueA, out id);

                        log.Debug($"Save2DB: model.ValueA={model.ValueA}, hasId={hasId}, id={id}");
                        if (hasId)
                        {
                            // Lock the compatibility resource until commit so
                            // two editors cannot both pass the hash check and
                            // silently overwrite one another.
                            Db.Ado.SqlQuery<int>(
                                """
                                SELECT id
                                FROM t_scgd_sys_resource
                                WHERE id = @id
                                FOR UPDATE
                                """,
                                new { id });
                            res = Db.Queryable<SysResourceModel>().InSingle(id);
                        }

                        if (res != null)
                        {
                            string actualHash = ComputeCanvasHash(
                                res.Value ?? string.Empty);
                            if (!string.IsNullOrWhiteSpace(
                                    expectedContentHash)
                                && !string.Equals(
                                    expectedContentHash,
                                    actualHash,
                                    StringComparison.Ordinal))
                            {
                                throw new FlowTemplateConcurrencyException(
                                    flowParam.Name,
                                    expectedContentHash,
                                    actualHash);
                            }

                            // 资源已存在，更新
                            res.Name = flowParam.Name;
                            res.Value = flowParam.DataBase64;
                            if (string.IsNullOrWhiteSpace(res.Code))
                                res.Code = Guid.NewGuid().ToString("N");
                            int updateResult = Db.Updateable(res).ExecuteCommand();
                            model.ValueA = res.Id.ToString();
                            log.Info($"Save2DB: 更新资源成功, ResId={res.Id}, updateResult={updateResult}");
                        }
                        else
                        {
                            // 新建资源
                            res = new SysResourceModel
                            {
                                Name = flowParam.Name,
                                Type = 101,
                                Value = flowParam.DataBase64,
                                Code = Guid.NewGuid().ToString("N")
                            };
                            res.Id = Db.Insertable(res).ExecuteReturnIdentity();
                            model.ValueA = res.Id.ToString();
                            log.Info($"Save2DB: 新建资源成功, ResId={res.Id}");
                        }

                        // 3. 更新明细表
                        long detailStartedAt = saveTimer.ElapsedMilliseconds;
                        int detailResult = Db.Updateable(details)
                            .Where(md => md.Pid == flowParam.Id)
                            .ExecuteCommand();
                        detailMilliseconds = saveTimer.ElapsedMilliseconds - detailStartedAt;
                        log.Debug($"Save2DB: 更新明细表结果={detailResult}");
                        savedResource = res;
                    }
                    else
                    {
                        log.Warn("Save2DB: details为空, 没有明细数据需要保存");
                    }

                    long commitStartedAt = saveTimer.ElapsedMilliseconds;
                    Db.Ado.CommitTran();
                    commitMilliseconds = saveTimer.ElapsedMilliseconds - commitStartedAt;
                }
                catch
                {
                    try
                    {
                        Db.Ado.RollbackTran();
                    }
                    catch (Exception rollbackException)
                    {
                        log.Error("Save2DB: 回滚数据库事务失败", rollbackException);
                    }
                    throw;
                }

                if (savedResource != null)
                    AssignRuntimeIdentity(flowParam, savedResource);
                UpdateLoadedContentHash(flowParam);
                long catalogStartedAt = saveTimer.ElapsedMilliseconds;
                TryRecordCatalogRevision(flowParam);
                long totalMilliseconds = saveTimer.ElapsedMilliseconds;
                if (totalMilliseconds >= SlowSaveMilliseconds)
                    log.Info($"Save2DB: MySQL 流程慢保存 {totalMilliseconds} ms，连接/主表/资源准备 {catalogStartedAt - detailMilliseconds - commitMilliseconds} ms，明细更新 {detailMilliseconds} ms，事务提交 {commitMilliseconds} ms，版本与索引 {totalMilliseconds - catalogStartedAt} ms");
                log.Info("Save2DB: 保存完成");
            }
            catch (Exception ex)
            {
                log.Error("Save2DB: 保存流程到数据库时发生异常", ex);
                throw;
            }
        }


        internal static void ExportTemplate(TemplateModel<FlowParam> template)
        {
            string name = template.Key;
            string dataBase64 = template.Value.DataBase64;
            using System.Windows.Forms.SaveFileDialog sfd = new System.Windows.Forms.SaveFileDialog();
            bool isLocal = LocalFlowTemplateStorage.IsLocalId(template.Id);
            sfd.DefaultExt = isLocal ? "stn" : "cvflow";
            sfd.Filter = isLocal ? "STN files (*.stn)|*.stn" : ColorVision.Engine.Properties.Resources.Flow_ExportFlowFilter;
            sfd.AddExtension = true;
            sfd.RestoreDirectory = true;
            sfd.Title = ColorVision.Engine.Properties.Resources.Flow_ExportFlow;
            sfd.FileName = Tool.SanitizeFileName(name);
            if (sfd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            byte[] fileBytes = Convert.FromBase64String(dataBase64);
            if (sfd.FileName.EndsWith(".cvflow", StringComparison.OrdinalIgnoreCase))
            {
                var manifest = FlowPackageHelper.CollectTemplatesForExport(name, fileBytes);
                FlowPackageHelper.ExportFlowPackage(sfd.FileName, name, fileBytes, manifest);
            }
            else
            {
                File.WriteAllBytes(sfd.FileName, fileBytes);
            }
        }

        public override void Export(int index) => ExportTemplates(GetMarkedTemplatesOrCurrent(index));

        internal override void ExportTemplates(IReadOnlyList<TemplateBase> selected)
        {
            var targets = selected.Cast<TemplateModel<FlowParam>>().ToArray();
            if (targets.Length == 1)
            {
                ExportTemplate(targets[0]);
                return;
            }

            using System.Windows.Forms.SaveFileDialog sfd = new System.Windows.Forms.SaveFileDialog();
            sfd.DefaultExt = "zip";
            sfd.Filter = "*.zip|*.zip";
            sfd.AddExtension = true;
            sfd.RestoreDirectory = true;
            sfd.Title = ColorVision.Engine.Properties.Resources.Export;
            sfd.FileName = $"{Code}.zip";
            if (sfd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            ExportBatch(sfd.FileName, targets);
        }

        internal static void ExportBatch(string destination, IReadOnlyList<TemplateModel<FlowParam>> targets)
        {
            string[] names = targets.Select(template => Tool.SanitizeFileName(template.Key)).ToArray();
            var reservedNames = names.Select(name => $"{name}.stn").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var writtenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            FlowPackageHelper.WriteArchiveAtomically(destination, archive =>
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    string name = names[i];
                    string entryName = $"{name}.stn";
                    if (!writtenNames.Add(entryName))
                    {
                        int suffix = 2;
                        do { entryName = $"{name} ({suffix++}).stn"; }
                        while (!reservedNames.Add(entryName));
                    }

                    byte[] fileBytes = Convert.FromBase64String(targets[i].Value.DataBase64);
                    using var entry = archive.CreateEntry(entryName).Open();
                    entry.Write(fileBytes);
                }
            });
        }

        public override bool Import()
        {
            System.Windows.Forms.OpenFileDialog ofd = new System.Windows.Forms.OpenFileDialog();
            ofd.Filter = UseLocalStorage ? "STN files (*.stn)|*.stn" : ColorVision.Engine.Properties.Resources.Flow_ImportFlowFilter;
            ofd.Title = ColorVision.Engine.Properties.Resources.ImportFlow;
            ofd.RestoreDirectory = true;
            if (ofd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return false;
            return ImportFile(ofd.FileName);
        }

        public override bool ImportFile(string filePath)
        {
            ClearCreateTemplateSource();
            if (!File.Exists(filePath)) return false;
            if (UseLocalStorage && filePath.EndsWith(".stn", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                FlowPackageStnValidator.ValidateAndDecompress(bytes);
                ImportName = Path.GetFileNameWithoutExtension(filePath);
                ImportTemp = new FlowParam { Id = -1, DataBase64 = Convert.ToBase64String(bytes) };
                return true;
            }
            if (UseLocalStorage) throw new NotSupportedException("本地流程目前支持导入 .stn 画布，关联模板包仍需在服务模式下导入。");

            return filePath.EndsWith(".cvflow", StringComparison.OrdinalIgnoreCase) && PrepareFlowPackage(filePath);
        }

        public override bool ImportJsonContent(string templateName, string jsonContent)
        {
            if (string.IsNullOrWhiteSpace(jsonContent)) return false;

            try
            {
                preparedPackage = null;
                ImportName = templateName;
                ImportTemp = JsonConvert.DeserializeObject<FlowParam>(jsonContent);
                if (ImportTemp != null)
                {
                    ImportTemp.Id = -1;
                    return true;
                }
            }
            catch (JsonException ex)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), string.Format(ColorVision.Engine.Properties.Resources.Flow_ParseFlowSampleError, ex.Message), "ColorVision");
            }

            return false;
        }

        private bool PrepareFlowPackage(string filePath)
        {
            try
            {
                var (stnData, manifest) = FlowPackageHelper.ImportFlowPackage(filePath);
                if (stnData == null || stnData.Length == 0)
                    return false;

                string flowName = Path.GetFileNameWithoutExtension(filePath);
                if (manifest != null && !string.IsNullOrEmpty(manifest.FlowName))
                    flowName = manifest.FlowName;

                ImportName = flowName;
                var draft = new FlowParam { Id = -1, DataBase64 = Convert.ToBase64String(stnData) };
                ImportTemp = draft;
                preparedPackage = new PreparedFlowPackage(draft, flowName, manifest);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), string.Format(ColorVision.Engine.Properties.Resources.Flow_ImportFlowPackageError, ex.Message), "ColorVision");
                return false;
            }
        }

        public override void ClearCreateTemplateSource()
        {
            preparedPackage = null;
            base.ClearCreateTemplateSource();
        }

        internal static string? ResolveExpectedContentHash(
            FlowParam flowParam,
            FlowTemplateSaveCondition? condition)
        {
            ArgumentNullException.ThrowIfNull(flowParam);
            return condition == null
                ? flowParam.LoadedContentHash
                : condition.ExpectedContentHash;
        }



        public override bool CopyTo(int index)
        {
            if (index > -1 && index < TemplateParams.Count)
            {
                preparedPackage = null;
                if (LocalFlowTemplateStorage.IsLocalId(TemplateParams[index].Id))
                {
                    ImportTemp = new FlowParam { Id = -1, DataBase64 = TemplateParams[index].Value.DataBase64 };
                    return true;
                }
                string fileContent = TemplateParams[index].Value.ToJsonN();
                ImportTemp = JsonConvert.DeserializeObject<FlowParam>(fileContent);
                if (ImportTemp != null)
                {
                    ImportTemp.Id = -1;
                }
                return true;
            }
            return false;
        }

        public override void Create(string templateName)
        {
            PreparedFlowPackage? package = preparedPackage != null && ReferenceEquals(preparedPackage.Draft, ImportTemp)
                ? preparedPackage : null;
            if (UseLocalStorage)
            {
                if (package != null) throw new NotSupportedException("关联模板包仍需在服务模式下导入。");
                ThrowIfUnavailableLocalName(templateName);
                var local = new FlowParam { Id = -1, Name = templateName, DataBase64 = ImportTemp?.DataBase64 ?? string.Empty };
                localStorage.Save(local);
                TemplateParams.Add(new TemplateModel<FlowParam>(templateName, local));
                ImportTemp = null;
                TryRecordCatalogRevision(local);
                return;
            }
            var database = source.CaptureDatabase();
            string? importData = ImportTemp?.DataBase64;
            if (package != null)
            {
                ValidatePackageDestination(templateName, database);
                if (package.Manifest is { Templates.Count: > 0 } manifest)
                {
                    var nameMap = FlowPackageHelper.ImportTemplates(manifest, package.FlowName);
                    if (nameMap.Count > 0)
                        importData = Convert.ToBase64String(FlowPackageHelper.ReplaceTemplateNames(Convert.FromBase64String(package.Draft.DataBase64), nameMap));
                }
            }
            FlowParam? param = AddServerFlowParam(templateName, database);
            if (param != null)
            {
                if (importData != null)
                {
                    param.DataBase64 = importData;
                    Save2DB(param);
                    ImportTemp = null;
                    preparedPackage = null;
                }
                var a = new TemplateModel<FlowParam>(templateName, param);
                TemplateParams.Add(a);
            }
            else
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), ColorVision.Engine.Properties.Resources.CreateDataBase+$"{typeof(FlowParam)}"+ ColorVision.Engine.Properties.Resources.TemplateFailed, "ColorVision");
            }
        }

        private void ValidatePackageDestination(string templateName, TemplateDatabase database)
        {
            if (string.IsNullOrWhiteSpace(templateName))
                throw new ArgumentException(Properties.Resources.InputTemplateName, nameof(templateName));
            if (!ExitsTemplateName(templateName))
            {
                using var db = database.Open();
                if (!db.Queryable<ModMasterModel>().Any(item => item.Pid == 11 && item.TenantId == 0 && !item.IsDelete && item.Name == templateName))
                    return;
            }
            throw new InvalidOperationException(LocalizedText.Format($"流程模板 {templateName} 已存在。"));
        }

        private sealed record PreparedFlowPackage(FlowParam Draft, string FlowName, FlowPackageManifest? Manifest);

        private static FlowParam? AddServerFlowParam(string templateName, TemplateDatabase database)
        {
            using var Db = database.Open();
            FlowParam? created = null;
            Db.Ado.BeginTran();
            try
            {
                var flowMaster = new ModMasterModel()
                {
                    Pid = 11,
                    Name = templateName,
                    TenantId = 0
                };
                flowMaster.Id =
                    Db.Insertable(flowMaster).ExecuteReturnIdentity();
                if (flowMaster.Id <= 0)
                    throw new InvalidOperationException("创建流程主记录失败。");

                List<ModDetailModel> list = new();
                foreach (var item in
                    Db.Queryable<SysDictionaryModDetaiModel>().Where(item => item.PId == flowMaster.Pid).ToList())
                {
                    list.Add(new ModDetailModel
                    {
                        SysPid = item.Id,
                        Pid = flowMaster.Id,
                        ValueA = item.DefaultValue
                    });
                }
                Db.Insertable(list).ExecuteCommand();

                var flowDetail = Db.Queryable<ModDetailModel>()
                    .Where(item => item.Pid == flowMaster.Id)
                    .ToList();
                if (flowDetail.Count > 0
                    && int.TryParse(
                        flowDetail[0].ValueA,
                        out int defaultResourceId))
                {
                    var defaultResource =
                        Db.Queryable<SysResourceModel>()
                            .InSingle(defaultResourceId);
                    if (defaultResource != null)
                    {
                        flowDetail[0].Value = defaultResource.Value;
                        var resource = new SysResourceModel
                        {
                            Name = flowMaster.Name,
                            Code = Guid.NewGuid().ToString("N"),
                            Type = defaultResource.Type,
                            Value = defaultResource.Value
                        };
                        resource.Id = Db.Insertable(resource)
                            .ExecuteReturnIdentity();
                        flowDetail[0].ValueA =
                            resource.Id.ToString();
                        Db.Updateable(flowDetail[0])
                            .ExecuteCommand();
                    }
                }

                created = new FlowParam(flowMaster, flowDetail) { Database = database };
                AssignRuntimeIdentity(Db, created, flowDetail);
                Db.Ado.CommitTran();
            }
            catch
            {
                try
                {
                    Db.Ado.RollbackTran();
                }
                catch (Exception rollbackException)
                {
                    log.Error(
                        "AddFlowParam: 回滚数据库事务失败",
                        rollbackException);
                }
                throw;
            }

            TryRecordCatalogRevision(created);
            return created;
        }

        public override IEnumerable<TemplateCreatePreset> GetCreatePresets() => FlowTemplatePresets.All.Select(preset => preset.Source);

        public override bool ApplyCreatePreset(string presetId)
        {
            var preset = FlowTemplatePresets.Find(presetId);
            if (preset == null) return false;
            preparedPackage = null;
            ImportTemp = FlowTemplatePresets.CreateDraft(preset);
            CreateTemp = null;
            ImportName = preset.Source.SuggestedName;
            return true;
        }

        public override object CreateDefault() => CreateTemp = new FlowParam
        {
            Id = -1, Name = ImportTemp?.Name ?? string.Empty, DataBase64 = ImportTemp?.DataBase64 ?? string.Empty,
            CreationPreset = ImportTemp?.CreationPreset
        };

        public override UserControl CreateUserControl() => new FlowTemplateCreatePreview();

        private static void TryRecordCatalogRevision(FlowParam flowParam)
        {
            if (string.IsNullOrWhiteSpace(flowParam.FlowKey)
                || string.IsNullOrWhiteSpace(flowParam.DataBase64))
            {
                flowParam.TemplateRevision = null;
                flowParam.TemplateContentHash = null;
                return;
            }

            try
            {
                var catalogTimer = Stopwatch.StartNew();
                byte[] canvasData =
                    Convert.FromBase64String(flowParam.DataBase64);
                flowParam.LoadedContentHash =
                    FlowSemanticHash.ComputeBinaryHash(canvasData);
                FlowCatalogService catalog =
                    FlowCatalogProvider.Shared;
                long projectionStartedAt = catalogTimer.ElapsedMilliseconds;
                FlowCanvasCatalogBuildResult projection =
                    new FlowCanvasCatalogBuilder().Build(canvasData);
                FlowNodeSearchDocument[] searchDocuments =
                    projection.SearchDocuments
                        .Select(document =>
                            WithFlowTemplateName(
                                document,
                                flowParam.Name))
                        .ToArray();
                long revisionStartedAt = catalogTimer.ElapsedMilliseconds;
                FlowRevision revision = catalog.RecordEditorSave(
                    flowParam.FlowKey,
                    canvasData,
                    projection.SemanticDocument,
                    searchDocuments,
                    message: $"Save template {flowParam.Name}");
                flowParam.TemplateRevision = revision.Revision;
                flowParam.TemplateContentHash = revision.BinaryHash;
                long totalMilliseconds = catalogTimer.ElapsedMilliseconds;
                if (totalMilliseconds >= SlowSaveMilliseconds)
                    log.Info($"流程版本与索引耗时 {totalMilliseconds} ms，目录准备 {projectionStartedAt} ms，画布解析 {revisionStartedAt - projectionStartedAt} ms，记录版本与索引 {totalMilliseconds - revisionStartedAt} ms");
            }
            catch (Exception ex)
            {
                // The template/STN save is the persistence contract. A local
                // catalog failure must not turn a valid save into a false
                // failure.
                flowParam.TemplateRevision = null;
                flowParam.TemplateContentHash = null;
                log.Warn(
                    $"流程 {flowParam.Name} 已保存，仅版本历史/节点搜索索引未更新，不影响流程保存和执行。",
                    ex);
            }
        }

        internal static void RefreshCatalogProjection(
            FlowParam flowParam)
        {
            ArgumentNullException.ThrowIfNull(flowParam);
            TryRecordCatalogRevision(flowParam);
        }

        private static void UpdateLoadedContentHash(
            FlowParam flowParam)
        {
            try
            {
                flowParam.LoadedContentHash =
                    ComputeCanvasHash(
                        flowParam.DataBase64
                            ?? string.Empty);
            }
            catch (FormatException)
            {
                flowParam.LoadedContentHash = null;
            }
        }

        private static string ComputeCanvasHash(
            string dataBase64)
        {
            return FlowSemanticHash.ComputeBinaryHash(
                Convert.FromBase64String(
                    dataBase64 ?? string.Empty));
        }

        private static void TryAttachCatalogRevision(FlowParam flowParam)
        {
            flowParam.TemplateRevision = null;
            flowParam.TemplateContentHash = null;
            flowParam.LoadedContentHash = null;
            try
            {
                flowParam.LoadedContentHash = ComputeCanvasHash(flowParam.DataBase64);
                if (string.IsNullOrWhiteSpace(flowParam.FlowKey) || string.IsNullOrWhiteSpace(flowParam.DataBase64))
                    return;
                FlowRevision? revision = FlowCatalogProvider.Shared.FindRevisionByHash(
                    flowParam.FlowKey, flowParam.LoadedContentHash);
                if (revision == null)
                    return;

                flowParam.TemplateRevision = revision.Revision;
                flowParam.TemplateContentHash = revision.BinaryHash;
            }
            catch (Exception ex)
            {
                log.Error(
                    $"读取流程 {flowParam.Name} 的版本目录失败。",
                    ex);
            }
        }

        private static FlowNodeSearchDocument WithFlowTemplateName(
            FlowNodeSearchDocument source,
            string? flowName)
        {
            return new FlowNodeSearchDocument
            {
                SourceNodeGuid = source.SourceNodeGuid,
                NodePath = source.NodePath,
                NodeTypeKey = source.NodeTypeKey,
                DisplayName = source.DisplayName,
                Title = source.Title,
                TemplateName = string.IsNullOrWhiteSpace(
                        source.TemplateName)
                    ? flowName
                    : source.TemplateName,
                DeviceCode = source.DeviceCode,
                ServiceCode = source.ServiceCode,
                Tags = source.Tags,
            };
        }

        private static int? GetResourceId(List<ModDetailModel> details) =>
            details.Count > 0 && int.TryParse(details[0].ValueA, out int id) && id > 0 ? id : null;

        private static void AssignRuntimeIdentity(
            SqlSugarClient db,
            FlowParam flowParam,
            List<ModDetailModel> details)
        {
            if (GetResourceId(details) is not int resourceId)
            {
                flowParam.FlowKey = FlowTemplateIdentity.Create(
                    flowParam.Id,
                    null,
                    null);
                return;
            }

            SysResourceModel? resource = db.Queryable<SysResourceModel>()
                .Where(item => item.Id == resourceId)
                .Select(item => new SysResourceModel
                {
                    Id = item.Id,
                    Code = item.Code
                })
                .First();
            if (resource != null)
            {
                AssignRuntimeIdentity(flowParam, resource);
            }
            else
            {
                flowParam.ResourceId = resourceId;
                flowParam.FlowKey = FlowTemplateIdentity.Create(
                    flowParam.Id,
                    resourceId,
                    null);
            }
        }

        private static void AssignRuntimeIdentity(
            FlowParam flowParam,
            SysResourceModel resource)
        {
            flowParam.ResourceId = resource.Id;
            flowParam.ResourceCode = resource.Code;
            flowParam.FlowKey = FlowTemplateIdentity.Create(
                flowParam.Id,
                resource.Id,
                resource.Code);
        }
    }
}
