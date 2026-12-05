# EncryptItVC

Self-hosted encrypted voice and text chat. One shared Avalonia UI runs on **Linux, Windows and Android**; the server runs on Linux (and anywhere .NET 10 runs).

## Features
- Voice chat (Opus, 48 kHz) with voice activation, push-to-talk, input gain, per-user volume, mute / deafen
- Text chat in channels, with `/help` chat commands
- Public, private and password-protected channels; create and delete channels
- Accounts (register / login), admin and per-user permissions, speaking/mute/deafen indicators
- Auto-reconnect with channel rejoin
- Server config in YAML, SQLite persistence

## Security model
- Control channel: TCP over **TLS**. The server creates a self-signed certificate on first start (`data/server.pfx`) or uses `security.tls_cert_path`. Clients pin the certificate fingerprint on first use (like SSH) and warn if it changes; CA-issued certificates are accepted automatically.
- Voice: UDP, **AES-256-GCM per packet**, with per-direction keys derived (HKDF-SHA256) from a per-session key delivered over TLS. Replay protection via strictly increasing counters. The server decrypts and re-encrypts per recipient, so it is not end-to-end encrypted.
- Passwords (accounts and channels) are stored as PBKDF2-SHA256 hashes. Login attempts are throttled per IP.

> **Change the default admin password** in `config.yml` before exposing a server.

## Running the server
Requires the .NET 10 runtime/SDK, or use Docker.
```bash
./start_server.sh                 # from source
docker compose up -d --build      # Docker; data persists in ./data
```
Open **7777/tcp** and **7778/udp** (both configurable in `config.yml`). On start the server prints the certificate fingerprint; compare it with what the client shows on first connect.

## Clients
| Platform | Build |
|---|---|
| Linux | `dotnet publish src/EncryptItVC.Desktop -c Release -r linux-x64 --self-contained` (needs `libasound2`) |
| Windows | `dotnet publish src/EncryptItVC.Desktop -c Release -r win-x64 --self-contained` |
| Android 7.0+ | `dotnet workload install android`, then `dotnet build src/EncryptItVC.Android -c Release -f net10.0-android` → `*-Signed.apk` |

## Development
```bash
dotnet test tests/EncryptItVC.Tests      # protocol, crypto and full client/server integration tests
dotnet run --project tests/EncryptItVC.UiHarness <outdir>   # headless UI run that saves screenshots
```
Layout: `Core` (protocol, client, voice engine), `Server`, `Audio` (ALSA / Windows backends), `App` (shared UI), `Desktop`, `Android`. See [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Status
Verified: automated tests (Linux), headless UI, Linux desktop and server start-up, Android on an emulator (login, TLS pinning, permissions, foreground service, chat, voice transmit → relay). Not verified on real hardware: Windows runtime and real-device Android audio quality. Protocol v2 is **not compatible** with the pre-2026 clients.

License: see [LICENSE](LICENSE).
