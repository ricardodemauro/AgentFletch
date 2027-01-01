# Eager and on-demand catalog comparison

Run `python3 scripts/verify-packages.py` on a restored checkout. The [consumer](../tests/PackageConsumer/CatalogComparison.cs) exercises the packed library with an isolated synthetic note, one authorized typed lookup, identical middleware and the same question. It checks the complete declaration set at every request, receipt names and call IDs, active run, successful result and version. The note is in memory. The temporary folder holds only the approved recipe. The scripts have no provider credential or internet tool.

| Mode | Expected model requests | Effective receipts |
| --- | ---: | --- |
| Eager | 2 | lookup |
| Hybrid | 4 | list_skills, load_skill, lookup through call_tool |

The eager registration adds the recipe to system instructions. The hybrid registration advertises three fixed declarations and adds the recipe and typed schema to the tool result only after discovery. Compare whole-task serialized request bytes, peak request size and number of dispatches. Count the catalog and repeated history on every request. A smaller first request alone would not demonstrate savings. The earlier [two-tool retrieval consumer](../tests/RetrievalConsumer/Program.cs) measured 585 eager versus 689 hybrid declaration bytes plus 2,656 bytes for its first disclosure. That measurement uses a different fixture and excludes repeated context.

The [SQLite companion](../tests/AgentFletch.IntegrationTests/DeferredToolTests.cs) tests correction with zero effects on bad arguments, a completed typed refusal, and a lost settlement that blocks replay after restart. These scripts establish deterministic behavior. Only an authorized live run can measure provider selection, reported tokens and actual debits. See [#208](https://github.com/ricardodemauro/AgentFletch/issues/208) for separate live evidence and limitations.
