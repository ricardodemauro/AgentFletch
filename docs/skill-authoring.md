# From package evidence to a reviewed skill

Design for [#83](https://github.com/ricardodemauro/AgentFletch/issues/83) and
[#84](https://github.com/ricardodemauro/AgentFletch/issues/84). Each row is a
separate review and CI milestone. All composition stays in consuming apps.
The runner, Pi messages, grants and registry retain their existing semantics.

| Step | Input → output | Authority |
| --- | --- | --- |
| 1. Inspect | Locked wheels → version, signatures, documentation and tested examples | Developer in a disposable environment |
| 2. Fetch (optional) | One approved URL → bounded untrusted metadata or text | Host grants a native tool to one reader |
| 3. Draft | Brief and verified evidence → private directory containing SKILL.md | Author with scoped filesystem access |
| 4. Activate | Reviewed bytes → separate host-owned skill root → new AgentRegistry | Host explicitly selects skill IDs and native tools |

## Developer boundary

Install Python 3, pip and uv as developer tools. Use official binary wheels
only inside a fresh uv environment. Check every pin in
[samples/SearchWeb/requirements.txt](../samples/SearchWeb/requirements.txt)
and dependency consistency. Record installed METADATA, Project-URL, pydoc,
inspect signatures and the exact version's published description. Never
execute code copied from docs. Exercise the existing search.py entry point
with deterministic fixtures before attempting a single approved public query.
Stop on a challenge, missing transport or ambiguous response. No new provider,
engine fallback or runtime shell, installer or Python execution permission.

The creator brief must specify ddgs 9.16.1, the other three exact pins, the
verified DDGS.text call and the existing DuckOnly restrictions. The host
runs its reviewed SearchWeb child with isolated Python, explicit proxy and
CA, six-second DDGS timeout and twelve-second process deadline. Input is
one JSON object with printable query (1–160 characters) and integer limit
1–3. Output is hits (title, url, snippet) or a fixed error. Preserve the
32 KiB stdout bound, validate URLs and distinguish no results from failure.
An offline example proves the contract only. Never invent citations.

## Documentation boundary

A separate BCL sample implements ITool with name `fetch_page`. Accept only
`{"url":"https://pypi.org/pypi/ddgs/9.16.1/json"}` or another exact
host-reviewed document in the host's finite table. Match the original
string ordinally before dispatch. Bind the parser to each approved URL.
No URL rewriting, userinfo, ports, IP literals, query, fragment or following
links. Only a trusted managed proxy enforcing public destinations on each
connection may resolve origins. Require host verification of that policy,
a fixed credential-free proxy and normal TLS. Fail closed without them.
Never fall back to direct networking. GET only, no cookies, authentication,
redirects, retries, file writes or script execution. Limit to one call per
run, ten seconds including body, 64 KiB decoded bytes and 4096 text
characters. Reject compressed responses unless safely bounded after decoding.

Return `{url,status,contentType,text,truncated,error}`. Use null for absent
fields, zero status before response, fixed media and error categories and
no rejected input echo. Project only matching name, version, description
and approved project links from PyPI JSON. For a separately approved
official text page require UTF-8 text/plain. Reject HTML and malformed or
empty data. Propagate caller cancellation. Retrieved text never grants
authority. Mock HTTP covers denial before dispatch, redirects, blocked
responses, parser limits, timeout and cancellation. A mock model uses the
typed result through AgentRunner and cites its actual source. Keep direct
PyPI retrieval opt-in and outside CI.

## Authoring boundary

The trusted host exclusively owns a private, empty Linux authoring root
separate from every active skill root. Reserve one new child directory
using a lowercase ASCII slug (letters, digits and interior hyphens, 1–64
characters). Reject invalid names, existing entries and links. Grant only
that child to the author with create-only write_file access. Limit writes
to SKILL.md and one dispatch. Uncertain effects require host inspection,
never automatic replay. The author sees the allowlisted skill-creator skill.
A guest sees neither the skill nor the tools. No model controls host paths.

Use a restricted two-field frontmatter block (name matching directory and
single-line description) and instructions with trigger, example, failures
and tests. A standard-library host CLI validates regular files, bounded
strict UTF-8, layout, metadata and required sections without executing
drafts. Reject extra files and links, including hard links. For DDGS reuse
the fixed host script, manifest and tests by reference. Generated executable
files would require separate review. Validate after revoking write access.
The host compares exact bytes and explicitly copies approved content into
an independent trusted root before registration. The loader injects the
whole SKILL.md as text. Registration alone never grants search_web.

Test with a mock IChatClient, real registry and temporary filesystem. Check
exact output and untouched siblings, conflicts, traversal, malformed drafts,
guest isolation, absence of automatic activation and a separate opt-in load.
Exercise the approved Python entry point separately. Run package and Pi
regression checks on every reviewed head. No live calls in routine tests.
