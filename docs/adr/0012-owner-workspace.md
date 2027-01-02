# 0012 · One paired workspace with permanent Settings

Accepted for [#255](https://github.com/ricardodemauro/AgentFletch/issues/255). This extends [0006](0006-authority.md). Scope is one trusted owner per host. The released preview predates these changes.

## Decision

Use the existing owner session, agent registry, revision checks and Pi chat. Replace provider-specific startup as the normal setup path. Retain those launches for compatibility with their own data. A second configuration database, browser-held credentials or merged tool grants would add independent authority.

The first slice exposes Providers at `/settings/providers` from the paired desktop sidebar and phone drawer. Outline works immediately. First-run setup is skippable. There is one current provider choice across tabs. Only an allowlisted route ID persists as a preference. A saved choice cannot authorize a request. Native Linux permits explicit installed-tag checks against fixed loopback. Docker cannot reach host loopback this way. Cloud lists are fixed and never refreshed automatically.

Switch, rotate or remove using the current revision and owner approval. Clear the old dispatch lease and retire its conversations. Already submitted requests could still complete or incur charges. No replay, history transfer, fallback or automatic reauthorization. Check provider usage for interrupted sends. To test, explicitly prepare a new Assistant chat and review the sample before Send. A response establishes only that this request worked. It cannot verify billing tier or retention.

## Agents

The paired local `/agents` route uses the existing native dialog as a full-screen, focus-contained editor. Keeping the originating chat mounted avoids disconnecting its Pi stream or moving an unsent message between agents. Closing returns to that context. Browser Back guards an unsaved edit. Reloading the page discards drafts.

The editor reads the owner definition API. A template supplies text only. Duplicate starts an independent create with the displayed name and instructions, Local Outline and no grants, history, revision identity or approval ticket. Only explicitly selected eligible bindings can enter the existing review and save flow. Advanced shows enforced bounds. There is no owner-supplied limit override.

## Settings sections

After local pairing, Workspaces and Skills distinguish an available operator export from current assignments projected by the host. The views consume the definition menu and the same agent details as chat. Only the agent editor can submit changes for review. An absent export is an empty state, never a path picker or a grant. Legacy launches keep their existing provider controls.

System reports the session expiry estimate, SQLite storage guidance and local diagnostics status. The authenticated local `/api/system` returns three booleans for container mode, operational logging and telemetry. No logs, connection strings, file paths or keys are exposed. Backup remains a stopped host operation.

## Separate checking from saving

**Test model visibility** sends an authenticated [Google models.get](https://aistudio.google.com/api-reference/models/get-model) for exactly one approved model and the current draft key. The host accepts only the exact model resource advertising generateContent. The UI discards the result on any key or model edit, dialog close or save. There is no stored verification state. Session and revision checks still govern saving and inference.

**Check installed models** refreshes the supported subset of [Ollama tags](https://docs.ollama.com/api/tags) on native numeric loopback. A public tag listing cannot establish access to a cloud account. Ollama Cloud remains unverified. No automatic checks, discovery, inference or retries. **Prepare test chat…** still requires a deliberate Send.

The native Linux reader demo uses a separate launch, pairing and history. Settings explains how to prepare the fixed sample and how to approve or remove its session access. A configured export alone grants nothing. To support another folder later, require a separate operator-approved root and generation, independent read and recipe review, and revalidation at dispatch. A browser path or recipe must never confer filesystem authority. Arbitrary folder registration and recipe installation remain unavailable.

See [0013](0013-workspace-sharing.md) for the separate owner decisions to read and disclose workspace data. The agent definition retains its tools across adapters. Only the separate native reviewed README launch enables this workflow. Tests use synthetic data.

## Remaining acceptance

- [#256](https://github.com/ricardodemauro/AgentFletch/issues/256) · Providers. Preserve drafts across settings reload without silently transferring text to another destination. Keep discovery limited to approved routes. Same-model reconnect would require reviewed history disclosure, new authorization and reconciliation first. Persistent keys need a separate vault decision.
- [#257](https://github.com/ricardodemauro/AgentFletch/issues/257) · Keep Chat as home. Changing limits would need runtime support and a separate decision. Arbitrary folders and new skill installation are outside this scope. A recipe cannot grant tools.
- [#258](https://github.com/ricardodemauro/AgentFletch/issues/258) · Keep Schedules and history on their existing route. Verify one-time and recurring availability and restrictions. No unattended provider authorization.
- [#260](https://github.com/ricardodemauro/AgentFletch/issues/260) · Verify all seven destinations on fresh desktop and mobile, from pairing through a permitted task and restart. No placeholders, duplicate state or telemetry uploads.

## Evidence

Published host tests in `web/tests/{demo,container,gemini,loopback}.py` exercise paired configuration and refusal. The optional Chromium Gemini journey uses synthetic terminal transports, switches providers, saves an agent, checks streamed delivery and reopens read-only. The published owner model journey in `web/tests/owner_model.py` covers independent duplication, stale edits and revoked access. This provides no live Google account or real daemon evidence.
