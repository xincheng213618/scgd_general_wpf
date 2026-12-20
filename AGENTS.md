# ColorVision

ColorVision is a Windows WPF inspection platform. Use PowerShell from the repository root unless a subsystem specifies otherwise.

## Scope and decisions

- Read and apply each `AGENTS.md` from the repository root down to each target directory. Resolve conflicts in favor of the closest file. Preserve unrelated work in the checkout.
- You may commit completed, verified work locally without a separate request. Prefer a dedicated commit for a feature retirement or refactor so it can be reverted independently. Exclude unrelated changes, including staged work from other sessions.
- Tag, push or publish only on explicit request. Deleting data, operating hardware and accessing credentials require task authorization. Command examples grant no permissions.
- Protect credentials. Before recursive deletes or moves, verify the resolved absolute path and use `-LiteralPath`.
- Preserve measurement semantics, algorithm decisions, device behavior and customer protocols during optimization and refactoring. State cross-module or protocol impact before editing, and confirm unrequested contract or protocol changes first. For requested behavior changes, describe the difference and how you verified it.

## Project knowledge

- Use code, callers and tests for implementation details. Consult relevant topics for contracts, compatibility and field behavior.
- To find an owner, use `node docs/.vitepress/scripts/knowledge.mjs search "<question or symbol>" --limit 5` or `docs/knowledge/index.md`. To find topics for a file, use `node docs/.vitepress/scripts/knowledge.mjs impact "<repo-relative file>"`.
- Update changed facts and source references in place per `docs/AGENTS.md`. Keep change records in Git, CHANGELOG or the task report. Code-only changes with accurate mappings need no docs regeneration.

## Architecture and compatibility

- Never let tests dictate production architecture. Module boundaries, dependency direction and APIs must have a production rationale independent of tests. Never add or retain abstractions, injection points, wider type or member visibility, protocol fields, state or branches solely for testing.
- Devices and services belong in `Engine/ColorVision.Engine/Services/`, algorithm templates in `Engine/ColorVision.Engine/Templates/` and flow primitives in `Engine/FlowEngineLib/`. Keep UI access to Engine behind existing abstractions. Use PropertyGrid metadata where supported.
- Engine history uses `IViewResult` and `IResultHandleBase` via `ResultHandleRegistry`. Unified local algorithms emit neutral Geometry/Overlay artifacts without Engine DAOs or handlers. `AlgorithmOverlayRenderer` renders overlays and `AlgorithmOverlayManager` manages their lifecycle. Keep customer judgments, exports and protocol fields in `Projects/` and shared drawing in `UI/ColorVision.ImageEditor/Draw/`. See `docs/04-api-reference/engine-components/result-handoff-chain.md`.
- Preserve project and package runtime dependencies, including `DLL/scgd_internal_dll/` and `OpenCvSharp5.runtime.win`. Use `CopyToOutputDirectory` for runtime assets as needed. `CVCommCore.*` and `MQTTMessageLib.*` compile into `cvColorVision.dll`. Retain matching standalone DLLs for plugins referencing those assembly identities. See `docs/04-api-reference/engine-components/cvColorVision.md`.
- For built-in Copilot settings and scoped instruction discovery, follow `docs/02-developer-guide/core-concepts/copilot-configuration.md`. ColorVision owns its runtime settings.
- Keep simple calls on one line when readable. Reserve forwarding overloads for reused public APIs. Prefer `out _` when internal callers discard an output.

## Verification

- Check `Directory.Build.props` and the owning project for framework and platform. Keep strong-name signing when `ColorVision.snk` exists. For the main app use `dotnet build .\ColorVision\ColorVision.csproj -p:Platform=x64`. Full solution prerequisites and commands are in `docs/00-getting-started/prerequisites.md`.
- Run the closest relevant build or tests per `docs/02-developer-guide/testing.md`. Keep managed, script, UI and performance tests local. Reserve `.github/workflows/dotnet.yml` for Release/x64 builds and delivery contracts.
- During open-ended improvement work, separate the observed defect from the proposed fix. Check how the fix affects other callers before turning a new restriction into a regression test.
- When a test conflicts with a requested change, identify the observable outcome and check it against the request, real callers, external contracts or a reproduced failure. Code, tests and docs from one decision count as one source.
- Preserve behavior during refactors. If a test fails, base any production fix on the verified defect. If only an implementation detail changed, adapt the test to the observable contract. For changed requirements, keep still-valid checks and update or remove obsolete assertions. Explain which behavior changed.
- Keep a new regression test when it catches a distinct failure missed by existing coverage. Prefer observable results over private state or call counts unless the mechanism itself is a requirement.
- Review the final diff. Report what you verified, blockers and gaps. Distinguish offline checks from hardware validation and delivery acceptance.

## Feedback

- For the latest feedback, first run `pwsh -NoProfile -File .\Scripts\download_feedback.ps1 -Latest -AllowInsecureHttp`. Use `-List` for candidates and `-Machine <name>` to filter. Report the selected machine, receive time (Beijing) and feedback ID from the script.
- Order by metadata, never file times. See `docs/02-developer-guide/backend/feedback.md` for timestamp precedence, credentials and layout. Rename historical folders only on explicit request.

## Releases

- Before editing release metadata or running wrappers, read `docs/02-developer-guide/scripts/README.md`. Honor explicit targets. Otherwise publish each affected artifact through its own entry point, including the main app only if its shipped code changed.
- Unless explicitly scoped otherwise, `Scripts\release.bat` builds, uploads and verifies the main app from the current branch and entire checkout, including pending work from other chats. Default to quick release. Only an explicit “完整发布” selects expanded acceptance.
