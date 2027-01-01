# Eager and on-demand catalog comparison

Run `python3 scripts/verify-packages.py` on a restored checkout. The [consumer](../tests/PackageConsumer/CatalogComparison.cs) exercises the packed library with an isolated synthetic note, one authorized typed lookup, identical middleware and the same question. It checks the complete declaration set at every request, receipt names and call IDs, active run, successful result and version. The note is in memory. The temporary folder holds only the approved recipe. The scripts have no provider credential or internet tool.

| Mode | Expected model requests | Effective receipts |
| --- | ---: | --- |
| Eager | 2 | lookup |
| Hybrid | 4 | list_skills, load_skill, lookup through call_tool |

The eager registration adds the recipe to system instructions. The hybrid registration advertises three fixed declarations and adds the recipe and typed schema to the tool result only after discovery. Compare whole-task serialized request bytes, peak request size and number of dispatches. Count the catalog and repeated history on every request. A smaller first request alone would not demonstrate savings. The earlier [two-tool retrieval consumer](../tests/RetrievalConsumer/Program.cs) measured 585 eager versus 689 hybrid declaration bytes plus 2,656 bytes for its first disclosure. That measurement uses a different fixture and excludes repeated context.

The [SQLite companion](../tests/AgentFletch.IntegrationTests/DeferredToolTests.cs) tests correction with zero effects on bad arguments, a completed typed refusal, and a lost settlement that blocks replay after restart. These scripts establish deterministic behavior. Only an authorized live run can measure provider selection, reported tokens and actual debits. See [#208](https://github.com/ricardodemauro/AgentFletch/issues/208) for separate live evidence and limitations.

## Bounded Ollama comparison

The private transport used the packed library and the same [consumer at 4672d25](https://github.com/ricardodemauro/AgentFletch/blob/4672d2568374e62f99c0f7c54b094bde2a594aa1/tests/PackageConsumer/CatalogComparison.cs) in four fresh conversations. Both registrations used the same context budget and tool error middleware. The shared prompt requested discovery if available and just the version number. One in-memory note required version 371.

| Model | Menu | Calls | Total / peak request bytes | Input (cached subset) | Output | Rate estimate USD | Settled USD | Outcome |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| gpt-oss:120b | Eager | 2 | 2,028 / 1,127 | 482 (272) | 109 | 0.000100708 | 0.00011 | Passed |
| gpt-oss:120b | Hybrid | 4 | 9,124 / 2,957 | 1,849 (1,232) | 247 | 0.000257998 | 0.00028 | Final answer check failed |
| deepseek-v4.1-flash:1214 | Eager | 2 | 2,052 / 1,139 | 852 (384) | 53 | 0.000103152 | 0.00011 | Passed |
| deepseek-v4.1-flash:1214 | Hybrid | 4 | 9,172 / 2,969 | 2,876 (1,792) | 153 | 0.000259776 | 0.00027 | Passed |

Bytes cover complete serialized request bodies, including each menu and repeated history. In both hybrid runs the same three declarations stayed fixed. The recipe first appeared on request three and appeared again on request four. Both reached the correct typed lookup and returned its result to the model. The GPT-OSS hybrid response failed the final number-only check before release. Its text was discarded, so factual correctness and final journal verification remain unknown for that arm. DeepSeek was a separate comparison after that stop. It passed the answer and journal checks for both menus.

Each model had two eager and four hybrid requests available at 8,192 input bytes and reported input tokens, 1,536 completion tokens per request, 80 seconds per exchange and 600 seconds per comparison. The controller reserved $0.025 per request locally. Each request settled against matching usage and balance deltas within $0.00001 of its individual rate estimate before release. Totals sum independent estimates and observed debits. No automatic retries, retrieval or external tools. These buffered runs include accounting waits. They measure neither interactive latency nor typical savings across catalogs. For this one lookup, discovery increased total bytes, input tokens and cost on both models.
