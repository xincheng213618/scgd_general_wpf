using ColorVisionServiceHost;

namespace ColorVision.UI.Tests;

public sealed class FirewallApplicationAccessTests
{
    private const string AppPath = @"C:\ColorVision\ColorVision.exe";

    [Fact]
    public void AllowPreservesOtherProgramsProfilesOutboundAndDisabledRules()
    {
        FakeRule[] unrelated =
        [
            new() { ApplicationName = @"D:\ColorVision\ColorVision.exe" },
            new() { ApplicationName = string.Empty },
            new() { Profiles = 2 },
            new() { Direction = 2 },
            new() { Enabled = false },
            new() { Action = 1 },
        ];
        var before = unrelated.Select(rule => (rule.Enabled, rule.Profiles)).ToArray();
        var policy = new FakePolicy(unrelated);

        var result = Apply(policy);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, result.ResolvedBlockRules);
        Assert.Equal(before, unrelated.Select(rule => (rule.Enabled, rule.Profiles)).ToArray());
        Assert.All(unrelated, rule => Assert.Contains(rule, policy.Rules));
    }

    [Fact]
    public void PartialWriteFailureReportsFailureAndCompletedRuleCount()
    {
        var first = new FakeRule();
        var denied = new FakeRule { DenyChanges = true };
        var policy = new FakePolicy(first, denied);

        var result = Apply(policy);

        Assert.False(result.Success);
        Assert.Equal(1, result.ResolvedBlockRules);
        Assert.False(first.Enabled);
        Assert.True(denied.Enabled);
        Assert.Contains("变更可能保留", result.Message);
    }

    [Theory]
    [InlineData("publci", 4)]
    [InlineData("all", 4)]
    [InlineData("", 0)]
    public void AmbiguousProfileNeverFallsBackToOpeningAllNetworks(string profile, int activeProfiles)
    {
        Assert.Throws<InvalidOperationException>(() => FirewallCommandService.ResolveProfileMask(profile, activeProfiles));
    }

    private static FirewallCommandService.FirewallAllowResult Apply(FakePolicy policy) =>
        FirewallCommandService.ConfigureApplicationRules(AppPath, 4, () => policy.Rules.Cast<object>().ToArray(), policy.AddAllow);

    private sealed class FakePolicy(params FakeRule[] rules)
    {
        public List<FakeRule> Rules { get; } = [.. rules];
        public bool FailAdd { get; init; }
        public bool IgnoreAdd { get; init; }
        public int AddCount { get; private set; }

        public void AddAllow(string name, string appPath, int profiles)
        {
            if (FailAdd)
                throw new UnauthorizedAccessException("test permission failure");
            AddCount++;
            if (!IgnoreAdd)
                Rules.Add(new FakeRule { Name = name, ApplicationName = appPath, Profiles = profiles, Action = 1 });
        }
    }

    // Public for the runtime binder used by the real COM rule code.
    public sealed class FakeRule
    {
        private bool _enabled = true;
        private int _profiles = 4;
        public string Name { get; init; } = "Existing application rule";
        public string ApplicationName { get; init; } = AppPath;
        public int Direction { get; init; } = 1;
        public int Action { get; init; }
        public int Protocol { get; init; } = 256;
        public string LocalAddresses { get; init; } = "*";
        public string RemoteAddresses { get; init; } = "*";
        public string InterfaceTypes { get; init; } = "All";
        public string ServiceName { get; init; } = string.Empty;
        public bool DenyChanges { get; init; }
        public bool IgnoreChanges { get; init; }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (DenyChanges) throw new UnauthorizedAccessException("test policy lock");
                if (!IgnoreChanges) _enabled = value;
            }
        }

        public int Profiles
        {
            get => _profiles;
            set
            {
                if (DenyChanges) throw new UnauthorizedAccessException("test policy lock");
                if (!IgnoreChanges) _profiles = value;
            }
        }
    }
}
