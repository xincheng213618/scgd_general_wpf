using System.Reflection;

namespace ColorVision.UI
{
    /// <summary>
    /// Configures advanced-property visibility and layout for a generated property editor.
    /// </summary>
    public sealed class PropertyEditorAdvancedOptions
    {
        public PropertyEditorAdvancedOptions(Predicate<PropertyInfo> isAdvancedProperty)
        {
            IsAdvancedProperty = isAdvancedProperty ?? throw new ArgumentNullException(nameof(isAdvancedProperty));
        }

        public Predicate<PropertyInfo> IsAdvancedProperty { get; }

        /// <summary>
        /// Gets or sets whether advanced properties are currently visible.
        /// Reuse the options instance to preserve this state when rebuilding an editor.
        /// </summary>
        public bool ShowAdvancedProperties { get; set; }

        public string ToolTip { get; set; } = "Advanced";

        /// <summary>
        /// Gets or sets whether categories are rendered directly in the editor instead of inside card borders.
        /// </summary>
        public bool UseIntegratedCategoryLayout { get; set; } = true;

        /// <summary>
        /// Gets or sets whether the first rendered category header is visible.
        /// An owning inspector can provide this header itself.
        /// </summary>
        public bool ShowFirstCategoryHeader { get; set; } = true;

        /// <summary>
        /// Gets or sets whether the advanced toggle is rendered in a category header.
        /// An owning inspector can render and control the toggle itself.
        /// </summary>
        public bool ShowAdvancedToggleInCategoryHeader { get; set; } = true;

        /// <summary>Sets a compact label width for an owning inspector.</summary>
        public double? PropertyLabelWidth { get; init; }

        /// <summary>Wrap long captions within the fixed label column instead of truncating them.</summary>
        public bool WrapPropertyLabels { get; init; }
    }
}
