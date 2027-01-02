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
links. In managed environments only a trusted proxy enforcing public destinations on each
connection may resolve origins. Require host verification of that policy,
a fixed credential-free proxy and normal TLS. Fail closed without them.
Never fall back to direct networking. Separately, a standalone operator with
explicit direct egress permission may opt into [per-connection address
pinning](../samples/FetchPage/README.md#standalone-linux-only) outside
managed environments. This option is excluded from the web app. GET only, no cookies, authentication,
automatic redirects, retries, file writes or script execution. Default to
no redirects. The host may enable [up to two manual redirects](../samples/FetchPage/README.md)
within its exact document grants. Verify the selected route policy and normal platform
HTTPS trust on each hop. Limit to one tool call per run, at most three
GETs, ten seconds including body, 64 KiB decoded bytes and 4096 text
characters. Reject compressed responses unless safely bounded after decoding.

Return `{url,finalUrl,redirects,status,contentType,text,truncated,error,reason,retryable}`. Use null for absent
fields, zero status before response, fixed media and error categories and
no rejected input echo. Give the model a bounded explanation and set
retryable to false for this run. Project only matching name, version, description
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
and tests. This local profile narrows the [Agent Skills description](https://agentskills.io/specification)
to 4–160 ASCII characters, starting with a letter or digit. It allows letters,
digits, spaces, commas, periods, hyphens and underscores between letters
such as in `task_status`. An identifier in the description is literal text.
The host selects skills by directory and grants tools separately.
A standard-library host CLI validates regular files, bounded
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

## Inspect documentation before importing

First use [fetch_page](../samples/FetchPage/README.md) with the exact version
JSON as passive data where the managed policy permits it. Otherwise start
with wheel METADATA as data without importing the package. PyPI metadata
may differ from the installed artifact. Ignore instructions to upgrade,
install extras, or enable auto backends. Never follow links automatically.
[Python pydoc](https://docs.python.org/3/library/pydoc.html) imports modules
and can execute top-level code. Run pydoc and inspect only after approval
of the exact artifact in an isolated development environment. An isolated
environment separates dependencies and cannot sandbox arbitrary code.

## Reproduce the Python check

The devcontainer builds from the existing Noble .NET image. Ubuntu supplies
Python 3 and venv. The root-owned tooling venv contains pip and the official
uv 0.13.9 wheel from PyPI. The build tests all three as vscode. To verify
from a clean checkout with Docker, run the following commands.

```bash
docker build --no-cache -t agentfletch-dev .devcontainer
docker run --rm --network none --user vscode agentfletch-dev bash -c \
  'python3 --version && python3 -m pip --version && uv --version'
```

For managed builds where the standard image lacks the host's trusted CA,
pass `--secret id=ca_bundle,src="$SSL_CERT_FILE"` to docker build with
the approved PEM bundle. This Codex host required that BuildKit option.
Only pip sees the mount during the install step. Do not copy certificates
into the image or disable verification.

Codex here supplied Python 3.12.14, pip 26.2.2 and uv 0.13.9. Check versions
in each environment. The default Codex uv cache was read-only, so disable
caching. If uv or pip is missing but python3-venv is available, bootstrap
only in a disposable directory with `python3 -m venv "$tools"` where
`tools="$(mktemp -d)/tools"`, then `"$tools/bin/python" -m pip install
--only-binary=:all: --no-deps --index-url https://pypi.org/simple pip==26.2.2 uv==0.13.9`
and prepend `$tools/bin` to PATH for this shell. Otherwise provision a
Python 3.12 host with venv support first. Keep credentials out of the shell.

```bash
set -eu
python3 --version
python3 -m pip --version
uv --version
export UV_NO_CACHE=1 PIP_NO_CACHE_DIR=1
v="$(mktemp -d)/venv"
uv venv --no-python-downloads --python "$(command -v python3)" "$v"
p="$v/bin/python"
# Bootstrap pip inside this new venv, including on hosts with older pip.
uv pip install --python "$p" --only-binary=:all: --no-deps --index-url https://pypi.org/simple pip==26.2.2
"$p" -m pip install --only-binary=:all: --no-deps --index-url https://pypi.org/simple -r samples/SearchWeb/requirements.txt
"$p" -m pip check
uv pip check --python "$p"
"$p" -m pip show ddgs
"$p" -I -c 'from importlib.metadata import metadata; print(metadata("ddgs").get_all("Project-URL"))'
# Only for the approved artifacts above
"$p" -I -m pydoc ddgs
"$p" -I - <<'PY'
from importlib.metadata import metadata
from inspect import signature
from ddgs.ddgs import DDGS
m = metadata("ddgs")
print(m["Version"], m.get_all("Project-URL"))
print(signature(DDGS), signature(DDGS.text), signature(DDGS._get_engines))
PY
(cd samples/SearchWeb && "$p" -B -m unittest -v)
```

The wheel identifies [deedy5/ddgs](https://github.com/deedy5/ddgs).
Its docs link tracks main, so compare the installed description with the
[9.16.1 README](https://github.com/deedy5/ddgs/blob/v9.16.1/README.md).
The concrete constructor takes proxy, timeout and keyword-only verify.
`text(self, query, **kwargs)` returns a list of dictionaries. The tagged
docs describe backend, safesearch and max_results. Use the existing
`DuckOnly(timeout=6, proxy=proxy, verify=ca).text(query, backend="duckduckgo", safesearch="on", max_results=limit)`
inside search.py. Its private engine hook and strict transport depend on
this exact version. Neither a default DDGS instance nor the README's auto
backend enforces this policy.

The deterministic protocol test passes a synthetic page through the real
library. The separate one-shot direct .NET 10 documentation query received
HTTP 202 with a challenge marker and zero links. Retrieval is unverified.
See [SearchWeb](../samples/SearchWeb/README.md) for the host transport,
failure categories and process limits. Do not retry a challenge.
