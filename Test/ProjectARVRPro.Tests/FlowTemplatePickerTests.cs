using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Testing;
using ProjectARVRPro.Process;
using System.Collections.ObjectModel;
using System.Windows.Controls;

namespace ProjectARVRPro.Tests;

public sealed class FlowTemplatePickerTests
{
    [Fact]
    public void FilterShowsReferencedTemplatesOnceAndIncludesDisabledSteps()
    {
        StaTest.Run(() =>
        {
            var white = Template("White");
            var whiteAuxiliary = Template("White_Auxiliary");
            var dark = Template("Dark");
            var unused = Template("Unused");
            var all = new ObservableCollection<TemplateModel<FlowParam>> { white, whiteAuxiliary, dark, unused };
            var darkStep = new ProcessMeta { Name = "Manual dark check", FlowTemplate = "dArk", IsEnabled = false, ConfigJson = "{}" };
            var group = new[] { darkStep, Step("WHITE"), Step("white"), Step("Deleted"), Step("White_Aux"), new ProcessMeta() };
            var selector = new ComboBox();
            var selections = new List<int>();
            using var picker = new FlowTemplatePicker(selector, selections.Add);

            picker.ShowTemplates(all, group, onlyActiveGroup: true, selectedFullIndex: 0);

            Assert.Equal(new[] { white, dark }, selector.Items.Cast<TemplateModel<FlowParam>>());
            Assert.Same(white, selector.SelectedItem);
            Assert.Empty(selections);
            Assert.Equal(new[] { white, whiteAuxiliary, dark, unused }, all);
            Assert.False(darkStep.IsEnabled);
            Assert.Equal("dArk", darkStep.FlowTemplate);
            Assert.Equal("{}", darkStep.ConfigJson);

            picker.ShowTemplates(all, group, onlyActiveGroup: false, selectedFullIndex: 0);

            Assert.Equal(all, selector.Items.Cast<TemplateModel<FlowParam>>());
            Assert.Same(white, selector.SelectedItem);
            Assert.Empty(selections);
        });
    }

    [Fact]
    public void GroupSwitchCanHideTheSelectionWithoutChangingCanonicalIndex()
    {
        StaTest.Run(() =>
        {
            var other = Template("Other");
            var white = Template("White");
            var dark = Template("Dark");
            var all = new ObservableCollection<TemplateModel<FlowParam>> { other, white, dark };
            var selector = new ComboBox();
            var selections = new List<int>();
            int canonicalIndex = 2;
            using var picker = new FlowTemplatePicker(selector, index =>
            {
                canonicalIndex = index;
                selections.Add(index);
            });

            picker.ShowTemplates(all, [Step("Dark")], onlyActiveGroup: true, selectedFullIndex: canonicalIndex);
            Assert.Same(dark, selector.SelectedItem);
            Assert.Equal(0, selector.SelectedIndex);

            picker.ShowTemplates(all, [Step("White")], onlyActiveGroup: true, selectedFullIndex: canonicalIndex);
            Assert.Empty(selections);
            Assert.Null(selector.SelectedItem);
            Assert.Equal(2, canonicalIndex);

            picker.ShowTemplates(all, [], onlyActiveGroup: true, selectedFullIndex: canonicalIndex);
            Assert.Empty(selector.Items);
            Assert.Null(selector.SelectedItem);
            Assert.Equal(2, canonicalIndex);

            picker.ShowTemplates(all, [], onlyActiveGroup: false, selectedFullIndex: canonicalIndex);
            Assert.Same(dark, selector.SelectedItem);
            Assert.Equal(2, selector.SelectedIndex);
            Assert.Empty(selections);

            picker.ShowTemplates(all, [Step("White"), Step("Dark")], onlyActiveGroup: true, selectedFullIndex: canonicalIndex);
            selector.SelectedIndex = 0;

            Assert.Same(white, selector.SelectedItem);
            Assert.Equal(1, canonicalIndex);
            Assert.Equal(1, Assert.Single(selections));

            picker.RestoreSelection(2);

            Assert.Same(dark, selector.SelectedItem);
            Assert.Equal(1, selector.SelectedIndex);
            Assert.Equal(1, Assert.Single(selections));
        });
    }

    [Fact]
    public void ReplacedTemplateSourceUsesItsOwnFullIndicesAndTemplateInstances()
    {
        StaTest.Run(() =>
        {
            var firstWhite = Template("White");
            var replacementWhite = Template("White");
            var replacementDark = Template("Dark");
            var original = new ObservableCollection<TemplateModel<FlowParam>> { firstWhite };
            var replacement = new ObservableCollection<TemplateModel<FlowParam>> { replacementDark, Template("Other"), replacementWhite };
            var group = new[] { Step("Dark"), Step("White") };
            var selector = new ComboBox();
            var selections = new List<int>();
            using var picker = new FlowTemplatePicker(selector, selections.Add);

            picker.ShowTemplates(original, group, onlyActiveGroup: true, selectedFullIndex: 0);
            Assert.Same(firstWhite, selector.SelectedItem);

            picker.ShowTemplates(replacement, group, onlyActiveGroup: true, selectedFullIndex: 0);
            Assert.Equal(new[] { replacementDark, replacementWhite }, selector.Items.Cast<TemplateModel<FlowParam>>());
            Assert.Same(replacementDark, selector.SelectedItem);
            Assert.Empty(selections);

            selector.SelectedIndex = 1;

            Assert.Same(replacementWhite, selector.SelectedItem);
            Assert.Equal(2, Assert.Single(selections));
            Assert.Same(firstWhite, Assert.Single(original));
        });
    }

    [Fact]
    public void DisposedPickerStopsForwardingSelectionChanges()
    {
        StaTest.Run(() =>
        {
            var all = new ObservableCollection<TemplateModel<FlowParam>> { Template("White"), Template("Dark") };
            var selector = new ComboBox();
            var selections = new List<int>();
            var picker = new FlowTemplatePicker(selector, selections.Add);
            try
            {
                picker.ShowTemplates(all, [], onlyActiveGroup: false, selectedFullIndex: 0);
            }
            finally
            {
                picker.Dispose();
            }

            selector.ItemsSource = all;
            selector.SelectedIndex = 1;

            Assert.Same(all[1], selector.SelectedItem);
            Assert.Empty(selections);
        });
    }

    private static TemplateModel<FlowParam> Template(string name) => new(name, new FlowParam());

    private static ProcessMeta Step(string flowTemplate) => new() { FlowTemplate = flowTemplate };
}
