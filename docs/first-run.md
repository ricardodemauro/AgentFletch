# First run without a model key

Use the **private Linux x86-64 candidate at 55d24e4b**. Verify the archive checksum
and follow the bundled [START-HERE](../web/Demo/START-HERE.md) for prerequisites
and HTTPS setup. Stop on a certificate warning. Leave provider options off.

These are Chromium captures from the extracted app with synthetic data and
disposable browser trust. Gray bars hide generated identifiers. The walkthrough
covers deterministic local behavior only. It doesn't establish clean desktop
trust, Windows support or live model performance.

## 1. Turn notes into a list

Run `./start-demo` in the extracted folder. Open `https://localhost:7246` on
the same computer. Pair privately with the one-use code from the demo folder
specified in START-HERE. In **Outline**, choose **Insert example notes**.
Check the draft, then press **Send** once. The **Local mock** reply renders
Markdown as three numbered items in the same order.

![Outline shows three notes and one numbered reply. Conversations lists Choose a date.](first-run/outline.png)

## 2. Save a plan without starting work

Open **Schedules → ＋ New schedule**. Enter “Daily review” and “Check the room
booking”. Keep the defaults. Choose **Preview times**, then **Save draft**.
Reload and check **Paused · Revision 1**. Scroll to **History**. The entries
record a saved definition. No task ran.

![History lists Assignment saved and Draft created for revision 1.](first-run/draft.png)

## 3. Try a named reader in a separate session

Sign out and stop the launcher with Ctrl+C. Run `./start-demo --prepare-reader`.
Keep the generated example unchanged. The permission covers the entire
export directory, so keep it private and add nothing. Run the exact
`./start-demo --reader …` command printed in your terminal. Pair again using
the separate [reader instructions](../web/Demo/START-HERE.md#optional-local-reader).

Open **My agents → Create agent**. Name it **Reporter**, enter “Review the
example notes.” as instructions, check **Read files in manual** and select
**project-brief-v1**. Choose **Review permissions**. Only choose **Approve and
save** if both requested permissions match.

![Reporter starts with no access and requests a session-only manual reader and project-brief-v1 recipe.](first-run/review.png)

Close the dialog. In **New chat** select **Reporter**, choose **Insert read
example** and send. Check for Tuesday. Then send the synthetic command
`read ../outside.txt`. Expect **Not read**. This scripted reader accepts
specific commands. Loading a recipe cannot grant wider access.

![At 320 pixels wide, Reporter previews the Tuesday fact from README.md and refuses the outside path.](first-run/reader.png)

## Stop and recover

Sign out and stop with Ctrl+C. Reader access ends, but file previews remain
in local plaintext history. If interrupted, restart the same mode, pair with
a fresh code and inspect **Conversations** or **Schedules** before repeating
an action. Reading again needs fresh approval. Follow START-HERE for stopped
backups and cleanup.

Keep observations in the [local worksheet](first-tester.md). Never share
pairing codes, paths, account details, logs or private screenshots. For
unexpected access, stop and follow [security guidance](../SECURITY.md).
