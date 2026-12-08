# Installing Suit AI

This sets up a PC for Suit AI: the host's PC, or a PC that joins a host's game. In the Suit AI panel (F6) the joining player picks:

- **MY PC**: their own Claude Code on this PC, on their own Claude account and usage, with their own notes.
  Its game tools reach the host's game through Suit AI. No extra port and no permission from the host.
- **HOST PC**: the host's Claude, on the host's account. The host must turn on host mode for this player.
  This PC does not need Claude Code for HOST PC.

The host and every joining player need the same Suit AI version and the same StationMCP version.
Subscribed on the Steam Workshop (step 5), Suit AI updates through Steam.

Close Stationeers before each step.

## 1. Steam account

The joining PC must be signed in to a different Steam account that owns Stationeers.
The host refuses its own Steam ID, and one account cannot be in the same game twice.
Both PCs must be on the same game version and the same Steam beta branch.

## 2. BepInEx 5

1. Download `BepInEx_win_x64_5.4.23.5.zip` (or a newer 5.4.23.x) from
   https://github.com/BepInEx/BepInEx/releases
   Use BepInEx 5, Windows x64. Not BepInEx 6.
2. In Steam, right-click Stationeers > Manage > Browse local files.
3. Extract the zip into that folder. You should then have `BepInEx\`, `doorstop_config.ini`
   and `winhttp.dll` next to `rocketstation.exe`.
4. Start the game once to the main menu, then quit. This creates `BepInEx\plugins` and `BepInEx\config`.

## 3. StationeersLaunchPad

1. Download the latest client zip (1.3.0 or newer) from
   https://github.com/StationeersLaunchPad/StationeersLaunchPad/releases/latest
2. Extract it into `<game folder>\BepInEx\plugins\`. You should get
   `BepInEx\plugins\StationeersLaunchPad\StationeersLaunchPad.dll`.
3. Start the game. The LaunchPad window shows at the bottom of the loading screen.

## 4. Workshop mods

Subscribe to StationMCP on the Workshop. It adds the gateway device, and Suit AI takes its sidecar from it.
A joining PC also needs every Workshop mod of the host's that adds devices or items.

## 5. Suit AI

Install Suit AI one way only. Two copies (Workshop, LaunchPad repo, or a hand-copied `mods\SuitAI`)
load twice and break joining.

1. Remove any other copy:
   - a hand-copied `Documents\My Games\Stationeers\mods\SuitAI` folder: delete it;
   - a LaunchPad repo install: start the game, press P on the loading screen, press M,
     and type `repomods remove com.local.suitai` in the LaunchPad console.
2. Subscribe to Suit AI on the Workshop:
   https://steamcommunity.com/sharedfiles/filedetails/?id=3853152005
3. Start the game and press M on the loading screen. Tick Suit AI (source Workshop) in your pack,
   then press Space.

Steam updates Suit AI like any other Workshop mod.

### Without the Workshop: LaunchPad repo

LaunchPad can also install Suit AI from this GitHub repo and update it when the game starts.
In the game console (F3):
```
slp repos add github.com/ntrixter/Stationeers-SuitAI
slp repomods add com.local.suitai
```
LaunchPad 1.3.0 drops a repo mod from your pack after each update: press M on the loading screen,
tick the new Suit AI and remove the old entry.

## 6. Claude Code (only for MY PC)

1. Install Claude Code: https://claude.com/claude-code
2. Sign in once: open PowerShell, run `claude`, type `/login` and finish in the browser.
   Do this again if Suit AI ever shows "OAuth session expired".

Nothing else to set up. Suit AI finds the StationMCP sidecar inside the StationMCP mod and unpacks it
to `%LOCALAPPDATA%\SuitAI\StationMCP\<version>` the first time.
If Claude Code is installed, Suit AI starts in MY PC mode; otherwise in HOST PC mode.

## 7. Test

1. Host: load the save and open it to multiplayer.
2. Joining PC: join by Steam (friends list) or by IP.
3. Joining PC: press F6. The status line shows the mode.
   - **MY PC**: ask about a device on the host's station. Claude's game tools should answer from the host's game.
   - **HOST PC** (press the MY PC button to switch): send a message. The banner goes CHECKING STEAM ID, then
     WAITING FOR HOST TO ACCEPT.
4. Host: the HUD shows "<name> wants access · F6". Open the panel and use the request bar or PLAYERS:
   This join, Always (adds the Steam ID to `AllowedSteamIds`) or Deny.
   PLAYERS also turns host mode on or off for any player, online or offline.
5. Joining PC in HOST PC mode: check the limits.
   - Ask it to read `C:\Windows\win.ini`. It should be refused.
   - Ask it to save a `.md` note. It should go to its own player folder on the host.
6. If the banner says HOST HAS SUIT AI x, YOU HAVE y, the two PCs have different Suit AI versions.
7. If something fails, send both PCs' `%USERPROFILE%\AppData\LocalLow\Rocketwerkz\rocketstation\Player.log`
   (Suit AI's lines start with `[SuitAI]`). The host log should say the network sender hook is active.

## Dedicated servers

On a dedicated server nobody is at the panel, so HOST PC works only for Steam IDs listed in
`AllowedSteamIds` in the server's `BepInEx\config\com.local.suitai.cfg`. MY PC needs nothing.
Suit AI starts its own unlisted Steam game server there to check players' Steam IDs.
Windows dedicated servers only.

To install on a server, extract `SuitAI-<version>.zip` from
https://github.com/ntrixter/Stationeers-SuitAI/releases into a `SuitAI` folder in the server's mods folder.
Replace it whenever a new version comes out: players need the same version as the server.
