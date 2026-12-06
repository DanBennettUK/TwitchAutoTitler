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

1. Run `TwitchAutoTitler.App.exe`. The tray icon and Settings window open. Before
   Twitch setup, the app evaluates a local process/OBS preview; Twitch requests
   and category writes are disabled.
2. **Connections tab → Twitch**: create a public Twitch application at
   <https://dev.twitch.tv/console> and paste its **Client ID** (public, not a
   secret) into the Client ID field. Device-code sign-in does not require a
   client secret or a local redirect listener. Tokens are stored with Windows
   DPAPI for the current user and are sent only to Twitch HTTPS endpoints when
   the app calls Twitch; they are never logged or exported.
3. **Connections tab → OBS**: in OBS Studio, enable *Tools → WebSocket Server
   Settings* (obs-websocket v5 is bundled with OBS 28+), keep the default
   `ws://127.0.0.1:4455` endpoint, and enter the OBS password if authentication
   is enabled. The password is stored with Windows current-user DPAPI. TwitchAutoTitler
   connects read-only each automation tick; it never changes OBS state.
4. **Games & rules tab**: enter an executable identity (for example
   `eldenring.exe`), search Twitch categories after sign-in, select a result,
   and save the mapping. Advanced scene and blacklist rules remain available
   through `Open rules.json`. Configuration lives under
   `%LocalAppData%\TwitchAutoTitler\rules.json`; every save keeps a
   `rules.json.bak` backup. Only a validated primary replaces a known-good
   backup; first-run defaults also create a validated backup. Recovery keeps
   automation disabled.
5. **Arm writes deliberately**: new and recovered rules start in preview mode.
   Use the tray menu or Status tab to enable automation only after the mappings,
   Twitch account and OBS state are ready. Pause remains available immediately.
   Pin and Release are session-only controls; pins are cleared when the app exits.

## Behavior notes

- The app writes a Twitch category only when automation is explicitly enabled,
  the Twitch session is connected and authorized, OBS is connected **and
  streaming**, the linked channel is live, a mapped process is running with
  stable evidence, and no pause, manual hold or stale-state gate is active.
- The app updates only the Twitch game/category field. It does not change the
  stream title.
- Closing the window keeps the tray running; use the tray menu to quit.
- One instance per user is enforced to avoid competing writers.

## Uninstall

Delete the `publish/win-x64` folder (or wherever the exe was copied) and
`%LocalAppData%\TwitchAutoTitler`. No registry entries, services, or scheduled
tasks are created.
