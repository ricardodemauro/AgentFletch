# Feedback and changes

This private preview is under review. Keep trial notes in the
[local worksheet](docs/first-tester.md). Feedback is voluntary. There is no
automatic submission. For possible exposure or an authorization bypass
stop and follow [security guidance](SECURITY.md).

For ordinary project feedback suitable for public discussion, the
[feedback form](.github/ISSUE_TEMPLATE/feedback.yml) also works as a
checklist. Use one invented example per report and review the title and
body for private data. Describe the task and impact respectfully. Critique
behavior, avoid personal remarks and never pressure someone to disclose data.

## How to triage

Prioritize safety and possible data loss. Stop further actions when an
effect is uncertain. For other cases weigh impact, reproducibility and
available workarounds. Record the next check and how to verify resolution.

| Report | Next check |
| --- | --- |
| Bug | Compare with the documented behavior on disposable data. Confirm a defect when reproduced. |
| UX friction | Identify where the person needed help and check whether they can finish unaided. |
| Feature request | Record the unmet task and workaround. Route changes to permissions, spending or scope to the owner for a decision. |
| Quality discrepancy | Compare the expected fact with the source, actual effect and saved state locally. Use scripted replies to isolate display or persistence errors. A wrong answer alone cannot distinguish a model error, provider issue or missing context. Leave cause unknown without evidence. |

Do not request private evidence or another paid call. A provider rejection
and a completed operation with an incorrect answer need different checks.
Verify the intended result on reopen before closing a recovery bug.

## Small changes and versions

For an agreed change, follow [project checks](AGENTS.md), reproduce through
the user entry point and include a focused regression where useful. Describe
the old and new behavior, affected versions, compatibility and any backup or
migration step in the PR. Use independent review and green CI on the exact
head. Keep dependencies and [license scope](LICENSE-SCOPE.txt) unchanged
without owner approval.

Identify a private demo by its COMMIT. Use merged PRs between commits as the
change record and flag recovery or privacy changes in tester guidance.
[Local package versions](docs/local-candidate.md) identify verification
builds only. No public release cadence or compatibility promise is implied.
