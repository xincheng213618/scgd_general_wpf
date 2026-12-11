using System;

namespace ColorVision.Copilot
{
    internal static class CopilotNonAuthoritativeDiagnosticBoundary
    {
        public static bool TryWrite(Action write)
        {
            ArgumentNullException.ThrowIfNull(write);
            try
            {
                write();
                return true;
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                return false;
            }
        }

        private static bool IsFatal(Exception exception) =>
            exception is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException;
    }
}
