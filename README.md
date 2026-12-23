# Suit AI

A Stationeers mod (StationeersLaunchPad, BepInEx 5). Press F6 in game to open a panel that talks to an AI
about your station, through the StationMCP mod's sidecar and an AI CLI on your PC:

- **Claude Code** (`claude -p`, stream-json) for Claude models.
- **Google Antigravity** (`agy acp`, Agent Client Protocol) for Gemini models and Claude through Antigravity.
  Local player and MY PC players only.

It covers single player, listen hosts, joining players and Windows dedicated servers.

## The panel

- **F6** opens and closes it. **Esc** closes an open menu first, then the settings, then the panel. The panel also closes
  when you leave the game for the main menu.
- Drag any corner to resize it.
- Bottom right, under SEND: the AI menu (**MY PC / HOST PC** after joining a game, model, thinking effort) and
  **WRITES: ASK / AUTO**.
- Settings (sliders icon) are a full page with sections: colours (six palettes or your own), **Size** 60% to 160%, **Opacity** 100% to 30%
  (backgrounds only; text stays solid), tool steps, alert sounds and notices, suit edit and share, read folders.
- **PIN** in the header keeps the panel on screen while you walk, look and use tools:
  - hold Left Alt (the game's Mouse Control key, so a rebind follows it) and click the panel to use it;
  - click outside it or press Esc to get game control back;
  - F6 also gives it focus so you can type straight away. Close it with the X or F6 while it has focus.
  - While pinned and not in use, the panel ignores clicks, so the crosshair can't hit it by accident.
- **STORM** checks for storms without Claude (no usage). It reads a Weather Station that is On and powered, on the
  data network of a StationMCP Gateway you can reach (same rules as the Suit AI: `Gateways.MaxDistance`, or a passive
  Logic Transmitter link). The chip shows NO STORM, STORM m:ss (incoming) or IN STORM. `General.StormHotkey` (empty by
  default) does the same with the panel closed. The storm watch (settings, on by default) checks every minute and shows
  a notice when a storm is incoming, starts and ends. A Weather Station indoors reads no storm.
- **Temp sessions** (settings -> **SESSIONS**, off by default): new chats are temporary. After a break
  (`Sessions.TempIdleMinutes`, 60) your next message clears the chat first and keeps its title, because going back to a long
  one bills the whole conversation again. The old messages can't be restored. A temp chat is deleted `Sessions.TempDeleteHours` (24) after its last use, with its Claude
  transcript; the open one never is.
  - **TEMP / KEEP** inside the session button shows the open chat's state; click the word to switch it. Renaming keeps it too.
  - When the open temp chat is stale, a notice above the input says that your next message clears it.
    **CONTINUE THIS ONE** carries on with it instead.
  - **Continue small chats after a break** (on): chats under `Sessions.TempMinTokens` (40000) continue instead of being cleared.
  - With HOST PC, each player has their own two switches; the host's config sets the times and the size.
- **/clear** empties the open chat. Its title, model, effort and temp or kept state stay; the messages and the Claude
  transcript are deleted and can't be restored. Works in HOST PC too. Antigravity keeps its own copy of the conversation.
- **IC** opens the IC view beside the chat. **WRITES: ASK / AUTO** sets whether changes wait for Approve.
- **Voice readback** (settings -> **VOICE**): reads AI replies aloud 100% offline on CPU inside the mod using `sherpa-onnx` with the Kokoro model (`kokoro-multi-lang-v1_0`, about 333 MB download) with zero GPU impact while playing. Storm alerts can be read aloud too.
  - On first setup, click **DOWNLOAD VOICE PACK** in Settings -> **VOICE** (or run `scripts/Install-VoiceRuntime.ps1`) to install the native `sherpa-onnx` runtime and INT8 model into `%LOCALAPPDATA%\SuitAI\Voice\` (kept outside the Stationeers mod folder so LaunchPad does not scan native DLLs).
  - Each AI reply also has a **SPEAK** button next to Copy; `Voice\voice_profile.json` picks the Kokoro speaker, and `Voice\game-lexicon.txt` holds pronunciations for game words.
- All settings are also in the mod settings at the main menu, or `BepInEx\config\com.local.suitai.cfg`
  (`Appearance.UiScale`, `Appearance.Opacity`, `Appearance.Pinned`, ...).

Install: subscribe on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3853152005).
Full setup, including the LaunchPad repo install without the Workshop: [INSTALL.md](INSTALL.md).

## Building

Needs the .NET SDK and an installed copy of Stationeers with BepInEx 5 and StationeersLaunchPad.
If the game is not in `C:\Program Files (x86)\Steam\steamapps\common\Stationeers`, create `Local.props`
(not committed):

```xml
<Project>
  <PropertyGroup>
    <StationeersPath>D:\SteamLibrary\steamapps\common\Stationeers</StationeersPath>
  </PropertyGroup>
</Project>
```

- `dotnet build -c Release` builds and installs into `Documents\My Games\Stationeers\mods\SuitAI`.
- `dotnet build -c Release -p:ModOutput=obj/staging` builds without installing.

Release builds also write `bin\Release\netstandard2.1\SuitAI-<version>.zip`.

## Releasing

1. Set the same version in `About/About.xml`, `SuitAI.csproj` and `SuitAiMod.Version`, and replace
   `ChangeLog` in About.xml (it becomes the Workshop change note).
2. Build Release (installs to `mods\SuitAI`), commit and push.
3. Workshop: in the game's Workshop menu, select Suit AI (Local) and click Update. `WorkshopHandle` in
   About.xml keeps it on the same Workshop item.
4. GitHub: `gh release create v<version> bin/Release/netstandard2.1/SuitAI-<version>.zip --title "Suit AI <version>"`.
   The `Build modrepo` workflow then updates `modrepo.xml` for LaunchPad repo installs, and the zip is
   what dedicated servers use.

## License

MIT. See [LICENSE](LICENSE).
