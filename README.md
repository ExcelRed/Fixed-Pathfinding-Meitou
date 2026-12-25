# Fixed Pathfinding [Meitou]

A code mod for [MeitouClient](https://github.com/VlcekM/MeitouClient), the open-source rewrite of Kenshi's engine. It keeps groups of characters together on one route.

**Test build 0.4.0, for MeitouClient 0.47.1 only.** Other versions refuse to load it.

## What it does

- **One route per group.** Characters who start a move order within 20 m of another member share one route for the whole trip, and reroute together when someone is blocked. A member who can't get onto the route takes their own way and tries to rejoin every 5 seconds. Characters who start farther apart keep their own routes.
- **Checks the route ahead.** The way just ahead of the group is tested for its largest member, and the group goes round spots that would stop them. Blocked ways are remembered for the rest of the trip.
- **Group speed keeps the group together.** The last member goes at full speed. Anyone over 5 m ahead of the member behind them goes slower than that member: 6% at 5 m, 11% at 10 m, down to a stop. Once the gap is under 2 m, they go at the slowest member's top speed. Run is unchanged.
- **Same acceleration for everyone.** Everyone, animals and NPCs included, speeds up and turns like a human, so Garru no longer swing wide and fall behind.

Each one has a switch in Settings, on the Mods page. All are on by default and act at once.

## Install

1. Unzip the mod into Kenshi's `mods` folder, so that `mods/GroupPathfinding/GroupPathfinding.mod` exists. On Steam, that's `steamapps/common/Kenshi/mods`.
2. Enable GroupPathfinding in the launcher's mod list and start the game.

## Known limits

- A trip already under way when a save is loaded isn't grouped. Give the move order again.
- Single player only: it does nothing on servers.
- Only move orders are grouped, not following, bodyguarding, or orders given with several points at once.

## Building

You need the .NET 11 SDK. This puts the finished mod folder in `src/bin/Release/GroupPathfinding`:

```sh
dotnet build src/GroupPathfinding.csproj -c Release
```

`tests` runs made-up maps with the mod off and on, and `loadcheck` loads a built mod folder with the game's own mod loader. Both need a MeitouClient 0.47.1 folder, given in `MEITOU_GAME_DIR`:

```sh
MEITOU_GAME_DIR=/path/to/MeitouClient sh run.sh
```

## Licence

GPL-3.0-or-later, the same as MeitouClient. See [LICENSE](LICENSE).
