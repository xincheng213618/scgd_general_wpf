using LocalizedText = global::ColorVision.DisplayText;
using ColorVision.Themes;
using ColorVision.Common.MVVM;
using ColorVision.UI.Docking;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Copilot
{
    public partial class CopilotChatPanel : UserControl, IDockPanelTitleActionProvider
    {
        private const double CompactSidebarThreshold = 960;
        private const double CompactComposerThreshold = 560;
        private const double ExpandedSidebarWidth = 232;
        private const byte VirtualKeyLeftWindows = 0x5B;
        private const byte VirtualKeyH = 0x48;
        private const uint KeyEventKeyUp = 0x0002;

        private CopilotChatViewModel? _attachedViewModel;
        private ObservableCollection<CopilotChatMessage>? _attachedMessages;
        private readonly HashSet<CopilotChatMessage> _attachedMessageItems = new();
        private readonly CopilotDoubleEscapeGesture _rewindEscapeGesture = new();
        private ScrollViewer? _messagesScrollViewer;
        private bool _isCompactSidebar;
        private bool _isConversationSidebarExpanded = true;
        private bool _hasConversationSearchPreviewSelection;
        private bool _isScrollToBottomPending;
        private bool _isFindNavigationPending;
        private bool _isThemeSubscriptionActive;
        private long _messageNavigationVersion;
        private DispatcherOperation? _messageNavigationOperation;

        public IReadOnlyList<DockPanelTitleAction> TitleActions { get; }

        public CopilotChatPanel()
        {
            TitleActions = new[]
            {
                new DockPanelTitleAction(new RelayCommand(
                    _ => (DataContext as CopilotChatViewModel)?.OpenSettingsCommand.Execute(null),
                    _ => DataContext is CopilotChatViewModel vm && vm.OpenSettingsCommand.CanExecute(null)),
                    "\uE713", LocalizedText.Get("Copilot 设置")),
            };
            InitializeComponent();
            BindPromptCaretToThemeResource(PromptTextBox);
            DataContextChanged += CopilotChatPanel_DataContextChanged;
            Loaded += CopilotChatPanel_Loaded;
            PreviewKeyDown += CopilotChatPanel_PreviewKeyDown;
            SizeChanged += CopilotChatPanel_SizeChanged;
            ComposerFooterGrid.SizeChanged += (_, _) => UpdateComposerLayout();
            AccessModeButton.SizeChanged += (_, _) => UpdateComposerLayout();
            ComposerActionStack.SizeChanged += (_, _) => UpdateComposerLayout();
            Unloaded += CopilotChatPanel_Unloaded;
            DataObject.AddPastingHandler(PromptTextBox, PromptTextBox_Pasting);
            PromptTextBox.SelectionChanged += PromptTextBox_SelectionChanged;
            PromptTextBox.TextChanged += PromptTextBox_TextChanged;
            PromptTextBox.CommandBindings.Add(new CommandBinding(ApplicationCommands.Save,
                (_, e) => { SaveComposerDraft(); e.Handled = true; },
                (_, e) => { e.CanExecute = DataContext is CopilotChatViewModel; e.Handled = true; }));
        }

        private void CopilotChatPanel_Loaded(object sender, RoutedEventArgs e)
        {
            if (!_isThemeSubscriptionActive)
            {
                ThemeManager.Current.CurrentUIThemeChanged += ThemeManager_CurrentUIThemeChanged;
                _isThemeSubscriptionActive = true;
            }

            SchedulePromptCaretBrushRefresh(ThemeManager.Current.CurrentUITheme);
            AttachViewModel(DataContext as CopilotChatViewModel);
            UpdateResponsiveLayout();
        }

        private static void BindPromptCaretToThemeResource(TextBox promptTextBox)
        {
            promptTextBox.SetResourceReference(TextBoxBase.CaretBrushProperty, "GlobalTextBrush");
        }

        private void ThemeManager_CurrentUIThemeChanged(Theme theme)
        {
            SchedulePromptCaretBrushRefresh(theme);
        }

        private void SchedulePromptCaretBrushRefresh(Theme theme)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () => ApplyPromptCaretBrush(PromptTextBox, theme));
        }

        private static void ApplyPromptCaretBrush(TextBox promptTextBox, Theme theme)
        {
            promptTextBox.CaretBrush = theme == Theme.Dark ? Brushes.White : Brushes.Black;
            promptTextBox.InvalidateVisual();
        }

        private void PromptTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            ApplyPromptCaretBrush(PromptTextBox, ThemeManager.Current.CurrentUITheme);
        }

        private void CopilotChatPanel_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var isPlainEscape = key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None;
            if (!isPlainEscape)
                _rewindEscapeGesture.Reset();
            var showRewindPoints = isPlainEscape
                && _rewindEscapeGesture.Register(DateTimeOffset.UtcNow);
            if (key is Key.Oem2 or Key.Divide
                && Keyboard.Modifiers == ModifierKeys.Control
                && DataContext is CopilotChatViewModel shortcutViewModel)
            {
                shortcutViewModel.ShowKeyboardShortcutHelp();
                e.Handled = true;
                return;
            }

            if (key == Key.P && Keyboard.Modifiers == ModifierKeys.Alt)
            {
                if (OpenProfileSelector())
                    e.Handled = true;
                return;
            }

            if (key == Key.U
                && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt)
                && DataContext is CopilotChatViewModel activityViewModel)
            {
                if (_isCompactSidebar && !_isConversationSidebarExpanded)
                {
                    _isConversationSidebarExpanded = true;
                    UpdateResponsiveLayout();
                }
                activityViewModel.ToggleActivityViewCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (DataContext is CopilotChatViewModel openFindViewModel)
                {
                    openFindViewModel.OpenConversationFind();
                    FocusConversationFind();
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control)
            {
                FocusConversationSearch();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (DataContext is CopilotChatViewModel viewModel && viewModel.NewChatCommand.CanExecute(null))
                {
                    CloseProfileSelectorPopup();
                    viewModel.NewChatCommand.Execute(null);
                    ReturnToConversation();
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (DataContext is CopilotChatViewModel viewModel
                    && viewModel.CopyLatestResponseCommand.CanExecute(null))
                {
                    viewModel.CopyLatestResponseCommand.Execute(null);
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.T && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
            {
                if (DataContext is CopilotChatViewModel viewModel
                    && viewModel.ToggleAgentTaskPanelCommand.CanExecute(null))
                {
                    viewModel.ToggleAgentTaskPanelCommand.Execute(null);
                    e.Handled = true;
                }
                return;
            }

            if (e.Key != Key.Escape)
                return;

            if (ProfileSelectorPopup.IsOpen)
            {
                _rewindEscapeGesture.Reset();
                ProfileSelectorContent_PreviewKeyDown(ProfileSelectorContent, e);
                return;
            }

            if (ConversationFindTextBox.IsKeyboardFocusWithin
                && DataContext is CopilotChatViewModel closeFindViewModel
                && closeFindViewModel.CloseConversationFindCommand.CanExecute(null))
            {
                _rewindEscapeGesture.Reset();
                closeFindViewModel.CloseConversationFindCommand.Execute(null);
                FocusPromptInput();
                e.Handled = true;
                return;
            }

            if (ConversationSearchTextBox.IsKeyboardFocusWithin
                || (ConversationListBox.IsKeyboardFocusWithin
                    && DataContext is CopilotChatViewModel focusedSearchViewModel
                    && focusedSearchViewModel.HasConversationSearchQuery))
            {
                _rewindEscapeGesture.Reset();
                if (DataContext is CopilotChatViewModel searchViewModel
                    && searchViewModel.ClearConversationSearchCommand.CanExecute(null))
                {
                    searchViewModel.ClearConversationSearchCommand.Execute(null);
                }
                ReturnToConversation();
                e.Handled = true;
                return;
            }

            if (DataContext is CopilotChatViewModel historyViewModel
                && historyViewModel.CancelPromptHistoryNavigation())
            {
                _rewindEscapeGesture.Reset();
                FocusPromptInput();
                e.Handled = true;
                return;
            }

            if (DataContext is CopilotChatViewModel editViewModel
                && editViewModel.CancelMessageEditCommand.CanExecute(null))
            {
                _rewindEscapeGesture.Reset();
                editViewModel.CancelMessageEditCommand.Execute(null);
                FocusPromptInput();
                e.Handled = true;
                return;
            }

            if (_isCompactSidebar && _isConversationSidebarExpanded)
            {
                _rewindEscapeGesture.Reset();
                _isConversationSidebarExpanded = false;
                UpdateResponsiveLayout();
                FocusPromptInput();
                e.Handled = true;
                return;
            }

            if (PromptTextBox.IsKeyboardFocusWithin
                && DataContext is CopilotChatViewModel composerViewModel
                && (composerViewModel.IsPromptHistorySearchOpen
                    || composerViewModel.IsComposerReferenceMentionActive))
            {
                _rewindEscapeGesture.Reset();
                return;
            }

            if (isPlainEscape
                && DataContext is CopilotChatViewModel escapeViewModel)
            {
                if (escapeViewModel.TryStopCurrentReplyFromKeyboard())
                {
                    _rewindEscapeGesture.Reset();
                    e.Handled = true;
                    return;
                }

                if (escapeViewModel.CanShowConversationRewindShortcut)
                {
                    e.Handled = true;
                    if (showRewindPoints)
                        escapeViewModel.ShowConversationRewindPointsFromKeyboard();
                    return;
                }
            }

            _rewindEscapeGesture.Reset();
        }

        private void FocusConversationFind()
        {
            CloseProfileSelectorPopup();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                ConversationFindTextBox.Focus();
                Keyboard.Focus(ConversationFindTextBox);
                ConversationFindTextBox.SelectAll();
            });
        }

        private void FocusConversationSearch()
        {
            CloseProfileSelectorPopup();
            _hasConversationSearchPreviewSelection = false;
            if (_isCompactSidebar && !_isConversationSidebarExpanded)
            {
                _isConversationSidebarExpanded = true;
                UpdateResponsiveLayout();
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                ConversationSearchTextBox.Focus();
                Keyboard.Focus(ConversationSearchTextBox);
                ConversationSearchTextBox.SelectAll();
            });
        }

        private void FocusPromptInput(int caretIndex = -1)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                PromptTextBox.Focus();
                Keyboard.Focus(PromptTextBox);
                ApplyPromptCaret(caretIndex);
            });
        }

        private void CopilotChatPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateResponsiveLayout();
        }

        private void CopilotChatPanel_DataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
        {
            _rewindEscapeGesture.Reset();
            DetachViewModel(e.OldValue as CopilotChatViewModel);
            AttachViewModel(e.NewValue as CopilotChatViewModel);
            ScrollToBottom(isExplicitNavigation: true);
        }

        private void CopilotChatPanel_Unloaded(object sender, System.Windows.RoutedEventArgs e)
        {
            _rewindEscapeGesture.Reset();
            if (_isThemeSubscriptionActive)
            {
                ThemeManager.Current.CurrentUIThemeChanged -= ThemeManager_CurrentUIThemeChanged;
                _isThemeSubscriptionActive = false;
            }

            CloseProfileSelectorPopup();
            DetachViewModel(DataContext as CopilotChatViewModel);
            _messagesScrollViewer = null;
        }

        private void AttachViewModel(CopilotChatViewModel? viewModel)
        {
            if (viewModel == null)
                return;
            if (ReferenceEquals(_attachedViewModel, viewModel))
            {
                if (!ReferenceEquals(_attachedMessages, viewModel.Messages))
                    ResetMessageSubscriptions(viewModel.Messages);
                return;
            }

            DetachViewModel(_attachedViewModel);

            _attachedViewModel = viewModel;
            viewModel.ConversationSearchRequested += ViewModel_ConversationSearchRequested;
            viewModel.ProfileSelectionRequested += ViewModel_ProfileSelectionRequested;
            viewModel.ReasoningSelectionRequested += ViewModel_ReasoningSelectionRequested;
            viewModel.AccessModeSelectionRequested += ViewModel_AccessModeSelectionRequested;
            viewModel.MessageNavigationRequested += ViewModel_MessageNavigationRequested;
            viewModel.PropertyChanged += ViewModel_PropertyChanged;
            ResetMessageSubscriptions(viewModel.Messages);
            UpdateEmptyStateVisibility();
        }

        private void DetachViewModel(CopilotChatViewModel? viewModel)
        {
            if (_attachedViewModel == null
                || viewModel != null && !ReferenceEquals(_attachedViewModel, viewModel))
                return;

            CancelPendingMessageNavigation();
            _attachedViewModel.ConversationSearchRequested -= ViewModel_ConversationSearchRequested;
            _attachedViewModel.ProfileSelectionRequested -= ViewModel_ProfileSelectionRequested;
            _attachedViewModel.ReasoningSelectionRequested -= ViewModel_ReasoningSelectionRequested;
            _attachedViewModel.AccessModeSelectionRequested -= ViewModel_AccessModeSelectionRequested;
            _attachedViewModel.MessageNavigationRequested -= ViewModel_MessageNavigationRequested;
            _attachedViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ResetMessageSubscriptions(null);
            _attachedViewModel = null;
        }

        private void ViewModel_ConversationSearchRequested(object? sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _attachedViewModel))
                FocusConversationSearch();
        }

        private void ViewModel_ProfileSelectionRequested(object? sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _attachedViewModel))
                OpenProfileSelector();
        }

        private void ViewModel_ReasoningSelectionRequested(object? sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _attachedViewModel))
                OpenReasoningSelector();
        }

        private void ViewModel_AccessModeSelectionRequested(object? sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _attachedViewModel))
                OpenAccessModeMenu();
        }

        private void ViewModel_MessageNavigationRequested(
            object? sender,
            CopilotChatMessageNavigationRequestedEventArgs e)
        {
            if (ReferenceEquals(sender, _attachedViewModel))
                ScrollToMessage(e.Message);
        }

        private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_attachedViewModel == null)
                return;

            if (ProfileSelectorPopup.IsOpen
                && e.PropertyName is nameof(CopilotChatViewModel.SelectedProfile)
                    or nameof(CopilotChatViewModel.SelectedProfileReasoningOptions)
                    or nameof(CopilotChatViewModel.CanSelectProfile))
                RefreshProfileSelector();

            if (e.PropertyName == nameof(CopilotChatViewModel.ComposerReferenceCaretIndex))
                ApplyPromptCaret(_attachedViewModel.ComposerReferenceCaretIndex);

            if (e.PropertyName == nameof(CopilotChatViewModel.Messages))
            {
                CancelPendingMessageNavigation();
                ResetMessageSubscriptions(_attachedViewModel.Messages);
                ScrollToBottom(isExplicitNavigation: true);
            }

            if (e.PropertyName == nameof(CopilotChatViewModel.Messages)
                || e.PropertyName == nameof(CopilotChatViewModel.SelectedConversation)
                || e.PropertyName == nameof(CopilotChatViewModel.IsConversationEmpty)
                || e.PropertyName == nameof(CopilotChatViewModel.CanShowCompactHistory))
            {
                UpdateEmptyStateVisibility();
            }

            if (e.PropertyName == nameof(CopilotChatViewModel.IsConversationFindOpen)
                && _attachedViewModel.IsConversationFindOpen)
            {
                FocusConversationFind();
            }

            if (_isFindNavigationPending
                && (e.PropertyName == nameof(CopilotChatViewModel.IsConversationFindOpen)
                    || e.PropertyName == nameof(CopilotChatViewModel.CurrentConversationFindMatch))
                && (!_attachedViewModel.IsConversationFindOpen || _attachedViewModel.CurrentConversationFindMatch == null))
            {
                CancelPendingMessageNavigation();
            }

            if (e.PropertyName == nameof(CopilotChatViewModel.CurrentConversationFindMatch)
                && _attachedViewModel.CurrentConversationFindMatch is { } match)
            {
                ScrollToMessage(match, isFindNavigation: true);
            }
        }

        private void ScrollToMessage(CopilotChatMessage message, bool isFindNavigation = false)
        {
            var viewModel = _attachedViewModel;
            if (viewModel == null)
                return;

            var messages = viewModel.Messages;
            CancelPendingMessageNavigation();
            _isFindNavigationPending = isFindNavigation;
            var version = _messageNavigationVersion;
            _messageNavigationOperation = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                try
                {
                    if (version != _messageNavigationVersion
                        || !ReferenceEquals(viewModel, _attachedViewModel)
                        || !ReferenceEquals(messages, viewModel.Messages)
                        || !messages.Contains(message)
                        || (isFindNavigation && (!viewModel.IsConversationFindOpen
                            || !ReferenceEquals(viewModel.CurrentConversationFindMatch, message))))
                        return;

                    MessagesListBox.ScrollIntoView(message);
                    if (MessagesListBox.ItemContainerGenerator.ContainerFromItem(message) is FrameworkElement container)
                        container.BringIntoView();
                }
                finally
                {
                    CompleteMessageNavigation(version);
                }
            });
        }

        private void ResetMessageSubscriptions(ObservableCollection<CopilotChatMessage>? messages)
        {
            if (_attachedMessages != null)
                _attachedMessages.CollectionChanged -= Messages_CollectionChanged;

            foreach (var message in _attachedMessageItems)
                message.PropertyChanged -= Message_PropertyChanged;
            _attachedMessageItems.Clear();

            _attachedMessages = messages;
            if (_attachedMessages != null)
                _attachedMessages.CollectionChanged += Messages_CollectionChanged;

            SynchronizeMessageSubscriptions();
        }

        private void Messages_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            var hasNewUserMessage = e.NewItems?.OfType<CopilotChatMessage>().Any(message => message.IsUser) == true;
            var shouldFollowNewMessage = _isScrollToBottomPending || IsNearBottom() || hasNewUserMessage;
            SynchronizeMessageSubscriptions(e);
            if (shouldFollowNewMessage)
                ScrollToBottom(isExplicitNavigation: hasNewUserMessage);
            else if (e.Action == NotifyCollectionChangedAction.Add)
                ShowScrollToLatestButton();
            UpdateEmptyStateVisibility();
        }

        private void SynchronizeMessageSubscriptions(NotifyCollectionChangedEventArgs? change = null)
        {
            if (change != null && change.Action != NotifyCollectionChangedAction.Reset)
            {
                if (change.Action == NotifyCollectionChangedAction.Move)
                    return;

                foreach (var message in change.OldItems?.OfType<CopilotChatMessage>() ?? [])
                {
                    if (_attachedMessages?.Contains(message) != true && _attachedMessageItems.Remove(message))
                        message.PropertyChanged -= Message_PropertyChanged;
                }
                foreach (var message in change.NewItems?.OfType<CopilotChatMessage>() ?? [])
                {
                    if (_attachedMessageItems.Add(message))
                        message.PropertyChanged += Message_PropertyChanged;
                }
                return;
            }

            var currentMessages = _attachedMessages == null
                ? new HashSet<CopilotChatMessage>()
                : new HashSet<CopilotChatMessage>(_attachedMessages);
            foreach (var message in _attachedMessageItems)
            {
                if (!currentMessages.Contains(message))
                    message.PropertyChanged -= Message_PropertyChanged;
            }

            _attachedMessageItems.RemoveWhere(message => !currentMessages.Contains(message));
            foreach (var message in currentMessages)
            {
                if (_attachedMessageItems.Add(message))
                    message.PropertyChanged += Message_PropertyChanged;
            }
        }

        private void Message_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(CopilotChatMessage.Content)
                || e.PropertyName == nameof(CopilotChatMessage.ExecutionContent))
            {
                if (_attachedViewModel?.IsConversationFindOpen == true)
                    _attachedViewModel.RefreshConversationFind();

                if (_isScrollToBottomPending || IsNearBottom())
                    ScrollToBottom();
                else
                    ShowScrollToLatestButton();
            }
        }

        private void AttachMenuButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.ContextMenu == null)
                return;

            element.ContextMenu.PlacementTarget = element;
            element.ContextMenu.Placement = PlacementMode.Top;
            element.ContextMenu.IsOpen = true;
        }

        private void ConversationBranchFamilyButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.ContextMenu == null)
                return;

            element.ContextMenu.PlacementTarget = element;
            element.ContextMenu.Placement = PlacementMode.Bottom;
            element.ContextMenu.IsOpen = true;
        }

        private void ConversationBranchFamilyMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not CopilotChatViewModel viewModel
                || sender is not MenuItem { DataContext: CopilotConversationBranchFamilyMember member }
                || !viewModel.SelectConversationCommand.CanExecute(member.Conversation))
            {
                return;
            }

            viewModel.SelectConversationCommand.Execute(member.Conversation);
        }

        private void ComposerReferenceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not CopilotChatViewModel viewModel)
                return;

            var updated = CopilotComposerReferenceCatalog.InsertMention(
                viewModel.InputText,
                PromptTextBox.SelectionStart,
                PromptTextBox.SelectionLength,
                out var caretIndex);
            viewModel.SetComposerReferenceInput(updated, caretIndex);
            PromptTextBox.Focus();
            Keyboard.Focus(PromptTextBox);
            PromptTextBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            PromptTextBox.CaretIndex = Math.Clamp(caretIndex, 0, PromptTextBox.Text.Length);
        }

        private void AccessModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, AccessModeButton))
                OpenAccessModeMenu();
        }

        private void OpenAccessModeMenu()
        {
            if (AccessModeButton.ContextMenu == null)
                return;

            AccessModeButton.ContextMenu.PlacementTarget = AccessModeButton;
            AccessModeButton.ContextMenu.Placement = PlacementMode.Top;
            AccessModeButton.ContextMenu.IsOpen = true;
        }



        private void ScrollToLatestButton_Click(object sender, RoutedEventArgs e)
        {
            ScrollToBottom(isExplicitNavigation: true);
        }


        private void UpdateResponsiveLayout()
        {
            var isCompact = ActualWidth > 0 && ActualWidth < CompactSidebarThreshold;
            if (isCompact && !_isCompactSidebar)
                _isConversationSidebarExpanded = false;

            if (!isCompact)
                _isConversationSidebarExpanded = true;

            _isCompactSidebar = isCompact;

            var showCollapsedStrip = _isCompactSidebar && !_isConversationSidebarExpanded;
            var historyOnly = _isConversationSidebarExpanded && ActualWidth is > 0 and < CompactComposerThreshold;
            ConversationSurface.Visibility = historyOnly ? Visibility.Collapsed : Visibility.Visible;
            ConversationColumnDefinition.Width = historyOnly ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            SidebarColumnDefinition.Width = historyOnly ? new GridLength(1, GridUnitType.Star)
                : new GridLength(showCollapsedStrip ? 0 : ExpandedSidebarWidth);
            ConversationSidebarBorder.Visibility = showCollapsedStrip ? Visibility.Collapsed : Visibility.Visible;
            TitleBarConversationButton.Visibility = showCollapsedStrip ? Visibility.Visible : Visibility.Collapsed;
            CompactSidebarToggleButton.Visibility = _isCompactSidebar && !showCollapsedStrip ? Visibility.Visible : Visibility.Collapsed;

            var isCompactComposer = ActualWidth > 0 && ActualWidth < CompactComposerThreshold;
            ComposerShellBorder.Margin = isCompactComposer ? new Thickness(8, 0, 8, 8) : new Thickness(18, 0, 18, 14);
            UpdateComposerLayout();

            UpdateEmptyStateVisibility();
        }

        private void UpdateComposerLayout()
        {
            // Keep access text and live controls intact. Only borrow a second line if the model would disappear.
            var width = ComposerFooterGrid.ActualWidth;
            var available = width - AttachMenuButton.ActualWidth - AccessModeButton.ActualWidth - ComposerActionStack.ActualWidth;
            var wrap = available < 82;
            Grid.SetColumnSpan(AccessModeButton, wrap ? 3 : 1);
            Grid.SetRow(ComposerSelectorGrid, wrap ? 2 : 1);
            Grid.SetColumn(ComposerSelectorGrid, wrap ? 0 : 2);
            Grid.SetColumnSpan(ComposerSelectorGrid, wrap ? 3 : 1);
            Grid.SetRow(ComposerActionStack, wrap ? 2 : 1);
            SelectedModelLabelTextBlock.FontSize = !wrap && available < 118 ? 11 : 12;
            ProfileSelectorButton.Padding = new Thickness(!wrap && available < 118 ? 2 : 4, 0, 2, 0);
            SelectedReasoningLabelTextBlock.Visibility = (wrap ? width - ComposerActionStack.ActualWidth : available) >= 145
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateEmptyStateVisibility()
        {
            if (DataContext is not CopilotChatViewModel viewModel)
            {
                CompactHistoryPanel.Visibility = Visibility.Collapsed;
                EmptyStatePanel.Visibility = Visibility.Collapsed;
                return;
            }

            var showCompactHistory = CopilotResponsiveLayout.ShouldShowCompactHistory(
                _isCompactSidebar,
                _isConversationSidebarExpanded,
                viewModel.IsConversationEmpty,
                viewModel.CanShowCompactHistory);
            CompactHistoryPanel.Visibility = showCompactHistory ? Visibility.Visible : Visibility.Collapsed;
            EmptyStatePanel.Visibility = viewModel.IsConversationEmpty && !showCompactHistory ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void SendWindowsVoiceTypingShortcut()
        {
            keybd_event(VirtualKeyLeftWindows, 0, 0, UIntPtr.Zero);
            keybd_event(VirtualKeyH, 0, 0, UIntPtr.Zero);
            keybd_event(VirtualKeyH, 0, KeyEventKeyUp, UIntPtr.Zero);
            keybd_event(VirtualKeyLeftWindows, 0, KeyEventKeyUp, UIntPtr.Zero);
        }

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    }
}
