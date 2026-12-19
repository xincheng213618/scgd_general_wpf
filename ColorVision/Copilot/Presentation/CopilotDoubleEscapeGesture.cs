using System;

namespace ColorVision.Copilot
{
    internal sealed class CopilotDoubleEscapeGesture
    {
        private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(750);

        private DateTimeOffset? _firstEscapeAtUtc;

        internal bool Register(DateTimeOffset occurredAtUtc)
        {
            var firstEscapeAtUtc = _firstEscapeAtUtc;
            if (firstEscapeAtUtc.HasValue
                && occurredAtUtc >= firstEscapeAtUtc.Value
                && occurredAtUtc - firstEscapeAtUtc.Value <= DefaultInterval)
            {
                Reset();
                return true;
            }

            _firstEscapeAtUtc = occurredAtUtc;
            return false;
        }

        internal void Reset()
        {
            _firstEscapeAtUtc = null;
        }
    }
}
