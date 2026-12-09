# AGENTS.md

## Project Overview

SimpleChat is a cross-platform peer-to-peer chat application written in C# with AvaloniaUI. It targets Windows, macOS, and Linux.

It uses direct TCP connections. NATUtils (already provided in the project) handles router NAT port mapping (UPnP / NAT-PMP) so the app can accept inbound connections without manual port forwarding.

There is no central server. Users share their external IP:Port out-of-band and connect directly.

## Core Requirements

- On startup the app must open a listening port on the router via NATUtils and begin listening for inbound TCP connections.
- Incoming connection requests show a simple Accept / Deny prompt to the user. Once accepted, the peer is stored as known.
- Known peers are persisted locally. Subsequent connection attempts from known peers are accepted automatically (even after app restarts) without prompting again.
- Settings page shows the current external IP and mapped port in a read-only text field that can be copied to the clipboard.
- “New Connection” button opens a dialog where the user pastes another person’s `IP:Port` and initiates an outbound TCP connection.
- Once connected the chat view supports:
  - Text messages (JSON-packaged, no maximum length)
  - Long messages are collapsible in the UI
  - Markdown rendering with syntax highlighting for common languages (C, C#, etc.)
  - Images pasted from the clipboard
  - Sharing of single files (drag-drop or file picker)
  - On Windows: independent screen sharing and two-way voice calls. Remote mouse/keyboard control requires a separate grant from the person sharing.
- Message history is stored locally only in SQLite. Users can:
  - Delete individual messages (for themselves or for the peer)
  - Clear all history (fully removes the data)

## Tech Stack

- C# (.NET 8 or later)
- AvaloniaUI for all UI (MVVM recommended)
- TCP sockets (`System.Net.Sockets`)
- NATUtils library (already in repo) for port mapping and external IP discovery
- SQLite for message history and known peers
- Basic symmetric encryption for messages (no certificates or complex key exchange required)

## Architecture Guidelines

Keep clear separation:

1. **Networking layer**
   - Port mapping + external IP via NATUtils
   - TCP listener for inbound connections
   - Outbound connection attempts
   - Connection lifetime management
   - Basic encryption wrapper around the stream (e.g. AES with a simple shared key derived or exchanged once)

2. **Authentication / known-peers store**
   - First connection: show Accept / Deny dialog.
   - On Accept: persist peer identity (endpoint + any stable identifier) in SQLite.
   - Known peers reconnect silently.
   - Deny closes the connection and does not store the peer.

3. **Protocol**
   - Messages are JSON objects framed over TCP (length-prefixed recommended so partial reads are easy).
   - No maximum message size.
   - Message types at minimum: Text, Image, FileStart/FileChunk/FileEnd, Auth (Accept path), Ping/Pong.
   - All payloads encrypted with the basic symmetric scheme after the peer is accepted.
   - Support concurrent send/receive on the same connection.

4. **UI (Avalonia)**
   - SettingsView: external endpoint display + copy button.
   - NewConnectionDialog: IP:Port entry.
   - Incoming connection prompt: simple Accept / Deny.
   - ChatView: message list with collapsible long messages, Markdown + code syntax highlighting, text input, clipboard image paste, file share.
   - History actions: delete message (local or for peer), clear all history.
   - Use ViewModels; keep code-behind minimal.

5. **Persistence**
   - SQLite database in a user-scoped location (ApplicationData or equivalent).
   - Tables for known peers and messages.
   - “Clear all history” must actually delete the rows (or the database) so data is fully removed.
   - Deleting a message for the peer should send a control message so the remote side also removes it (if connected).

## Implementation Notes for Agents

- Prefer Avalonia’s built-in clipboard APIs for image paste detection.
- File transfers must be stream-based; do not load entire files into memory.
- Handle NAT mapping failures gracefully (show clear error, fall back to manual port instructions if needed).
- All network operations must be asynchronous and not block the UI thread.
- Persist known peers and messages in a user-scoped location so the data survives updates.
- Keep chat cross-platform. Isolate Windows screen, input, and audio APIs behind live media device interfaces so other platforms can be added later.
- Markdown rendering: use an Avalonia-compatible Markdown control or a lightweight renderer that supports common code languages (C, C#, etc.). Long messages should collapse by default with an expand control.
- Encryption: keep it basic (AES-256-CBC or similar with a key generated once per connection or derived simply). No certificates, no TLS handshake complexity.
- Ports: choose a high port in the dynamic/private range (49152–65535) or let the OS assign an available port, then map it with NATUtils. Prefer automatic selection that avoids common service ports.

## Non-Goals (unless explicitly requested later)

- Group chats or multi-party rooms
- Central discovery or signaling server
- Strong end-to-end encryption with certificates or complex key exchange
- Webcam video

## Build & Run

```bash
# Restore and build
dotnet restore
dotnet build

# Run
dotnet run --project SimpleChat
```

Update the project path above once the solution structure is finalized.

## Code Style

- Modern C# (nullable reference types enabled, file-scoped namespaces, records where appropriate)
- Async/await throughout networking
- Clear naming: `PeerConnection`, `KnownPeerStore`, `ChatMessage`, `PortMapper`, `MessageHistory`
- Unit tests for JSON framing, encryption round-trip, and SQLite persistence

When implementing features, stay faithful to the requirements above. If a design choice is not covered, prefer the simplest solution that still satisfies the listed behavior.
