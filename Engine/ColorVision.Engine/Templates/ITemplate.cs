using LocalizedText = global::ColorVision.Engine.EngineLocalization;
#pragma warning disable CA1822,CS8602
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Solution;
using ColorVision.UI.Extension;
using log4net;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Threading.Tasks;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Templates
{

    public class ITemplate
    {
        public ITemplate()
        {
            Name = Name ?? Code ?? this.GetType().ToString();
            TemplateControl.AddITemplateInstance(Name, this);
        }

        public int TemplateDicId { get; set; } = -1;

        public string Name { get ; set; }
        public virtual IEnumerable ItemsSource { get; }
        public virtual List<string> GetTemplateNames()
        {
            return new List<string>();
        }

        public virtual string Title { get; set; }

        public string Code { get; set; }

        /// <summary>Retired templates stay registered so existing data can be resolved.</summary>
        public virtual bool IsRetired => false;

        public virtual int Count { get; }

        /// <summary>Restricts the new-template chooser to built-in presets and existing copies; prepared imports remain supported.</summary>
        public virtual bool UseCatalogCreateSources => false;

        public virtual string GetTemplateName(int index)
        {
            throw new NotImplementedException();
        }

        public virtual int GetTemplateIndex(string templateName)
        {
            throw new NotImplementedException();
        }

        internal static int FindTemplateIndexByName<T>(IEnumerable<TemplateModel<T>> source, string templateName) where T : ParamBase
        {
            ArgumentNullException.ThrowIfNull(source);
            int index = -1;
            foreach (TemplateModel<T> template in source)
            {
                index = checked(index + 1);
                if (template.Key == templateName) return index;
            }
            return -1;
        }

        public List<int> SaveIndex { get; set; } = new List<int>();

        public void SetSaveIndex(int Index)
        {
            if (!SaveIndex.Contains(Index))
            {
                SaveIndex.Add(Index);
            }
        }

        public virtual IEnumerable GetValue()
        {
            throw new NotImplementedException();
        }

        public virtual object CreateDefault()
        {
            throw new NotImplementedException();
        }
        public virtual object GetValue(int index)
        {
            throw new NotImplementedException();
        }

        public virtual object GetParamValue(int index)
        {
            throw new NotImplementedException();
        }

        public string NewCreateFileName(string FileName)
        {
            for (int i = 1; i < 9999; i++)
            {
                if (!TemplateControl.ExitsTemplateName($"{FileName}{i}"))
                    return $"{FileName}{i}";
            }
            return FileName;
        }



        public virtual void Save()
        {

        }

        public virtual bool CanSetJsonAsDefault => false;

        public virtual bool SetJsonAsDefault(int selectedIndex, out string message)
        {
            message = Properties.Resources.TemplateEditor_DefaultParametersNotSupported;
            return false;
        }

        public virtual Type GetTemplateType { get; }

        public virtual void Export(int index)
        {

        }

        internal virtual void ExportTemplates(IReadOnlyList<TemplateBase> targets)
        {
            foreach (var target in targets)
            {
                int index = GetSourceIndex(target);
                if (index >= 0) Export(index);
            }
        }

        public virtual bool CopyTo(int index)
        {
            return false;
        }
        public string ImportName { get; set; }

        public virtual bool Import()
        {
            throw new NotImplementedException();
        }
        public virtual bool ImportFile(string filePath)
        {
            throw new NotImplementedException();
        }

        public virtual bool HasCreateTemplateSource => !string.IsNullOrWhiteSpace(ImportName);

        public virtual bool ImportJsonContent(string templateName, string jsonContent)
        {
            if (string.IsNullOrWhiteSpace(jsonContent)) return false;

            string tempDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
            try
            {
                string fileName = Tool.SanitizeFileName(string.IsNullOrWhiteSpace(templateName) ? Code : templateName);
                if (string.IsNullOrWhiteSpace(fileName))
                    fileName = "Template";

                string filePath = Path.Combine(tempDirectory, fileName + ".cfg");
                File.WriteAllText(filePath, jsonContent);
                return ImportFile(filePath);
            }
            finally
            {
                if (Directory.Exists(tempDirectory))
                    Directory.Delete(tempDirectory, true);
            }
        }

        public virtual void ClearCreateTemplateSource()
        {
            ImportName = string.Empty;
        }

        public bool IsSideHide { get; set; }

        public virtual void PreviewMouseDoubleClick(int index)
        {

        }

        public virtual Window CreateManagerWindow(int selectedIndex = 0) => new TemplateEditorWindow(this, selectedIndex);

        public virtual string InitialDirectory { get; set; } 

        public virtual void Load() { }

        public virtual void Delete(int index)
        {
        }

        internal virtual void DeleteTemplates(IReadOnlyList<TemplateBase> targets)
        {
            foreach (var target in targets)
            {
                int index = GetSourceIndex(target);
                if (index >= 0) Delete(index);
            }
        }

        protected TemplateBase[] GetMarkedTemplatesOrCurrent(int index)
        {
            var marked = ItemsSource.OfType<TemplateBase>().Where(item => item.IsSelected).ToArray();
            return marked.Length == 0 ? [(TemplateBase)GetValue(index)] : marked;
        }

        internal int GetSourceIndex(TemplateBase target)
        {
            int index = 0;
            foreach (var item in ItemsSource)
            {
                if (ReferenceEquals(item, target)) return index;
                index++;
            }
            return -1;
        }

        public virtual void Create(string templateName)
        {

        }

        public virtual bool TryCreateTemplate(string templateName, out string message)
        {
            int countBeforeCreate = Count;
            try
            {
                Create(templateName);
                bool created = Count > countBeforeCreate
                    || GetTemplateNames().Any(name => name.Equals(templateName, StringComparison.OrdinalIgnoreCase))
                    || ExitsTemplateName(templateName);
                message = created ? string.Empty : $"创建模板 {templateName} 失败，请检查模板配置或数据库连接。";
                return created;
            }
            catch (Exception ex)
            {
                message = $"创建模板 {templateName} 失败：{ex.Message}";
                return false;
            }
        }

        public virtual void OpenCreate()
        {
            TemplateCreate createWindow = new TemplateCreate(this) { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
            createWindow.ShowDialog();
        }

        public virtual bool ExitsTemplateName(string templateName) => TemplateControl.ExitsTemplateName(templateName);

        public virtual void Create(string templateCode, string templateName)
        {

        }

        public bool IsUserControl { get; set; }


        public virtual UserControl GetUserControl()
        {
            throw new NotImplementedException();
        }
        public virtual UserControl CreateUserControl()
        {
            return new UserControl();
        }

        public virtual void SetUserControlDataContext(int index)
        {
            throw new NotImplementedException();
        }

        public virtual bool SwapTemplateOrder(int index1, int index2)
        {
            return false;
        }

        public virtual Task<bool> SwapTemplateOrderAsync(int index1, int index2)
            => Task.FromResult(SwapTemplateOrder(index1, index2));
    }

    public class ITemplate<T> : ITemplate, ITemplateCreatePresetProvider where T : ParamModBase, new()
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ITemplate<T>));


        public ObservableCollection<TemplateModel<T>> TemplateParams { get; set; } = new ObservableCollection<TemplateModel<T>>();
        public override int GetTemplateIndex(string templateName)
            => FindTemplateIndexByName(TemplateParams, templateName);
        public override List<string> GetTemplateNames()
        {
            return TemplateParams.Select(a => a.Key).ToList();
        }


        public override Type GetTemplateType => typeof(T);

        public int FindIndex(int id) => TemplateParams.ToList().FindIndex(a => a.Id == id);

        public override int Count => TemplateParams.Count;

        public override IEnumerable GetValue() => TemplateParams;

        public override object GetParamValue(int index) => TemplateParams[index].Value;
        public override object GetValue(int index) => TemplateParams[index];

        public override IEnumerable ItemsSource { get => TemplateParams; }

        public override string GetTemplateName(int index) => TemplateParams[index].Key;

        public T? CreateTemp { get; set; }

        public virtual IEnumerable<TemplateCreatePreset> GetCreatePresets() => ParameterTemplatePresets.Read(Code, ParameterTemplatePresets.DetailsKind).Select(preset => preset.Source);

        public virtual bool ApplyCreatePreset(string presetId)
        {
            var preset = ParameterTemplatePresets.Read(Code, ParameterTemplatePresets.DetailsKind).FirstOrDefault(item => item.Source.Id == presetId);
            if (preset == null) return false;
            var definitions = SysDictionaryModDetailDao.Instance.GetAllByPid(TemplateDicId);
            var details = ParameterTemplatePresets.CreateDetails(preset, definitions);
            var master = new ModMasterModel { Id = -1, Pid = TemplateDicId, Name = string.Empty, TenantId = 0 };
            ImportTemp = (T)Activator.CreateInstance(typeof(T), [master, details]);
            CreateTemp = null;
            ImportName = preset.Source.SuggestedName;
            return true;
        }

        public override object CreateDefault()
        {
            List<ModDetailModel> list = new();
            List<SysDictionaryModDetaiModel> sysDic = SysDictionaryModDetailDao.Instance.GetAllByPid(TemplateDicId);
            foreach (var item in sysDic)
            {
                list.Add(new ModDetailModel() { SysPid = item.Id, Pid = -1, ValueA = item.DefaultValue });
            }

            ModMasterModel modMaster = new ModMasterModel() { Pid = TemplateDicId, Name = "", TenantId = 0};
            CreateTemp = (T)Activator.CreateInstance(typeof(T), new object[] { modMaster, list });

            if (ImportTemp != null)
                CreateTemp?.CopyFrom(ImportTemp);
            return CreateTemp ?? new T();
        }


        public virtual void Save(TemplateModel<T> item)
        {
            using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });

            item.Value.ModMaster.Name = item.Value.Name;
            Db.Updateable(item.Value.ModMaster).ExecuteCommand();
            var details = new List<ModDetailModel>();
            item.Value.GetDetail(details);
            Db.Updateable(details).ExecuteCommand();
        }

        public override void Save()
        {
            if (SaveIndex.Count == 0) return;
            using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });

            foreach (var index in SaveIndex)
            {
                if(index >-1 && index < TemplateParams.Count)
                {
                    var item = TemplateParams[index];

                    item.Value.ModMaster.Name = item.Value.Name;
                    Db.Updateable(item.Value.ModMaster).ExecuteCommand();

                    var details = new List<ModDetailModel>();
                    item.Value.GetDetail(details);
                    Db.Updateable(details).ExecuteCommand();
                }
            }
        }

        /// <summary>Keep the original per-parent detail query for collections with meaningful record order.</summary>
        protected virtual bool PreserveDetailReadOrder => false;

        public override void Load()
        { 
            SaveIndex.Clear();
            var backup = TemplateParams.ToDictionary(tp => tp.Id, tp => tp);

            if (MySqlSetting.IsConnect)
            {
                using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });

                List<ModMasterModel> smus = Db.Queryable<ModMasterModel>().Where(x => x.Pid == TemplateDicId).Where(x => x.TenantId == 0).Where(x => x.IsDelete == false).ToList();
                var detailReader = new TemplateDetailReader(Db, smus.Select(master => master.Id),
                    static id => SymbolCache.Instance.Cache.TryGetValue(id, out var definition) ? definition.Symbol : null, PreserveDetailReadOrder);
                foreach (var dbModel in smus)
                {
                    
                    List<ModDetailModel> smuDetails = detailReader.Read(dbModel.Id);
                    if (dbModel != null && smuDetails != null)
                    {
                        if (Activator.CreateInstance(typeof(T), new object[] { dbModel, smuDetails }) is T t)
                        {
                            if (backup.TryGetValue(t.Id, out var model))
                            {
                                model.Value = t;
                                model.Key = t.Name;
                            }
                            else
                            {
                                var templateModel = new TemplateModel<T>(dbModel.Name ?? "default", t);
                                TemplateParams.Add(templateModel);
                            }
                        }
                    }
                }
            }
        }

        public override void Delete(int index) => DeleteTemplates(GetMarkedTemplatesOrCurrent(index));

        internal override void DeleteTemplates(IReadOnlyList<TemplateBase> targets)
        {
            foreach (var target in targets.Cast<TemplateModel<T>>())
            {
                int id = target.Id;
                using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });
                Db.Deleteable<ModMasterModel>().Where(x => x.Id == id).ExecuteCommand();
                Db.Deleteable<ModDetailModel>().Where(x => x.Pid == id).ExecuteCommand();
                TemplateParams.Remove(target);
            }
        }

        public override void Export(int index) => ExportTemplates(GetMarkedTemplatesOrCurrent(index));

        internal override void ExportTemplates(IReadOnlyList<TemplateBase> targets)
        {
            var selected = targets.Cast<TemplateModel<T>>().ToArray();

            if (selected.Length == 1)
            {
                using System.Windows.Forms.SaveFileDialog sfd = new System.Windows.Forms.SaveFileDialog();
                sfd.DefaultExt = "cfg";
                sfd.Filter = "*.cfg|*.cfg";
                sfd.AddExtension = false;
                sfd.RestoreDirectory = true;
                sfd.Title = ColorVision.Engine.Properties.Resources.Engine_Dlg_ExportTemplate;
                sfd.InitialDirectory = SolutionManager.GetInstance().CurrentSolutionExplorer.DirectoryInfo.FullName;
                sfd.FileName = Tool.SanitizeFileName(selected[0].Key);
                if (sfd.FileName.Contains('.'))
                    sfd.FileName = sfd.FileName + ".cfg";
                if (sfd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                selected[0].Value.ToJsonNFile(sfd.FileName);
            }
            else
            {
                using System.Windows.Forms.SaveFileDialog sfd = new System.Windows.Forms.SaveFileDialog();
                sfd.DefaultExt = "zip";
                sfd.Filter = "*.zip|*.zip";
                sfd.AddExtension = true;
                sfd.RestoreDirectory = true;
                sfd.Title = ColorVision.Engine.Properties.Resources.Export;
                sfd.FileName = $"{Code}.zip";
                if (sfd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

                string tempDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
                Directory.CreateDirectory(tempDirectory);
                try
                {
                    // 导出所有模板文件到临时目录
                    foreach (var kvp in selected)
                    {
                        string filePath = Path.Combine(tempDirectory, $"{Tool.SanitizeFileName(kvp.Key)}.cfg");
                        kvp.Value.ToJsonNFile(filePath);
                    }
                    // 创建压缩文件
                    using (FileStream zipToOpen = new FileStream(sfd.FileName, FileMode.Create))
                    {
                        using (ZipArchive archive = new ZipArchive(zipToOpen, ZipArchiveMode.Create))
                        {
                            foreach (string filePath in Directory.GetFiles(tempDirectory))
                            {
                                archive.CreateEntryFromFile(filePath, Path.GetFileName(filePath));
                            }
                        }
                    }
                }
                finally
                {
                    // 清理临时目录
                    Directory.Delete(tempDirectory, true);
                }
            }
        }
        public override bool CopyTo(int index)
        {
            string fileContent = TemplateParams[index].Value.ToJsonN();
            ImportTemp = JsonConvert.DeserializeObject<T>(fileContent);
            if (ImportTemp != null)
            {
                ImportTemp.Id = -1;
            }
            return true;
        }

        public T? ImportTemp { get; set; }

        public override bool HasCreateTemplateSource => ImportTemp != null || !string.IsNullOrWhiteSpace(ImportName);

        public override void ClearCreateTemplateSource()
        {
            ImportName = string.Empty;
            CreateTemp = null;
            ImportTemp = null;
        }

        public override bool Import()
        {
            System.Windows.Forms.OpenFileDialog ofd = new System.Windows.Forms.OpenFileDialog();
            ofd.Filter = "*.cfg|*.cfg";
            ofd.Title = ColorVision.Engine.Properties.Resources.Engine_Dlg_ImportTemplate;
            ofd.RestoreDirectory = true;
            ofd.InitialDirectory = SolutionManager.GetInstance().CurrentSolutionExplorer.DirectoryInfo.FullName;
            if (ofd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return false;

            return ImportFile(ofd.FileName);

        }
        public override bool ImportFile(string filePath)
        {
            if (!File.Exists(filePath)) return false;
            byte[] fileBytes = File.ReadAllBytes(filePath);
            string fileContent = System.Text.Encoding.UTF8.GetString(fileBytes);
            ImportName = Path.GetFileNameWithoutExtension(filePath);
            CreateDefault();
            try
            {
                T Temp = JsonConvert.DeserializeObject<T>(fileContent);
                foreach (var item in Temp.ModDetailModels)
                {
                    CreateTemp.ModDetailModels.First(a => a.SysPid == item.SysPid).ValueA = item.ValueA;
                }
                ImportTemp = CreateTemp;
                return true;
            }
            catch (JsonException ex)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"解析模板文件时出错: {ex.Message}"), "ColorVision");
                return false;
            }
        }


        public T? AddParamMode(string Name, int resourceId = -1)
        {
            using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });

            ModMasterModel modMaster = new ModMasterModel() { Pid = TemplateDicId, Name = Name, TenantId = 0};
            if (resourceId > 0)
                modMaster.ResourceId = resourceId;
            int id = Db.Insertable(modMaster).ExecuteReturnIdentity();
            modMaster.Id = id;

            List<ModDetailModel> details = new();
            foreach (var item in SysDictionaryModDetailDao.Instance.GetAllByPid(TemplateDicId))
            {
                details.Add(new ModDetailModel() { SysPid = item.Id, Pid = modMaster.Id, ValueA = item.DefaultValue });
            }
            Db.Deleteable<ModDetailModel>().Where(x => x.Pid == modMaster.Id).ExecuteCommand();
            Db.Insertable(details).ExecuteCommand();


            if (modMaster.Id > 0)
            {
                ModMasterModel modMasterModel = Db.Queryable<ModMasterModel>().InSingle(modMaster.Id);
                List<ModDetailModel> modDetailModels = Db.Queryable<ModDetailModel>().Where(x => x.Pid == modMaster.Id).ToList();
                if (modMasterModel != null)
                    return (T)Activator.CreateInstance(typeof(T), new object[] { modMasterModel, modDetailModels });
            }
            return null;
        }

        public override void Create(string templateName)
        {
            if (CreateTemp == null && ImportTemp != null)
                CreateDefault();

            T? AddParamMode()
            {
                using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });

                ModMasterModel modMaster = new ModMasterModel() { Pid = TemplateDicId, Name = templateName, TenantId = 0};
                int id = Db.Insertable(modMaster).ExecuteReturnIdentity();
                modMaster.Id = id;

                List<ModDetailModel> details = new();
                if (CreateTemp != null)
                {
                    CreateTemp.GetDetail(details);
                    foreach (var item in details)
                    {
                        item.Pid = modMaster.Id;
                    }
                }
                else
                {
                    List<SysDictionaryModDetaiModel> sysDic = SysDictionaryModDetailDao.Instance.GetAllByPid(TemplateDicId);
                    foreach (var item in sysDic)
                    {
                        details.Add(new ModDetailModel() { SysPid = item.Id, Pid = -1, ValueA = item.DefaultValue });
                    }
                }

                Db.Deleteable<ModDetailModel>().Where(x => x.Pid == modMaster.Id).ExecuteCommand();
                Db.Insertable(details).ExecuteCommand();

                List<ModDetailModel> modDetailModels = Db.Queryable<ModDetailModel>().Where(x => x.Pid == modMaster.Id).ToList();
                return (T)Activator.CreateInstance(typeof(T), new object[] { modMaster, modDetailModels });

            }
            T? param = AddParamMode();
            if (ImportTemp != null) ImportTemp = null;
            if (param != null)
            {
                var a = new TemplateModel<T>(templateName, param);
                TemplateParams.Add(a);
            }
            else
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"数据库创建{typeof(T)}模板失败"), "ColorVision");
            }
        }

        public override bool SwapTemplateOrder(int index1, int index2)
            => TemplateOrderSwap.SwapAsync(this, TemplateParams, index1, index2, false).GetAwaiter().GetResult();

        public override Task<bool> SwapTemplateOrderAsync(int index1, int index2)
            => TemplateOrderSwap.SwapAsync(this, TemplateParams, index1, index2, true);
    }
}
