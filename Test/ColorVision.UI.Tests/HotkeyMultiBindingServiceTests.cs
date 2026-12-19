using ColorVision.UI.HotKey;
using Newtonsoft.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class HotkeyMultiBindingServiceTests
{
    [Fact]
    public void AddingEditingAndRemovingThePrimaryBindingPersistsEveryRemainingBinding()
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A);
            Assert.True(fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.A, Key.B, Key.C)]).Success);
            AssertBindings(runtime.GetBindings(), Key.A, Key.B, Key.C);
            AssertBindings(fixture.Handle(runtime).Bindings, Key.A, Key.B, Key.C);

            Assert.True(fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.B, Key.C)]).Success);
            AssertBindings(runtime.GetBindings(), Key.B, Key.C);
            Assert.Equal(Key.B, runtime.Hotkey.Key);
            AssertBindings(runtime.AdditionalHotkeys, Key.C);

            Assert.True(fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.B, Key.D)]).Success);
            AssertBindings(runtime.GetBindings(), Key.B, Key.D);
            AssertBindings(fixture.Persisted().Hotkeys.Single().GetBindings(), Key.B, Key.D);
            AssertBindings(fixture.Config.Hotkeys.Single().GetBindings(), Key.B, Key.D);

            // The saved JSON, not the existing runtime object, supplies the new service's bindings.
            using Fixture restarted = new();
            HotKeys restartedRuntime = restarted.Add("action", Key.F1);
            restarted.Config.Hotkeys = fixture.Persisted().Hotkeys;
            restarted.Service.ReloadSettings();
            Assert.True(restarted.Service.LastApplyResult!.Success);
            AssertBindings(restartedRuntime.GetBindings(), Key.B, Key.D);
            AssertBindings(restarted.Handle(restartedRuntime).Bindings, Key.B, Key.D);
        });
    }

    [Fact]
    public void ExplicitlyClearingTheLastBindingSurvivesReloadAndDiscoveryInsteadOfRestoringDefaults()
    {
        WithFixture(fixture =>
        {
            fixture.LoadProviders();
            HotKeys runtime = fixture.Entry("provider-assigned");
            Assert.True(fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.O)]).Success);
            Assert.True(fixture.Service.ApplyAndSaveSettings([Setting(runtime)]).Success);
            Assert.Empty(runtime.GetBindings());
            Assert.False(runtime.IsRegistered);
            Assert.Empty(fixture.Persisted().Hotkeys.Single().GetBindings());

            fixture.Service.ReloadSettings();
            Assert.True(fixture.Service.LastApplyResult!.Success);
            Assert.Empty(runtime.GetBindings());
            fixture.Config.Hotkeys = fixture.Persisted().Hotkeys;
            fixture.LoadProviders();

            HotKeys reloaded = fixture.Entry("provider-assigned");
            Assert.Empty(reloaded.GetBindings());
            Assert.False(reloaded.IsRegistered);
            AssertBindings(reloaded.GetDefaultBindings(), Key.N, Key.O);
            Assert.Empty(fixture.Entry("provider-unassigned").GetBindings());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateBindingsWithinOneActionAreRejectedWithoutMutatingOrSaving(bool duplicateAdditional)
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A, Key.B);
            FakeRegistration original = fixture.Handle(runtime);
            HotkeySetting candidate = duplicateAdditional ? Setting(runtime, Key.A, Key.C, Key.C) : Setting(runtime, Key.A, Key.A);

            HotkeyApplyResult result = fixture.Service.ApplyAndSaveSettings([candidate]);

            Assert.False(result.Success);
            Assert.Contains(result.Errors, error => error.Message.Contains("重复", StringComparison.Ordinal));
            Assert.Same(original, runtime.Registration);
            Assert.True(original.IsRegistered);
            AssertBindings(runtime.GetBindings(), Key.A, Key.B);
            Assert.Equal(1, fixture.RegisterCalls);
            Assert.Equal(0, fixture.PersistCalls);
        });
    }

    [Theory]
    [InlineData(Key.None, ModifierKeys.None)]
    [InlineData(Key.A, ModifierKeys.None)]
    public void InvalidAdditionalBindingsAreRejectedBeforeReplacingAnExistingGroup(Key key, ModifierKeys modifiers)
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A, Key.B);
            FakeRegistration original = fixture.Handle(runtime);
            HotkeySetting candidate = Setting(runtime, Key.A);
            candidate.AdditionalHotkeys.Add(new(key, modifiers));

            HotkeyApplyResult result = fixture.Service.ApplyAndSaveSettings([candidate]);

            Assert.False(result.Success);
            Assert.Same(original, runtime.Registration);
            AssertBindings(runtime.GetBindings(), Key.A, Key.B);
            Assert.Equal(0, fixture.PersistCalls);
        });
    }

    [Fact]
    public void SwappingAdditionalBindingsInOneSubmissionSucceedsAndUnchangedGroupsKeepTheirHandle()
    {
        WithFixture(fixture =>
        {
            HotKeys first = fixture.Add("first", Key.A, Key.B);
            HotKeys second = fixture.Add("second", Key.C, Key.D);
            HotKeys unchanged = fixture.Add("unchanged", Key.E, Key.F);
            FakeRegistration unchangedHandle = fixture.Handle(unchanged);

            HotkeyApplyResult result = fixture.Service.ApplyAndSaveSettings([Setting(first, Key.A, Key.D), Setting(second, Key.C, Key.B), Setting(unchanged, Key.E, Key.F)]);

            Assert.True(result.Success, result.Message);
            AssertBindings(first.GetBindings(), Key.A, Key.D);
            AssertBindings(second.GetBindings(), Key.C, Key.B);
            Assert.Same(unchangedHandle, unchanged.Registration);
            Assert.Equal(5, fixture.RegisterCalls);
        });
    }

    [Fact]
    public void RegistrationFailureRestoresTheWholePreviousGroupWithoutSaving()
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A, Key.B);
            FakeRegistration oldHandle = fixture.Handle(runtime);
            fixture.RegisterFailure = entry => entry.GetBindings().Any(binding => binding.Key == Key.C) ? "additional-unavailable" : null;

            HotkeyApplyResult result = fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.A, Key.C, Key.D)]);

            Assert.False(result.Success);
            Assert.Empty(result.RestoreErrors);
            Assert.False(oldHandle.IsRegistered);
            AssertBindings(runtime.GetBindings(), Key.A, Key.B);
            AssertBindings(fixture.Handle(runtime).Bindings, Key.A, Key.B);
            AssertBindings(fixture.Config.Hotkeys.Single().GetBindings(), Key.A, Key.B);
            Assert.Equal(0, fixture.PersistCalls);
        });
    }

    [Fact]
    public void PersistenceFailureRestoresEveryBindingAndScopeInRuntimeAndConfiguration()
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A, Key.B);
            fixture.PersistOverride = (_, _) => new(ConfigSavePublicationStatus.NotPersisted, "save-failed");
            HotkeySetting candidate = Setting(runtime, Key.C, Key.D, Key.E);
            candidate.Kinds = HotKeyKinds.Global;

            HotkeyApplyResult result = fixture.Service.ApplyAndSaveSettings([candidate]);

            Assert.False(result.Success);
            Assert.Empty(result.RestoreErrors);
            AssertBindings(runtime.GetBindings(), Key.A, Key.B);
            AssertBindings(fixture.Handle(runtime).Bindings, Key.A, Key.B);
            Assert.Equal(HotKeyKinds.Windows, runtime.Kinds);
            AssertBindings(fixture.Config.Hotkeys.Single().GetBindings(), Key.A, Key.B);
            Assert.Equal(HotKeyKinds.Windows, fixture.Config.Hotkeys.Single().Kinds);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationFailureKeepsDiskAndTheCompleteRuntimeGroupAligned(bool compensationFails)
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A, Key.B);
            fixture.PersistOverride = (candidate, publish) =>
            {
                if (fixture.PersistCalls == 1)
                {
                    fixture.PersistedJson = JsonConvert.SerializeObject(candidate);
                    return new(ConfigSavePublicationStatus.PersistedButPublishFailed, "publish-failed");
                }
                if (compensationFails) return new(ConfigSavePublicationStatus.NotPersisted, "compensation-failed");
                fixture.PersistedJson = JsonConvert.SerializeObject(candidate);
                publish();
                return new(ConfigSavePublicationStatus.PersistedAndPublished);
            };

            HotkeyApplyResult result = fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.C, Key.D, Key.E)]);

            Assert.False(result.Success);
            Key[] expected = compensationFails ? [Key.C, Key.D, Key.E] : [Key.A, Key.B];
            AssertBindings(runtime.GetBindings(), expected);
            AssertBindings(fixture.Handle(runtime).Bindings, expected);
            AssertBindings(fixture.Persisted().Hotkeys.Single().GetBindings(), expected);
            AssertBindings(fixture.Config.Hotkeys.Single().GetBindings(), expected);
            Assert.Equal(compensationFails, result.RestoreErrors.Count > 0);
            Assert.Equal(2, fixture.PersistCalls);
        });
    }

    [Fact]
    public void FailedExplicitReplacementRestoresAllCurrentAndDefaultBindings()
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("action", Key.A, Key.B);
            runtime.SetDefaultBindings([Combination(Key.F1), Combination(Key.F2), Combination(Key.F3)]);
            HotKeyCallBackHanlder? callback = runtime.HotKeyHandler;
            HotKeys replacement = new("replacement", Combination(Key.C), () => { }) { Id = runtime.Id };
            replacement.SetBindings([Combination(Key.C), Combination(Key.D)]);
            replacement.SetDefaultBindings([Combination(Key.E), Combination(Key.F)]);
            fixture.RegisterFailure = entry => entry.GetBindings().Any(binding => binding.Key == Key.D) ? "replacement-failed" : null;

            Assert.False(fixture.Service.AddHotKeys(fixture.Host, replacement));

            Assert.False(fixture.Service.LastApplyResult!.Success);
            Assert.Empty(fixture.Service.LastApplyResult.RestoreErrors);
            AssertBindings(runtime.GetBindings(), Key.A, Key.B);
            AssertBindings(runtime.GetDefaultBindings(), Key.F1, Key.F2, Key.F3);
            AssertBindings(fixture.Handle(runtime).Bindings, Key.A, Key.B);
            Assert.Same(callback, runtime.HotKeyHandler);
            Assert.Equal(0, fixture.PersistCalls);
        });
    }

    [Fact]
    public void SavingALoadedActionPreservesAbsentPluginsMultipleAndUnassignedBindings()
    {
        WithFixture(fixture =>
        {
            HotKeys runtime = fixture.Add("loaded", Key.A, Key.B);
            HotkeySetting absent = new() { Id = "absent-plugin", Kinds = HotKeyKinds.Global };
            absent.SetBindings([Combination(Key.C), Combination(Key.D)]);
            fixture.Config.Hotkeys.Add(absent);
            fixture.Config.Hotkeys.Add(new() { Id = "absent-unassigned" });

            Assert.True(fixture.Service.ApplyAndSaveSettings([Setting(runtime, Key.E, Key.F)]).Success);

            HotKeyConfig saved = fixture.Persisted();
            Assert.Equal(3, saved.Hotkeys.Count);
            AssertBindings(saved.Hotkeys.Single(item => item.Id == "absent-plugin").GetBindings(), Key.C, Key.D);
            Assert.Equal(HotKeyKinds.Global, saved.Hotkeys.Single(item => item.Id == "absent-plugin").Kinds);
            Assert.Empty(saved.Hotkeys.Single(item => item.Id == "absent-unassigned").GetBindings());
            AssertBindings(saved.Hotkeys.Single(item => item.Id == "loaded").GetBindings(), Key.E, Key.F);
        });
    }

    private static Hotkey Combination(Key key) => new(key, ModifierKeys.Control);

    private static HotkeySetting Setting(HotKeys runtime, params Key[] keys)
    {
        HotkeySetting setting = new() { Id = runtime.Id, Kinds = runtime.Kinds };
        setting.SetBindings(keys.Select(Combination));
        return setting;
    }

    private static void AssertBindings(IEnumerable<Hotkey> bindings, params Key[] keys)
        => Assert.Equal(keys.Select(Combination), bindings);

    private static void WithFixture(Action<Fixture> action) => WpfTestHost.Invoke(() =>
    {
        using Fixture fixture = new();
        action(fixture);
        Assert.Equal(0, fixture.CallbackInvocations);
    });

    private sealed class Fixture : IDisposable
    {
        public Window Host { get; } = new();
        public HotKeyConfig Config { get; } = new();
        public HotkeyService Service { get; }
        public int RegisterCalls { get; private set; }
        public int PersistCalls { get; private set; }
        public int CallbackInvocations { get; private set; }
        public string? PersistedJson { get; set; }
        public Func<HotKeys, string?>? RegisterFailure { get; set; }
        public Func<HotKeyConfig, Action, HotkeyPersistenceAttempt>? PersistOverride { get; set; }

        public Fixture() => Service = new(Register, Persist, () => Config, () => [typeof(MultipleDefaultsProvider)]);

        public void LoadProviders() => Service.LoadFromAssemblies(Host);
        public HotKeys Entry(string id) => Service.HotKeys.Single(item => item.Id == id);
        public FakeRegistration Handle(HotKeys runtime) => Assert.IsType<FakeRegistration>(runtime.Registration);
        public HotKeyConfig Persisted() => JsonConvert.DeserializeObject<HotKeyConfig>(Assert.IsType<string>(PersistedJson))!;

        public HotKeys Add(string id, params Key[] keys)
        {
            HotKeys runtime = new() { Id = id, Name = id, HotKeyHandler = () => CallbackInvocations++ };
            runtime.SetBindings(keys.Select(Combination));
            runtime.SetDefaultBindings(keys.Select(Combination));
            Assert.Equal(keys.Length > 0, Service.AddHotKeys(Host, runtime));
            Config.Hotkeys.Add(HotkeySetting.FromHotKeys(runtime));
            return runtime;
        }

        private HotkeyRegistrationAttempt Register(Control owner, HotKeys runtime)
        {
            RegisterCalls++;
            string? error = RegisterFailure?.Invoke(runtime);
            return error == null ? new(new FakeRegistration(runtime.Id, runtime.GetBindings())) : new(null, error);
        }

        private HotkeyPersistenceAttempt Persist(HotKeyConfig candidate, Action publish)
        {
            PersistCalls++;
            if (PersistOverride != null) return PersistOverride(candidate, publish);
            PersistedJson = JsonConvert.SerializeObject(candidate);
            publish();
            return new(ConfigSavePublicationStatus.PersistedAndPublished);
        }

        public void Dispose()
        {
            Service.UnregisterAll();
            Host.Close();
        }
    }

    private sealed class FakeRegistration(string id, IReadOnlyList<Hotkey> bindings) : IHotkeyRegistration
    {
        public string Id { get; } = id;
        public IReadOnlyList<Hotkey> Bindings { get; } = bindings.Select(binding => new Hotkey(binding.Key, binding.Modifiers)).ToList();
        public Hotkey Hotkey => Bindings.FirstOrDefault() ?? new();
        public bool IsRegistered { get; private set; } = true;
        public void Dispose() => IsRegistered = false;
    }

    private sealed class MultipleDefaultsProvider : IHotkeyProvider
    {
        public MultipleDefaultsProvider() { }
        public IEnumerable<HotkeyDefinition> GetHotkeyDefinitions() =>
        [
            new("provider-assigned", "Assigned", Combination(Key.N), () => { }) { AdditionalDefaultHotkeys = [Combination(Key.O)] },
            new("provider-unassigned", "Unassigned", new(), () => { })
        ];
    }
}
