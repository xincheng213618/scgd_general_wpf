using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.BatchProcessing;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FrequencySpectrum;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.MoireAnalysis;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.ImageEditor.EditorTools.Algorithms
{
    /// <summary>
    /// WPF compatibility adapter over the catalog-driven interactive presentation projection.
    /// Specialized editors remain mapped here, but membership, capability filtering and order
    /// are owned by the catalog rather than by a second UI algorithm list.
    /// </summary>
    public record class AlgorithmsContextMenu(ImageProcessingContext imageContext) : IIEditorToolContextMenu
    {
        private readonly DrawEditorContext? _drawContext;

        private AlgorithmRuntime Runtime => (imageContext ?? throw new InvalidOperationException("The menu has no image context.")).AlgorithmRuntime;

        public AlgorithmsContextMenu(ImageProcessingContext imageContext, DrawEditorContext drawContext)
            : this(imageContext)
        {
            _drawContext = drawContext ?? throw new ArgumentNullException(nameof(drawContext));
        }

        public List<MenuItemMetadata> GetContextMenuItems() => GetContextMenuItems(hasImage: true);

        public List<MenuItemMetadata> GetContextMenuItems(bool hasImage)
        {
            // The workbench needs an image. Batch processing can choose its own inputs on an empty canvas.
            MenuItemMetadata batch = new()
            {
                OwnerGuid = hasImage ? AlgorithmMenuGroups.ProcessingRootId : MenuItemConstants.Menu,
                GuidId = "BatchImageProcessing",
                Order = hasImage ? 0 : 103,
                Header = ColorVision.ImageEditor.Properties.Resources.ImageView_BatchProcessing,
                Command = new RelayCommand(_ => ShowBatchWindow()),
            };
            if (!hasImage) return [batch];

            List<MenuItemMetadata> items =
            [
                new()
                {
                    GuidId = AlgorithmMenuGroups.ProcessingRootId,
                    Order = 103,
                    Header = ColorVision.ImageEditor.Properties.Resources.ImageAlgorithm,
                },
                batch,
                new()
                {
                    GuidId = AlgorithmMenuGroups.AnalysisRootId,
                    Order = 104,
                    Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_AlgorithmCalls,
                },
                new()
                {
                    OwnerGuid = AlgorithmMenuGroups.ImageQuality.Id,
                    GuidId = SFREditorTool.ActionId,
                    Order = 1,
                    Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_SfrMtfAnalysis,
                    Command = new RelayCommand(_ => new SFREditorTool(imageContext, _drawContext).Execute()),
                },
                new()
                {
                    OwnerGuid = AlgorithmMenuGroups.ImageQuality.Id,
                    GuidId = "Artculation",
                    Order = 4,
                    Header = ColorVision.ImageEditor.Properties.Resources.Artculation_MenuHeader,
                    Command = new RelayCommand(_ => new ArtculationEditorTool(imageContext).Execute()),
                },
            ];

            const string bmwSfrActionId = "BmwSfr";
            items.Add(new MenuItemMetadata
            {
                OwnerGuid = AlgorithmMenuGroups.ImageQuality.Id,
                GuidId = bmwSfrActionId,
                Order = 2,
                Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_FourEdgeSfr,
                Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(imageContext, WorkbenchMode.Analysis, bmwSfrActionId)),
            });

            AlgorithmInteractiveCatalogEntry[] interactiveEntries = AlgorithmCatalogProjection.ForInteractiveMenu(Runtime.Catalog)
                .Where(entry => CanExecuteDescriptor(entry.Descriptor))
                .ToArray();
            foreach (AlgorithmInteractiveGroupPresentation group in interactiveEntries
                .Select(entry => entry.Presentation.Group)
                .OfType<AlgorithmInteractiveGroupPresentation>()
                .Concat(AlgorithmMenuGroups.Analysis.Where(group => group != AlgorithmMenuGroups.ColorRegistration))
                .DistinctBy(group => group.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Order)
                .ThenBy(group => group.Id, StringComparer.Ordinal))
            {
                if (items.Any(item => string.Equals(item.GuidId, group.Id, StringComparison.OrdinalIgnoreCase))) continue;
                items.Add(new MenuItemMetadata
                {
                    OwnerGuid = AlgorithmMenuGroups.GetOwnerGuid(group),
                    GuidId = group.Id,
                    Order = group.Order,
                    Header = ResolveHeader(group.DisplayName, group.ResourceKey, group.Id),
                });
            }

            foreach (AlgorithmInteractiveCatalogEntry entry in interactiveEntries)
            {
                string ownerGuid = entry.Presentation.Group?.Id ?? AlgorithmMenuGroups.ProcessingRootId;
                items.Add(new MenuItemMetadata
                {
                    OwnerGuid = ownerGuid,
                    GuidId = entry.Presentation.CompatibilityId,
                    Order = entry.Presentation.Order,
                    Header = ResolveHeader(entry),
                    Command = CreateCommand(entry),
                });
            }

            return items;
        }

        private void ShowBatchWindow()
        {
            BatchImageProcessingWindow window = new(Runtime) { Owner = Application.Current.GetActiveWindow() };
            window.ShowDialog();
        }

        internal AlgorithmDescriptor? GetWorkbenchDescriptor(string compatibilityId)
        {
            var descriptor = FindInteractiveEntry(compatibilityId)?.Descriptor;
            return descriptor != null && DisplayMetrologyEditorTool.SupportsInlineParameters(descriptor)
                && CanExecuteDescriptor(descriptor) ? descriptor : null;
        }

        private AlgorithmInteractiveCatalogEntry? FindInteractiveEntry(string compatibilityId) =>
            AlgorithmCatalogProjection.ForInteractiveMenu(Runtime.Catalog)
                .FirstOrDefault(entry => entry.Presentation.CompatibilityId == compatibilityId);

        internal (AlgorithmDescriptor Descriptor, string PresetName)? GetCorrectionDescriptor(string compatibilityId)
        {
            var entry = FindInteractiveEntry(compatibilityId);
            if (entry == null || CorrectionPresetName(entry) is not { } name || !CanExecuteDescriptor(entry.Descriptor)) return null;
            return (entry.Descriptor, name);
        }

        private static string? CorrectionPresetName(AlgorithmInteractiveCatalogEntry entry)
        {
            if (entry.Presentation.Group != AlgorithmMenuGroups.Correction || !UsesSpecializedAdapter(entry.Descriptor)) return null;
            AlgorithmId id = entry.Descriptor.Id;
            return entry.Presentation.CompatibilityId switch
            {
                "GeometricTransform" when id == StandardAlgorithmIds.GeometricTransform => "geometric-transform",
                "LensDistortionCorrection" when id == StandardAlgorithmIds.LensDistortionCorrection => "lens-distortion-correction",
                "ImageRegistration" when id == StandardAlgorithmIds.ImageRegistration => "image-registration",
                "ImagingCorrection" when id == StandardAlgorithmIds.ImagingCorrection => "imaging-correction",
                _ => null
            };
        }

        private static bool IsProcessingEntry(AlgorithmInteractiveCatalogEntry entry)
        {
            var group = entry.Presentation.Group;
            return (group == AlgorithmMenuGroups.Tone || group == AlgorithmMenuGroups.Filters || group == AlgorithmMenuGroups.Morphology)
                && entry.Descriptor.ResultSemantics == AlgorithmResultSemantics.ImageTransform && UsesSpecializedAdapter(entry.Descriptor);
        }

        internal AlgorithmDescriptor? GetProcessingDescriptor(string compatibilityId)
        {
            var entry = FindInteractiveEntry(compatibilityId);
            return entry != null && IsProcessingEntry(entry) && CanExecuteDescriptor(entry.Descriptor) ? entry.Descriptor : null;
        }

        private RelayCommand CreateCommand(AlgorithmInteractiveCatalogEntry entry)
        {
            string compatibilityId = entry.Presentation.CompatibilityId;
            AlgorithmId id = entry.Descriptor.Id;
            if (DisplayMetrologyEditorTool.SupportsInlineParameters(entry.Descriptor) && entry.Presentation.Group is { } group
                && AlgorithmMenuGroups.GetOwnerGuid(group) == AlgorithmMenuGroups.AnalysisRootId)
                return new RelayCommand(_ => AnalysisWorkbenchTool.Open(imageContext, WorkbenchMode.Analysis, compatibilityId),
                    _ => CanExecuteDescriptor(entry.Descriptor));

            // Only redirect commands that the corresponding page can edit. Direct operations keep their one-click semantics.
            if (CorrectionPresetName(entry) != null || (entry.Descriptor.ParameterType != typeof(NoAlgorithmParameters) && IsProcessingEntry(entry)))
                return new RelayCommand(_ => AnalysisWorkbenchTool.Open(imageContext, WorkbenchMode.Processing, compatibilityId),
                    _ => CanExecuteDescriptor(entry.Descriptor) && (id != StandardAlgorithmIds.WhiteBalance || IsColorImage()));

            string? specialized = UsesSpecializedAdapter(entry.Descriptor) ? compatibilityId : null;
            Action execute = specialized switch
            {
                "InvertImage" when id == StandardAlgorithmIds.Invert => () => new InvertEditorTool(imageContext).Execute(),
                "AutoLevelsAdjust" when id == StandardAlgorithmIds.AutoLevels => () => new AutoLevelsAdjustEditorTool(imageContext).Execute(),
                "RemoveMoire" when id == StandardAlgorithmIds.RemoveMoire => () => new RemoveMoireEditorTool(imageContext).Execute(),
                "Sharpen" when id == StandardAlgorithmIds.Sharpen => () => new SharpenEditorTool(imageContext).Execute(),
                "HistogramEqualization" when id == StandardAlgorithmIds.HistogramEqualization => () => new HistogramEqualizationEditorTool(imageContext).Execute(),
                "FrequencySpectrum" when id == StandardAlgorithmIds.FrequencySpectrum => () => _ = new FrequencySpectrumEditorTool(imageContext).ExecuteAsync(),
                "MoireAnalysis" when id == StandardAlgorithmIds.MoireAnalysis => () => _ = new MoireAnalysisEditorTool(imageContext).ExecuteAsync(),
                _ => () => _ = ExecuteCatalogDefaultAsync(entry.Descriptor),
            };
            return new RelayCommand(_ => execute(), _ => CanExecuteDescriptor(entry.Descriptor));
        }

        private bool CanExecuteDescriptor(AlgorithmDescriptor descriptor)
        {
            int plannedInputCount = UsesSpecializedAdapter(descriptor)
                && descriptor.Id == StandardAlgorithmIds.ImageRegistration
                ? 2
                : DisplayMetrologyIds.All.Contains(descriptor.Id) ? descriptor.MinimumInputCount : 1;
            return StandardAlgorithmAdapterContract.TryGetInteractiveRequiredCapabilities(
                    descriptor,
                    plannedInputCount,
                    hasRoi: false,
                    AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
                    out AlgorithmHostCapabilities required)
                && Runtime.CanExecuteDescriptor(descriptor, required);
        }

        internal static bool UsesSpecializedAdapter(AlgorithmDescriptor descriptor)
            => StandardAlgorithmAdapterContract.IsCompatible(descriptor);

        private static string ResolveHeader(AlgorithmInteractiveCatalogEntry entry)
            => ResolveHeader(entry.Presentation.DisplayName, entry.Presentation.ResourceKey, entry.Descriptor.Name);

        private static string ResolveHeader(string? displayName, string? resourceKey, string fallback)
        {
            if (!string.IsNullOrWhiteSpace(resourceKey))
            {
                CultureInfo culture = ColorVision.ImageEditor.Properties.Resources.Culture ?? CultureInfo.CurrentUICulture;
                string? localized = ColorVision.ImageEditor.Properties.Resources.ResourceManager.GetString(resourceKey, culture);
                if (!string.IsNullOrWhiteSpace(localized)) return localized;
            }
            return displayName ?? fallback;
        }

        private bool IsColorImage() => imageContext.Config.GetProperties<int>("Channel") > 1;

        private async Task ExecuteCatalogDefaultAsync(AlgorithmDescriptor descriptor)
        {
            try
            {
                IAlgorithmParameters parameters = descriptor.ParameterSchema.Defaults
                    .Deserialize(descriptor.ParameterType, AlgorithmJson.Options) as IAlgorithmParameters
                    ?? throw new InvalidOperationException($"Could not create default parameters for '{descriptor.Id}'.");
                if (parameters is not NoAlgorithmParameters)
                {
                    bool submitted = false;
                    PropertyEditorWindow editor = new(parameters, PropertyEditorEditMode.Transactional)
                    {
                        Owner = Application.Current.GetActiveWindow(),
                        Title = descriptor.Name,
                    };
                    editor.Submitted += (_, _) => submitted = true;
                    editor.ShowDialog();
                    if (!submitted) return;
                }

                AlgorithmValidationResult validation = parameters.Validate();
                if (!validation.IsValid)
                {
                    MessageBox.Show(string.Join("; ", validation.Issues), descriptor.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                AlgorithmInvocation invocation = AlgorithmInvocation.Create(descriptor.Id, parameters);
                using AlgorithmResult result = await ImageAlgorithmApplier.ApplyAsync(imageContext, invocation);
                if (result.Status == AlgorithmResultStatus.Succeeded
                    && descriptor.ResultSemantics == AlgorithmResultSemantics.Analysis)
                {
                    DefaultAlgorithmAnalysisResultPresenter.Present(result, descriptor.Name);
                }
                if (result.Status is not AlgorithmResultStatus.Succeeded and not AlgorithmResultStatus.Cancelled)
                {
                    MessageBox.Show(string.Join("; ", result.Failures), descriptor.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception exception)
            {
                MessageBox.Show(exception.Message, descriptor.Name, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
