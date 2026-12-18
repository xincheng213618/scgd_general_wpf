namespace ColorVision.UI.ServiceHost;

/// <summary>Connection steps can run without the broker. Only this startup's service recovery is optional.</summary>
public abstract class ServiceRecoveryInitializer : InitializerBase
{
    // Other hosts that do not run the desktop readiness check retain their existing behavior.
    public bool ServiceHostAvailable { get; set; } = true;
}
