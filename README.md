# Fixed Pathfinding [Meitou]

A code mod for [MeitouClient](https://github.com/VlcekM/MeitouClient), the open-source rewrite of Kenshi's engine. It keeps groups of characters together on one route.

**Test build 0.8.1, for MeitouClient 0.46.0 and later.** Tested on 0.46.0, 0.47.1 and 0.49.1. On a later version that changed something a feature needs, the features that rely on it turn off and the log says which. See [what changed](CHANGELOG.md).

## What it does

- **One route per group.** Characters who start a move order within 20 m of another member share one route for the whole trip, and reroute together when someone is blocked. A member who can't get onto the route takes their own way and tries to rejoin every 5 seconds. Characters who start farther apart keep their own routes.
- **Checks the route ahead.** The way just ahead of the group is tested for its largest member, and the group goes round spots that would stop them. Blocked ways are remembered for the rest of the trip. The map along the path is loaded early enough for this.
- **Group speed keeps the group together.** The last member goes at full speed. Anyone over 20 m ahead of the member behind them slows down, more the bigger the gap, down to half the slowest member's top speed at 100 m. Once the gap is under 10 m, they go at the slowest member's top speed.
- **Run lets everyone run.** In Run, everyone goes at their own top speed, as in the original game. MeitouClient holds back the members at the front.
- **Same acceleration for everyone.** Everyone, animals and NPCs included, speeds up and turns like a human, so Garru no longer swing wide and fall behind.

Each one has a switch in Settings, on the Mods page. All are on by default and act at once.

You can also change:

| Setting | Default | What it does |
| --- | --- | --- |
| Check this far ahead (metres) | 100 | How far ahead of the group the route is tested. Fast groups at high game speeds check farther when they need to. |
| Number of ghosts | 1 | How many places on each group's route are tested at once. 1 is only the farthest; more are spaced evenly along the path between the group and the farthest one. |
| Send a scout down new routes | Off | After a move order or a reroute, one more ghost runs down the route from the front member, at 1.5 times the fastest member's speed, and disappears at the set distance. |
| Show ghosts | Off | Shows a green sphere for every ghost and scout, as big around as the group's largest member. |
| Start slowing down at (metres) | 20 | How far ahead of the next member behind someone must be before they slow down. |
| Stop slowing down at (metres) | 10 | How close that member must be before they go at the slowest member's top speed again. |
| Maximum slowdown (%) | 50 | The most anyone slows down, compared with the slowest member's top speed. 100% is a complete stop. |
| Reach maximum slowdown at (metres) | 100 | The gap at which they slow down by the maximum. |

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

`tests` runs made-up maps with the mod off and on, and `loadcheck` loads a built mod folder with the game's own mod loader. Both need a folder of MeitouClient 0.46.0 or later, given in `MEITOU_GAME_DIR`:

```sh
MEITOU_GAME_DIR=/path/to/MeitouClient sh run.sh
```

## Licence

GPL-3.0-or-later, the same as MeitouClient. See [LICENSE](LICENSE).
