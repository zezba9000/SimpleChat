# SimpleChat

Cross-platform peer-to-peer chat built with C# and Avalonia UI. There is no central server — peers connect directly over TCP and share their public `IP:Port` out of band.

NAT port mapping (UPnP / NAT-PMP) is handled via the bundled `NATUtils` / Open.NAT helpers so inbound connections can work without manual router setup when the network allows it.

## Features

- Listen for inbound TCP connections on startup
- Shareable external endpoint shown in **Settings** (copy to clipboard)
- **New Connection** dialog (`IP:Port`) for outbound connects
- Accept / Deny prompt for unknown peers; known peers reconnect automatically
- Offline outbox for text, images, and files; queued items survive restarting the app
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
2. On the receiving machine, open **Settings** and copy the connection address. Use **Show local IP:Port** if both machines are on the same LAN.
3. Share that address with the other person.
4. On the other machine, click **New connection**, paste the `IP:Port`, and connect. Only one person needs to initiate the connection.
5. The receiving side gets an Accept / Deny prompt (first time only).
6. Once accepted, the conversation shows **Online** in the sidebar. After you quit and reopen the app, it tries to reconnect to saved peers without another invitation.

If NAT mapping fails, the app still listens on a local port. Forward that port on your router (or use LAN IPs) and share the reachable address instead.

Either person can reopen the app first. SimpleChat reuses its listening port when available and retries saved addresses without waiting for router mapping. On the same LAN, two updated apps can also rediscover a known peer whose IP or listening port has changed.

If a LAN chat stays offline, check that the firewall allows SimpleChat's inbound TCP connection. LAN rediscovery uses IPv4 multicast (UDP port `49783`); some guest networks block multicast or isolate devices. If the saved address is stale and multicast is unavailable, use **New Connection** with the current **Show local IP:Port** address. This reconnects the existing chat when the machines can reach each other.

## Using the app

| Action | How |
|--------|-----|
| Share your address | **Settings** → copy the endpoint field |
| Connect to someone | **New Connection** → paste `IP:Port` |
| Send text | Press **Enter/Return** or click **Send**. Use **Shift+Enter** for a new line. |
| Paste an image | Copy an image, then choose **Paste image** in the composer |
| Share a file | **Attach file**, or drag a file onto the conversation |
| Delete a message | Click **×** on the message, then **Delete for me** or **Delete for everyone**. The latter requires a connected peer. **Cancel** keeps both copies. |
| Clear a chat | **Clear history** in the chat header |

You can send to a known peer while the chat is offline. Submitted messages show **Queued** and send in order when the peer reconnects, even if you quit in the meantime. An attachment is copied into the outbox when you send it, so moving the original does not interrupt delivery. To cancel an item before delivery starts, delete it locally or clear the chat. Text left in the composer is a draft and is not sent automatically.

## Data & privacy

Local data lives under the user application data folder:

- **Windows:** `%AppData%\SimpleChat\`
- **macOS / Linux:** `~/.config/SimpleChat/` (or the platform equivalent of `ApplicationData`)

Contents typically include:

- `simplechat.db` — known peers, message history, local peer identity
- `files/` — received file transfers
- `outbox/` — temporary snapshots of queued outbound files, removed after delivery or cancellation

Clearing history deletes message rows from SQLite and cancels queued items. The app keeps the IDs of received messages (without their contents) so a late retry does not restore a deleted message. There is no cloud sync.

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

Supported types include text, image, chunked file transfer, delete, delivery receipt, and ping/pong. Two updated peers confirm delivery after the receiver stores the message; if confirmation is lost, retrying the same message ID does not make a second copy. Older peers do not send receipts, so delivery to them is marked complete after the socket write.

## Non-goals

- Group / multi-party chats
- Central discovery or signaling server
- Certificate-based or TLS-grade E2E encryption
- Voice / video

## License

Add a license file if/when you publish the project.
