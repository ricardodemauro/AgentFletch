# Draft and verify a skill

Run on Linux from the checkout with .NET 10 and Python 3. The host uses
a trusted build, a private stable temporary directory and no provider keys.

```bash
dotnet build samples/SkillCreator -c Release
python3 -ISB samples/SkillCreator/verify.py samples/SkillCreator/bin/Release/net10.0/SkillCreator.dll
```

The offline suite exercises the standard-library CLI and checks conflicts,
links, traversal, metadata and layout. The DDGS fixture calls the real runner
with a scripted IChatClient. It reserves a child and grants just that
directory. Only write_file is registered. The host requires root draft,
path SKILL.md and mode create, and permits one call. The mock attempts
denied paths and overwrite in independent runs before making a valid
create. It takes the pins from the brief and max_results from synthetic
untrusted documentation. Exact-byte comparison to [the reviewed example](example.md)
catches copied upgrade commands, extra dependencies or altered routing.
This tests host controls and the example contract. It does not measure a
live model's ability to ignore hostile instructions.

A separate task-status fixture uses the same creator and validator with
a different brief. It checks that only completed tasks return a result,
queued tasks remain pending, and search-specific guidance stays out of
the draft. Explicit registration loads instructions without granting a
task tool. Both fixtures use a scripted model.

The draft stays outside all skill roots. The host ends the writer process
before validation. For this offline test only, a separate registration
step copies the exact checked bytes to a trusted root and constructs a
new AgentRegistry. Only the reader sees ddgs-docs. It receives no search
grant. The author sees only skill-creator, and the guest sees neither.
The temporary files disappear after the test.

## Reuse

Load [skill-creator](skills/skill-creator/SKILL.md) via allowedSkills and
skillRoot as in Program.cs. Keep the skill directory read-only. Reserve a
new draft inside a private, owner-controlled root that no other writer
can change. The following host commands operate on an example directory.

```bash
root="$(mktemp -d)"
python3 -ISB samples/SkillCreator/draft.py --help
python3 -ISB samples/SkillCreator/draft.py reserve "$root" ddgs-docs
# Grant only "$root/ddgs-docs" to the author. Revoke access before validation.
# For a CLI-only demonstration, substitute the approved example for a model.
( set -C; cat samples/SkillCreator/example.md > "$root/ddgs-docs/SKILL.md" )
python3 -ISB samples/SkillCreator/draft.py validate "$root" ddgs-docs
```

For ddgs-docs, [the evidence fixture](search-contract.json) records the
public search_web request and two synthetic responses. CI compares it
with the packaged consumer using an isolated fake child. DDGS 9.16.1
documents internal rows. The [Python child](../SearchWeb/search.py)
emits either hits or error, and the [native adapter](../SearchWeb/SearchTool.cs)
returns both fields. HTTP 200 plus parsed hits is a positive control.
HTTP 202 with the challenge marker is blocked. Without that marker 202
is still unexpected. The approved route has no verified live results.

Include the three fixture values as separate fenced json blocks under
Example in request, success, challenge order. Describe the 200 and 202
cases in Tests. The validator checks parsed values, rejects duplicate
keys and flags explicit claims of success on 202. Independently compare
all prose to the wrapper, including the response shape, empty results,
challenge classification and stop behavior. A passing comparison does
not approve the draft or prove that its instructions are true.

The validator checks a restricted frontmatter and section format and
prints a SHA-256 digest. It cannot assess the safety or truth of prose.
Review instructions, permissions and evidence manually before separately
copying reviewed bytes to a host-owned root. Never register the draft
directory or run code from it. Reject extra files. For a script-backed
skill, reference existing approved host artifacts. A new script or
dependency requires separate review.

Use the [inspection workflow](../../docs/skill-authoring.md) before
authoring. For DDGS the reviewed executable remains SearchWeb/search.py,
with the exact adjacent requirements.txt and test_search.py. Run its
direct deterministic test independently of registration in the approved
environment. The one live public query encountered an HTTP 202 challenge.
Do not rerun it as part of authoring. A consuming app must opt into
[SearchWeb](../SearchWeb/README.md) separately and enforce its fixed
query, transport and process limits. No shell, installer or Python tool
is provided to the agent.

## One optional live authoring run

The [package driver](../Delegation/CreatorAcceptance.cs) shares Authoring.Bind
with this sample and embeds the reviewed skill-creator instructions. Its
offline --phase-d-test checks streamed create proposals, traversal, excess
fields, account reconciliation, the native receipt, exact bytes, sibling
and active root isolation, final response and reopened SQLite journal.
A synthetic HTTP fixture supplies the offline example. The live prompt
contains the verified brief and conflicting documentation, never the
example draft. The generated skill is untrusted data.

Build with `python3 scripts/delegation.py` and build SkillCreator as above,
with provider variables absent. Test the exact package with
`dotnet "$driver" --phase-d-test`. Require independent review and green
CI before live use. In a fresh private Linux home outside the checkout,
create a mode-0700 authoring directory and reserve the only draft with
`python3 -ISB samples/SkillCreator/draft.py reserve "$HOME/authoring" ddgs-docs`.
No agent has shell, installer, network or registration tools. The trusted
host supplies a sibling sentinel. Scratch skills and SQLite state are
temporary. Leave the draft outside all active skill roots.

Follow the [Phase D admission and account checks](../../docs/live-delegation.md).
Use the reviewed Kimi route only, FileTask `skill-creator`, Files true,
MaxUsd 0.52 for two 0.26 operational reservations. Check the exact build,
price, quiet account and clock before consuming approval. The cap is two
logical POSTs, 16384 bytes and 1536 completion tokens each. The only
process with the Ollama key runs
`dotnet "$driver" --live ollama --model kimi-k2.7-code --phase D`.
Do not retry. Stop on any failure and reconcile outstanding usage read-only.
The driver reports a digest and confirmation checks without printing model
text. It never activates the draft.

After the process exits, exclude all credentials again. Run
`python3 -ISB samples/SkillCreator/draft.py validate "$HOME/authoring" ddgs-docs`
and compare the digest to the verified journal result. Inspect those bytes
as data. Reject sensitive material, missing facts, upgrades, extras,
automatic backends, any broadening of permissions or an incomplete task.
Check all four exact pins, the approved DuckOnly wrapper and transport,
bounds, JSON example, failure behavior and tests against the brief. Passing
format checks alone is insufficient. Only after explicit review, put
the same bytes into ddgs-docs/SKILL.md under a fresh separate, immutable
private directory. Verify disposable registration with
`dotnet "$creator" register-reviewed "$trusted" "$reviewedSha256"`.
This checks the approved digest before registry loading and verifies
no tools or guest access. Never load the authoring root. Remove disposable
host files after review. No live retrieval, script invocation by the model
or publication is part of this test.
