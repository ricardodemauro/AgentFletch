# Windows x64 first-run evaluation

**Open gate, no Windows or WSL support claim.** The [private candidate](local-candidate.md)
and `start-demo` use Linux x86-64, Bash and Unix ownership checks. Do not run the
Linux archive directly on Windows. There is no reviewed PowerShell launcher.
The checks below are for a future authorized disposable Windows desktop, not
instructions to install anything on a tester's computer.

## What we can check without Windows

Use the existing [locked build prerequisites](local-candidate.md) and a clean,
trusted checkout. After building Angular and restoring the locked web host,
publish the same DLL and client without an OS-specific app host. On Linux
with an existing disposable development certificate, from the repository root:

```bash
export DOTNET_CLI_TELEMETRY_OPTOUT=1
out="$(mktemp -d)" &&
dotnet publish web/Host -c Release --no-restore --self-contained false \
  -p:UseAppHost=false -warnaserror -o "$out" &&
python3 web/tests/published.py "$out"
```

At `7543cfc` this passed on Linux. The runtime configuration requires
Microsoft.NETCore.App and Microsoft.AspNetCore.App 10. The dependency manifest
maps `win-x64` to `runtimes/win-x64/native/e_sqlite3.dll` and inspection found
an x86-64 PE DLL there. The suite checks notices, web assets, pairing, request
protections, WSS admission and restart. Neither Ubuntu CI job exercises Windows
native loading, ACLs, certificate trust or a Windows browser.

## Native acceptance before offering a preview

1. **Prepare and verify the folder.** Use a standard, non-admin Windows x64
   account with an approved x64 .NET 10 SDK, both shared frameworks and a clean
   Chromium profile. Check `dotnet --list-runtimes`. The SDK supplies certificate
   tooling. The browser needs no Node installation. Verify a trusted manifest
   before extraction, retain notices and keep the full folder including
   `wwwroot` and `runtimes`. Require a Windows-specific checklist in place of
   the bundled Linux instructions before any handoff.
2. **Fail before writing private state.** A future launcher must pre-provision
   a new local NTFS directory under the owner's Local Application Data,
   outside the application, sync folders and network shares. Verify the owner
   SID and effective user-only access, child file and directory inheritance,
   and absence of reparse points along the path. Reject shared or unverifiable
   ACLs, junctions, existing unrelated state and a second writer. Check with
   a different standard user that the directory, pairing file, database,
   journals, locks and backups are inaccessible. [Current storage](sqlite-store.md)
   relies on inheritance. The [host](../web/Host/Program.cs) creates missing
   directories and checks some links but cannot establish these ACL guarantees.
3. **Start intentionally offline.** Use a trusted x64 dotnet executable with
   a clean, allowlisted child environment, SDK telemetry disabled, no startup
   hooks, provider keys or optional AgentFletch settings. Do not dump the
   environment. Check the current user's localhost certificate with
   `dotnet dev-certs https --check --trust`. Stop on failure or a browser
   warning. Any change to trust needs separate consent. After the preceding
   gates, the intended PowerShell child invocation is
   `& $dotnet (Join-Path $app 'AgentFletch.Web.dll') $privateData 7246`
   with verified absolute paths. Running it from an ordinary inherited shell
   skips the launch safeguards. Confirm only 127.0.0.1 listens and the host
   makes no external requests. No firewall exception, tunnel or proxy.
4. **Pair and use.** Close other localhost services first because cookies span
   ports. Open https://localhost:7246 manually. Read `pairing.txt` privately,
   enter the code once in the page and verify deletion and replay denial.
   Check WSS requires the paired session and exact Origin. Verify HTTP
   mutations also reject a missing XSRF cookie or header.
   Use Outline on two synthetic lines and Echo in another thread. Verify
   streamed text, Markdown, independent history and sign-out invalidation.
   Check traffic during use. Keep provider modes, workspace access and
   executable schedules disabled. No keys, model downloads or inference.
5. **Stop and restore.** Stop with Ctrl+C and wait for process exit and lock
   release. Back up the whole stopped data directory privately, including
   `schedule-owner` and SQLite sidecars if present. Restore into a separate
   private directory, recheck ACLs and links, and start only the restored
   copy. Require fresh pairing, stale-session refusal, both histories intact
   and no replay. Remove only disposable test data after stopping. Report
   sanitized findings using the [worksheet](first-tester.md).

WSL would exercise Linux binaries. Use a private Linux filesystem, never a
Windows mount as a substitute for Unix ownership. Windows browser trust and
WSL loopback reachability need separate verification. Do not widen the listener
or disable TLS to make them work. A WSL pass would leave native Windows open.
