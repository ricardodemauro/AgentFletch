# Private local Docker Compose

Use a trusted, clean checkout, a private Linux x64 Docker Engine 28+ and recent Compose v2 with `--wait`. Run from the repository root in a private shell. You need port 7246 free and several GB of image and build space. Check `docker info` and `docker system df` first. The vfs driver makes full layer copies. Keep other people and untrusted containers off this engine and project network.

```sh
docker compose up --build --wait
```

This builds locally using digest-pinned official Node 24, .NET 10 SDK and ASP.NET images, the npm lock and locked NuGet restore. Building contacts the image and package registries. No checkout, Docker socket or home directory is mounted at runtime. The non-root .NET host serves Angular, HTTPS and WSS together. The bridge listener is for Docker port forwarding. Compose publishes **127.0.0.1:7246** only. Never use host networking, attach peers, add a public mapping or forward the port. A loopback publish cannot protect against an administrator of the host or engine.

## Trust and pair

The first start generates a private 90-day, self-signed localhost **leaf** in the identity volume. The health check pins that certificate. Browser trust is separate. Export only the public certificate to a new private directory outside the checkout.

```sh
private=$(mktemp -d) || exit 1
docker compose exec -T app cat /identity/localhost.crt > "$private/localhost.crt" || exit 1
openssl x509 -in "$private/localhost.crt" -noout -fingerprint -sha256 -dates
```

Trust only this server certificate in a dedicated browser profile. For Linux Chromium using a fresh isolated HOME and the NSS tools already installed, one option is

```sh
test -d "${private:?Keep the certificate shell open}" || exit 1
mkdir -m 700 -p "$private/.pki/nssdb" || exit 1
certutil -N --empty-password -d "sql:$private/.pki/nssdb"
certutil -A -d "sql:$private/.pki/nssdb" -n Fletch -t 'P,,' -i "$private/localhost.crt"
HOME="$private" chromium --user-data-dir="$private/browser" https://localhost:7246
```

Keep the same private profile for this installation. Check the fingerprint in the browser. Stop if trust fails. Never bypass a warning or install this as a system root. Use the exact address **https://localhost:7246**. In a private terminal, read the one-use code only when prompted.

```sh
docker compose exec -T app cat /state/data/pairing.txt
```

Enter it in the pairing screen. Choose **Outline**, insert the example notes and send. This is deterministic. The default starts without keys, model traffic, scheduling activation or remote telemetry. Stop with `docker compose stop`, restart with `docker compose up --wait` and pair again. The app keeps private conversations and receipts on the state volume. No credentials belong in Compose, build arguments, the image, source control or bug reports.

## Optional provider

On current main, no Compose override is required. Open **Settings** after pairing and choose Ollama Cloud or Google Gemini. Read the disclosure and approve one provider and model. Your key stays in the host process until replacement, removal, sign-out, expiry or restart. Only the model preference survives. **Prepare test chat…** prepares a real chat. **Send** shares chat content with the selected provider and may incur charges. No live provider is required for the smoke test.

Older provider-specific commands remain available. The preview.1 tag predates unified Settings. Do not put keys in Compose files or environment variables.

Container loopback is the container itself. Host Ollama and sibling daemons are unsupported. Do not substitute a host gateway, proxy or arbitrary URL. There is no OpenRouter configuration in this mode.

## Stopped backup and restore

Keep the same Compose project name and checkout location for normal restarts. `docker compose down` preserves both named volumes. Avoid `down -v` and volume pruning. Never share either volume. Docker volume data including the private TLS key is not encrypted by the app.

```sh
docker compose stop || exit 1
umask 077
backup=$(mktemp -d "$HOME/fletch-backup.XXXXXXXX") || exit 1
docker compose run --rm --no-deps -T --entrypoint tar app -C /state -cf - data > "$backup/state.tar" || exit 1
tar -tf "$backup/state.tar" data/agentfletch.db >/dev/null || exit 1
printf 'Backup at %s/state.tar\n' "$backup"
```

Protect the archive as private data. Restore only your trusted stopped backup to a **new, unused** project with the same version and the original stopped. Substitute a unique name throughout.

```sh
test -f "${backup:?Set backup to the verified directory}/state.tar" || exit 1
docker compose -p fletch-restore build || exit 1
docker compose -p fletch-restore run --rm --no-deps -T --entrypoint sh app -ec 'test ! -e /state/data && tar -C /state -xf -' < "$backup/state.tar" || exit 1
docker compose -p fletch-restore up --wait
```

Repeat trust and pairing with `docker compose -p fletch-restore` and a new private profile. Verify history before retiring the original. Startup replaces the pairing code. A backup cannot resolve an uncertain external effect. Never retry it based on a restored snapshot.

For an expired or compromised certificate, stop the original and follow the same stopped backup and fresh project procedure. Retire trust in the old certificate. Keep TLS identity separate from data backups. No image publication or public hosting is involved.
