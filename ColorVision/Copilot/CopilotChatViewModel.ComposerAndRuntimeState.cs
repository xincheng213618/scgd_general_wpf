using LocalizedText = global::ColorVision.DisplayText;
#pragma warning disable CA1001,CA1822,CA1859,CA1861,CA1870,CS4014
using ColorVision.Copilot.Mcp;
using ColorVision.Common.MVVM;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Input;

namespace ColorVision.Copilot
{
    public partial class CopilotChatViewModel : ViewModelBase, IDisposable
    {
        public bool IsConversationEmpty => Messages.Count == 0;

        public string ConversationSearchText
        {
            get => _conversationSearchText;
            set
            {
                var normalizedValue = NormalizeConversationSearchText(value);
                if (!SetProperty(ref _conversationSearchText, normalizedValue))
                    return;

                OnPropertyChanged(nameof(IsConversationSearchEmpty));
                OnPropertyChanged(nameof(HasConversationSearchQuery));
                ScheduleConversationSearchRefresh();
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool IsConversationSearchEmpty => string.IsNullOrWhiteSpace(ConversationSearchText);

        public bool HasConversationSearchQuery => !IsConversationSearchEmpty;

        public bool HasNoConversationSearchResults => HasConversationSearchQuery && FilteredConversations.Count == 0;

        public bool IsConversationFindOpen => _conversationFindSession.IsOpen;

        public string ConversationFindText
        {
            get => _conversationFindSession.Query;
            set
            {
                if (!_conversationFindSession.SetQuery(Messages, value))
                    return;

                OnPropertyChanged(nameof(ConversationFindText));
                OnPropertyChanged(nameof(HasConversationFindQuery));
                if (IsConversationFindOpen)
                    NotifyConversationFindStateChanged();
            }
        }

        public bool HasConversationFindQuery => _conversationFindSession.HasQuery;

        public bool HasConversationFindMatches => _conversationFindSession.HasMatches;

        public string ConversationFindStatusText => _conversationFindSession.StatusText;

        public CopilotChatMessage? CurrentConversationFindMatch => _conversationFindSession.Current;

        public bool HasAttachments => Attachments.Count > 0;

        public bool HasActiveDocument => !string.IsNullOrWhiteSpace(_activeDocumentPath);

        public bool IsActiveDocumentAttached => HasActiveDocument && Attachments.Any(item =>
            (item.Type is CopilotAttachmentType.File or CopilotAttachmentType.Image)
            && string.Equals(item.Value, _activeDocumentPath, StringComparison.OrdinalIgnoreCase));

        public bool CanAttachActiveDocument => !IsBusy && HasActiveDocument && !IsActiveDocumentAttached;

        public string ActiveDocumentAttachmentMenuText
        {
            get
            {
                if (!HasActiveDocument)
                    return "添加当前文件（当前没有打开的文件）";

                var fileName = Path.GetFileName(_activeDocumentPath);
                return IsActiveDocumentAttached
                    ? $"当前文件已附加：{fileName}"
                    : $"添加当前文件：{fileName}";
            }
        }

        public string LocalCommandResultTitle
        {
            get => _localCommandResultTitle;
            private set
            {
                Interlocked.Increment(ref _localCommandResultRevision);
                SetProperty(ref _localCommandResultTitle, value ?? string.Empty);
            }
        }

        public string LocalCommandResultText
        {
            get => _localCommandResultText;
            private set
            {
                Interlocked.Increment(ref _localCommandResultRevision);
                if (!SetProperty(ref _localCommandResultText, value ?? string.Empty))
                    return;

                OnPropertyChanged(nameof(HasLocalCommandResult));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool HasLocalCommandResult => !string.IsNullOrWhiteSpace(LocalCommandResultText);

        public bool HasCurrentLiveContext => _currentLiveContext != null;

        public bool HasAvailableCurrentLiveContext => _currentLiveContext?.SnapshotItems?.Count > 0
            && !IsCurrentLiveContextAttached;

        public bool CanAttachCurrentLiveContext => !IsBusy && HasAvailableCurrentLiveContext;

        public bool IsCurrentLiveContextAttached => ResolveAttachedLiveContext(Attachments) != null;

        public string CurrentLiveContextAttachmentLabel
        {
            get
            {
                var label = string.IsNullOrWhiteSpace(_currentLiveContext?.AttachmentTitle)
                    ? _currentLiveContext?.Title
                    : _currentLiveContext.AttachmentTitle;
                return string.IsNullOrWhiteSpace(label) ? LocalizedText.Get("上下文") : label.Trim();
            }
        }

        public bool NeedsModelSetup => SelectedProfile?.IsConfigured != true;

        public string EmptyStateText
        {
            get
            {
                if (!NeedsModelSetup)
                    return LocalizedText.Get("有什么可以帮你？");
                if (Profiles.Count == 0)
                    return LocalizedText.Get("添加第一个模型");
                if (!Profiles.Any(profile => profile.IsAvailable))
                    return LocalizedText.Get("模型已停用");
                if (SelectedProfile is not { IsAvailable: true } profile)
                    return LocalizedText.Get("选择模型");
                if (string.IsNullOrWhiteSpace(profile.BaseUrl))
                    return LocalizedText.Get("请填写 Base URL");
                if (!CopilotProviderEndpoint.Validate(profile).IsValid)
                    return LocalizedText.Get("请检查 Base URL");
                if (string.IsNullOrWhiteSpace(profile.ApiKey))
                    return LocalizedText.Get("缺少 API Key");
                return LocalizedText.Get("请填写模型 ID");
            }
        }

        public string EmptyStateDescription => !NeedsModelSetup
            ? LocalizedText.Get("输入问题，或拖入图片和文件。")
            : Profiles.Count == 0
                ? LocalizedText.Get("连接本机 Codex 或添加 API 供应商。")
                : !Profiles.Any(profile => profile.IsAvailable)
                    ? LocalizedText.Get("在模型设置中启用供应商和模型。")
                    : SelectedProfile is { IsAvailable: true } profile
                        ? LocalizedText.Format($"请补全 {profile.ModelDisplayLabel} 的连接信息。")
                        : LocalizedText.Get("从输入框下方选择一个可用模型。");

        private void NotifyModelSetupChanged()
        {
            OnPropertyChanged(nameof(NeedsModelSetup));
            OnPropertyChanged(nameof(EmptyStateText));
            OnPropertyChanged(nameof(EmptyStateDescription));
            OnPropertyChanged(nameof(CanShowCompactHistory));
            OnPropertyChanged(nameof(CanSelectProfile));
        }

        public string PrimaryActionGlyph
        {
            get
            {
                if (IsPromptHistorySearchOpen)
                    return "✓";
                if (HasExclusiveLocalOperation || HasSelectedImagePreparation)
                    return "■";
                if (IsViewingActiveRun)
                {
                    return ActiveHostedRunInteraction.PrimaryAction switch
                    {
                        CopilotHostedRunPrimaryAction.Cancel => "×",
                        CopilotHostedRunPrimaryAction.None => "…",
                        _ => "■",
                    };
                }
                return IsViewingQueuedRun ? "×" : "↑";
            }
        }

        public string PrimaryActionToolTip
        {
            get
            {
                if (IsPromptHistorySearchOpen)
                    return HasPromptHistorySearchResults
                        ? LocalizedText.Get("把选中的历史请求恢复到输入框")
                        : LocalizedText.Get("请修改历史搜索关键词");
                if (_isCompactingConversation)
                    return LocalizedText.Get("停止上下文压缩");
                if (_isEndingConversation)
                    return LocalizedText.Get("正在保存会话变更，请稍候");
                if (_fileAttachmentCts != null)
                    return LocalizedText.Get("停止处理附件");
                if (_webPageAttachmentCts != null)
                    return LocalizedText.Get("停止读取网页附件");
                if (HasSelectedImagePreparation)
                    return LocalizedText.Get("停止准备图片附件");
                if (IsViewingQueuedRun)
                    return LocalizedText.Get("取消这个排队任务");
                if (IsViewingActiveRun)
                {
                    return ActiveHostedRun?.State switch
                    {
                        CopilotHostedRunState.PauseRequested => LocalizedText.Get("正在暂停当前 Agent 任务；再次点击将改为取消"),
                        CopilotHostedRunState.CancelRequested => LocalizedText.Get("正在取消当前任务"),
                        _ => IsAgentRequestActive ? LocalizedText.Get("停止当前 Agent 任务") : Properties.Resources.CopilotStopGeneration,
                    };
                }
                if (IsBusy)
                {
                    var admission = EvaluateComposerRequestAdmission(ResolveComposerRequestMode());
                    return GetRequestAdmissionText(admission);
                }

                var action = Properties.Resources.CopilotSend;
                var preview = BuildComposerRequestPreview();
                return string.IsNullOrWhiteSpace(preview)
                    ? action
                    : $"{action}{Environment.NewLine}{Environment.NewLine}{preview}";
            }
        }

        public CopilotConversationRecord? SelectedConversation
        {
            get => _conversationSession.SelectedConversation;
            set => SelectConversation(value, persist: true);
        }

        public CopilotAgentAccessMode ComposerAccessMode
        {
            get
            {
                var conversationMode = SelectedConversation?.AccessMode
                    ?? CopilotAgentAccessMode.ConfirmProtectedActions;
                if (conversationMode == CopilotAgentAccessMode.FullAccess)
                    return conversationMode;

                return _state.DefaultAccessMode == CopilotAgentAccessMode.UnrestrictedFullAccess
                    ? CopilotAgentAccessMode.UnrestrictedFullAccess
                    : conversationMode;
            }
        }

        public bool IsComposerFullAccess => ComposerAccessMode == CopilotAgentAccessMode.UnrestrictedFullAccess;

        public bool IsComposerTemporaryAutoReview => ComposerAccessMode == CopilotAgentAccessMode.FullAccess;

        public bool IsComposerElevatedAccess => !IsComposerConfirmAccess;

        public bool IsComposerConfirmAccess => ComposerAccessMode == CopilotAgentAccessMode.ConfirmProtectedActions;

        public string ComposerAccessModeLabel => IsComposerFullAccess ? LocalizedText.Get("完全访问") : !IsComposerTemporaryAutoReview
            ? LocalizedText.Get("按需确认")
            : SelectedConversation?.IsFullAccessPreparedForNextTask == true
                ? LocalizedText.Get("自动复核 · 下一任务")
                : LocalizedText.Get("自动复核 · 本任务");

        public string ComposerAccessModeToolTip => IsComposerFullAccess
            ? LocalizedText.Get("完全访问：受保护工具直接执行，无需逐次确认或模型复核。该选择会保留，直到手动切换回按需确认。")
            : IsComposerTemporaryAutoReview
            ? BuildFullAccessToolTip()
            : LocalizedText.Get("受保护操作执行前逐次确认。可为下一任务临时授权；已有待审批操作始终需要单独决定。");

        internal bool TrySelectConversation(string? conversationId)
        {
            if (string.IsNullOrWhiteSpace(conversationId) || !CanSwitchConversation)
                return false;

            var conversation = Conversations.FirstOrDefault(item =>
                string.Equals(item.Id, conversationId.Trim(), StringComparison.Ordinal));
            if (conversation == null)
                return false;

            SelectConversation(conversation, persist: true, preferredProfileId: conversation.ProfileId);
            return true;
        }

        public CopilotProfileConfig? SelectedProfile
        {
            get => _conversationSession.SelectedProfile;
            set => SelectProfile(value, syncConversation: true, persist: true);
        }

        public string SelectedProfileToolTip
        {
            get
            {
                var profile = SelectedProfile;
                if (profile == null)
                    return LocalizedText.Get("选择模型");

                var builder = new StringBuilder();
                builder.AppendLine(profile.DisplayLabel);
                builder.AppendLine(profile.SecondaryLabel);
                builder.AppendLine(LocalizedText.Format($"推理：{profile.ReasoningLabel}"));

                if (!string.IsNullOrWhiteSpace(profile.BaseUrl))
                    builder.AppendLine(profile.BaseUrl.Trim());

                return builder.ToString().TrimEnd();
            }
        }

        public string ComposerTokenSummary
        {
            get => _composerTokenSummary;
            private set => SetProperty(ref _composerTokenSummary, value ?? string.Empty);
        }
        private string _composerTokenSummary = "Token usage appears after sending";

        public string ComposerTokenDetails
        {
            get => _composerTokenDetails;
            private set => SetProperty(ref _composerTokenDetails, value ?? string.Empty);
        }
        private string _composerTokenDetails = "Local estimates are disabled. This panel shows only token usage returned by the API.";

        public bool IsConversationContextReduced
        {
            get => _isConversationContextReduced;
            private set
            {
                if (SetProperty(ref _isConversationContextReduced, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }
        private bool _isConversationContextReduced;

        public string ConversationContextCompactionToolTip
        {
            get => _conversationContextCompactionToolTip;
            private set => SetProperty(ref _conversationContextCompactionToolTip, value ?? string.Empty);
        }
        private string _conversationContextCompactionToolTip = string.Empty;

        public string ConversationContextUsageLabel
        {
            get => _conversationContextUsageLabel;
            private set => SetProperty(ref _conversationContextUsageLabel, value ?? string.Empty);
        }
        private string _conversationContextUsageLabel = "历史 0%";

        public string ConversationContextUsageToolTip
        {
            get => _conversationContextUsageToolTip;
            private set => SetProperty(ref _conversationContextUsageToolTip, value ?? string.Empty);
        }
        private string _conversationContextUsageToolTip = string.Empty;

        public bool IsConversationContextUnderPressure
        {
            get => _isConversationContextUnderPressure;
            private set => SetProperty(ref _isConversationContextUnderPressure, value);
        }
        private bool _isConversationContextUnderPressure;

        public bool IsProviderRateLimitStatusVisible
        {
            get => _isProviderRateLimitStatusVisible;
            private set => SetProperty(ref _isProviderRateLimitStatusVisible, value);
        }
        private bool _isProviderRateLimitStatusVisible;

        public string ProviderRateLimitStatusLabel
        {
            get => _providerRateLimitStatusLabel;
            private set => SetProperty(ref _providerRateLimitStatusLabel, value ?? string.Empty);
        }
        private string _providerRateLimitStatusLabel = string.Empty;

        public string ProviderRateLimitStatusToolTip
        {
            get => _providerRateLimitStatusToolTip;
            private set => SetProperty(ref _providerRateLimitStatusToolTip, value ?? string.Empty);
        }
        private string _providerRateLimitStatusToolTip = string.Empty;

        public bool IsProviderRateLimitUnderPressure
        {
            get => _isProviderRateLimitUnderPressure;
            private set => SetProperty(ref _isProviderRateLimitUnderPressure, value);
        }
        private bool _isProviderRateLimitUnderPressure;

        public string InputText
        {
            get => IsPromptHistorySearchOpen
                ? _promptHistorySearchQuery
                : _composerSession.Text;
            set
            {
                var normalizedValue = value ?? string.Empty;
                if (IsPromptHistorySearchOpen)
                {
                    if (string.Equals(
                        _promptHistorySearchQuery,
                        normalizedValue,
                        StringComparison.Ordinal))
                    {
                        return;
                    }

                    _promptHistorySearchQuery = normalizedValue;
                    NotifyComposerTextChanged(synchronizeDraft: false);
                    return;
                }

                if (!_composerSession.SetText(normalizedValue))
                    return;

                NotifyComposerTextChanged(synchronizeDraft: !IsPromptHistorySearchOpen);
            }
        }

        private void NotifyComposerTextChanged(bool synchronizeDraft)
        {
            OnPropertyChanged(nameof(InputText));
            if (!_isApplyingPromptHistory)
                _promptHistoryNavigator.Reset();
            if (IsPromptHistorySearchOpen)
            {
                RefreshPromptHistorySearchResults();
                OnPropertyChanged(nameof(IsInputEmpty));
                CommandManager.InvalidateRequerySuggested();
                return;
            }
            if (synchronizeDraft)
                SynchronizeSelectedConversationComposerDraft();
            OnPropertyChanged(nameof(IsInputEmpty));
            RefreshLocalCommandSuggestions();
            OnPropertyChanged(nameof(CanSubmitUserQuestionAnswer));
            OnPropertyChanged(nameof(CanSteerCurrentRun));
            OnPropertyChanged(nameof(CanQueueCurrentRunFollowUp));
            RefreshComposerReferenceSuggestions();
            RefreshComposerTokenEstimate();
            NotifyPromptHistoryPrefixCompletionChanged();
            CommandManager.InvalidateRequerySuggested();
        }

        public int ComposerMaximumCharacters => CopilotConversationHistoryWindow.MaximumContentCharacterLimit;

        public bool IsPromptHistorySearchOpen
        {
            get => _isPromptHistorySearchOpen;
            private set
            {
                if (!SetProperty(ref _isPromptHistorySearchOpen, value))
                    return;

                OnPropertyChanged(nameof(InputPlaceholder));
                OnPropertyChanged(nameof(PrimaryActionGlyph));
                OnPropertyChanged(nameof(PrimaryActionToolTip));
                OnPropertyChanged(nameof(HasPromptHistorySearchResults));
                OnPropertyChanged(nameof(PromptHistorySearchHeader));
                OnPropertyChanged(nameof(PromptHistorySearchStatusText));
                OnPropertyChanged(nameof(CanOpenExpandedComposerEditor));
                RefreshLocalCommandSuggestions();
                NotifyPromptHistoryPrefixCompletionChanged();
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool HasPromptHistorySearchResults =>
            IsPromptHistorySearchOpen && PromptHistorySearchResults.Count > 0;

        public string PromptHistorySearchHeader =>
            $"历史请求 · {PromptHistorySearchScopeLabel} · {PromptHistorySearchResults.Count:N0}";

        public string PromptHistorySearchStatusText => HasPromptHistorySearchResults
            ? "继续输入可筛选；保存快捷键切换范围，选中后只恢复到输入框，不会自动发送。"
            : "没有匹配的可见历史请求；保存快捷键可切换范围，或按 Esc 关闭。";

        public string PromptHistorySearchScopeLabel =>
            _promptHistorySearchScope == CopilotPromptHistorySearchScope.AllConversations
                ? LocalizedText.Get("全部会话")
                : LocalizedText.Get("当前会话");

        public CopilotPromptHistorySearchItem? SelectedPromptHistorySearchResult
        {
            get => _selectedPromptHistorySearchResult;
            set => SetProperty(ref _selectedPromptHistorySearchResult, value);
        }

        public bool IsNavigatingPromptHistory => _promptHistoryNavigator.IsActive;

        public bool HasPromptHistoryPrefixCompletion =>
            TryResolvePromptHistoryPrefixCompletion(out _);

        public string PromptHistoryPrefixCompletionText =>
            TryResolvePromptHistoryPrefixCompletion(out var completion)
                ? completion.FullText
                : string.Empty;


        private CopilotHostedAgentRun? ActiveHostedRun => _taskHost.ActiveRun is { IsQueuedLocalCommand: false } run
            ? run
            : null;

        private CopilotHostedRunInteraction ActiveHostedRunInteraction =>
            CopilotHostedRunInteractionPolicy.Evaluate(ActiveHostedRun?.State ?? CopilotHostedRunState.Completed);

        private CopilotHostedAgentRun? SelectedHostedRun =>
            _taskHost.FindRunByConversationId(SelectedConversation?.Id) is { IsQueuedLocalCommand: false } run
                ? run
                : null;

        private bool IsAgentRequestActive => ActiveHostedRun?.IsAgent == true;

        private bool IsViewingActiveRun => string.Equals(ActiveHostedRun?.ConversationId, SelectedConversation?.Id, StringComparison.Ordinal);

        private bool IsViewingQueuedRun => SelectedHostedRun?.State == CopilotHostedRunState.Queued;

        internal bool CanShowConversationRewindShortcut =>
            SelectedConversation != null
            && !IsBusy
            && !IsEditingMessage
            && CanSwitchConversation;

        private CopilotLocalCommandComposerContext ResolveLocalCommandComposerContext()
        {
            if (IsAnsweringUserQuestion)
                return CopilotLocalCommandComposerContext.AwaitingUserAnswer;
            if (IsViewingQueuedRun)
                return CopilotLocalCommandComposerContext.QueuedRun;
            return IsViewingActiveRun
                ? CopilotLocalCommandComposerContext.ActiveRun
                : CopilotLocalCommandComposerContext.Idle;
        }

        private CopilotChatMessage? ActiveUserQuestionMessage
        {
            get
            {
                var run = ActiveHostedRun;
                if (run?.IsAgent != true)
                    return null;
                var conversation = Conversations.FirstOrDefault(item =>
                    string.Equals(item.Id, run.ConversationId, StringComparison.Ordinal));
                return conversation?.Messages.LastOrDefault(message =>
                    !message.IsUser
                    && message.UserQuestion?.IsPending == true
                    && string.Equals(message.UserQuestion.TaskId, run.Id, StringComparison.Ordinal));
            }
        }

        private CopilotUserQuestionSnapshot? ActiveUserQuestion => ActiveUserQuestionMessage?.UserQuestion;

        public bool IsAnsweringUserQuestion => IsBusy
            && IsAgentRequestActive
            && IsViewingActiveRun
            && ActiveHostedRunInteraction.AcceptsNewInput
            && ActiveUserQuestion?.IsPending == true;

        public bool CanSubmitUserQuestionAnswer => IsAnsweringUserQuestion
            && CopilotUserQuestionSnapshot.TryNormalizeAnswer(InputText, out _);

        public bool CanSteerCurrentRun => IsBusy
            && IsAgentRequestActive
            && IsViewingActiveRun
            && ActiveHostedRunInteraction.AcceptsNewInput
            && !IsAnsweringUserQuestion
            && !IsInputEmpty;

        public bool CanQueueCurrentRunFollowUp => CanSteerCurrentRun
            && ActiveHostedRun is { } activeRun
            && SelectedConversation is { } conversation
            && _taskHost.EvaluateFollowUpAdmission(conversation.Id, activeRun.Mode).IsAllowed;

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy == value)
                    return;

                _isBusy = value;
                if (value && IsPromptHistorySearchOpen)
                    DismissPromptHistorySearch();
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanSwitchConversation));
                OnPropertyChanged(nameof(CanSelectProfile));
                OnPropertyChanged(nameof(PrimaryActionGlyph));
                OnPropertyChanged(nameof(PrimaryActionToolTip));
                OnPropertyChanged(nameof(AttachmentMenuToolTip));
                OnPropertyChanged(nameof(CanAttachCurrentLiveContext));
                OnPropertyChanged(nameof(IsAnsweringUserQuestion));
                OnPropertyChanged(nameof(CanSubmitUserQuestionAnswer));
                OnPropertyChanged(nameof(CanSteerCurrentRun));
                OnPropertyChanged(nameof(CanQueueCurrentRunFollowUp));
                OnPropertyChanged(nameof(InputPlaceholder));
                RefreshComposerTokenEstimate();
                CommandManager.InvalidateRequerySuggested();
            }
        }
        private bool _isBusy;

        public bool CanSwitchConversation => !_isEndingConversation
            && (!IsBusy || IsAgentRequestActive);

        public bool CanSelectProfile => !IsBusy && Profiles.Any(profile => profile.IsAvailable);

        public bool IsMcpEnabled => _config.McpEnabled;

        public bool IsMcpRunning => _config.McpEnabled && CopilotMcpServer.Instance.IsRunning;

        public bool IsControlModeVisible => _config.McpEnabled || HasPendingMcpActions || HasRecentMcpFailures;

        public bool HasPendingMcpActions => _hasPendingMcpActions;

        public bool HasRecentMcpFailures => _hasRecentMcpFailures;

        public string McpStatusLabel
        {
            get
            {
                var pendingCount = _approvalCoordinator.TotalPendingCount;
                if (pendingCount > 0)
                    return pendingCount == 1 ? LocalizedText.Get("等待确认") : LocalizedText.Format($"等待确认 {pendingCount}");

                if (HasRecentMcpFailures)
                    return LocalizedText.Get("控制异常");

                if (!_config.McpEnabled)
                    return string.Empty;

                return CopilotMcpServer.Instance.IsRunning ? LocalizedText.Get("控制运行中") : LocalizedText.Get("控制停止");
            }
        }

        public string McpStatusToolTip
        {
            get => BuildMcpDiagnosticsReport(verbose: false);
        }

    }
}
