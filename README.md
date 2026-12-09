# SimpleChat

Cross-platform peer-to-peer chat built with C# and Avalonia UI. There is no central server — peers connect directly over TCP and share their public `IP:Port` out of band.

NAT port mapping (UPnP / NAT-PMP) is handled via the bundled `NATUtils` / Open.NAT helpers so inbound connections can work without manual router setup when the network allows it.

## Features

- Listen for inbound TCP connections on startup
- Shareable external endpoint shown in **Settings** (copy to clipboard)
- **New Connection** dialog (`IP:Port`) for outbound connects
- Accept / Deny prompt for unknown peers; known peers reconnect automatically
- Chat: text (Markdown + syntax highlighting), collapsible long messages, clipboard image paste, file share (picker or drag-and-drop)
- Local SQLite history with delete (for me / for peer) and clear history
- Basic AES-256-CBC encryption of chat payloads after the auth handshake

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (project targets `net10.0`)
- Windows, macOS, or Linux with Avalonia desktop support
- For remote peers: a router that supports UPnP or NAT-PMP, **or** manual port forwarding

## Build & run

```bash
dotnet restore
dotnet build
dotnet run --project SimpleChat
```

Run tests:

```bash
dotnet test
```

## Quick start

1. Start SimpleChat on both machines.
2. On each side, open **Settings** and copy the shareable `IP:Port` endpoint.
3. Exchange endpoints (message, email, etc.).
4. Click **New Connection**, paste the other person’s `IP:Port`, and connect.
5. The receiving side gets an Accept / Deny prompt (first time only).
6. Once accepted, chat normally. That peer is remembered for future reconnects.

If NAT mapping fails, the app still listens on a local port. Forward that port on your router (or use LAN IPs) and share the reachable address instead.

## Using the app

| Action | How |
|--------|-----|
| Share your address | **Settings** → copy the endpoint field |
| Connect to someone | **New Connection** → paste `IP:Port` |
| Send text | Type in the composer (Markdown supported) → **Send** |
| Paste an image | Copy an image, then **Image** in the chat toolbar |
| Share a file | **File**, or drag a file onto the chat view |
| Delete a message | **Delete for me** or **Delete for peer** on a bubble |
| Clear a chat | **Clear history** in the chat header |

## Data & privacy

Local data lives under the user application data folder:

- **Windows:** `%AppData%\SimpleChat\`
- **macOS / Linux:** `~/.config/SimpleChat/` (or the platform equivalent of `ApplicationData`)

Contents typically include:

- `simplechat.db` — known peers, message history, local peer identity
- `files/` — received file transfers

Clearing history deletes message rows from SQLite. There is no cloud sync.

Encryption is intentionally simple (per-connection AES key exchanged during auth). It is not a substitute for strong end-to-end crypto with certificates or authenticated key exchange.

## Project layout

```
SimpleChat/                 Avalonia app
  Models/                   Chat + protocol DTOs
  Networking/               Framing, AES, PeerConnection, NAT wrapper, ConnectionManager
  Persistence/              SQLite stores
  Services/                 ChatAppService orchestration
  ViewModels/ / Views/      MVVM UI
  NAT/                      NATUtils + Open.NAT
SimpleChat.Tests/           Unit tests (framing, crypto, SQLite)
AGENTS.md                   Implementation guidance for agents/contributors
```

## Protocol (summary)

Messages are length-prefixed JSON frames over TCP (4-byte big-endian length + payload).

1. Outbound peer sends plaintext `AuthHello` (stable peer id, display name, session key).
2. Inbound peer Accept / Deny (or auto-accept if known).
3. After accept, further frames are AES-256-CBC encrypted (IV prepended per frame).

Supported types include text, image, chunked file transfer, delete, and ping/pong.

## Non-goals

- Group / multi-party chats
- Central discovery or signaling server
- Certificate-based or TLS-grade E2E encryption
- Voice / video

## License

Add a license file if/when you publish the project.
