# AgentFletch · Private Linux demo

**Bring your own LLM. Keep your own data.**

Start here to see how conversations work without an account, model or API key. Outline and Echo are local examples. Outline numbers your notes and Echo repeats a message. This demo does not use a language model.

## Before you start

Use the complete private publish folder on a trusted Linux x86-64 desktop with Bash, standard GNU utilities, a Chromium browser and the official [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) including ASP.NET Core. No Node, repository checkout or source build is required to run this folder. There is no public download. The launcher does not install software or modify certificate trust.

Use your normal account, a private home on a local disk with file locking, and a dedicated browser profile on the same computer. Localhost cookies can be shared across ports. Stop untrusted local services first. Never expose this port to the network or use a shared or synced home.

**One-time HTTPS setup.** If you already trust your own working ASP.NET Core development certificate, skip this step. Otherwise review Microsoft's [development certificate instructions](https://learn.microsoft.com/dotnet/core/tools/dotnet-dev-certs) and, if you agree, run the following as the same user. Trust changes affect your user account beyond this demo.

```bash
DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet dev-certs https --trust
```

Some Linux browsers need a separate trust step. Check that you trust only your own localhost certificate. Never bypass a browser certificate warning or share a private key.

## Start and try it

In a terminal in the publish folder run

```bash
./start-demo
```

1. Keep the terminal running. If it reports an error or exits, resolve that before pairing. Open [https://localhost:7246](https://localhost:7246).
2. Open `~/.agentfletch-demo/pairing.txt` locally in a private text viewer. The folder is hidden. Enter the one-use code in **Pairing code** and choose **Open workspace**. Keep the code out of URLs, screenshots and support reports. Pairing removes the file.
3. Choose **Outline** in the agent selector. Click **Insert example notes**, edit a line, then click **Send**. Look for a numbered list in the same order. Inserting the example alone sends nothing.
4. Reload to check the saved conversation. On a small screen use **Conversations** to find saved chats. Choose **New chat** to try Echo.

AgentFletch collects no analytics, uploads no crash reports and sends no demo prompts to a provider. No cloud keys, optional workspace permissions, diagnostic switches or schedule execution settings are inherited by this launch. Schedules are for planning only. Cloud options may appear unavailable. In a separately configured provider session, the selected provider receives model inputs, which can include instructions, conversation history and tool results. That provider's retention and billing policies apply. Do not enter secrets.

## Stop, restore or start fresh

* **Sign out** ends browser access and rotates the code. Stop the process with Ctrl+C in its terminal. To resume, run `./start-demo` again, pair with the **new** code and open the saved chat. After any interruption check history and pending messages before resending.
* **Back up** only after the process exits. Copy the entire `~/.agentfletch-demo` folder, including hidden files, into a new private location with permissions preserved. The SQLite database and copies are plaintext. Use encrypted local storage if necessary.
* **Restore** with the app stopped. Move the current folder aside first. Restore the whole trusted backup at the original path with the same owner and directory mode 0700. Never merge live databases, remove lock files or substitute links.
* **Clear demo state** with the app stopped. Move that folder to a new private name and relaunch for an empty workspace. Delete the old copy and any backups only when you are sure you no longer need them. Clearing browser cookies alone does not erase conversations.

## If startup fails

* **Missing SDK or certificate** — check `dotnet --list-sdks` for 10.x and `dotnet dev-certs https --check`. Restart the browser after establishing trust.
* **Permission denied** — if the script lost its executable bit, use `bash ./start-demo`. Keep all published files and notices together.
* **Unrecognized or insecure folder** — stop, check ownership and back up existing data. Move the folder aside to start fresh. Do not create a marker manually or reuse another application's storage.
* **Busy port or locked data** — check the first terminal. Stop the earlier instance or free port 7246 before launching again. Never pair with another service.
* **Lost code or cookies** — restart the demo, then use the newly generated code.

Windows has no supported launcher in this preview. The Linux checks rely on Unix ownership and permissions. A Windows launcher needs separate testing of private ACLs, SQLite locks, browser certificate trust, restart and backup.
