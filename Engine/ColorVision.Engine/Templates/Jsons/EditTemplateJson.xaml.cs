using LocalizedText = global::ColorVision.Engine.EngineLocalization;
#pragma warning disable CA1805,CS8601,CS8604,CS8625
using ColorVision.UI;
using ColorVision.UI.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Templates.Jsons
{

    public class EditTemplateJsonConfig :IConfig
    {
        public static EditTemplateJsonConfig Instance { get; set; } = ConfigService.Instance.GetRequiredService<EditTemplateJsonConfig>();

        public double Width { get => _Width; set { _Width = value; } }
        private double _Width = double.NaN;

        public bool UsePropertyEditor { get; set; } = true; // Default to property editor mode
    }

    public partial class EditTemplateJson : UserControl, ITemplateUserControl, ITemplateEditorValidation
    {
        private const string SchemaIndexResourceName = "Templates/Jsons/Schemas/schema-index.json";

        private bool _isInPropertyEditorMode = false;
        private bool _isSyncingFromPropertyEditor = false;
        private string _loadedJsonSnapshot = string.Empty;
        private TemplateJsonSchemaInfo? _schemaInfo;

        public EditTemplateJson()
        {
            InitializeComponent();
            PropertyModeButton.GroupName = TextModeButton.GroupName = Guid.NewGuid().ToString("N");
            this.Width = double.IsNaN(EditTemplateJsonConfig.Instance.Width) ? 740 : Math.Max(480, EditTemplateJsonConfig.Instance.Width);
            this.SizeChanged += (s, e) => EditTemplateJsonConfig.Instance.Width = this.ActualWidth;
            textEditor.TextArea.IndentationStrategy = new ICSharpCode.AvalonEdit.Indentation.DefaultIndentationStrategy();
            textEditor.ShowLineNumbers = true;
            textEditor.TextChanged += TextEditor_TextChanged;

            // Set initial mode from config
            _isInPropertyEditorMode = EditTemplateJsonConfig.Instance.UsePropertyEditor;
            UpdateEditorMode();

            // Subscribe to property editor changes
            propertyEditor.JsonValueChanged += PropertyEditor_JsonValueChanged;
            propertyEditor.ValidationStateChanged += (_, _) => UpdateStatus();
            InitializeTextTools();

            Loaded += EditTemplateJson_Loaded;
            Unloaded += EditTemplateJson_Unloaded;
        }

        private void EditTemplateJson_Loaded(object sender, RoutedEventArgs e)
        {
            ColorVision.Themes.ThemeManager.Current.CurrentUIThemeChanged += EditorThemeChanged;
            EditorThemeChanged(ColorVision.Themes.ThemeManager.Current.CurrentUITheme);
        }

        private void EditTemplateJson_Unloaded(object sender, RoutedEventArgs e)
        {
            ColorVision.Themes.ThemeManager.Current.CurrentUIThemeChanged -= EditorThemeChanged;
        }

        private void TextEditor_TextChanged(object? sender, EventArgs e)
        {
            if (_isSyncingFromPropertyEditor) return;
            EditTemplateJsonChanged();
        }

        public void EditTemplateJsonChanged()
        {
            if (IEditTemplateJson != null && TryReadDraft(out _, out _))
                IEditTemplateJson.JsonValue = textEditor.Text;
            UpdateStatus();
        }

        private IEditTemplateJson IEditTemplateJson;


        public void SetParam(object param)
        {
            if (param is IEditTemplateJson editTemplateJson)
            {
                this.DataContext = param; 
                if (IEditTemplateJson !=null)
                    IEditTemplateJson.JsonValueChanged -= IEditTemplateJson_JsonValueChanged;
                if (!ReferenceEquals(IEditTemplateJson, editTemplateJson)) propertyEditor.ResetNavigation();
                IEditTemplateJson = editTemplateJson;
                var templateCode = GetTemplateCode(editTemplateJson);
                if (_schemaInfo == null || !_schemaInfo.SchemaPath.StartsWith("resource://", StringComparison.Ordinal) ||
                    !string.Equals(_schemaInfo.Code, templateCode, StringComparison.OrdinalIgnoreCase))
                    _schemaInfo = TryLoadTemplateSchema(templateCode);
                _loadedJsonSnapshot = IEditTemplateJson.JsonValue ?? string.Empty;
                SetTextSilently(_loadedJsonSnapshot);
                IEditTemplateJson.JsonValueChanged += IEditTemplateJson_JsonValueChanged;
                if (_isInPropertyEditorMode)
                {
                    SetPropertyEditorJson(textEditor.Text);
                    if (!propertyEditor.CanEdit) _isInPropertyEditorMode = false;
                }
                EditorTitleText.Text = GetCurrentTemplateName();
                EditorSubtitleText.Text = _schemaInfo == null ? LocalizedText.Get("模板参数") : $"{_schemaInfo.Title}  ·  {_schemaInfo.Code}";
                EditorSubtitleText.ToolTip = _schemaInfo?.SchemaPath;
                UpdateEditorMode();
                UpdateStatus();
            }
        }

        private void IEditTemplateJson_JsonValueChanged(object? sender, EventArgs e)
        {
            SetTextSilently(IEditTemplateJson.JsonValue);
            if (_isInPropertyEditorMode) SetPropertyEditorJson(textEditor.Text);
            UpdateStatus();
        }

        private void SetPropertyEditorJson(string json)
        {
            propertyEditor.SetJson(json, _schemaInfo?.SchemaJson, _schemaInfo?.Title);
        }

        private static string? GetTemplateCode(IEditTemplateJson editTemplateJson)
        {
            return editTemplateJson is TemplateJsonParam templateJsonParam
                ? templateJsonParam.TemplateJsonModel?.Code
                : null;
        }

        private static TemplateJsonSchemaInfo? TryLoadTemplateSchema(string? templateCode)
        {
            if (string.IsNullOrWhiteSpace(templateCode))
                return null;

            var embeddedSchema = TryLoadEmbeddedTemplateSchema(templateCode);
            if (embeddedSchema != null)
                return embeddedSchema;

            foreach (var indexPath in EnumerateSchemaIndexPaths())
            {
                try
                {
                    if (!File.Exists(indexPath))
                        continue;

                    using var indexDocument = JsonDocument.Parse(File.ReadAllText(indexPath));
                    if (!indexDocument.RootElement.TryGetProperty("schemas", out var schemas) ||
                        schemas.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var schemaItem in schemas.EnumerateArray())
                    {
                        if (!TryGetString(schemaItem, "code", out var code) ||
                            !string.Equals(code, templateCode, StringComparison.OrdinalIgnoreCase) ||
                            !TryGetString(schemaItem, "file", out var relativeFile))
                            continue;

                        var jsonsRoot = Directory.GetParent(Path.GetDirectoryName(indexPath) ?? string.Empty)?.FullName;
                        if (string.IsNullOrWhiteSpace(jsonsRoot))
                            continue;

                        var schemaPath = Path.GetFullPath(Path.Combine(
                            jsonsRoot,
                            relativeFile.Replace('/', Path.DirectorySeparatorChar)));

                        if (!File.Exists(schemaPath))
                            continue;

                        var schemaJson = File.ReadAllText(schemaPath);
                        var title = TryGetString(schemaItem, "name", out var itemName) ? itemName : code;

                        return new TemplateJsonSchemaInfo
                        {
                            Code = code,
                            Title = title,
                            SchemaJson = schemaJson,
                            SchemaPath = schemaPath
                        };
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Load JSON schema failed: {indexPath}, {ex.Message}");
                }
            }

            return null;
        }

        private static TemplateJsonSchemaInfo? TryLoadEmbeddedTemplateSchema(string templateCode)
        {
            try
            {
                var assembly = typeof(EditTemplateJson).Assembly;
                var indexJson = ReadEmbeddedResourceText(assembly, SchemaIndexResourceName);
                if (string.IsNullOrWhiteSpace(indexJson))
                    return null;

                using var indexDocument = JsonDocument.Parse(indexJson);
                if (!indexDocument.RootElement.TryGetProperty("schemas", out var schemas) ||
                    schemas.ValueKind != JsonValueKind.Array)
                    return null;

                foreach (var schemaItem in schemas.EnumerateArray())
                {
                    if (!TryGetString(schemaItem, "code", out var code) ||
                        !string.Equals(code, templateCode, StringComparison.OrdinalIgnoreCase) ||
                        !TryGetString(schemaItem, "file", out var relativeFile))
                        continue;

                    string resourceName = "Templates/Jsons/" + relativeFile.Replace('\\', '/');
                    string windowsResourceName = "Templates/Jsons/" + relativeFile.Replace('/', '\\');
                    var schemaJson = ReadEmbeddedResourceText(assembly, resourceName)
                        ?? ReadEmbeddedResourceText(assembly, windowsResourceName)
                        ?? ReadEmbeddedResourceText(assembly, resourceName.Replace('/', '\\'));
                    if (string.IsNullOrWhiteSpace(schemaJson))
                        continue;

                    var title = TryGetString(schemaItem, "name", out var itemName) ? itemName : code;

                    return new TemplateJsonSchemaInfo
                    {
                        Code = code,
                        Title = title,
                        SchemaJson = schemaJson,
                        SchemaPath = "resource://" + resourceName
                    };
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Load embedded JSON schema failed: {ex.Message}");
            }

            return null;
        }

        private static string? ReadEmbeddedResourceText(Assembly assembly, string resourceName)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
                return null;

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        private static IEnumerable<string> EnumerateSchemaIndexPaths()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var basePath in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                if (string.IsNullOrWhiteSpace(basePath))
                    continue;

                var directory = new DirectoryInfo(basePath);
                for (var depth = 0; directory != null && depth < 8; depth++, directory = directory.Parent)
                {
                    foreach (var relativePath in new[]
                    {
                        Path.Combine("Templates", "Jsons", "Schemas", "schema-index.json"),
                        Path.Combine("Engine", "ColorVision.Engine", "Templates", "Jsons", "Schemas", "schema-index.json")
                    })
                    {
                        var candidate = Path.GetFullPath(Path.Combine(directory.FullName, relativePath));
                        if (seen.Add(candidate))
                            yield return candidate;
                    }
                }
            }
        }

        private static bool TryGetString(JsonElement element, string propertyName, out string value)
        {
            value = string.Empty;
            if (!element.TryGetProperty(propertyName, out var property) ||
                property.ValueKind != JsonValueKind.String)
                return false;

            value = property.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        private void PropertyMode_Click(object sender, RoutedEventArgs e) => SwitchToPropertyEditorMode();
        private void TextMode_Click(object sender, RoutedEventArgs e) => SwitchToTextMode();

        private void SwitchToPropertyEditorMode()
        {
            if (_isInPropertyEditorMode) return;
            if (!TryReadDraft(out var rootKind, out var error) || rootKind != JsonValueKind.Object)
            {
                ShowStatusError(error.Length > 0 ? error : "顶层数组请在 JSON 视图编辑。");
                UpdateEditorMode();
                return;
            }
            SetPropertyEditorJson(textEditor.Text);
            if (!propertyEditor.CanEdit) { UpdateEditorMode(); return; }
            _isInPropertyEditorMode = true;
            EditTemplateJsonConfig.Instance.UsePropertyEditor = true;
            UpdateEditorMode();
            UpdateStatus();
        }

        private void SwitchToTextMode()
        {
            if (_isInPropertyEditorMode && !propertyEditor.ValidateJson())
            {
                ShowStatusError("请先修正错误输入，再切换到 JSON。");
                UpdateEditorMode();
                return;
            }
            _isInPropertyEditorMode = false;
            EditTemplateJsonConfig.Instance.UsePropertyEditor = false;
            UpdateEditorMode();
            UpdateStatus();
        }

        private void UpdateEditorMode()
        {
            textEditor.Visibility = _isInPropertyEditorMode ? Visibility.Collapsed : Visibility.Visible;
            propertyEditor.Visibility = _isInPropertyEditorMode ? Visibility.Visible : Visibility.Collapsed;
            PropertyModeButton.IsChecked = _isInPropertyEditorMode;
            TextModeButton.IsChecked = !_isInPropertyEditorMode;
            FormatButton.Visibility = SearchButton.Visibility = _isInPropertyEditorMode ? Visibility.Collapsed : Visibility.Visible;
            PositionText.Visibility = _isInPropertyEditorMode ? Visibility.Collapsed : Visibility.Visible;
        }

        private void PropertyEditor_JsonValueChanged(object? sender, string json)
        {
            if (_isSyncingFromPropertyEditor) return;
            SetTextSilently(json);
            if (IEditTemplateJson != null) IEditTemplateJson.JsonValue = json;
            UpdateStatus();
        }

        private string GetCurrentTemplateName()
        {
            if (DataContext is TemplateJsonParam templateJsonParam && !string.IsNullOrWhiteSpace(templateJsonParam.Name))
                return templateJsonParam.Name;

            return IEditTemplateJson is TemplateJsonParam fallbackParam && !string.IsNullOrWhiteSpace(fallbackParam.Name)
                ? fallbackParam.Name
                : "Unnamed template";
        }

        private sealed class TemplateJsonSchemaInfo
        {
            public string Code { get; init; } = string.Empty;

            public string Title { get; init; } = string.Empty;

            public string SchemaJson { get; init; } = string.Empty;

            public string SchemaPath { get; init; } = string.Empty;
        }
    }
}
