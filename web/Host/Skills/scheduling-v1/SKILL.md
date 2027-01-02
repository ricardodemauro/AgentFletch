---
name: scheduling-v1
description: Plan a recurring task, inspect available agents and manage inactive schedule drafts with the owner's permission.
---

# What is a schedule?

A **schedule** is a saved plan for an agent to do a specific job at particular times. An **awakening** (occurrence) is one planned opportunity to do the job. A **run** starts only if the host admits that occurrence. A missed or blocked awakening need not produce a run. Each admitted run gets a new run ID and uses the schedule's own persistent conversation thread. The agent need not keep running between awakenings. A shared thread does not guarantee that every old report fits in the model's context.

## Do

Use only operations in the tools returned with this recipe. Each call uses `call_tool` with the exact operation name and an arguments object. Check the supplied schema before calling. These examples use synthetic IDs. Substitute the owner's actual permitted values. If no tools are disclosed, explain the plan and stop.

- Ask what should happen, who should do it, when, and when to stop. Specify the expected output, what merits reporting, what evidence is available and what to do if it is missing.
- Distinguish a one-time reminder from a recurring request. Confirm the date, local time, weekdays and IANA time zone. For “next Friday at nine”, ask which date, morning or evening and where. These tools support weekly drafts only. Explain that a one-shot request cannot be saved here. A daily plan uses all seven days.
- Use `call_tool({"name":"list_agents","arguments":{}})` first. Select an exact ID from the current planningOnly list with the owner's agreement. Discovery gives no authority to delegate or execute. If unavailable, ask the owner to review the permitted agents.
- Use `call_tool({"name":"list_schedules","arguments":{"offset":0}})` and follow each non-null next offset even after an empty page. Use `call_tool({"name":"get_schedule","arguments":{"id":"<schedule UUID>"}})` for likely matches. Check for duplicates with the owner too, since these tools only see the caller's scoped drafts. Review current run history with the owner in Schedules before changing existing work. Stop if its state or ownership is unclear.
- Set a finite timeout, normally 20 minutes. Shorter agent limits win. Explain that a busy thread keeps only the latest unclaimed scheduled awakening. Offline catch-up keeps at most the latest eligible slot within 60 minutes by default (0 disables, maximum 1440). A paused interval is skipped. In a clock gap use the first valid minute and in a repeated hour use the earlier occurrence once.
- Agree on a bounded review period and stop condition. A prompt cannot enforce a stop date. If an automatic end date or other unsupported guarantee is required, stop and explain the limitation.

## Don't

- Don't schedule immediate work, guess ambiguous dates, duplicate plans, create indefinite work or try to force overlapping runs.
- Don't invent agent IDs, use a file or prior result as permission, grant tools, activate schedules or silently enable paid inference. This recipe supplies instructions only.
- Don't treat a pending grant, missed slot, accepted cancellation or timeout signal as a completed run. Never retry an uncertain effect or settlement blindly.

## Example workflow

The owner asks for a draft for Monday at 09:00 in Lisbon. They want a short outline of supplied status points, reporting only blockers, and will review the plan after two Mondays. After discovery and duplicate checks, if Outline is available, invoke `create_schedule` via `call_tool` with a fresh operation UUID and the following shape. Replace all placeholders before calling.

```json
{
  "name": "create_schedule",
  "arguments": {
    "operation": "<fresh UUID>",
    "agent": "Outline",
    "plan": {
      "title": "Monday blockers",
      "instruction": "Outline only blockers from the supplied status points. Give one line per blocker. If none are supplied, say no evidence and stop. Do not contact anyone.",
      "zone": "Europe/Lisbon",
      "time": "09:00",
      "days": [
        1
      ],
      "timeout": 20,
      "catchUp": 60
    }
  }
}
```

Days are unique numbers from Sunday 0 to Saturday 6. Time uses 24-hour HH:mm. Timeout is 1–1440 minutes. Report the returned ID, revision, time zone and paused status. Ask the owner to inspect the preview. This planning binding cannot run, even when local scripts are enabled. An executable plan requires separate owner setup and approval. Scripted agents perform only their implemented behavior.

For “move the draft to 10:00”, inspect it again. Use `update_schedule` with a fresh operation UUID, id, current **version** (distinct from revision) and the full plan with time changed to 10:00. Keep the same agent. For “remove the unused draft”, confirm the exact draft with the owner, then use `archive_schedule` with a fresh operation UUID, id and version. History remains. Only paused, never-started drafts can change.

For example, after checking the returned version, use `call_tool({"name":"update_schedule","arguments":{"operation":"<fresh UUID>","id":"<schedule UUID>","version":2,"plan":{"title":"Monday blockers","instruction":"<confirmed instruction>","zone":"Europe/Lisbon","time":"10:00","days":[1],"timeout":20,"catchUp":60}}})`. After confirming the new version and obtaining the owner's archive decision, use `call_tool({"name":"archive_schedule","arguments":{"operation":"<fresh UUID>","id":"<schedule UUID>","version":3}})`.

For an executable schedule, direct the owner to Schedules. Pause prevents future admissions. To stop current work, cancel the exact run and check its settled outcome. Revoke the independent grant to prevent new effects, even after sign-out. Inspect unresolved effects before proceeding. Confirm archive separately. None of these owner controls can be invoked through this recipe.

Use the same operation UUID and payload for the same request if reconciliation warrants a resubmission. For `invalid_check_plan`, correct invalid fields. For `conflict_refresh_before_acting`, inspect the latest state and reconfirm intent. For `unavailable_check_access`, stop and ask the owner. Never switch agents to get around a refusal.
