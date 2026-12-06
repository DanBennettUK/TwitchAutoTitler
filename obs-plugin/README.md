# TwitchAutoTitler for OBS

TwitchAutoTitler updates your Twitch category to match the game you play or a rule for the OBS scene on stream. It never changes your stream title.

The plugin runs inside OBS. It doesn't need a companion app, a server, or a separate .NET install.

## Install and set up

1. Close OBS and the TwitchAutoTitler companion app, if you use it.
2. Extract `TwitchAutoTitler-OBS-0.2.0-windows-x64.zip`, or build from source first with `./scripts/build.ps1`.
3. Run `./install.ps1` in PowerShell. It installs to `%ProgramData%/obs-studio/plugins/twitchautotitler`. If Windows blocks the install, reopen PowerShell as an administrator and run it again.
4. Open OBS, then choose **Docks > TwitchAutoTitler**.
5. In **Settings**, select **Sign in with Twitch**. Open Twitch and enter the code shown in OBS. The plugin uses its publisher's Twitch app; you don't need to create an app or enter a Client ID.
6. Open **Games**. Steam games appear automatically when opened if Twitch has a matching category (including common *Enhanced*, *Remastered*, or *Edition* suffixes). For games from other launchers or custom category overrides, select **Add…** or **Edit…**. Untick **Use** to ignore a game. Check the preview on the **Status** tab.
7. When you're ready, turn on **Enable automatic category changes**.

Automatic changes need the checkbox on, OBS streaming, your Twitch channel live, a valid sign-in and a matching game or scene rule. Until all of these are ready, the plugin shows a preview and makes no changes. Each OBS launch starts in preview mode.

## How category selection works

- A game must remain eligible for 15 seconds by default. This wait starts when automation can run. After a change, the plugin waits 60 seconds before making another automatic change. You can adjust both times in **Settings**.
- Automatic discovery detects games installed through Steam when the foreground executable is inside a Steam game's install folder and the title (or its base title without edition suffixes) matches a Twitch category. Games from other launchers (Rockstar, Xbox, Battle.net, Epic, standalone `.exe`) can be added manually on the **Games** tab, and any discovered game's Twitch category or priority can be edited with **Edit…**.
- Steam can be closed. The plugin reads local install manifests; it doesn't connect to Steam or read your Steam account.
- It remembers detected games in **Games**; untick **Use** to keep one out of automatic changes.
- When several detected games are running, the plugin checks OBS capture settings, which game is in the foreground and the previous category. If they remain equally likely, automation waits for a clearer selection.
- OBS capture settings can help choose between detected games, but they don't prove that the game is visible. Display capture and automatic game capture may not identify one.
- Scene rules follow the scene in OBS's live output, not the Studio Mode preview. A scene can pause automation or choose a category.
- Closing a game leaves the current category alone until another game qualifies. Switching to an app with no Twitch game match doesn't change it.
- If you change the category on Twitch, automation pauses until you select **Resume**. A pinned category lasts until OBS closes.
- Pausing, disabling automation, editing rules, changing OBS scenes or profiles, and closing OBS cancel pending changes.
- The plugin checks Twitch before and after a category change. If Twitch can't confirm the result or someone changes the category during the update, automation pauses for you to review it.

The **Activity** tab shows the latest 100 messages from the current OBS session. Rule files can be imported or exported; they never contain Twitch sign-in details. Importing rules turns automation off. You can import a companion app `rules.json` file, but credentials aren't transferred.

## Settings and compatibility

OBS stores rules and encrypted Twitch sign-in details in `%APPDATA%/obs-studio/plugin_config/twitchautotitler`. Removing the plugin doesn't remove these settings. The Twitch Client ID is included with the plugin; no client secret is used.

The companion app and plugin can't run at the same time. Close the companion app before opening OBS with the plugin. Only one copy of the plugin can run at a time for your Windows account.

This package is unsigned. OBS 32.2.1 on Windows x64 is the tested version. Other versions, operating systems, and architectures haven't been verified.

## Build

Build on Windows x64 with OBS, PowerShell 7, and .NET SDK 10.0.401 or a later approved patch version. The .NET SDK is only needed to build the plugin.

```powershell
./scripts/bootstrap.ps1
./scripts/build.ps1 -DotNet 'C:/path/to/dotnet.exe' -ObsDirectory 'C:/Program Files/obs-studio'
```

The publisher supplies the public Twitch Client ID with `-TwitchClientId` or `TWITCH_AUTO_TITLER_CLIENT_ID`. Never supply a client secret. Without a Client ID, local game preview still works, but Twitch sign-in is unavailable.

`bootstrap.ps1` downloads the Microsoft build tools, Windows SDK, OBS headers and Qt dependencies, CMake, and Ninja into `.deps`. It doesn't install tools system-wide. Downloaded packages are checked against their published hashes and remain subject to their respective licences.

The build runs the regression suite, compiles the engine and OBS dock, checks them in an offline harness, and creates a ZIP in `dist`. OBS supplies the Qt libraries; they aren't included in the ZIP.

To check startup in a separate copy of OBS:

```powershell
./scripts/obs-smoke.ps1 -ObsDirectory 'C:/Program Files/obs-studio'
```

This creates fresh portable settings under `build/obs-smoke`, loads the plugin with a test driver, captures its tabs, then closes the test OBS. It doesn't change your OBS profile, start a stream, or connect to Twitch.

## Source layout

- `native/`: OBS dock and native engine loader.
- `../src/TwitchAutoTitler.Core/`: shared category selection, Twitch connection and update logic.
- `../src/TwitchAutoTitler.Infrastructure/`: shared Windows process detection and encrypted storage.
- `src/TwitchAutoTitler.Bridge/`: communication between the OBS dock and engine.
- `tests/`: engine and plugin checks.
- `install.ps1`: installs the plugin from an extracted release zip or the latest local `dist/` build.
- `scripts/`: setup, build, package, and OBS smoke-check scripts.

See [ACCEPTANCE.md](ACCEPTANCE.md) for completed checks and work that still needs live-stream testing.
