using ColorVision.Startup;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class StartupDiscoveryTests
{
    public StartupDiscoveryTests() => AssemblyHandler.Instance.RegisterAssembly(typeof(StartupDiscoveryTests).Assembly);

    [Fact]
    public void ExplicitArgumentsSelectMatchingConstructorsWithoutSharingInstances()
    {
        var handler = AssemblyHandler.Instance;
        var first = Assert.Single(handler.LoadImplementations<IWithArguments>("first"));
        var second = Assert.Single(handler.LoadImplementations<IWithArguments>("second"));
        Assert.Equal("first", first.Value);
        Assert.Equal("second", second.Value);
        Assert.NotSame(first, second);
        Assert.Empty(handler.LoadImplementations<IWithArguments>());
        Assert.Throws<ArgumentException>(() => handler.LoadImplementations<WithArguments>());
    }

    [Fact]
    public async Task RequiredActivationFailuresDegradeStartupWhileHealthySiblingsRun()
    {
        var results = new List<StartupInitializerResult>();
        var candidates = StartupInitializerDiscovery.Load<ITestStep>(results);
        var working = Assert.IsType<Working>(Assert.Single(candidates));
        var constructor = Assert.Single(results, result => result.Name == typeof(Broken).FullName);
        Assert.Equal("test constructor", Assert.IsType<InvalidOperationException>(constructor.Error).Message);
        Assert.Contains(results, result => result.Name == typeof(NeedsArgument).FullName && result.Error is MissingMethodException);
        Assert.Contains(results, result => result.Name == typeof(BrokenOrder).FullName && result.Error is InvalidOperationException);

        results.AddRange(await StartupInitializerRunner.RunAsync(candidates));
        Assert.True(working.Initialized);
        Assert.Equal(StartupReadiness.Degraded, Complete(results));
    }

    [Fact]
    public async Task RequiredMainWindowActivationErrorsCountButOptionalFailuresDoNot()
    {
        var results = new List<StartupInitializerResult>();
        var candidates = StartupInitializerDiscovery.Load<ITestWindowStep>(results);
        Assert.Equal(typeof(BrokenWindow).FullName, Assert.Single(results).Name);
        Assert.Single(candidates);
        results.AddRange(await MainWindowInitializerRunner.RunRequiredAsync(candidates));
        Assert.Equal(StartupReadiness.Degraded, Complete(results));

        var optional = new List<StartupInitializerResult>();
        Assert.Empty(StartupInitializerDiscovery.Load<ITestOptionalStep>(optional));
        Assert.Empty(optional);
        Assert.Equal(StartupReadiness.Ready, Complete(optional));
    }

    private static StartupReadiness Complete(IEnumerable<StartupInitializerResult> results)
    {
        var session = new StartupSession();
        session.AddResults(results);
        session.MarkFirstFrame();
        session.MarkInitializationCompleted();
        Assert.True(session.TryPublishCompletion());
        return session.Readiness;
    }

    private interface IWithArguments { string Value { get; } }
    private sealed class WithArguments(string value) : IWithArguments { public string Value => value; }
    private interface ITestStep : IInitializer { }
    private class Working : InitializerBase, ITestStep
    {
        public bool Initialized { get; private set; }
        public override Task InitializeAsync()
        {
            Initialized = true;
            return Task.CompletedTask;
        }
    }

    private sealed class Broken : Working
    {
        public Broken() => throw new InvalidOperationException("test constructor");
    }

    private sealed class NeedsArgument : Working
    {
        public NeedsArgument(string value) => ArgumentNullException.ThrowIfNull(value);
    }

    private sealed class BrokenOrder : Working
    {
        public override int Order => throw new InvalidOperationException("test metadata");
    }

    private interface ITestWindowStep : IMainWindowInitialized { }
    private interface ITestOptionalStep : ITestWindowStep, IBackgroundMainWindowInitializer { }
    private class WorkingWindow : MainWindowInitializedBase, ITestWindowStep
    {
        public override Task Initialize() => Task.CompletedTask;
    }

    private sealed class BrokenWindow : WorkingWindow
    {
        public BrokenWindow() => throw new InvalidOperationException("required");
    }

    private sealed class BrokenOptional : WorkingWindow, ITestOptionalStep
    {
        public BrokenOptional() => throw new InvalidOperationException("optional");
    }
}
