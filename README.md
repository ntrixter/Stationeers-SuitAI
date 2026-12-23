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
- **ALERTS** in the header lists alerts with a count of uncleared ones (red when one is an alarm). Filters: uncleared, all,
  alarm, info. Each entry has **CLEAR** (read, for you only), **CLEAR FOR ALL**, **ASK** (attaches the alert to your next
  message, so the AI gets its full data), **IC** (opens the chip in the IC view) and **MUTE** (this line, this chip, or the
  chip for 1 h; a muted one says until when and has UNMUTE in the same menu). Cleared alerts stay in the history, kept per save (`Alerts.HistoryMax`, 200). Storm notices go into it too.
  Settings -> **ALERTS**: toast, sound, voice and repeat for each kind (alarm, info, storm, AI result, chip stopped), quiet
  mode, muted chips and lines, the alarm volume. Volumes go up to 300%. **TEST** plays a kind's sound and shows a sample notice.
  With the panel pinned in the background, alerts notify and repeat as if it were closed; giving it focus counts as seen.
- **IC comment alerts**: a comment line in normal IC code raises an alert when the chip reaches it. Without the mod it is
  just a comment, so the chip runs the same.
  ```
  #!I Silo low: {r0} items left
  #!A Liquid in O2 line cd=60
  #!P Check the furnace room. Pressure is {r5} kPa.
  ```
  - `#!I` (or `#!info`) raises an info alert, `#!A` (`#!alarm`) an alarm. The tag must be on a line of its own; the IC view
    marks one after an instruction in red, because the chip never stops on it.
  - `{r0}`..`{r15}`, `{sp}`, `{ra}` and `{db.Setting}` (a logic value of the chip's own housing) are filled in when the line is reached.
  - Keys at the end of the line: `cd=<seconds>` (cooldown for that line, default 300; repeats inside it raise the count),
    `notify=all|near|owner|<player name>` (the name is the player's in-game name, so it only picks who receives), `sev=info|alarm` (`#!P` results), `keep` (`#!P`: resume the line's last AI session).
  - Who hears it: players in range of a StationMCP Gateway on the chip's data network (`Gateways.MaxDistance`), or the
    player carrying the chip. Players in host mode who are out of range or offline get it when they come in range, unless
    it was cleared for everyone first.
  - Chips run only on the host, so alerts come from the host's game.
  - **Stopped-chip alarm** (`Alerts.StoppedChipCheck`, on): a chip with `#!` lines, on a network with a gateway, that has a
    compile or runtime error, or loses power while On. Turning it Off is not a fault. The repeats end when the chip runs
    again or its housing is turned Off or removed; the entry stays and says when it was resolved.
- **IC prompts** (`#!P`, host only, off by default): Settings -> **PROMPTS** -> **Allow IC prompts**. A reached `#!P` line runs a
  short read-only check on the host's Claude, which can raise one alert with the answer. Off, the line only raises an info
  alert saying prompts are off.
  - Players in host mode who are on `Multiplayer.AllowedSteamIds` see PROMPTS after joining too (also on a dedicated
    server) and can change Allow IC prompts, the model, the runs per hour and the shortest cooldown on the host.
  - Cheapest model by default (`Prompts.Model`, blank = haiku); `#!P sonnet: ...` picks one for that line. Lowest effort,
    fresh session per run, answers capped at 200 characters.
  - The run can only read: the tool allow-list is checked in code for every call. It can save short notes for the line's next run.
  - `ic-prompt-rules.md` in `BepInEx\config\SuitAI` is added to every run. Ask Suit AI to change it (`set_prompt_rules`): the host, or a
    player in host mode using HOST PC. The last 10 versions are kept.
  - `#!P @name` uses a long prompt from `BepInEx\config\SuitAI\ic-prompts\saved\<save>.txt` (a line `@name`, then the prompt).
  - Limits: `Prompts.MinEvery` (shortest cooldown, 60 s), `Prompts.MaxPerHour` (20), `Prompts.TimeoutSeconds` (120), one run
    at a time. The PROMPTS list shows each line's runs, alerts and token cost.
- The AI reads alerts with `get_alerts` and clears its own player's copy with `clear_alert` (asks first, like other changes).
  Each message adds one short line when there are uncleared alerts (`Alerts.TellAi`). A player's AI sees only the alerts
  that player got; on MY PC it reads the player's own copy.
- All settings are also in the mod settings at the main menu, or `BepInEx\config\com.local.suitai.cfg`
  (`Appearance.UiScale`, `Appearance.Opacity`, `Appearance.Pinned`, ...).
- Suit AI keeps the last 5 copies of the settings file and `alert-settings.json` in `%LOCALAPPDATA%\SuitAI\settings-backup` (not on
  a dedicated server). If the settings file is missing or cut short at start, it puts the newest copy back and says so. At the first
  start after a mod update it also puts back settings that went back to their default, except those that
  give access (such as allowed Steam IDs, Share notes, Auto approval): it names them so you can check them. To
  start over on purpose, delete that folder as well as the settings file.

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
