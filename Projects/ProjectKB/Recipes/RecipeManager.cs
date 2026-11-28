#pragma warning disable CA1822
using LocalizedText = global::ProjectKB.DisplayText;
using ColorVision.Common.MVVM;
using ColorVision.Engine.Templates.Flow;
using log4net;
using ProjectKB.Auth;
using System.IO;
using System.Windows;

namespace ProjectKB
{
    public class RecipeManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(RecipeManager));
        private static RecipeManager? _instance;
        private static readonly object _locker = new();
        private readonly KBConfigurationFile recipesFile;
        private readonly KBConfigurationFile defaultFile;
        public static RecipeManager GetInstance() { lock (_locker) { _instance ??= new RecipeManager(); return _instance; } }

        public static string DirectoryPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ColorVision", "Config");
        public static string RecipeDirectoryPath { get; set; } = Path.Combine(DirectoryPath, "ProjectKB", "Recipes");
        public static string RecipeFixPath { get; set; } = Path.Combine(RecipeDirectoryPath, "ProjectKBRecipe.json");
        public static string RecipeDefaultPath { get; set; } = Path.Combine(RecipeDirectoryPath, "ProjectKBRecipeDefault.json");
        public static string LegacyRecipeFixPath { get; set; } = Path.Combine(DirectoryPath, "ProjectKBRecipe.json");

        public Dictionary<string, KBRecipeConfig> RecipeConfigs { get; set; } = new();

        public KBRecipeConfig RecipeConfig { get; set; } = new();

        public KBRecipeConfig DefaultRecipeConfig { get; set; } = new();

        public string CurrentTemplateName { get; private set; } = string.Empty;

        public RelayCommand EditCommand { get; set; }
        internal string? LoadError { get; }

        public RecipeManager() : this(RecipeFixPath, RecipeDefaultPath, LegacyRecipeFixPath) { }

        internal RecipeManager(string recipesPath, string defaultPath, string legacyPath)
        {
            EditCommand = new RelayCommand(a => Edit());
            recipesFile = new KBConfigurationFile(recipesPath);
            defaultFile = new KBConfigurationFile(defaultPath);

            try
            {
                Dictionary<string, KBRecipeConfig>? recipes = LoadRecipes(recipesFile);
                var defaultRecipe = defaultFile.Load<KBRecipeConfig>();
                RecipeConfigs = recipes ?? LoadRecipes(new KBConfigurationFile(legacyPath)) ?? new();
                DefaultRecipeConfig = defaultRecipe ?? new KBRecipeConfig();
                SyncTemplateRecipes();

                if (recipes == null) recipesFile.Save(RecipeConfigs);
                if (defaultRecipe == null) defaultFile.Save(DefaultRecipeConfig);
            }
            catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
            {
                LoadError = LocalizedText.Get("键盘 Recipe 配置不可用。请检查配置文件，恢复后重启软件。");
                log.Error(LoadError, ex);
            }
        }

        public static void Edit()
        {
            if (!KBAuthManager.GetInstance().RequireAdmin(Application.Current.GetActiveWindow())) return;
            if (GetInstance().LoadError is string error)
            {
                MessageBox.Show(error, LocalizedText.Get("键盘 Recipe 配置"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            EditRecipeWindow editRecipeWindow = new() { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
            editRecipeWindow.ShowDialog();
        }

        public void SyncTemplateRecipes(bool removeDeletedRecipes = false)
        {
            HashSet<string> templateNames = GetTemplateNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool removedRecipe = false;

            if (removeDeletedRecipes)
            {
                foreach (string recipeName in RecipeConfigs.Keys.Where(name => !templateNames.Contains(name)).ToList())
                {
                    RecipeConfigs.Remove(recipeName);
                    removedRecipe = true;
                }

                if (removedRecipe && !string.IsNullOrWhiteSpace(CurrentTemplateName) && !templateNames.Contains(CurrentTemplateName))
                {
                    CurrentTemplateName = string.Empty;
                    RecipeConfig = new KBRecipeConfig();
                }
            }

            foreach (string templateName in templateNames)
            {
                if (!RecipeConfigs.ContainsKey(templateName))
                {
                    RecipeConfigs[templateName] = CreateRecipeFromDefault();
                }
            }

            if (!string.IsNullOrWhiteSpace(CurrentTemplateName))
            {
                SetCurrentTemplate(CurrentTemplateName);
            }

            if (removedRecipe)
            {
                Save();
            }
        }

        public IReadOnlyList<RecipeEditorItem> GetRecipeEditorItems()
        {
            SyncTemplateRecipes(removeDeletedRecipes: true);

            HashSet<string> templateNames = GetTemplateNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<string> names = templateNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OrderByDescending(name => string.Equals(name, CurrentTemplateName, StringComparison.OrdinalIgnoreCase))
                .ThenBy(name => name)
                .ToList();

            return names.Select(name => new RecipeEditorItem(
                    name,
                    EnsureRecipe(name),
                    string.Equals(name, CurrentTemplateName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        public KBRecipeConfig SetCurrentTemplate(string templateName)
        {
            if (string.IsNullOrWhiteSpace(templateName))
            {
                return RecipeConfig;
            }

            CurrentTemplateName = templateName;
            RecipeConfig = EnsureRecipe(templateName);
            return RecipeConfig;
        }

        public KBRecipeConfig EnsureRecipe(string templateName)
        {
            if (!RecipeConfigs.TryGetValue(templateName, out KBRecipeConfig? config))
            {
                config = CreateRecipeFromDefault();
                RecipeConfigs[templateName] = config;
            }
            return config;
        }

        public KBRecipeConfig CreateRecipeFromDefault()
        {
            KBRecipeConfig recipeConfig = new();
            recipeConfig.CopyFrom(DefaultRecipeConfig);
            return recipeConfig;
        }

        public void CopyRecipe(KBRecipeConfig source, KBRecipeConfig target)
        {
            target.CopyFrom(source);
        }

        public void ApplyDefaultTo(KBRecipeConfig target)
        {
            target.CopyFrom(DefaultRecipeConfig);
        }

        public void ApplyDefaultToAll()
        {
            SyncTemplateRecipes(removeDeletedRecipes: true);
            foreach (KBRecipeConfig config in RecipeConfigs.Values)
            {
                ApplyDefaultTo(config);
            }
        }

        public void SetDefaultFrom(KBRecipeConfig source)
        {
            DefaultRecipeConfig.CopyFrom(source);
        }

        public static bool HasAnyLimit(KBRecipeConfig? config)
        {
            if (config == null) return false;

            return config.EnableKeyLvLimit
                || config.EnableAvgLvLimit
                || config.EnableUniformityLimit
                || config.EnableKeyLcLimit
                || config.EnableBacklightAutotune;
        }

        public void Save()
        {
            if (LoadError != null) return;
            try
            {
                recipesFile.Save(RecipeConfigs);
                defaultFile.Save(DefaultRecipeConfig);
            }
            catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
            {
                log.Error("保存键盘 Recipe 配置失败。", ex);
            }
        }

        public static Dictionary<string, KBRecipeConfig>? LoadFromFile(string filePath)
        {
            try
            {
                return LoadRecipes(new KBConfigurationFile(filePath));
            }
            catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
            {
                log.Error($"读取键盘 Recipe 配置失败：{filePath}", ex);
                return null;
            }
        }

        private static Dictionary<string, KBRecipeConfig>? LoadRecipes(KBConfigurationFile file)
        {
            var recipes = file.Load<Dictionary<string, KBRecipeConfig>>();
            if (recipes?.Values.Any(recipe => recipe == null) == true)
                throw new InvalidDataException("键盘 Recipe 条目缺少配置对象。");
            return recipes;
        }

        private static IEnumerable<string> GetTemplateNames()
        {
            return TemplateFlow.Params
                .Select(item => item.Key)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

    }
}
