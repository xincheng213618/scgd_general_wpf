using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.UI
{
    public sealed class CopilotBusinessContextBundle
    {
        public string SourceId { get; init; } = string.Empty;

        public string Title { get; init; } = string.Empty;

        public string Summary { get; init; } = string.Empty;

        public string AttachmentTitle { get; init; } = string.Empty;

        public IReadOnlyList<CopilotContextItem> Items { get; init; } = Array.Empty<CopilotContextItem>();

        public static CopilotBusinessContextBundle FromItem(string sourceId, CopilotContextItem item)
        {
            ArgumentNullException.ThrowIfNull(item);
            return new CopilotBusinessContextBundle
            {
                SourceId = sourceId ?? string.Empty,
                Title = item.Title,
                Summary = item.Summary,
                AttachmentTitle = item.Title,
                Items = new[] { item },
            };
        }

        public static CopilotBusinessContextBundle FromLiveContext(CopilotLiveContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            return new CopilotBusinessContextBundle
            {
                SourceId = context.SourceId,
                Title = context.Title,
                Summary = context.Summary,
                AttachmentTitle = context.AttachmentTitle,
                Items = context.SnapshotItems,
            };
        }
    }

    public interface ICopilotBusinessContextSource
    {
        CopilotBusinessContextBundle CaptureCopilotContext();
    }

    public static class CopilotBusinessContextCoordinator
    {
        public static void Publish(CopilotBusinessContextBundle bundle)
        {
            Validate(bundle);
            CopilotLiveContextRegistry.Publish(new CopilotLiveContext
            {
                SourceId = bundle.SourceId,
                Title = bundle.Title,
                Summary = bundle.Summary,
                AttachmentTitle = string.IsNullOrWhiteSpace(bundle.AttachmentTitle) ? bundle.Title : bundle.AttachmentTitle,
                SnapshotItems = bundle.Items,
            });
        }

        public static CopilotPromptDispatchResult DispatchDiagnosis(
            CopilotBusinessContextBundle bundle,
            string prompt,
            bool startNewConversation = true,
            bool sendNow = true,
            ICopilotService? service = null)
        {
            Validate(bundle);
            Publish(bundle);
            var request = CopilotPromptRequestHelper.CreateRequest(new CopilotPromptRequestOptions
            {
                Prompt = prompt ?? string.Empty,
                Mode = CopilotPromptMode.Diagnose,
                StartNewConversation = startNewConversation,
                SendNow = sendNow,
                AttachContextSnapshot = true,
                ContextAttachmentTitle = string.IsNullOrWhiteSpace(bundle.AttachmentTitle) ? bundle.Title : bundle.AttachmentTitle,
                ContextAttachmentSourceId = bundle.SourceId,
                ContextItems = bundle.Items,
            });
            return CopilotPromptRequestHelper.Dispatch(request, service);
        }

        private static void Validate(CopilotBusinessContextBundle bundle)
        {
            ArgumentNullException.ThrowIfNull(bundle);
            if (string.IsNullOrWhiteSpace(bundle.SourceId))
                throw new ArgumentException("A business context source id is required.", nameof(bundle));
            if (bundle.Items == null || bundle.Items.Count == 0 || bundle.Items.All(item => item == null))
                throw new ArgumentException("At least one business context item is required.", nameof(bundle));
        }
    }
}
