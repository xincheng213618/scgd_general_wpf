using ColorVision.ImageEditor.Algorithms;
using ColorVision.UI;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

internal sealed class RgbCrossConfigurationEditor : JsonParameterEditor
{
    private readonly bool _includeJudgment;
    private RgbCrossConfigurationDraft? _draft;
    internal RgbCrossRegistrationParameters Parameters { get; }

    internal RgbCrossConfigurationEditor(RgbCrossRegistrationParameters parameters)
        : this(RgbCrossConfigurationDraft.SerializeParameters(parameters, includeJudgment: true), true, parameters) { }

    internal RgbCrossConfigurationEditor(string json, bool includeJudgment, RgbCrossRegistrationParameters? parameters = null)
    {
        _includeJudgment = includeJudgment;
        Parameters = parameters ?? new();
        JudgmentSection.Visibility = includeJudgment ? Visibility.Visible : Visibility.Collapsed;
        InitializeEditor(json, Get("默认 3×3，单个十字设为 1×1。"), standalone: parameters == null);
    }

    protected override bool TryBuildForm(string json)
    {
        if (!RgbCrossConfigurationDraft.TryCreate(json, out var candidate, out string error, _includeJudgment)) return Invalid(error);
        _draft = candidate!;
        ResetFields();
        var names = RgbCrossConfigurationDraft.Properties;
        Fill(BasicForm, names.Take(2));
        Fill(AdvancedForm, names.Skip(2));
        if (_includeJudgment) Fill(JudgmentForm, [nameof(_draft.MaximumEdgeSeparationPixels)]);
        return true;
    }

    private void Fill(Panel panel, IEnumerable<string> names)
    {
        var resources = Properties.Resources.ResourceManager;
        foreach (string name in names)
        {
            var property = typeof(RgbCrossConfigurationDraft).GetProperty(name)!;
            var binding = PropertyEditorHelper.CreateTwoWayBinding(_draft!, property);
            binding.NotifyOnSourceUpdated = true;
            var box = PropertyEditorHelper.CreateSmallTextBox(binding);
            box.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            box.SourceUpdated += (_, _) =>
            {
                ClearMessage();
                _draft!.TryApplyTo(Parameters, out _);
            };
            AddField(panel, name, PropertyEditorHelper.GetDisplayName(resources, property), box, PropertyEditorHelper.GetDescription(resources, property));
        }
    }

    protected override void OnJsonEdited()
    {
        if (RgbCrossConfigurationDraft.TryCreate(JsonText.Text, out var candidate, out _, _includeJudgment))
            candidate!.TryApplyTo(Parameters, out _);
    }

    protected override bool TryRead(out string json)
    {
        json = JsonText.Text;
        var candidate = _draft;
        if (EditingJson && !RgbCrossConfigurationDraft.TryCreate(json, out candidate, out string parseError, _includeJudgment))
            return Invalid(parseError);
        return candidate!.TryApplyTo(Parameters, out json, out string error) || Invalid(error, candidate.ErrorProperty);
    }
}
