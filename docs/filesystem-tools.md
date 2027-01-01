# Opt-in filesystem tools

[Design review #59](https://github.com/ricardodemauro/AgentFletch/pull/59) passed at `a7fb74d486e8f554fadb20c6735ed9175bd1179d`. The optional package for [#58](https://github.com/ricardodemauro/AgentFletch/issues/58) currently supports isolated local Linux directories only.

## Register tools

With the local `AgentFletch.Tools.FileSystem` package and a caller-supplied `IChatClient model`, pass existing absolute directories for `projectPath` and `referencePath`.

```csharp
using AgentFletch;
using AgentFletch.Tools.FileSystem;

var workspace = new AgentWorkspace(projectPath, [referencePath]);
var tools = FileSystemTools.Create(workspace, [
    new FileGrant("project", projectPath, Writable: true),
    new FileGrant("reference", referencePath)
]);
var agent = new AgentDefinition("editor", "Check every edit by reading it back.", model, tools);
var registration = new AgentRegistration(agent, workspace: workspace);
```

Use the normalized paths from the workspace if the input paths have trailing separators. No grants returns no tools. Read-only sets omit mutation tools. Use up to 32 distinct aliases of 1–32 ASCII letters, digits, hyphens or underscores. Pass a `FileLimits` instance to lower file, result, depth, entry, scan or hit ceilings. Result budgets must allow at least 256 bytes. Discovery conservatively reports truncation when a budget is reached. It sorts the collected subset and does not promise which files are visited first.

Linux support requires a local, case-sensitive UTF-8 filesystem, libc `statx` with mount IDs and `renameat2` for publication. The original BCL-only proposal could not guarantee pre-open type checks or rule out a copy fallback. The Linux implementation deliberately limits libc interop to `statx` (including verified file size), `geteuid` (ownership) and `renameat2` (atomic publication). No third-party native library is shipped. Other platforms throw `PlatformNotSupportedException` at grant binding. Never grant pseudo-filesystems, network mounts, untrusted trees or directories with aliases. Use private ordinary data files without custom ACLs or extended metadata. Replacement requires an owner-readable, owner-writable, single-link file without execute or special bits. Publication replaces its inode with a private file (at most 0600), so existing group permissions, ACLs and extended attributes are not retained. Atomic visibility does not guarantee power-loss durability. A crash may leave a hidden staging file for host cleanup.

Run `python3 scripts/verify-packages.py` after the solution restore to exercise the [scripted temporary-project task](../tests/FileSystemConsumer/EditingTask.cs) through a clean package consumer.

The isolated consumer uses a disposable writable project. It locates a command with
`glob` and `grep`, reads the matching guide, edits by revision, creates a note and
reads both files back. The [SQLite integration case](../tests/AgentFletch.IntegrationTests/FileSystemRecoveryTests.cs)
reopens that same kind of project and checks stale edits, duplicate creation and
traversal. A successful invocation can return a typed refusal. After the host
rebinds the same agent read-only, a proposed write is rejected before it starts.
Match receipts by run ID and call ID together. A prior receipt grants no authority.

The [web editor](../web/README.md#workspace-editor-opt-in-local-linux) has a
separate allowlist and requires approval of the exact change. The ordinary
workspace profile grants file inspection only. Neither profile inherits this
test project's writable root. The [historical packaged Phase D run](https://github.com/ricardodemauro/AgentFletch/issues/56#issuecomment-8134058992)
used GPT-OSS and a restricted skill. The reopen regression uses scripted responses.


A useful first task is to find a stale command in a project guide, correct it and write a short change note. The five capabilities take inspiration from the [Claude Code tool list](https://code.claude.com/docs/en/hooks). The contracts below are native to AgentFletch.

## Composition and authority

Add an optional .NET 10 project under `src/AgentFletch.Tools.FileSystem/` referencing only `AgentFletch`. Core has no dependency on it. Use .NET APIs, the Linux primitives above and existing test infrastructure, with no new third-party dependencies or version changes. Keep five small sealed C# tools implementing `ITool<TInput,TOutput>` with typed records, a shared internal root resolver and a shared bounded text reader and commit helper. Keep the [existing runner](streaming.md), middleware, checkpoints and Pi messages unchanged.

The host binds a fresh set of tools to each opted-in agent through `AgentDefinition.tools`. Map opaque root names to explicit grants on existing local directories from its [AgentWorkspace](v2-design.md) (`Root` or `SharedRoots`). Metadata alone grants nothing. Snapshot grants immutably at construction because `ToolContext` has no agent ID. Never share instances across agents. Advertise only opaque root names and allowed modes in tool descriptions. Require read permission for all tools and additional write permission for mutations. Granted shared roots default to read-only even when the primary root is writable. Reject duplicate or overlapping grants that could widen access. No ambient current directory, caller grants inherited by specialists or model-selected physical roots. The app owns shared resource coordination across agents, processes and other writers.

## Model contract

Use short snake_case tool names and camelCase JSON fields. Every call requires a granted `root` name. Paths are relative with slash separators. Brackets below mark optional fields. Reject unknown fields, invalid combinations and out-of-range values before mutation.

| Tool | Other inputs | Result and rules |
| --- | --- | --- |
| `read_file` | `path, [offset], [limit]` | One-based first line (default 1), 1–200 lines (default 100). Return numbered text with endings preserved, total and returned line counts, byte count, whole-file revision and next offset if truncated. Count CRLF as one ending and lone CR or LF as one. A final ending adds no phantom line. Empty and BOM-only files have zero lines. EOF gives an empty page. |
| `glob` | `pattern` | Relative file and directory names with kind. Match ordinally with segment-local `*`, `?` and whole-segment `**` for zero or more directories. Bound matching work, avoid backtracking. |
| `grep` | `text, [pattern]` | Nonempty single-line ordinal literal across eligible files, optionally filtered by glob. Return relative path, one-based line and bounded snippet per matching line. No regex mode. |
| `edit_file` | `path, oldText, newText, expectedRevision, [occurrence]` | Nonempty exact ordinal old text. Without `occurrence`, require exactly one starting position, counting overlaps (`aa` in `aaa` is ambiguous). With a positive one-based `occurrence`, count left to right, advancing past each entire match. Reject missing, ambiguous or out-of-range selection. Replace once. |
| `write_file` | `path, mode, content, [expectedRevision]` | Validate `mode` as a case-sensitive string (core rejects enums). Require explicit `create` for absent targets with no revision or `overwrite` for existing targets with a matching revision. Parent must exist. |

These ceilings apply per call. Hosts may lower them.

- Strict UTF-8 text only, reject NUL, malformed input and binary data detected by these checks. Cap each source and final file at 1 MiB, the entire serialized request at the existing 64 KiB core limit, paths and patterns at 512 UTF-8 bytes and search literals at 1 KiB.
- Walk at most 12 levels and 2,000 entries including excluded entries, scan at most 8 MiB and return at most 100 discovery results. Measure the complete UTF-8 JSON result after core escaping, including metadata and truncation flags, against 32 KiB. Reserve space for these fields and check mutation receipts before staging. Stop at a boundary, sort collected paths ordinally, report counts, skips and truncation. Skip unsupported text during search without exposing denied names. Fail an oversized single read line explicitly so pagination always progresses.
- Return short typed failures only when the target is known to be unchanged by the call. Use codes such as `invalid_argument`, `denied`, `not_found`, `unsupported`, `limit_exceeded`, `ambiguous`, `conflict` and `io_error`. Never return raw exceptions, absolute paths or file contents on failure. Successful mutations return relative path, bytes written and new revision. Treat results as untrusted data visible to the model, history and app logs. Grant only roots suitable for disclosure.

## Filesystem boundary

Support trusted, isolated local projects. Validate the grant itself and every component on each operation, including traversal during discovery, the destination parent and final entry. Reject rooted, drive, UNC, device, network, stream, traversal, empty or ambiguous components, reserved names and platform aliases. Normalize and verify component-wise containment using filesystem-appropriate comparisons. Reject links including dangling links, junctions, reparse points, special files and unverified types. Exclude hidden entries, Git internals, credentials and private configuration by default (including dotfiles, keys, certificates, secrets and local settings). Check denied names before probing existence, including absent create targets. Give the same `denied` response for existing and missing forbidden names. Prune denied entries before descent or matching and omit their names from all results. A name filter cannot identify every secret.

Fail closed when validation or safe publication is uncertain. BCL path checks cannot reliably detect every hard link, mount, special file or hostile rename race. Require the host to provision a private local tree of ordinary files with no such aliases and exclude concurrent uncoordinated mutation. Document unsupported platform and filesystem combinations. Untrusted actors require OS isolation. No shell, network, delete, move or chmod tool.

Compute revisions as SHA-256 over original bytes including BOM. Treat one initial UTF-8 BOM as metadata, excluded from reading, searching and editing text. Preserve it on edit and overwrite. Create without BOM. Reject any resulting text beginning with U+FEFF as `invalid_argument` before staging, including when an edit exposes it. Interior U+FEFF is ordinary text. Preserve mixed endings and all untouched bytes on edits. Use supplied text verbatim for writes, including empty content.

Check the revision before staging and again immediately before commit. Stage a complete flushed file under an exclusive random name in the same directory. Revalidate paths and use atomic no-replace publication for create or atomic replacement for existing files only where supported without weakening access controls. Never truncate in place or fall back to copy. Clean up staging files on pre-commit failure.

Check cancellation during traversal, reading and staging and just before publication. Propagate cancellation before commit. Return `io_error` only for definite non-publication. Return a success receipt only after confirmed publication. If publication may have occurred and the operation fails (including after replacement), throw a controlled exception with a sanitized message and no raw inner exception. A returned DTO would register as a successful invocation. The existing runner instead marks the thrown operation `Uncertain` and interrupts the run. Cancellation after dispatch can also yield uncertainty. A lost checkpoint can independently hide a completed write. In either case the host must re-read the target and reconcile bytes and revision before deciding how to proceed. Never automatically replay.

The last revision check and replacement are separate operations. Require app serialization across that interval to prevent lost updates. No library-wide lock or cross-file transaction.

## Milestones and definition of done

1. Obtain independent re-review of this revised design, including grant mapping, platform support, limits and the write race. Record the decision before coding. No owner decision needed to draft. Escalate scope changes or dependencies for explicit owner sign-off.
2. After approval, implement grants and read/discovery first, then conditional writes and the scripted task. Use existing unit and integration test projects. The matrix has run on Linux only. Windows binding is unsupported and untested. Follow-up for #58 is to run `GrantsAreExplicitAndImmutable` on a native Windows runner and verify that binding a grant throws `PlatformNotSupportedException`. A WSL run on a qualifying Linux filesystem exercises Linux behavior only.
3. Add `AgentFletch.Tools.FileSystem` to `CURRENT_PACKAGES` in `scripts/verify-packages.py` with only the matching core dependency. Verify a fresh isolated consumer referencing the local filesystem package alone, checking feed bytes, resolved graph and the scripted task without project references. Leave frozen `PACKAGES` and the 223 ordered Pi records unchanged.
4. Require passing exact-head repository CI, independent code review and authorized approval of that tested head before guarded merge. No publishing, V3 scheduling, memory or voice work. A later package-only CLI trial with a capable live model needs a separate owner request and budget. Routine CI uses no provider or spend.

| Test | Required evidence |
| --- | --- |
| End-to-end | Script an `IChatClient` through the public runner against a fresh temporary project outside any checkout. Glob guides, grep for `build-old`, read the guide, edit to `build-new`, create `changes.txt`, then read both back. Assert correlated calls, exact expected byte diff and unchanged siblings, including a decoy. |
| Authority | No grants, wrong agent, middleware denial, read-only shared root, overlapping roots, traversal, prefix collisions, aliases, hidden credentials, Git, links, devices and unsupported filesystems. Assert no disclosure or mutation, including outside sentinels. Compare existing and missing denied paths across direct calls and discovery. Verify immutable grants after host input mutation and include authorized controls. |
| Bounds | Empty and BOM-only files, EOF, Unicode, leading and interior U+FEFF, CRLF, mixed endings, invalid bytes, binary, huge line, exact and over-limit inputs and escaped JSON results, deep and wide walks, pathological glob and regex-like literal. Assert bounded work, counts and truncation. |
| Edit selection | Replacing `aa` with `X` in `aaa` without an index must fail unchanged. Occurrence 1 gives `Xa`, 2 fails. In `aaaa`, 2 gives `aaX`. Reject zero, negative and missing matches. |
| Before publication | Missing or invalid fields and modes, stale revision, target changed during staging, create collision, missing parent, cancellation and injected staging I/O failure. Check typed `io_error` for definite I/O failure, cancellation propagation, intact original or competing bytes and no staging residue. |
| Uncertain effects | Inject failure after replacement but before returning. Assert sanitized uncertain invocation, interrupted run and applied bytes. Separately lose the result checkpoint after tool success and recover. In both cases verify reconciliation by re-read and no automatic replay. |
