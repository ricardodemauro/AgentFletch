# Search public documentation with an allowlisted skill

From the repository root on Linux with .NET SDK 10.0.405, run

```bash
dotnet run --project samples/SearchWeb
```

This mode requires no Python or provider account. After .NET restore it runs
offline. The mock IChatClient checks the exact system message and tool list on
each turn. AgentRegistry loads [search-web](skills/search-web/SKILL.md) at
registration. The host grants the researcher a separate native search_web
tool. The guest gets neither. Both attempt the same call through AgentRunner.
A 161-character query and a limit of four also fail before dispatch.

The mock reads the returned JSON and cites its titles and URLs. The offline
answer `Offline example https://example.org/docs` is synthetic. This exercises
binding and delivery. It cannot measure how a real model follows instructions.

## Optional live smoke

Use a dedicated trusted environment outside the checkout. Tested with CPython
3.12 on Linux. The unittest command uses fake HTTP responses and the installed
DDGS parser. Only the last command sends a search.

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
an empty environment. This excludes provider keys and proxy variables.
The child still runs with the host account's filesystem and network permissions.

DDGS gets six seconds and the host enforces a twelve-second deadline, kills
the process tree on cancellation and waits for exit. Output caps are 32 KiB
stdout and 4 KiB stderr. The tool returns up to three untrusted hits with
160-character titles and 320-character snippets. It drops unsafe URLs,
credentials, explicit ports and long links, and strips queries and fragments.
This can break parameter-dependent links. No result pages are fetched.
Read output as plain text. Exit 1 indicates search failure and 2 invalid CLI
usage. Stop on network failure or rate limiting.

## Dependency inventory and trade-offs

The [base DDGS distribution](https://pypi.org/project/ddgs/9.16.1/) is
MIT licensed. The pinned Linux installation has three required dependencies.

| Package | DDGS minimum | Installed | License | Purpose |
| --- | --- | --- | --- | --- |
| click | 8.1.8 | 8.5.1 | BSD-3-Clause | Required CLI support |
| lxml | 4.9.4 | 6.2.1 | BSD-3-Clause | HTML parsing |
| primp | 1.3.1 | 2.0.3 | MIT | HTTP client |

No extras, DHT, provider plugins or paid APIs. The optional process keeps
native Python wheels out of NuGet at the cost of startup time. The
[upstream library](https://github.com/deedy5/ddgs) can select other engines
on fallback and its DuckDuckGo HTML backend ignores the safesearch argument.
The script narrows engine selection, requests safesearch on, explicitly sends
strict kp=1 and disables redirects. Filtering depends on the service. Recheck
the private engine hook and HTTP contract before changing the pin.

## Definition of done

* Run the offline entry point above and check three rejections, exactly one
  invocation and the fixture citation. Test an unavailable interpreter with
  `dotnet run --project samples/SearchWeb -- --live /missing/venv/bin/python`.
* Run the [repository checks](../../.agents/skills/agentfletch-verify/SKILL.md)
  and `python3 scripts/verify-packages.py`. The latter repeats the offline run
  using only the locally packed core and Microsoft.Extensions.AI.Abstractions.
* Record one opt-in attempt including sanitized links or the actual failure.
  Require independent review and passing CI for the exact head before merge.
