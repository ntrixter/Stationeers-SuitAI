# Installing Suit AI on a joining player's PC

This sets up a PC that joins a host's game and uses the host's Suit AI.
The joining PC does not need Claude Code. Claude runs on the host.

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

1. Download the latest client zip from
   https://github.com/StationeersLaunchPad/StationeersLaunchPad/releases/latest
   The host uses 1.3.0.
2. Extract it into `<game folder>\BepInEx\plugins\`. You should get
   `BepInEx\plugins\StationeersLaunchPad\StationeersLaunchPad.dll`.
3. Start the game. The LaunchPad window shows at the bottom of the loading screen.

## 4. Workshop mods

Subscribe to the same Workshop mods as the host. Mods that add devices or items must be on both PCs.
The host currently runs:

| Mod | Needed on the joining PC |
|---|---|
| StationMCP | Yes (adds the gateway device) |
| Slot Configuration Cartridge | Yes (adds an item) |
| IC10 Editor | Optional |
| Beef's SEGI Plus | Optional (graphics) |
| Wall Direction Indicator | Optional |

## 5. Suit AI

1. Copy the host's `Documents\My Games\Stationeers\mods\SuitAI` folder to the same place on this PC:
   `C:\Users\<you>\Documents\My Games\Stationeers\mods\SuitAI`
   It must contain `About\About.xml` and `SuitAI.dll` directly, not inside another `SuitAI` folder.
2. Start the game. In the LaunchPad mod list, check that Suit AI 0.2.0 is listed and enabled.

## 6. Test

1. Host: load the save and open it to multiplayer.
2. Joining PC: join by Steam (friends list), then later by IP.
3. Joining PC: press F6. The banner goes CONNECTING, then CHECKING STEAM ID, then WAITING FOR HOST TO ACCEPT.
4. Host: the HUD shows "<name> wants access · F6". Open the panel and press Accept (this session only)
   or Always (adds the Steam ID to `AllowedSteamIds`).
5. Joining PC: ask Suit AI something about the station. Then check the limits:
   - Ask it to read `C:\Windows\win.ini`. It should be refused.
   - Ask it to save a `.md` note. It should go to its own player folder on the host.
6. If something fails, send both PCs' `<game folder>\BepInEx\LogOutput.log`.
   The host log should say the network sender hook is active.

Using Suit AI solo on this PC (not joined to a host) needs Claude Code installed and signed in
(`claude auth login`), like the host.
