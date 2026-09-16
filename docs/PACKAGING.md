# TwitchAutoTitler — packaging and setup

## Self-contained package

Build the Windows x64 self-contained package from the repository root:

```powershell
dotnet publish src/TwitchAutoTitler.App/TwitchAutoTitler.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -o publish/win-x64
```

The output folder contains `TwitchAutoTitler.App.exe` plus the .NET 10 runtime —
no installed runtime is required on the target machine. The package is unsigned;
signing and public distribution are a distinct release gate (PLAN.md M4).

## First-run setup

1. Run `TwitchAutoTitler.App.exe`. A tray icon appears; the main window opens on
   first launch.
2. **Connections tab → Twitch**: create a Twitch application at
   <https://dev.twitch.tv/console> with a redirect URI of
   `http://localhost:port` and paste the **client ID** (public, not a secret)
   into the client ID field. Then use *Sign in with Twitch…* to complete the
   device-code flow. Tokens are stored with Windows DPAPI for the current user
   and never leave the machine.
3. **Connections tab → OBS**: in OBS Studio, enable *Tools → WebSocket Server
   Settings* (obs-websocket v5 is bundled with OBS 28+), set a password, and
   keep the default `ws://127.0.0.1:4455` endpoint. TwitchAutoTitler connects
   read-only each automation tick; it never changes OBS state.
4. **Rules tab**: map executable identities (for example `eldenring.exe`) to
   Twitch categories. Configuration lives under
   `%LocalAppData%\TwitchAutoTitler\rules.json`; every save keeps a
   `rules.json.bak` backup that the app restores automatically if the primary
   file is corrupted.

## Behavior notes

- The app writes a Twitch category only when: the Twitch session is connected,
  OBS is connected **and streaming**, a mapped process is running in the
  foreground with stable evidence, and no manual hold or pin is active.
- Closing the window keeps the tray running; use the tray menu to quit.
- One instance per user is enforced to avoid competing writers.

## Uninstall

Delete the `publish/win-x64` folder (or wherever the exe was copied) and
`%LocalAppData%\TwitchAutoTitler`. No registry entries, services, or scheduled
tasks are created.
