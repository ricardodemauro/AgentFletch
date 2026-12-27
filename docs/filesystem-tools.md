# Opt-in filesystem tools

Design draft for [#58](https://github.com/ricardodemauro/AgentFletch/issues/58) at `6eb97858d914c79a35b91cfad66900eb635011d6`. Independent design review is required before implementation.

A useful first task is to find a stale command in a project guide, correct it and write a short change note. The five capabilities take inspiration from the [Claude Code tool list](https://code.claude.com/docs/en/hooks). The contracts below are native to AgentFletch.

## Composition and authority

Add an optional .NET 10 project under `src/AgentFletch.Tools.FileSystem/` referencing only `AgentFletch`. Core has no dependency on it. Use BCL APIs and existing test infrastructure, with no new third-party dependencies or version changes. Keep five small sealed C# tools implementing `ITool<TInput,TOutput>` with typed records, a shared internal root resolver and a shared bounded text reader and commit helper. Keep the [existing runner](streaming.md), middleware, checkpoints and Pi messages unchanged.

The host binds a fresh set of tools to each opted-in agent through `AgentDefinition.tools`. Map opaque root names to explicit grants on existing local directories from its [AgentWorkspace](v2-design.md) (`Root` or `SharedRoots`). Metadata alone grants nothing. Require read permission for all tools and additional write permission for mutations. Granted shared roots default to read-only even when the primary root is writable. Reject duplicate or overlapping grants that could widen access. No ambient current directory, caller grants inherited by specialists or model-selected physical roots. The app owns shared resource coordination across agents, processes and other writers.

## Model contract

Use short snake_case tool names and camelCase JSON fields. Every call requires a granted `root` name. Paths are relative with slash separators. Brackets below mark optional fields. Reject unknown fields, invalid combinations and out-of-range values before mutation.

| Tool | Other inputs | Result and rules |
| --- | --- | --- |
| `read_file` | `path, [offset], [limit]` | One-based first line (default 1), 1–200 lines (default 100). Return numbered text with endings preserved, total and returned line counts, byte count, whole-file revision and next offset if truncated. EOF gives an empty page. |
| `glob` | `pattern` | Relative file and directory names with kind. Match ordinally with segment-local `*`, `?` and whole-segment `**` for zero or more directories. Bound matching work, avoid backtracking. |
| `grep` | `text, [pattern]` | Nonempty single-line ordinal literal across eligible files, optionally filtered by glob. Return relative path, one-based line and bounded snippet per matching line. No regex mode. |
| `edit_file` | `path, oldText, newText, expectedRevision, [occurrence]` | Nonempty exact ordinal old text. Require one match unless a positive one-based occurrence selects among non-overlapping matches. Reject missing, ambiguous or out-of-range selection. Replace once. |
| `write_file` | `path, mode, content, [expectedRevision]` | Require explicit `create` for absent targets with no revision or `overwrite` for existing targets with a matching revision. Parent must exist. |

These proposed ceilings apply per call. Hosts may lower them.

- Strict UTF-8 text only, reject NUL, malformed input and binary data detected by these checks. Cap each source and final file at 1 MiB, the entire serialized request at the existing 64 KiB core limit, paths and patterns at 512 UTF-8 bytes and search literals at 1 KiB.
- Walk at most 12 levels and 2,000 entries including excluded entries, scan at most 8 MiB and return at most 100 discovery results. Cap serialized output at 32 KiB including escaping. Stop at a boundary, sort collected paths ordinally, report counts, skips and truncation. Skip unsupported text during search without exposing denied names. Fail an oversized single read line explicitly so pagination always progresses.
- Return short typed failures such as `invalid_argument`, `denied`, `not_found`, `unsupported`, `limit_exceeded`, `ambiguous`, `conflict` and `io_error`. Never return raw exceptions, absolute paths or file contents on failure. Successful mutations return relative path, bytes written and new revision. Treat results as untrusted data visible to the model, history and app logs. Grant only roots suitable for disclosure.

## Filesystem boundary

Support trusted, isolated local projects. Validate the grant itself and every component on each operation, including traversal during discovery, the destination parent and final entry. Reject rooted, drive, UNC, device, network, stream, traversal, empty or ambiguous components, reserved names and platform aliases. Normalize and verify component-wise containment using filesystem-appropriate comparisons. Reject links including dangling links, junctions, reparse points, special files and unverified types. Exclude hidden entries, Git internals, credentials and private configuration by default (including dotfiles, keys, certificates, secrets and local settings). Apply the same checks to creation. Prune denied entries before descent. A name filter cannot identify every secret.

Fail closed when validation or safe publication is uncertain. BCL path checks cannot reliably detect every hard link, mount, special file or hostile rename race. Require the host to provision a private local tree of ordinary files with no such aliases and exclude concurrent uncoordinated mutation. Document unsupported platform and filesystem combinations. Untrusted actors require OS isolation. No shell, network, delete, move or chmod tool.

Compute revisions as SHA-256 over original bytes including BOM. Preserve BOM and untouched bytes including mixed endings on edits. For overwrite retain existing BOM and use supplied text verbatim. Create UTF-8 without BOM. Check the revision before staging and again immediately before commit. Stage a complete flushed file under an exclusive random name in the same directory. Revalidate paths and use atomic no-replace publication for create or atomic replacement for existing files only where supported without weakening access controls. Never truncate in place or fall back to copy. Clean up staging files on pre-commit failure.

Check cancellation during traversal, reading and staging and just before publication. Propagate cancellation before commit. After publication report success if possible. A lost result or checkpoint can leave an applied change. Re-read before deciding what to do, never automatically replay. The last revision check and replacement are separate operations. Require app serialization across that interval to prevent lost updates. No library-wide lock or cross-file transaction.

## Milestones and definition of done

1. Independently review this design, including grant mapping, platform support, limits and the write race. Record the decision before coding. No owner decision needed to draft. Escalate scope changes or dependencies for explicit owner sign-off.
2. After approval, implement grants and read/discovery first, then conditional writes and the scripted task. Use existing unit and integration test projects and a local package consumer. Run the matrix on Linux and Windows, documenting explicit unsupported results where guarantees cannot be met.
3. Require passing exact-head repository CI, independent code review and authorized approval of that tested head before guarded merge. Keep the frozen Pi corpus unchanged. No publishing, V3 scheduling, memory or voice work. A later package-only CLI trial with a capable live model needs a separate owner request and budget. Routine CI uses no provider or spend.

| Test | Required evidence |
| --- | --- |
| End-to-end | Script an `IChatClient` through the public runner against a fresh temporary project outside any checkout. Glob guides, grep for `build-old`, read the guide, edit to `build-new`, create `changes.txt`, then read both back. Assert correlated calls, exact expected byte diff and unchanged siblings, including a decoy. |
| Authority | No grants, wrong agent, middleware denial, read-only shared root, overlapping roots, traversal, prefix collisions, aliases, hidden credentials, Git, links, devices and unsupported filesystems. Assert no disclosure or mutation, including outside sentinels. Include authorized controls. |
| Bounds | Empty file, EOF, Unicode, BOM, CRLF, mixed endings, invalid bytes, binary, huge line, exact and over-limit input/output, deep and wide walks, pathological glob and regex-like literal. Assert bounded work, counts and truncation. |
| Mutations | Missing or invalid fields, duplicate matches, selected occurrence, stale revision, changed target during staging, create collision, missing parent, cancellation and I/O failure. Assert original or competing bytes intact and no staging residue. Simulate loss after commit and verify no automatic replay. |
