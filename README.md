# Suit AI

A Stationeers mod (StationeersLaunchPad, BepInEx 5). Press F6 in game to open a panel that talks to Claude
through the Claude Code CLI on your PC and the StationMCP mod's sidecar. It covers single player, listen hosts,
joining players and Windows dedicated servers.

Install and update: see [INSTALL.md](INSTALL.md). Short version, in the game console:

```
slp repos add github.com/ntrixter/Stationeers-SuitAI
slp repomods add com.local.suitai
```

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

1. Set the same version in `About/About.xml`, `SuitAI.csproj` and `SuitAiMod.Version`.
2. Build Release, commit and push.
3. `gh release create v<version> bin/Release/netstandard2.1/SuitAI-<version>.zip --title "Suit AI <version>"`

The `Build modrepo` workflow then updates `modrepo.xml` on the `modrepo` branch, and LaunchPad picks the new
version up the next time each player starts the game.

## License

MIT. See [LICENSE](LICENSE).
