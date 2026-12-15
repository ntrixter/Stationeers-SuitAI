# Suit AI panel face lift (0.7.0)

Planned 2026-12-09. Replaces the Stationpedia-borrowed look with the mod's own "Suit HUD" style.

## Style
- Near-black panel, 1px lines, one highlight colour, amber for warnings, red for danger, monospace for data.
- Frames are drawn procedurally (white sprites, tinted), not taken from Stationpedia. The game font is kept.
- All colours come from one palette table. Nothing else holds a hex colour.

## Palettes
Selectable in settings, saved as `Appearance.Palette`. Default P1.

| ID | Name | Background | Line | Text | Dim | Highlight | Warning | Danger |
|---|---|---|---|---|---|---|---|---|
| P1 | Teal visor | #0A0E11 | #1E3B3A | #CFE7E3 | #5E8580 | #46D3C1 | #E9A93A | #F0645A |
| P2 | Ice blue | #080C14 | #1C2C44 | #D6E4F5 | #5D7393 | #6DB8FF | #F2B33D | #F0645A |
| P3 | Green phosphor | #070D08 | #1B3522 | #CDEBD3 | #5A8063 | #5FE08A | #E9C43A | #F0645A |
| P4 | Amber phosphor | #0E0B07 | #3A2C14 | #F2E2C4 | #8C7650 | #F0A830 | #FF6B4A | #E0447A |
| P5 | Graphite + game orange | #121315 | #2C2E33 | #DEDFE2 | #7B7F87 | #FF7A1A | #F4D03F | #F0645A |
| P6 | Violet ops | #0C0A12 | #2B2440 | #E2DCF2 | #7A6F96 | #A98CFF | #F2B33D | #F0645A |
| Custom | from config | `Appearance.CustomPalette`: 7 hex values in the column order above | | | | | | |

Changing the palette rebuilds the panel and re-renders the chat.

## Layout
- Header, left to right: `SUIT·AI`, status, session ▾, + NEW, (space), PLAYERS (hosting only, with waiting count), MY PC / HOST PC (joined only), model · effort ▾, IC ◧, WRITES: ASK/AUTO, PIN, settings, close. The status label sizes to its text (ellipsis past a limit) and does not repeat MY PC / HOST PC.
- Settings popover slides in from the right of the chat area:
  - Chat: tool steps
  - Alerts: sound, volume, toasts, toast time
  - Suit: suit edit, suit share
  - Panel: palette (with swatches), size (`Appearance.UiScale`, 0.6x to 1.25x), opacity (`Appearance.Opacity`, backgrounds only)
- PIN (0.8.2, `Appearance.Pinned`): the panel stays open while the player plays. The game unlocks the cursor while the Mouse Control key (Left Alt) is held or an `IModal` asks for it, and stops walking/looking while the cursor is free, so the pinned panel asks for the cursor only while it has focus. Alt+click gives focus; a click outside (on release) or Esc takes it away; F6 gives focus. Without focus the window's `CanvasGroup.blocksRaycasts` is off unless the cursor is free, because the game's input module reads the mouse at the crosshair while locked.
- Input, then a thin usage strip below it (5H, 7D, CTX with full reset times).

## Chat
- Tool steps collapse to one line per turn ("▸ 4 steps · …"); click to expand.
- Markdown tables render as aligned columns (TMP `<pos>`); too wide for the panel → one block per row.
- Drag-select within one reply, Ctrl+C. Tables copy as tab-separated text. The copy icon copies the whole reply as markdown.

## Alerts
- Toasts at top centre, no background, text outline. One line each, max 3, cut with "…". Replies show the start of the reply.
- Replies and join notices fade after the toast time (default 6 s). Approvals and access requests stay until handled. No toasts while the panel is open.
- Sound when a reply arrives with the panel closed; different tone for approvals and access requests. Uses the game's UI sounds (`UIAudioManager` TaskComplete / PointOfInterestDiscovered) through its mixer, scaled by `Alerts.SoundVolume`; a generated chime if those fail.

## IC side view
- Docked pane on the right, opened by the IC ◧ chip. Read-only, live.
- Tabs: ICs referenced in the session: any IC tool call (read or write), plus the `show_ic` tool the AI calls when the player mentions an IC. Never all chips. Tabs close with ×, saved with the session.
- Shows device, reference ID, network, status (running / paused / error), running line ▶, error line, line count, last edit time, IC10 colours, + / ~ gutter marks for the last edit, removed lines under DIFF.
- Guests: source and error line/type already reach clients (`ProgrammableChip.BuildUpdate` flags 256/512 and `SerializeOnJoin`). The running line (`_NextAddr`) and Suit AI's paused state do not; the host sends them for tabs a guest has open.

## Decisions
- D1 toast shows start of reply. D2 game sounds first. D3 selection within one reply. D4 suit edit/share in settings.
- D5 IC view docked. D6 live. D7 session ICs only, including ones the player mentions (`show_ic`). D8 works for guests.
