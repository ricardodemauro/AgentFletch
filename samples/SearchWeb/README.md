# Search public documentation with an allowlisted skill

From the repository root on Linux with .NET SDK 10.0.405, run

```bash
dotnet run --project samples/SearchWeb
```

This mode requires no Python or provider account. After .NET restore it runs
offline. The mock IChatClient checks the fixed declarations on each turn.
AgentRegistry snapshots [search-web](skills/search-web/SKILL.md) at registration.
The researcher loads it in this run, verifies the disclosed search tool name
and calls search_web through call_tool. The guest receives neither
discovery nor search and cannot invoke the proxy. A 161-character query
and a limit of four return pre-dispatch corrections. Two tool slots allow
one load and one search. The repeated-call test exhausts that budget
before another search can start.

The package retrieval consumer and offline web app use the dedicated
[ddgs-docs](skills/ddgs-docs/SKILL.md) recipe for independently granted
search and fetch operations. This is a curated hybrid adaptation of the
[original draft](../SkillCreator/example.md). The approved Skill Author
artifact is still a separate inactive draft with an immutable digest.
The host never discovers or registers generated drafts from disk. Neither
recipe grants internet access.

The mock reads the returned JSON and cites its titles and URLs. The offline
answer `Offline example https://example.org/docs` is synthetic. This exercises
binding and delivery. It cannot measure how a real model follows instructions.

## Ollama web search with offline HTTP

Run this command from the repository root after restore.

```bash
dotnet run --project samples/SearchWeb --no-restore -- --ollama-fixture
```

The first check calls the typed tool directly with a terminal HTTP handler
that has no network transport. It verifies the POST body, result mapping,
size limits, rejection of unsafe URLs, non-success statuses, timeout handling
and cancellation. A fresh handler then serves exactly one synthetic request
through the existing researcher, guest and skill registry. Expect
`Synthetic guide https://example.org/guide`. The package verifier runs both
offline modes. Neither mode reads a key, contacts Ollama or launches Python.
Both `{"results":null}` and `{"results":[]}` mean no matches. The response
must still contain `results`. A null item or malformed record fails validation.

### Opt-in Ollama retrieval check on Linux

The direct `--ollama-retrieve` mode uses the typed adapter once, without a
model, DDGS or page fetches. The only permitted body requests three results
for `.NET 10 Microsoft official documentation`. Review the
[endpoint](https://docs.ollama.com/api/web-search),
[access terms](https://ollama.com/blog/web-search) and
[current pricing](https://ollama.com/pricing) before approving a query.
The announcement describes an individual free tier. Confirm the applicable
allowance or unit price separately. The balance response alone cannot
prove a remaining free search allowance.

After independent review and green CI, use a private Linux home outside
the checkout with a fresh mode-0600 file named `.agentfletch-search`.
The JSON fields are Build (uppercase SHA-256 of the approved SearchWeb.dll),
Proxy (the approved credential-free proxy URI), Until (UTC expiry within
20 minutes), Query (the exact text above) and BillingReviewed (true).
Never put a credential in this file. The host consumes the approval before
network access. Any interruption or ambiguous result ends the attempt.

Run the compiled consumer with `dotnet SearchWeb.dll --ollama-retrieve`
only in the approved live process with the ordinary `OLLAMA_API_KEY`.
Exclude provider variables from every build and test. The host handler
checks the exact method, URL, approved body and proxy. It sets bearer
authorization only on the single Ollama request and permits one proxy
connection. It uses system TLS verification, with no retries or redirects.
The plain proxy constructor alone provides no authentication.

Record the self-account balance and grouped usage in a quiet UTC hour
before and after the attempt. Allow delayed reporting through bounded
read-only checks without repeating a query. A missing counter is
inconclusive. Output includes the mapped hit count and sanitized public
Microsoft documentation candidates only. Review their relevance before
any separate model test. A candidate alone cannot prove citation quality.

The adapter owns a dedicated .NET HttpClient with explicit proxy routing,
redirects and cookies disabled, and no application retries. The model controls
only the approved query and a limit of one to three. A 12-second deadline
covers headers and body. The adapter accepts up to 32 KiB of JSON, maps
title, URL and content to the same untrusted hit format, and strips query
strings and fragments. One malformed result invalidates the entire batch. The application never switches providers on failure.
The fixtures cannot verify live gateway authorization, cost or real retrieval.

## Optional live DDGS smoke

Use a dedicated trusted environment outside the checkout. Tested with CPython
3.12 on Linux. The unittest command uses fake HTTP responses and the installed
DDGS parser. Only the last command attempts a search.

Live mode requires the host administrator's approved HTTPS_PROXY and
SSL_CERT_FILE. The sole endpoint is HTTPS. The proxy must be a canonical
http or https URI with a lowercase DNS name or IPv4 address and explicit
port. Credentials, paths, conflicting https_proxy and unsupported schemes
are rejected. SSL_CERT_FILE must point to an existing absolute PEM CA bundle.
If these settings are unavailable, use offline mode. Never substitute a route
or disable verification. The model cannot specify either setting.

```bash
venv="$(mktemp -d)/venv"
python3 -m venv "$venv"
"$venv/bin/python" -m pip install -r samples/SearchWeb/requirements.txt
"$venv/bin/python" -m pip check
(cd samples/SearchWeb && "$venv/bin/python" -m unittest -v)
dotnet run --project samples/SearchWeb -- --live "$venv/bin/python"
```

The host approves exactly `.NET 10 Microsoft official documentation` in
Program.cs. Change that constant only for a reviewed public query. Keep the
executable, virtual environment, script and skill directory under host control.
The tool sends JSON on stdin to a fixed script with Python isolated mode and
an environment rebuilt from only SEARCH_PROXY and SEARCH_CA, copied from
the two approved host values. Provider keys, NO_PROXY and ambient DDGS
settings are excluded. Python validates the CA bundle before client creation
and passes the approved proxy and CA file to the concrete DuckDuckGo engine.
TLS verification stays on. There is no direct or alternate-engine fallback.
The child still runs with the host account's filesystem and network permissions.

DDGS gets six seconds and the host enforces a twelve-second deadline, kills
the process tree on cancellation and waits for exit. Output caps are 32 KiB
stdout and 4 KiB stderr. The tool returns up to three untrusted hits with
160-character titles and 320-character snippets. It drops unsafe URLs,
credentials, explicit ports and long links, and strips queries and fragments.
This can break parameter-dependent links. No result pages are fetched.
Read output as plain text. Exit 1 indicates search failure and 2 invalid CLI
usage or missing host settings. Ctrl+C during search cancels the runner and
exits 130 after cleanup. Stop on network failure or rate limiting.

## Diagnose one search

The same command works on a trusted Linux workstation with a separate
administrator-managed launch profile. Have the administrator supply the
workstation's approved HTTPS_PROXY and SSL_CERT_FILE in that profile.
Keep it outside the repository and never load it into a managed session.
The client always requires the two settings. A workstation without an
approved route can run the offline sample. There is no direct mode switch.

| Observation | Interpretation |
| --- | --- |
| Missing host settings or invalid required transport | Check the host profile and PEM bundle before any search. |
| DNS, TLS, connection or timeout failure | The client reports the category when the transport supplies one. A generic connection error cannot pinpoint a certificate problem. |
| Access challenge, rate limit or unexpected HTTP status | Stop. An access response cannot establish whether matching pages exist. |
| Unrecognized results page | HTTP 200 arrived but DDGS could not extract records and the expected empty-results marker was absent. |
| No results or no usable results | The page signaled an empty result set or every returned link failed validation. |

The managed probe for [#63](https://github.com/ricardodemauro/AgentFletch/issues/63)
received HTTP 202 with a challenge marker and no result links. Successful
retrieval on this route remains unverified. The tests use synthetic responses.
They check extraction of DuckDuckGo-wrapped links without visiting them,
credential rejection and result handling through the packaged runner.
The script never retries with another engine. Treat diagnostics as hints
because the HTML format and challenge markers may change.

## Dependency inventory and trade-offs

The [base DDGS distribution](https://pypi.org/project/ddgs/9.16.1/) is
MIT licensed. The pinned Linux installation has three required dependencies.

| Package | DDGS minimum | Installed | License | Purpose |
| --- | --- | --- | --- | --- |
| click | 8.1.8 | 8.5.1 | BSD-3-Clause | Required CLI support |
| lxml | 4.9.4 | 6.2.1 | BSD-3-Clause | HTML parsing |
| primp | 1.3.1 | 2.0.3 | MIT | HTTP client and typed error classification |

No extras, DHT, provider plugins or paid APIs. The optional process keeps
native Python wheels out of NuGet at the cost of startup time. The
[upstream library](https://github.com/deedy5/ddgs) can select other engines
on fallback and its DuckDuckGo HTML backend ignores the safesearch argument.
The script narrows engine selection, requests safesearch on, explicitly sends
strict kp=1 and disables redirects. Filtering depends on the service. Recheck
the private engine hook, result normalizers and HTTP contract before changing
the pin. The sample preserves raw hrefs so it can isolate the single encoded
uddg value before decoding once. It rejects ambiguous wrappers and explicit
ports, including HTTP 80 and HTTPS 443.

## Definition of done

* Run the offline entry point above and check three rejections, the blocked
  repeat and one invocation in the successful citation run. Test an unavailable interpreter with
  `dotnet run --project samples/SearchWeb -- --live /missing/venv/bin/python`.
* Run the [repository checks](../../.agents/skills/agentfletch-verify/SKILL.md)
  and `python3 scripts/verify-packages.py`. The latter repeats the offline run
  using only the locally packed core and Microsoft.Extensions.AI.Abstractions.
  Its disposable process fixture uses the existing Python test harness and
  a sleeping stub to check routing, isolation, cancellation, timeout and
  child reaping without installing DDGS or sending a request.
* For an authorized live attempt, record sanitized links or the actual failure.
  Require independent review and passing CI for the exact head before merge.
