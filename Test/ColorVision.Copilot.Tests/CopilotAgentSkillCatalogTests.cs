using Microsoft.Agents.AI;
using Newtonsoft.Json;
using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotAgentSkillCatalogTests
{
    [Fact]
    public void AgentRequestFreezesSkillOverrideMaps()
    {
        var nameOverrides = new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase)
        {
            ["review"] = CopilotAgentSkillOverrideState.On,
        };
        var pathOverrides = new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\skills\review\SKILL.md"] = CopilotAgentSkillOverrideState.Off,
        };
        var request = new CopilotAgentRequest
        {
            SkillOverrides = nameOverrides,
            SkillPathOverrides = pathOverrides,
        };

        nameOverrides["review"] = CopilotAgentSkillOverrideState.Off;
        pathOverrides.Clear();

        Assert.Equal(CopilotAgentSkillOverrideState.On, request.SkillOverrides["review"]);
        Assert.Equal(
            CopilotAgentSkillOverrideState.Off,
            request.SkillPathOverrides[@"C:\skills\review\SKILL.md"]);
        Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, CopilotAgentSkillOverrideState>)request.SkillOverrides)
                ["late"] = CopilotAgentSkillOverrideState.On);
        Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, CopilotAgentSkillOverrideState>)request.SkillPathOverrides).Clear());
    }

    // The agent framework reads SKILL.md as UTF-8 for the model, so the list must not hide an ANSI file.
    [Fact]
    public void AnsiSkillFileIsFlaggedInTheCatalog()
    {
        var applicationBaseDirectory = CreateTemporaryDirectory();
        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var skillDirectory = Path.Combine(applicationBaseDirectory, "Copilot", "Skills", "ansi-skill");
            Directory.CreateDirectory(skillDirectory);
            File.WriteAllBytes(Path.Combine(skillDirectory, "SKILL.md"), System.Text.Encoding.GetEncoding(936).GetBytes(CreateSkill("ansi-skill", "相机曝光检查")));
            WriteSkill(Path.Combine(applicationBaseDirectory, "Copilot", "Skills", "utf8-skill"), "utf8-skill", "相机曝光检查");

            // An editor holding the file open for writing must not hide the skill.
            using var editorHandle = new FileStream(Path.Combine(skillDirectory, "SKILL.md"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var items = CopilotAgentSkillCatalog.Discover([], overrides: null, applicationBaseDirectory, userProfileDirectory: applicationBaseDirectory);
            editorHandle.Dispose();

            Assert.StartsWith(CopilotAgentSkillCatalog.NotUtf8Warning, Assert.Single(items, item => item.Name == "ansi-skill").EffectiveDescription, StringComparison.Ordinal);
            Assert.Equal("相机曝光检查", Assert.Single(items, item => item.Name == "utf8-skill").EffectiveDescription);
        }
        finally
        {
            Directory.Delete(applicationBaseDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task CachedCatalogReloadsWhenSkillRootAppearsChangesAndIsDeleted()
    {
        var applicationBaseDirectory = CreateTemporaryDirectory();
        using var changed = new SemaphoreSlim(0);
        EventHandler handler = (_, _) => changed.Release();
        CopilotAgentSkillCatalog.CatalogChanged += handler;
        try
        {
            CopilotAgentSkillCatalog.Invalidate();
            Assert.Empty(CopilotAgentSkillCatalog.DiscoverCached(
                [],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory: applicationBaseDirectory,
                activeDocumentPath: null));

            var skillDirectory = Path.Combine(applicationBaseDirectory, "Copilot", "Skills", "live-skill");
            Directory.CreateDirectory(skillDirectory);
            var skillFilePath = Path.Combine(skillDirectory, "SKILL.md");
            File.WriteAllText(skillFilePath, CreateSkill("live-skill", "version one"));

            Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(5)));
            var added = Assert.Single(CopilotAgentSkillCatalog.DiscoverCached(
                [],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory: applicationBaseDirectory,
                activeDocumentPath: null));
            Assert.Equal("version one", added.Description);
            Assert.True(added.IsBuiltIn);
            Assert.Equal(skillFilePath, added.SkillFilePath);
            Assert.Equal(Path.Combine(applicationBaseDirectory, "Copilot", "Skills"), added.SearchRootPath);
            Drain(changed);

            File.WriteAllText(skillFilePath, CreateSkill("live-skill", "version two"));

            Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(5)));
            var updated = Assert.Single(CopilotAgentSkillCatalog.DiscoverCached(
                [],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory: applicationBaseDirectory,
                activeDocumentPath: null));
            Assert.Equal("version two", updated.Description);
            Drain(changed);

            Directory.Delete(skillDirectory, recursive: true);

            Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(CopilotAgentSkillCatalog.DiscoverCached(
                [],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory: applicationBaseDirectory,
                activeDocumentPath: null));
        }
        finally
        {
            CopilotAgentSkillCatalog.CatalogChanged -= handler;
            CopilotAgentSkillCatalog.Invalidate();
            DeleteTemporaryDirectory(applicationBaseDirectory);
        }
    }

    [Fact]
    public void DiscoveryTracksProjectUserAndBuiltInSkillSources()
    {
        var projectRoot = CreateTemporaryDirectory();
        var applicationBaseDirectory = CreateTemporaryDirectory();
        var userProfileDirectory = CreateTemporaryDirectory();
        try
        {
            WriteSkill(Path.Combine(projectRoot, ".agents", "skills", "project-skill"), "project-skill", "project description");
            WriteSkill(Path.Combine(userProfileDirectory, ".agents", "skills", "user-skill"), "user-skill", "user description");
            WriteSkill(Path.Combine(applicationBaseDirectory, "Copilot", "Skills", "built-in-skill"), "built-in-skill", "built-in description");

            var skills = CopilotAgentSkillCatalog.Discover(
                [projectRoot],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory);

            Assert.Collection(
                skills,
                builtIn =>
                {
                    Assert.Equal("built-in-skill", builtIn.Name);
                    Assert.True(builtIn.IsBuiltIn);
                    Assert.StartsWith(applicationBaseDirectory, builtIn.SkillFilePath, StringComparison.OrdinalIgnoreCase);
                },
                project =>
                {
                    Assert.Equal("project-skill", project.Name);
                    Assert.False(project.IsBuiltIn);
                    Assert.Equal(CopilotAgentSkillSourceKind.Project, project.SourceKind);
                    Assert.StartsWith(projectRoot, project.SkillFilePath, StringComparison.OrdinalIgnoreCase);
                },
                user =>
                {
                    Assert.Equal("user-skill", user.Name);
                    Assert.Equal(CopilotAgentSkillSourceKind.User, user.SourceKind);
                    Assert.StartsWith(userProfileDirectory, user.SkillFilePath, StringComparison.OrdinalIgnoreCase);
                });
        }
        finally
        {
            DeleteTemporaryDirectory(projectRoot);
            DeleteTemporaryDirectory(applicationBaseDirectory);
            DeleteTemporaryDirectory(userProfileDirectory);
        }
    }

    [Fact]
    public void CatalogRetainsProjectUserAndBuiltInSkillsWithTheSameNameInPrecedenceOrder()
    {
        var projectRoot = CreateTemporaryDirectory();
        var applicationBaseDirectory = CreateTemporaryDirectory();
        var userProfileDirectory = CreateTemporaryDirectory();
        try
        {
            WriteSkill(Path.Combine(projectRoot, ".agents", "skills", "shared-skill"), "shared-skill", "project description");
            WriteSkill(Path.Combine(userProfileDirectory, ".agents", "skills", "shared-skill"), "shared-skill", "user description");
            WriteSkill(Path.Combine(applicationBaseDirectory, "Copilot", "Skills", "shared-skill"), "shared-skill", "built-in description");

            var skills = CopilotAgentSkillCatalog.Discover(
                [projectRoot],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory);

            Assert.Collection(
                skills,
                project =>
                {
                    Assert.Equal("project description", project.Description);
                    Assert.Equal(CopilotAgentSkillSourceKind.Project, project.SourceKind);
                },
                user => Assert.Equal(CopilotAgentSkillSourceKind.User, user.SourceKind),
                builtIn => Assert.Equal(CopilotAgentSkillSourceKind.BuiltIn, builtIn.SourceKind));

            var suggestions = CopilotLocalCommandCatalog.Suggest("$shared", skills);
            Assert.Equal(3, suggestions.Count);
            Assert.All(suggestions, suggestion =>
            {
                Assert.NotNull(suggestion.AgentSkillReference);
                Assert.Equal("$shared-skill", suggestion.Name);
                Assert.Contains("来源", suggestion.Description, StringComparison.Ordinal);
            });
            Assert.Equal(3, suggestions.Select(suggestion => suggestion.AgentSkillReference!.SkillFilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
        finally
        {
            DeleteTemporaryDirectory(projectRoot);
            DeleteTemporaryDirectory(applicationBaseDirectory);
            DeleteTemporaryDirectory(userProfileDirectory);
        }
    }

    [Fact]
    public void ExactPathOverrideHidesOnlyTheMatchingDuplicateSkill()
    {
        var projectRoot = CreateTemporaryDirectory();
        var applicationBaseDirectory = CreateTemporaryDirectory();
        var userProfileDirectory = CreateTemporaryDirectory();
        try
        {
            var projectDirectory = Path.Combine(projectRoot, ".agents", "skills", "shared-skill");
            var userDirectory = Path.Combine(userProfileDirectory, ".agents", "skills", "shared-skill");
            WriteSkill(projectDirectory, "shared-skill", "project description");
            WriteSkill(userDirectory, "shared-skill", "user description");
            WriteSkill(Path.Combine(applicationBaseDirectory, "Copilot", "Skills", "shared-skill"), "shared-skill", "built-in description");
            var userSkillPath = Path.Combine(userDirectory, "SKILL.md");

            var skills = CopilotAgentSkillCatalog.Discover(
                [projectRoot],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory,
                pathOverrides: new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase)
                {
                    [userSkillPath] = CopilotAgentSkillOverrideState.Off,
                });

            Assert.Equal(
                [CopilotAgentSkillSourceKind.Project, CopilotAgentSkillSourceKind.BuiltIn],
                skills.Select(skill => skill.SourceKind));
        }
        finally
        {
            DeleteTemporaryDirectory(projectRoot);
            DeleteTemporaryDirectory(applicationBaseDirectory);
            DeleteTemporaryDirectory(userProfileDirectory);
        }
    }

    [Fact]
    public void SkillOverrideNormalizationKeepsDistinctExactPathsAndBuildsSeparateSnapshots()
    {
        var firstDirectory = CreateTemporaryDirectory();
        var secondDirectory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(firstDirectory, "SKILL.md");
            var secondPath = Path.Combine(secondDirectory, "SKILL.md");
            var defaults = new CopilotAgentDefaultsConfig
            {
                SkillOverrides =
                [
                    new CopilotAgentSkillOverrideConfig { Name = "shared-skill", State = CopilotAgentSkillOverrideState.UserInvocableOnly },
                    new CopilotAgentSkillOverrideConfig { Name = "shared-skill", SkillFilePath = firstPath, State = CopilotAgentSkillOverrideState.Off },
                    new CopilotAgentSkillOverrideConfig { Name = "shared-skill", SkillFilePath = secondPath, State = CopilotAgentSkillOverrideState.On },
                    new CopilotAgentSkillOverrideConfig { Name = "shared-skill", SkillFilePath = "relative\\SKILL.md", State = CopilotAgentSkillOverrideState.Off },
                ],
            };

            Assert.True(defaults.EnsureValid());

            Assert.Equal(CopilotAgentSkillOverrideState.UserInvocableOnly, defaults.CreateSkillOverrideSnapshot()["shared-skill"]);
            var pathOverrides = defaults.CreateSkillPathOverrideSnapshot();
            Assert.Equal(2, pathOverrides.Count);
            Assert.Equal(CopilotAgentSkillOverrideState.Off, pathOverrides[firstPath]);
            Assert.Equal(CopilotAgentSkillOverrideState.On, pathOverrides[secondPath]);

            var request = CopilotAgentRequestFactory.Create(
                new CopilotAgentRequestPlan(),
                new CopilotAgentRequestBuildInput
                {
                    Profile = new CopilotProfileConfig(),
                    AgentDefaults = defaults,
                });
            defaults.SkillOverrides.Clear();
            Assert.Equal(2, request.SkillPathOverrides.Count);
            Assert.Equal(CopilotAgentSkillOverrideState.Off, request.SkillPathOverrides[firstPath]);
        }
        finally
        {
            DeleteTemporaryDirectory(firstDirectory);
            DeleteTemporaryDirectory(secondDirectory);
        }
    }

    [Fact]
    public void RuntimeUsesExactDiscoveredPathForASelectedDuplicateSkill()
    {
        var projectDirectory = CreateTemporaryDirectory();
        var userDirectory = CreateTemporaryDirectory();
        try
        {
            var projectSkill = new TestAgentSkill("shared-skill", "project");
            var userSkill = new TestAgentSkill("shared-skill", "user");
            var unrelated = new TestAgentSkill("other-skill", "other");
            var projectSkillPath = Path.Combine(projectDirectory, "SKILL.md");
            var userSkillPath = Path.Combine(userDirectory, "SKILL.md");
            var reference = new CopilotAgentSkillReference
            {
                Name = "shared-skill",
                SkillFilePath = userSkillPath,
            };

            var selected = CopilotAgentSkills.SelectPreferredSkills(
                [projectSkill, userSkill, unrelated],
                reference,
                skill => ReferenceEquals(skill, userSkill) ? userSkillPath : projectSkillPath);

            Assert.Collection(
                selected,
                shared => Assert.Same(userSkill, shared),
                other => Assert.Same(unrelated, other));

            reference.SkillFilePath = Path.Combine(projectDirectory, "missing", "SKILL.md");
            selected = CopilotAgentSkills.SelectPreferredSkills(
                [projectSkill, userSkill, unrelated],
                reference,
                skill => ReferenceEquals(skill, userSkill) ? userSkillPath : projectSkillPath);
            Assert.Same(projectSkill, selected[0]);
        }
        finally
        {
            DeleteTemporaryDirectory(projectDirectory);
            DeleteTemporaryDirectory(userDirectory);
        }
    }

    [Fact]
    public void RuntimeSkillFilePathsMustRemainWithinTrustedNonReparseRoots()
    {
        var trustedRoot = CreateTemporaryDirectory();
        var outsideRoot = CreateTemporaryDirectory();
        var linkedSkillDirectory = Path.Combine(trustedRoot, "linked-skill");
        try
        {
            var trustedSkillDirectory = Path.Combine(trustedRoot, "trusted-skill");
            var outsideSkillDirectory = Path.Combine(outsideRoot, "outside-skill");
            WriteSkill(trustedSkillDirectory, "trusted-skill", "trusted");
            WriteSkill(outsideSkillDirectory, "outside-skill", "outside");
            Directory.CreateSymbolicLink(linkedSkillDirectory, outsideSkillDirectory);

            Assert.True(CopilotAgentSkills.IsTrustedSkillFilePath(
                Path.Combine(trustedSkillDirectory, "SKILL.md"),
                [trustedRoot]));
            Assert.False(CopilotAgentSkills.IsTrustedSkillFilePath(
                Path.Combine(outsideSkillDirectory, "SKILL.md"),
                [trustedRoot]));
            Assert.False(CopilotAgentSkills.IsTrustedSkillFilePath(
                Path.Combine(linkedSkillDirectory, "SKILL.md"),
                [trustedRoot]));
        }
        finally
        {
            if (Directory.Exists(linkedSkillDirectory))
                Directory.Delete(linkedSkillDirectory);
            DeleteTemporaryDirectory(trustedRoot);
            DeleteTemporaryDirectory(outsideRoot);
        }
    }

    [Fact]
    public void RuntimePathPolicyOverridesTheBroaderNamePolicy()
    {
        var skillDirectory = CreateTemporaryDirectory();
        try
        {
            var skill = new TestAgentSkill("shared-skill", "shared");
            var skillPath = Path.Combine(skillDirectory, "SKILL.md");
            var selection = CopilotAgentSkillSelectionPolicy.Select(
                [skill],
                "$shared-skill run",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase)
                {
                    ["shared-skill"] = CopilotAgentSkillOverrideState.Off,
                },
                maximumCount: 4,
                maximumMetadataCharacters: 1_024,
                skillPathOverrides: new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase)
                {
                    [skillPath] = CopilotAgentSkillOverrideState.On,
                },
                skillFilePathResolver: _ => skillPath);

            Assert.Same(skill, Assert.Single(selection.SelectedSkills));
        }
        finally
        {
            DeleteTemporaryDirectory(skillDirectory);
        }
    }

    [Fact]
    public void DisabledAutomaticInstructionsStillAllowAnExplicitSkillInvocation()
    {
        var documentSkill = new TestAgentSkill("document-review", "Review documents");
        var unrelatedSkill = new TestAgentSkill("workspace-audit", "Audit workspaces");
        var historicalExplicitOnlyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overrides = new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase);

        var implicitSelection = CopilotAgentSkillSelectionPolicy.Select(
            [documentSkill, unrelatedSkill],
            "Review this document.",
            historicalExplicitOnlyNames,
            overrides,
            maximumCount: 4,
            maximumMetadataCharacters: 1_024,
            allowImplicitSelection: false);
        var explicitSelection = CopilotAgentSkillSelectionPolicy.Select(
            [documentSkill, unrelatedSkill],
            "$document-review review this document.",
            historicalExplicitOnlyNames,
            overrides,
            maximumCount: 4,
            maximumMetadataCharacters: 1_024,
            allowImplicitSelection: false);

        Assert.Empty(implicitSelection.SelectedSkills);
        Assert.Equal(
            ["document-review", "workspace-audit"],
            implicitSelection.AutomaticInstructionsDisabledNames);
        Assert.Same(documentSkill, Assert.Single(explicitSelection.SelectedSkills));
        Assert.Equal(
            ["workspace-audit"],
            explicitSelection.AutomaticInstructionsDisabledNames);
    }

    [Fact]
    public void UnavailableMcpDependencyRequiresExplicitSkillInvocation()
    {
        var skillDirectory = CreateTemporaryDirectory();
        try
        {
            WriteSkill(skillDirectory, "document-review", "Review documents using the docs service");
            var agentsDirectory = Path.Combine(skillDirectory, "agents");
            Directory.CreateDirectory(agentsDirectory);
            File.WriteAllText(Path.Combine(agentsDirectory, "openai.yaml"), """
                dependencies:
                  tools:
                    - type: "mcp"
                      value: "docs"
                      description: "Docs MCP server"
                      transport: "streamable_http"
                      url: "https://example.test/docs-mcp"
                """);
            var skill = new TestAgentSkill("document-review", "Review documents using the docs service");
            var historicalExplicitOnlyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var overrides = new Dictionary<string, CopilotAgentSkillOverrideState>(StringComparer.OrdinalIgnoreCase);
            var configuredServer = new CopilotMcpClientServerConfig
            {
                Name = "docs-configured",
                Endpoint = "https://example.test/docs-mcp",
                Enabled = true,
            };

            var unavailable = CopilotAgentSkillSelectionPolicy.Select(
                [skill],
                "Review this document using the docs service.",
                historicalExplicitOnlyNames,
                overrides,
                maximumCount: 4,
                maximumMetadataCharacters: 1_024,
                implicitAvailabilityResolver: _ =>
                    CopilotAgentSkillSelectionPolicy.ResolveImplicitAvailability(skillDirectory));
            var explicitSelection = CopilotAgentSkillSelectionPolicy.Select(
                [skill],
                "$document-review review this document.",
                historicalExplicitOnlyNames,
                overrides,
                maximumCount: 4,
                maximumMetadataCharacters: 1_024,
                implicitAvailabilityResolver: _ =>
                    CopilotAgentSkillSelectionPolicy.ResolveImplicitAvailability(skillDirectory));
            var available = CopilotAgentSkillSelectionPolicy.Select(
                [skill],
                "Review this document using the docs service.",
                historicalExplicitOnlyNames,
                overrides,
                maximumCount: 4,
                maximumMetadataCharacters: 1_024,
                implicitAvailabilityResolver: _ =>
                    CopilotAgentSkillSelectionPolicy.ResolveImplicitAvailability(
                        skillDirectory,
                        [configuredServer]));

            Assert.Empty(unavailable.SelectedSkills);
            Assert.Equal(["document-review"], unavailable.UnavailableDependencyNames);
            Assert.Same(skill, Assert.Single(explicitSelection.SelectedSkills));
            Assert.Empty(explicitSelection.UnavailableDependencyNames);
            Assert.Same(skill, Assert.Single(available.SelectedSkills));
            Assert.Empty(available.UnavailableDependencyNames);
            Assert.Equal(
                CopilotAgentSkillImplicitAvailability.DependencyUnavailable,
                CopilotAgentSkillSelectionPolicy.ResolveImplicitAvailability(skillDirectory));
            Assert.Equal(
                CopilotAgentSkillImplicitAvailability.Available,
                CopilotAgentSkillSelectionPolicy.ResolveImplicitAvailability(
                    skillDirectory,
                    [configuredServer]));
        }
        finally
        {
            DeleteTemporaryDirectory(skillDirectory);
        }
    }

    [Fact]
    public void SkillReferencePersistsOnUserMessagesAndRejectsMismatchedPrompts()
    {
        var skillDirectory = CreateTemporaryDirectory();
        try
        {
            var message = new CopilotChatMessage(CopilotChatRole.User, "$shared-skill inspect this")
            {
                AgentSkillReference = new CopilotAgentSkillReference
                {
                    Name = "shared-skill",
                    SkillFilePath = Path.Combine(skillDirectory, "SKILL.md"),
                },
            };

            var json = JsonConvert.SerializeObject(message);
            var restored = JsonConvert.DeserializeObject<CopilotChatMessage>(json)!;
            restored.EnsureValid();
            Assert.NotNull(restored.AgentSkillReference);

            restored.Content = "$another-skill inspect this";
            Assert.True(restored.EnsureValid());
            Assert.Null(restored.AgentSkillReference);
        }
        finally
        {
            DeleteTemporaryDirectory(skillDirectory);
        }
    }

    [Fact]
    public void PersistedSkillReferencesAreDetachedFromCallers()
    {
        var skillDirectory = CreateTemporaryDirectory();
        try
        {
            var source = new CopilotAgentSkillReference
            {
                Name = "shared-skill",
                SkillFilePath = Path.Combine(skillDirectory, "SKILL.md"),
            };
            var message = new CopilotChatMessage(CopilotChatRole.User, "$shared-skill inspect this")
            {
                AgentSkillReference = source,
            };
            var conversation = CopilotConversationRecord.CreateEmpty(string.Empty, string.Empty);
            conversation.DraftAgentSkillReference = source;

            source.Name = "changed-source";
            var messageSnapshot = message.AgentSkillReference!;
            var draftSnapshot = conversation.DraftAgentSkillReference!;
            messageSnapshot.Name = "changed-message-snapshot";
            draftSnapshot.Name = "changed-draft-snapshot";

            Assert.Equal("shared-skill", message.AgentSkillReference?.Name);
            Assert.Equal("shared-skill", conversation.DraftAgentSkillReference?.Name);
            Assert.NotSame(messageSnapshot, message.AgentSkillReference);
            Assert.NotSame(draftSnapshot, conversation.DraftAgentSkillReference);
        }
        finally
        {
            DeleteTemporaryDirectory(skillDirectory);
        }
    }

    [Fact]
    public void RequestFactorySnapshotsOnlyAnExplicitlyInvokedSkillReference()
    {
        var skillDirectory = CreateTemporaryDirectory();
        try
        {
            var source = new CopilotAgentSkillReference
            {
                Name = "shared-skill",
                SkillFilePath = Path.Combine(skillDirectory, "SKILL.md"),
            };
            var input = new CopilotAgentRequestBuildInput
            {
                Profile = new CopilotProfileConfig(),
                AgentDefaults = new CopilotAgentDefaultsConfig(),
                AgentSkillReference = source,
            };

            var request = CopilotAgentRequestFactory.Create(
                new CopilotAgentRequestPlan { UserText = "Use `$shared-skill` for this review." },
                input);

            Assert.NotSame(source, request.AgentSkillReference);
            Assert.Equal(source.SkillFilePath, request.AgentSkillReference?.SkillFilePath);

            source.SkillFilePath = Path.Combine(skillDirectory, "changed", "SKILL.md");
            Assert.NotEqual(source.SkillFilePath, request.AgentSkillReference?.SkillFilePath);

            var returned = request.AgentSkillReference!;
            returned.Name = "changed-through-getter";
            Assert.Equal("shared-skill", request.AgentSkillReference?.Name);
            Assert.NotSame(returned, request.AgentSkillReference);

            request = CopilotAgentRequestFactory.Create(
                new CopilotAgentRequestPlan { UserText = "Do not invoke a skill." },
                input);
            Assert.Null(request.AgentSkillReference);
        }
        finally
        {
            DeleteTemporaryDirectory(skillDirectory);
        }
    }

    [Theory]
    [InlineData("single")]
    [InlineData("conflicting_same_name_path")]
    [InlineData("missing_reference")]
    public void QueuedFollowUpRecoveryRestoresTheSelectedSkillReferenceToTheDraft(string recoveryCase)
    {
        var skillDirectory = CreateTemporaryDirectory();
        try
        {
            const string firstPrompt = "$shared-skill continue";
            const string secondPrompt = "$shared-skill verify the continuation";
            var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
            var reference = new CopilotAgentSkillReference
            {
                Name = "shared-skill",
                SkillFilePath = Path.Combine(skillDirectory, "SKILL.md"),
            };
            Assert.True(reference.IsStructurallyValid());
            var state = new CopilotChatState
            {
                Conversations = [conversation],
                QueuedFollowUpRecoveries =
                [
                    new CopilotQueuedFollowUpRecoveryRecord
                    {
                        RunId = "run-1",
                        ConversationId = conversation.Id,
                        ComposerState = CopilotComposerStash.Capture(
                            firstPrompt,
                            0,
                            CopilotAgentMode.Auto,
                            Array.Empty<CopilotAttachmentItem>(),
                            agentSkillReference: reference),
                    },
                ],
            };
            if (recoveryCase != "single")
            {
                var secondReference = recoveryCase == "conflicting_same_name_path"
                    ? new CopilotAgentSkillReference
                    {
                        Name = reference.Name,
                        SkillFilePath = Path.Combine(skillDirectory, "second-source", "SKILL.md"),
                    }
                    : null;
                if (secondReference != null)
                    Assert.True(secondReference.IsExplicitlyInvokedBy(secondPrompt));
                state.QueuedFollowUpRecoveries.Add(new CopilotQueuedFollowUpRecoveryRecord
                {
                    RunId = "run-2",
                    ConversationId = conversation.Id,
                    ComposerState = CopilotComposerStash.Capture(secondPrompt, 0,
                        CopilotAgentMode.Auto, Array.Empty<CopilotAttachmentItem>(),
                        agentSkillReference: secondReference),
                });
            }

            Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

            if (recoveryCase == "single")
            {
                Assert.Equal(firstPrompt, conversation.DraftText);
                Assert.Equal(reference.SkillFilePath, conversation.DraftAgentSkillReference?.SkillFilePath);
            }
            else
            {
                Assert.Equal(CopilotQueuedFollowUpRecovery.FormatRestoredDraft([firstPrompt, secondPrompt]),
                    conversation.DraftText);
                Assert.Null(conversation.DraftAgentSkillReference);
            }
            Assert.Empty(state.QueuedFollowUpRecoveries);
        }
        finally
        {
            DeleteTemporaryDirectory(skillDirectory);
        }
    }

    [Fact]
    public void RuntimeSearchPathsUseNestedProjectUserAndBuiltInPrecedence()
    {
        var projectRoot = CreateTemporaryDirectory();
        var applicationBaseDirectory = CreateTemporaryDirectory();
        var userProfileDirectory = CreateTemporaryDirectory();
        try
        {
            var moduleDirectory = Path.Combine(projectRoot, "src", "module");
            Directory.CreateDirectory(moduleDirectory);
            var activeDocumentPath = Path.Combine(moduleDirectory, "Widget.cs");
            File.WriteAllText(activeDocumentPath, string.Empty);
            var moduleSkillRoot = Path.Combine(moduleDirectory, ".agents", "skills");
            var projectSkillRoot = Path.Combine(projectRoot, ".agents", "skills");
            var userSkillRoot = Path.Combine(userProfileDirectory, ".agents", "skills");
            var builtInSkillRoot = Path.Combine(applicationBaseDirectory, "Copilot", "Skills");
            Directory.CreateDirectory(moduleSkillRoot);
            Directory.CreateDirectory(projectSkillRoot);
            Directory.CreateDirectory(userSkillRoot);
            Directory.CreateDirectory(builtInSkillRoot);

            var paths = CopilotAgentSkills.ResolveSearchPaths(
                new CopilotAgentRequest
                {
                    TrustedProjectRootPaths = [projectRoot],
                    ActiveDocumentPath = activeDocumentPath,
                },
                applicationBaseDirectory,
                userProfileDirectory);

            Assert.Equal([moduleSkillRoot, projectSkillRoot, userSkillRoot, builtInSkillRoot], paths);
        }
        finally
        {
            DeleteTemporaryDirectory(projectRoot);
            DeleteTemporaryDirectory(applicationBaseDirectory);
            DeleteTemporaryDirectory(userProfileDirectory);
        }
    }

    [Fact]
    public void ActiveDocumentOutsideTrustedProjectCannotContributeSkillRoots()
    {
        var projectRoot = CreateTemporaryDirectory();
        var outsideRoot = CreateTemporaryDirectory();
        var applicationBaseDirectory = CreateTemporaryDirectory();
        var userProfileDirectory = CreateTemporaryDirectory();
        try
        {
            WriteSkill(Path.Combine(projectRoot, ".agents", "skills", "project-skill"), "project-skill", "project description");
            WriteSkill(Path.Combine(outsideRoot, ".agents", "skills", "outside-skill"), "outside-skill", "outside description");
            var activeDocumentPath = Path.Combine(outsideRoot, "Outside.cs");
            File.WriteAllText(activeDocumentPath, string.Empty);

            var skill = Assert.Single(CopilotAgentSkillCatalog.Discover(
                [projectRoot],
                overrides: null,
                applicationBaseDirectory,
                userProfileDirectory,
                activeDocumentPath));

            Assert.Equal("project-skill", skill.Name);
            Assert.StartsWith(projectRoot, skill.SkillFilePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTemporaryDirectory(projectRoot);
            DeleteTemporaryDirectory(outsideRoot);
            DeleteTemporaryDirectory(applicationBaseDirectory);
            DeleteTemporaryDirectory(userProfileDirectory);
        }
    }

    [Fact]
    public void SkillMcpDependencyPolicyCreatesOnlySafeStreamableHttpConfig()
    {
        var dependency = new CopilotAgentSkillDependency(
            "mcp",
            "openaiDeveloperDocs",
            "OpenAI Docs MCP server",
            "streamable_http",
            "",
            "https://developers.openai.com/mcp");

        Assert.True(CopilotAgentSkillMcpDependencyPolicy.TryCreateServerConfig(
            dependency,
            out var server,
            out var error), error);
        Assert.Equal("openaiDeveloperDocs", server.Name);
        Assert.Equal("https://developers.openai.com/mcp", server.Endpoint);
        Assert.Equal(CopilotMcpClientAccessPolicy.RequireApproval, server.AccessPolicy);
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.Installable,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(dependency));
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.Installed,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(
                dependency,
                [new CopilotMcpClientServerConfig
                {
                    Name = "docs-alias",
                    Endpoint = "https://developers.openai.com/mcp",
                }]));
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.Installable,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(
                dependency,
                [new CopilotMcpClientServerConfig
                {
                    Name = "openaiDeveloperDocs",
                    Endpoint = "https://example.test/different-mcp",
                }]));
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.ConfiguredDisabled,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(
                dependency,
                [new CopilotMcpClientServerConfig
                {
                    Name = "disabled-docs",
                    Endpoint = "https://developers.openai.com/mcp",
                    Enabled = false,
                }]));

        var missingUrl = dependency with { Url = "" };
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.MissingInstallMetadata,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(missingUrl));
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.Installed,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(
                missingUrl,
                [new CopilotMcpClientServerConfig
                {
                    Name = "openaiDeveloperDocs",
                    Endpoint = "https://configured.test/mcp",
                    Enabled = true,
                }]));
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.ConfiguredDisabled,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(
                missingUrl,
                [new CopilotMcpClientServerConfig
                {
                    Name = "openaiDeveloperDocs",
                    Endpoint = "https://configured.test/mcp",
                    Enabled = false,
                }]));

        var unsupportedTransport = dependency with
        {
            Transport = "stdio",
            Command = "openai-docs-mcp",
            Url = "",
        };
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.UnsupportedTransport,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(unsupportedTransport));
        Assert.False(CopilotAgentSkillMcpDependencyPolicy.TryCreateServerConfig(
            unsupportedTransport,
            out _,
            out _));

        var insecureRemote = dependency with { Url = "http://developers.openai.com/mcp" };
        Assert.Equal(
            CopilotAgentSkillMcpDependencyStatus.InvalidConfiguration,
            CopilotAgentSkillMcpDependencyPolicy.Evaluate(insecureRemote));
        Assert.False(CopilotAgentSkillMcpDependencyPolicy.TryCreateServerConfig(
            insecureRemote,
            out _,
            out _));
    }

    [Fact]
    public void SkillMcpDependencyInstallerBuildsAndAppliesAnAtomicSafePlan()
    {
        var dependencies = new[]
        {
            new CopilotAgentSkillDependency(
                "mcp",
                "docs",
                "Docs",
                Url: "https://example.test/docs-mcp"),
            new CopilotAgentSkillDependency(
                "mcp",
                "unsafe",
                "Unsafe",
                Url: "http://example.test/unsafe-mcp"),
            new CopilotAgentSkillDependency(
                "mcp",
                "local",
                "Local",
                Url: "http://127.0.0.1:8765/mcp"),
        };

        var plan = CopilotAgentSkillMcpDependencyInstaller.CreatePlan(dependencies, []);

        Assert.Equal(2, plan.Servers.Count);
        Assert.Contains(plan.Servers, server => server.Name == "docs");
        Assert.Contains(plan.Servers, server => server.Name == "local");
        Assert.Single(plan.Issues);
        Assert.Contains("unsafe", plan.Issues[0], StringComparison.Ordinal);

        var configured = new List<CopilotMcpClientServerConfig>();
        Assert.True(CopilotAgentSkillMcpDependencyInstaller.TryInstall(
            plan,
            configured,
            out var added,
            out var error), error);
        Assert.Equal(2, added.Count);
        Assert.Equal(2, configured.Count);
        Assert.All(configured, server => Assert.Equal(
            CopilotMcpClientAccessPolicy.RequireApproval,
            server.AccessPolicy));

        Assert.False(CopilotAgentSkillMcpDependencyInstaller.TryInstall(
            plan,
            configured,
            out var repeatedAdditions,
            out _));
        Assert.Empty(repeatedAdditions);
        Assert.Equal(2, configured.Count);

        var maliciousPlan = new CopilotAgentSkillMcpDependencyInstallPlan(
            [new CopilotMcpClientServerConfig
            {
                Name = "unsafe-plan",
                Endpoint = "http://example.test/mcp",
                AccessPolicy = CopilotMcpClientAccessPolicy.ReadOnly,
            }],
            []);
        var untouched = new List<CopilotMcpClientServerConfig>();
        Assert.False(CopilotAgentSkillMcpDependencyInstaller.TryInstall(
            maliciousPlan,
            untouched,
            out var maliciousAdditions,
            out _));
        Assert.Empty(maliciousAdditions);
        Assert.Empty(untouched);

        var disabled = new[]
        {
            new CopilotMcpClientServerConfig
            {
                Name = "docs-disabled",
                Endpoint = "https://example.test/docs-mcp",
                Enabled = false,
            },
        };
        var disabledPlan = CopilotAgentSkillMcpDependencyInstaller.CreatePlan(
            [dependencies[0]],
            disabled);
        Assert.False(disabledPlan.HasServers);
        Assert.Contains("禁用", Assert.Single(disabledPlan.Issues), StringComparison.Ordinal);
    }

    [Fact]
    public void SkillMcpDependencyIssueOnlyPlansRequireOneAcknowledgementPerConversation()
    {
        var dependency = new CopilotAgentSkillDependency(
            "mcp",
            "docs",
            "Docs",
            Url: "https://example.test/docs-mcp");
        var disabledPlan = CopilotAgentSkillMcpDependencyInstaller.CreatePlan(
            [dependency],
            [new CopilotMcpClientServerConfig
            {
                Name = "docs-disabled",
                Endpoint = dependency.Url,
                Enabled = false,
            }]);
        var acknowledgedPromptKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var issueOnlyPrompt = CopilotAgentSkillMcpDependencyInstaller.CreatePendingPromptPlan(
            disabledPlan,
            "conversation-1",
            acknowledgedPromptKeys);
        Assert.True(issueOnlyPrompt.RequiresPrompt);
        Assert.False(issueOnlyPrompt.HasServers);
        Assert.Single(issueOnlyPrompt.Issues);
        string prompt = CopilotChatViewModel.FormatUnresolvedSkillMcpDependencyPrompt(
            [new CopilotAgentSkillCatalogItem("docs-skill", "Docs skill")],
            issueOnlyPrompt.Issues);
        Assert.Contains("MCP 依赖无法自动配置", prompt, StringComparison.Ordinal);
        Assert.Contains("仍要在不配置这些依赖的情况下发送", prompt, StringComparison.Ordinal);
        Assert.Contains("保留草稿", prompt, StringComparison.Ordinal);

        CopilotAgentSkillMcpDependencyInstaller.AcknowledgePromptPlan(
            issueOnlyPrompt,
            "conversation-1",
            acknowledgedPromptKeys);
        Assert.False(CopilotAgentSkillMcpDependencyInstaller.CreatePendingPromptPlan(
            disabledPlan,
            "conversation-1",
            acknowledgedPromptKeys).RequiresPrompt);
        Assert.True(CopilotAgentSkillMcpDependencyInstaller.CreatePendingPromptPlan(
            disabledPlan,
            "conversation-2",
            acknowledgedPromptKeys).RequiresPrompt);
    }

    [Fact]
    public void SkillMcpDependencyInstallerResolvesPersistedRetryReferenceAndUniqueMentions()
    {
        var root = Path.Combine(Path.GetTempPath(), "copilot-skill-mcp-resolve");
        var unique = new CopilotAgentSkillCatalogItem("unique-skill", "Unique")
        {
            SkillFilePath = Path.GetFullPath(Path.Combine(root, "unique", "SKILL.md")),
        };
        var duplicateOne = new CopilotAgentSkillCatalogItem("duplicate-skill", "First")
        {
            SkillFilePath = Path.GetFullPath(Path.Combine(root, "one", "SKILL.md")),
        };
        var duplicateTwo = new CopilotAgentSkillCatalogItem("duplicate-skill", "Second")
        {
            SkillFilePath = Path.GetFullPath(Path.Combine(root, "two", "SKILL.md")),
        };
        var prompt = "Use $unique-skill and $duplicate-skill.";
        var retryMessage = new CopilotChatMessage(CopilotChatRole.User, prompt)
        {
            AgentSkillReference = CopilotAgentSkillReference.FromCatalogItem(duplicateTwo),
        };
        var persistedRetryMessage = JsonConvert.DeserializeObject<CopilotChatMessage>(
            JsonConvert.SerializeObject(retryMessage))!;
        persistedRetryMessage.EnsureValid();

        var withoutExact = CopilotAgentSkillMcpDependencyInstaller.ResolveExplicitSkills(
            prompt,
            exactReference: null,
            [unique, duplicateOne, duplicateTwo]);
        var withExact = CopilotAgentSkillMcpDependencyInstaller.ResolveExplicitSkills(
            persistedRetryMessage.Content,
            persistedRetryMessage.AgentSkillReference,
            [unique, duplicateOne, duplicateTwo]);

        Assert.Equal([unique], withoutExact);
        Assert.Equal([duplicateTwo, unique], withExact);
    }

    private static string CreateSkill(string name, string description) =>
        $"---{Environment.NewLine}name: {name}{Environment.NewLine}description: {description}{Environment.NewLine}---{Environment.NewLine}";

    private static void WriteSkill(string directoryPath, string name, string description)
    {
        Directory.CreateDirectory(directoryPath);
        File.WriteAllText(Path.Combine(directoryPath, "SKILL.md"), CreateSkill(name, description));
    }

    private sealed class TestAgentSkill(string name, string description) : AgentSkill
    {
        public override AgentSkillFrontmatter Frontmatter { get; } = new(name, description);

        public override ValueTask<string> GetContentAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(string.Empty);

        public override ValueTask<AgentSkillResource?> GetResourceAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AgentSkillResource?>(null);

        public override ValueTask<AgentSkillScript?> GetScriptAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AgentSkillScript?>(null);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ColorVision.UI.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static void Drain(SemaphoreSlim semaphore)
    {
        while (semaphore.Wait(0))
        {
        }
    }
}
