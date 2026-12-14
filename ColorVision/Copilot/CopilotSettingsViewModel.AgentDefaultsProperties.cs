#pragma warning disable CA1822
using System;
using System.Linq;
using System.Windows.Input;

namespace ColorVision.Copilot
{
    public sealed partial class CopilotSettingsViewModel
    {
        private void MarkAgentSettingsPending() => MarkSettingsPending(DisplayText.Get("Agent 设置已修改，点击应用或保存后生效。"));

        public CopilotShellKind PreferredShell
        {
            get => _preferredShell;
            set
            {
                if (SetProperty(ref _preferredShell, value) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private CopilotShellKind _preferredShell = CopilotShellKind.Auto;

        public int AgentContextWindowTokens
        {
            get => _agentContextWindowTokens;
            set
            {
                var normalized = Math.Clamp(value, CopilotAgentTokenBudget.MinimumContextWindowTokens, CopilotAgentTokenBudget.MaximumContextWindowTokens);
                if (SetProperty(ref _agentContextWindowTokens, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private int _agentContextWindowTokens = CopilotAgentDefaultsConfig.DefaultContextWindowTokens;

        public bool AutoCompactConversationHistory
        {
            get => _autoCompactConversationHistory;
            set
            {
                if (SetProperty(ref _autoCompactConversationHistory, value) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private bool _autoCompactConversationHistory = true;

        public int AutoCompactThresholdPercent
        {
            get => _autoCompactThresholdPercent;
            set
            {
                var normalized = Math.Clamp(
                    value,
                    CopilotAgentDefaultsConfig.MinimumAutoCompactThresholdPercent,
                    CopilotAgentDefaultsConfig.MaximumAutoCompactThresholdPercent);
                if (SetProperty(ref _autoCompactThresholdPercent, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private int _autoCompactThresholdPercent = CopilotAgentDefaultsConfig.DefaultAutoCompactThresholdPercent;

        public string AutoCompactInstructions
        {
            get => _autoCompactInstructions;
            set
            {
                var normalized = value ?? string.Empty;
                if (normalized.Length > CopilotAgentDefaultsConfig.MaximumAutoCompactInstructionsCharacters)
                {
                    var length = CopilotAgentDefaultsConfig.MaximumAutoCompactInstructionsCharacters;
                    if (char.IsHighSurrogate(normalized[length - 1]))
                        length--;
                    normalized = normalized[..length];
                }
                if (SetProperty(ref _autoCompactInstructions, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private string _autoCompactInstructions = string.Empty;

        public int AgentRequestTokenBudget
        {
            get => _agentRequestTokenBudget;
            set
            {
                var normalized = Math.Clamp(value, CopilotAgentRunBudget.MinimumRequestTokenBudget, CopilotAgentRunBudget.MaximumRequestTokenBudget);
                if (SetProperty(ref _agentRequestTokenBudget, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private int _agentRequestTokenBudget = CopilotAgentDefaultsConfig.DefaultRequestTokenBudget;

        public int MaxAgentToolCalls
        {
            get => _maxAgentToolCalls;
            set
            {
                var normalized = Math.Clamp(value, CopilotAgentRunBudget.MinimumToolCalls, CopilotAgentRunBudget.MaximumToolCalls);
                if (SetProperty(ref _maxAgentToolCalls, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private int _maxAgentToolCalls = CopilotAgentDefaultsConfig.DefaultMaxToolCalls;

        public int MaxAgentPasses
        {
            get => _maxAgentPasses;
            set
            {
                var normalized = Math.Clamp(value, CopilotAgentRunBudget.MinimumAgentPasses, CopilotAgentRunBudget.MaximumAgentPasses);
                if (SetProperty(ref _maxAgentPasses, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private int _maxAgentPasses = CopilotAgentDefaultsConfig.DefaultMaxAgentPasses;

        public int AgentTimeoutSeconds
        {
            get => _agentTimeoutSeconds;
            set
            {
                var normalized = Math.Clamp(value, (int)CopilotAgentRunBudget.MinimumTotalDuration.TotalSeconds, (int)CopilotAgentRunBudget.MaximumTotalDuration.TotalSeconds);
                if (SetProperty(ref _agentTimeoutSeconds, normalized) && _isReadyForUserChanges)
                    MarkAgentSettingsPending();
            }
        }
        private int _agentTimeoutSeconds = CopilotAgentDefaultsConfig.DefaultTimeoutSeconds;

        public string NewAgentSkillName
        {
            get => _newAgentSkillName;
            set
            {
                if (!SetProperty(ref _newAgentSkillName, value ?? string.Empty))
                    return;
                OnPropertyChanged(nameof(CanAddAgentSkillOverride));
                CommandManager.InvalidateRequerySuggested();
            }
        }
        private string _newAgentSkillName = string.Empty;

        public bool CanAddAgentSkillOverride
        {
            get
            {
                var name = CopilotAgentSkillOverrideConfig.NormalizeName(NewAgentSkillName);
                return name.Length > 0
                    && AgentSkillSettings.Count(setting => setting.State != CopilotAgentSkillOverrideState.Auto) < CopilotAgentSkillOverrideConfig.MaxEntries
                    && !AgentSkillSettings.Any(setting =>
                        !setting.HasExactPath
                        && string.Equals(setting.Name, name, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
