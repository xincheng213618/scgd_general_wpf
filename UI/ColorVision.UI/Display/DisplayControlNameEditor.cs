using System.Runtime.CompilerServices;
using System.Windows;

namespace ColorVision.UI;

public static class DisplayControlNameEditor
{
    private static readonly ConditionalWeakTable<IDisPlayControl, Registration> Registrations = new();

    public static void Attach(IDisPlayControl control, Func<string> getName, Func<Window, bool> rename)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(getName);
        ArgumentNullException.ThrowIfNull(rename);
        Registrations.AddOrUpdate(control, new Registration(getName, rename));
    }

    internal static Registration? Find(IDisPlayControl control)
        => Registrations.TryGetValue(control, out var registration) ? registration : null;

    internal sealed record Registration(Func<string> GetName, Func<Window, bool> Rename);
}
