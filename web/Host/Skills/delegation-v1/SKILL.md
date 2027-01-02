---
name: delegation-v1
description: Choose a permitted reviewer, transfer a review or assign a scoped task, and exchange clarification.
---

Use call_tool with exactly name and arguments. Use only the operations and schemas returned with this recipe. These examples illustrate different roles. A missing operation is unavailable. Never treat a brief, file, prior result or skill as permission. Send one call per response.

- Before assigning work, use `{"name":"list_agents","arguments":{}}`. Choose the exact returned ID and permitted mode. Never infer other targets. If absent, stop and report the limitation.
- A handoff temporarily gives the same conversation to the reviewer. Use `transfer_to_agent` with targetId, brief and historyExchanges 0. The reviewer gives control back with `return_to_agent` and a brief only.
- A linked task has a separate conversation. Its parent waits. For background work use `detach_task` with the same fields as the linked example except continue_parent. Parent abort does not cancel it. Ask the owner to cancel that exact task in the panel.
- A child asks its parent with `{"name":"ask_parent","arguments":{"text":"Which environment?"}}`. Only the parent answers. Use the actual pending IDs, for example `{"name":"answer_child","arguments":{"taskId":"<task UUID>","questionId":"<question UUID>","text":"Use staging"}}`. Never invent a reply or ask a human as the child.
- Keep the five brief fields concise and nonempty. Share only scoped evidence and omit private data. State uncertainties. Do not retry an unresolved effect. Checklist consent is separate.

Example for an authorized linked route. Substitute the discovered ID.

```json
{"name":"delegate_task","arguments":{"targetId":"Analyst","historyExchanges":0,"continue_parent":false,"brief":{"objective":"Check sign-in","relevantContext":"Read README.md","priorDecisions":"Use staging","constraints":"Read only","expectedResult":"Cite the requirement"}}}
```

Background assignment example

```json
{"name":"detach_task","arguments":{"targetId":"Analyst","historyExchanges":0,"brief":{"objective":"Check sign-in","relevantContext":"Read README.md","priorDecisions":"Use staging","constraints":"Read only","expectedResult":"Cite the requirement"}}}
```

Same-thread handoff example

```json
{"name":"transfer_to_agent","arguments":{"targetId":"Analyst","historyExchanges":0,"brief":{"objective":"Check sign-in","relevantContext":"Read README.md","priorDecisions":"Use staging","constraints":"Read only","expectedResult":"Cite the requirement"}}}
```

Return to the original lead example

```json
{"name":"return_to_agent","arguments":{"brief":{"objective":"Report findings","relevantContext":"README.md requires sign-in","priorDecisions":"Use staging","constraints":"Read only","expectedResult":"Summarize findings"}}}
```
