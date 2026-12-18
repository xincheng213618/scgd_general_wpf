using ColorVision.Common.MVVM;

namespace ColorVision.UI.Desktop.Wizards;

internal sealed record WizardSession(List<IWizardStep> Steps, List<IWizardInitializer> Initializers);

public class WizardManager : ViewModelBase
{
    private static readonly Lazy<WizardManager> Instance = new(() => new WizardManager());
    private readonly AssemblyHandler _assemblies;
    private WizardSession _current = new([], []);

    public WizardManager() : this(AssemblyHandler.Instance) { }
    internal WizardManager(AssemblyHandler assemblies) => _assemblies = assemblies;
    public static WizardManager GetInstance() => Instance.Value;

    // Keep the existing manager API for callers inspecting the latest successful discovery.
    public List<IWizardStep> IWizardSteps => Volatile.Read(ref _current).Steps;
    public List<IWizardInitializer> WizardInitializers => Volatile.Read(ref _current).Initializers;
    public void Initialized() => CreateSession();

    internal WizardSession CreateSession()
    {
        var failures = new List<Exception>();
        void RecordFailure(Type type, Exception error) =>
            failures.Add(new InvalidOperationException($"{type.FullName}: {error.GetBaseException().Message}", error));

        List<T> Discover<T>(Func<T, int> order) where T : class
        {
            var entries = new List<(T Value, int Order)>();
            foreach (var instance in _assemblies.LoadImplementationsWithDiagnostics<T>(RecordFailure))
            {
                try { entries.Add((instance, order(instance))); }
                catch (Exception ex) { RecordFailure(instance.GetType(), ex); }
            }
            return entries.OrderBy(entry => entry.Order).Select(entry => entry.Value).ToList();
        }

        var session = new WizardSession(Discover<IWizardStep>(step => step.Order),
            Discover<IWizardInitializer>(initializer => initializer.Order));
        // A constructor failure can hide a required setup step. Never publish an incomplete wizard.
        if (failures.Count > 0) throw new AggregateException(failures);
        Volatile.Write(ref _current, session);
        return session;
    }

    internal void Release(WizardSession session) =>
        Interlocked.CompareExchange(ref _current, new WizardSession([], []), session);
}
