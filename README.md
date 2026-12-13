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
- Windows-to-Windows screen sharing, optional remote mouse and keyboard control, and independent two-way voice calls
- Local SQLite history with delete (for me / for peer) and clear history
- Basic AES-256-CBC encryption of chat payloads after the auth handshake

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (project targets `net10.0`)
- Windows, macOS, or Linux with Avalonia desktop support
- For remote peers: a router that supports UPnP or NAT-PMP, **or** manual port forwarding

## Build & run

Check out [SimpleUpdate](https://github.com/zezba9000/SimpleUpdate) beside this repository, so `../SimpleUpdate/SimpleUpdate/SimpleUpdate.csproj` exists. The app references the updater core and links its Avalonia update button. From the SimpleChat repository root:

```bash
dotnet restore
dotnet build
dotnet run --project SimpleChat
```

Run tests:

```bash
dotnet test
```

## Publish

From the repository root, use the .NET SDK to build a self-contained Release folder with a trimmed .NET runtime and no debug symbol files:

- **Windows:** `.\publish.bat` builds `win-x64`, `win-x86`, and `win-arm64`. Pass one runtime ID, e.g. `.\publish.bat win-arm64`, to build just that target.
- **Linux:** `sh publish.sh linux` builds `linux-x64` and `linux-arm64`.
- **macOS:** `sh publish.sh macos` builds `osx-x64` (Intel) and `osx-arm64` (Apple Silicon).

On Linux or macOS, `sh publish.sh` defaults to both architectures for the current OS. Pass a single target such as `sh publish.sh osx-arm64`, or use `sh publish.sh all` for all four Unix targets. To cross-publish for Windows on ARM, run `sh publish.sh win-arm64`.

Distribute the **entire** `artifacts/publish/<target>/` folder. The recipient does not need .NET installed. Launch `SimpleChat.exe` on Windows or `./SimpleChat` from the folder on Linux/macOS (`chmod +x SimpleChat` if the transfer dropped its executable permission). The macOS output is a command-line-launchable desktop app, not a signed `.app` bundle.

To publish an updatable GitHub release, install Python 3 and sign in to the GitHub CLI (`gh`). From the repository root run `.\publish_to_github.bat 1.2.3` on Windows or `sh ./publish_to_github.sh 1.2.3` on macOS/Linux. For local archives without a GitHub login or upload, append `--package-only`, for example `sh ./publish_to_github.sh 1.2.3 --package-only`. Both forms set the version metadata in your checkout.

## Updating SimpleChat

Extract the release archive for your OS and architecture into its own writable folder and keep the files together. A source build or raw publish folder can check for updates, but installing requires the `simpleupdate.files.json` manifest from a release package. SimpleChat quietly checks its GitHub releases on startup. If a newer build is available, **Check for updates** in the sidebar changes to **Update available…**. Click the button at any time for a result, including when you’re offline.

Nothing is installed unless you choose **Install and restart**. Finish file transfers and calls, stop screen shares, and save unsent drafts first: restarting closes active chats and sessions. Choose **Not now** to keep chatting. After you confirm, the updater downloads the release and relaunches SimpleChat; leave it running during the handoff.

## Quick start

1. Start the same SimpleChat release on both machines. Compare the version in each window title (including the patch number); the OS and CPU architecture do not need to match.
2. On the receiving machine, open **Settings** and copy the connection address. Use **Show local IP:Port** if both machines are on the same LAN.
3. Share that address with the other person.
4. On the other machine, click **New connection**, paste the `IP:Port`, and connect. Only one person needs to initiate the connection.
5. The receiving side gets an Accept / Deny prompt (first time only).
6. Once accepted, the conversation shows **Online** in the sidebar. After you quit and reopen the app, it tries to reconnect to saved peers without another invitation.

If NAT mapping fails, the app still listens on a local port. Forward that port on your router (or use LAN IPs) and share the reachable address instead.

Either person can reopen the app first. SimpleChat reuses its listening port when available and retries saved addresses without waiting for router mapping. On the same LAN, two updated apps can also rediscover a known peer whose IP or listening port has changed.

If the status reports a **version mismatch**, install the same release on both machines. An older client that does not report its version is also blocked. You don't need to delete the chat: known peers retry automatically, and queued messages and shared deletions stay pending until a compatible connection succeeds.

If a LAN chat stays offline, check that the firewall allows SimpleChat's inbound TCP connection. LAN rediscovery uses IPv4 multicast (UDP port `49783`); some guest networks block multicast or isolate devices. If the saved address is stale and multicast is unavailable, use **New Connection** with the current **Show local IP:Port** address. This reconnects the existing chat when the machines can reach each other.

## Using the app

| Action | How |
|--------|-----|
| Share your address | **Settings** → copy the endpoint field |
| Change your display name | In **Settings → Display name**, enter a name of up to 128 characters and choose **Save name**. Clear the field and save to use your computer’s name again. |
| Connect to someone | **New Connection** → paste `IP:Port` |
| Send text | Press **Enter/Return** or click **Send**. Use **Shift+Enter** for a new line. |
| Copy a formatted message | Right-click a text bubble and choose **Copy with formatting**. This copies the whole message, even when collapsed. Rich-text editors can paste the formatting; plain-text editors get the original Markdown. |
| Copy a selection | Drag across message text or a file name, then press **Ctrl+C** (**Cmd+C** on macOS). For long messages, choose **Show more** to select text beyond the preview. |
| Paste an image | Copy an image, then choose **Paste image** in the composer |
| Keep a file in chat | **Attach file**, or drag a file onto the conversation. Either person can save it from history later. |
| Send a file once | Choose **Send File** beside **Attach file**. The online recipient sees the sender, filename, and size, then can deny the offer or accept and choose a save location. Both apps must support this option. |
| Save an attachment | On a sent or received image or file, choose **Save as…** and select a destination. This works offline. |
| Enlarge an image | Click the image to open it in a separate window. Resize or maximize the window to see more detail. |
| Delete a message | Click **×**, then **Delete for me** or **Delete for everyone**. A shared deletion takes effect locally immediately and reaches an offline peer when you reconnect. |
| Clear a chat | **Clear history** opens a confirmation. **Clear for me** affects only this device. **Clear for everyone** also removes the peer’s copies of the messages this device remembers, on reconnect if necessary. **Cancel** changes nothing. |
| Delete a chat | Select the conversation, choose **Delete chat**, and confirm. This removes it from your sidebar, deletes its local history and queued sends, and forgets the peer so you no longer reconnect automatically. The peer keeps their chat. |

Both sides of the conversation align on the left. Your bubbles are blue and labeled **You**; your peer’s are amber and show their name.

Peers see your current display name each time you connect or reconnect. Renaming does not start a new conversation or change your peer ID. Long names appear with an ellipsis in the conversation list; hover over a row to see the full name.

New incoming chat messages and attachments play a short chime. An incoming **Send File** request has a different sound. On Linux, sound uses `pw-play`, `paplay`, or `aplay`; if none is available, chat and file prompts still work silently.

You can send to a known peer while the chat is offline. Submitted messages show **Queued** and send in order when the peer reconnects, even if you quit in the meantime. An attachment is copied into the outbox when you send it, so moving the original does not interrupt delivery. To cancel an item before delivery starts, delete it locally or clear the chat. Text left in the composer is a draft and is not sent automatically.

**Send File** is different: no file contents are sent before acceptance and destination selection. Neither chat stores the file or a message about it; only the original and the recipient’s chosen copy remain after a successful transfer. A disconnect stops the transfer without queuing a retry. To try again, make a new offer.

### Screen sharing, control and voice (Windows)

Connect two Windows peers running a version with live media support. Open **Live…** in the conversation:

- **Share my screen** offers a live view of your primary monitor. The other person can accept or decline. Sharing starts view-only and does not turn on either microphone.
- For keyboard and mouse control, the viewer chooses **Request control**. The person sharing must grant this separately and can revoke it while continuing to share. Once allowed, click inside the image to control it; **Esc** releases control. Input is limited to the normal Windows desktop; secure prompts and elevated apps are not supported.
- **Start voice call** invites the other person to a two-way call using the microphone and speakers selected in **Settings**. The initial choice follows the Windows *communications* defaults, which can differ from the devices playing music or videos. Voice works without a screen share. If you use both, you can hang up or stop sharing without ending the other session.

The activity bar stays visible when you switch chats or open Settings. Use it to stop sharing, revoke control, return to the viewer, or end a call.

Live sessions use the existing peer connection; no extra port, relay, or account is required. Audio, screen frames, and input are not saved to chat history or the offline outbox. Disconnecting ends the sessions and discards control permission. Chat and file transfers remain available on Linux and macOS when the peers' app versions match.

**If a call is silent:** Open **Settings** on each PC. Choose the microphone you speak into and the headphones or speakers you listen through. Run the microphone test and speak: the level should move. Then run the speaker test and listen for the tone. These checks are local and do not require a peer.

- If Alice cannot hear Bob, check **Bob’s microphone** and **Alice’s speakers** first. A moving meter on Alice’s PC does not test Bob’s microphone.
- If the microphone test stays silent, check the device’s mute switch, input volume, and Windows **Settings → Privacy & security → Microphone → Let desktop apps access your microphone**. If the tone is silent, check the selected output and the Windows volume mixer.
- After plugging in a headset, refresh the device list. Choices are saved on this PC and take effect on the **next call**; end and restart an existing call. An explicitly selected device is not silently replaced with another microphone or speaker if it disappears.

## Data & privacy

Local data lives under the user application data folder:

- **Windows:** `%AppData%\SimpleChat\`
- **macOS / Linux:** `~/.config/SimpleChat/` (or the platform equivalent of `ApplicationData`)

Contents typically include:

- `simplechat.db` — known peers, message history, local peer identity
- `files/` — received file transfers
- `outbox/` — snapshots of outgoing files, kept with their chat messages so the sender can save the exact bytes later. For files sent by older versions, saving uses the original file if it is still available.

Clearing history removes the selected conversation’s local messages and managed attachments and cancels its unsent messages. A clear for everyone uses the known message IDs, so it can also remove previously hidden shared messages without erasing new messages or undelivered messages the peer composed separately. Neither choice erases originals, one-time transfers already saved, or separate downloads. The app keeps IDs, not payloads, to remember private deletions and synchronize shared deletions. There is no cloud sync.

Deleting a chat also disconnects the peer and removes the saved connection address. Original files and separately saved downloads are kept. You can start a new conversation with the same person through **New connection**; message receipts prevent their old messages from reappearing.

On reconnect, two updated peers retry pending messages and shared deletions, then compare IDs for previously confirmed deletions and messages sent with history sync enabled. Only missing content is transferred. A private deletion is not treated as missing content. Earlier versions didn’t record whether a past deletion was shared, so the app does not guess or replay old history on upgrade.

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

1. The caller sends plaintext `AuthHello` with its app version, stable peer ID, display name, and session key.
2. The receiver checks the exact `appVersion` before prompting or auto-accepting a known peer. A missing or different version receives an encrypted `AuthDeny` with `versionMismatch` and the receiver's version.
3. The caller independently checks `appVersion` in the encrypted `AuthAccept` before registering the connection or sending chat traffic. Subsequent frames use AES-256-CBC with an IV per frame.

Two updated peers confirm messages and shared deletions after committing them locally. Duplicate deliveries and deletions are safe to retry. History inventory, message receipts, and delete receipts are negotiated during the handshake. For peers without delete receipts, the app sends the compatible delete command once per connection and retains it until it can be confirmed.

Live media v1 is negotiated during the handshake. Each call or share gets a new session ID; each control grant is scoped to the current share. Voice packets are 20 ms of mono 16 kHz PCM. The screen stream uses JPEG frames up to 1280 × 720, intended for desktop assistance rather than full-motion video. Large chat transfers can add latency because they use the same TCP connection.

## Non-goals

- Group / multi-party chats
- Central discovery or signaling server
- Certificate-based or TLS-grade E2E encryption
- Webcam video calls

## License

Add a license file if/when you publish the project.
