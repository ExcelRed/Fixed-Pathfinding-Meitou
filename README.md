# Fixed Pathfinding [Meitou]

A code mod for [MeitouClient](https://github.com/VlcekM/MeitouClient), the open-source rewrite of Kenshi's engine. It keeps groups of characters together on one route.

**Version 0.9.1, for MeitouClient 0.46.0 and later.** Tested on 0.46.0, 0.47.1 and 0.49.1. On a later version that changed something a feature needs, the features that rely on it turn off and the log says which. See [what changed](CHANGELOG.md).

## What it does

- **One route per group.** Characters who start a move order within 20 m of another member share one route for the whole trip, and reroute together when someone is blocked. A member who can't get onto the route takes their own way and tries to rejoin, after 5 seconds at first and up to 20 seconds later on. Characters who start farther apart keep their own routes.
- **Checks the route ahead.** The way just ahead of the group is tested for its largest member, and the group goes round spots that would stop them. The map along the path is loaded early enough for this.
- **Remembers dead ends.** Dead ends a group finds are kept in your save, with the size of character they stop, so later trips avoid them. If the best route would go through one, the mod first checks whether it's still blocked. Closed doors are never saved.
- **Keeps to its route.** A group only changes to another route if it's blocked or the new one saves at least 5% of the distance left and at least 20 m. It doesn't go back to a route it gave up on unless something has changed.
- **Group speed keeps the group together.** The last member goes at full speed. Anyone over 10 m ahead of the member behind them slows down, more the bigger the gap, down to half the slowest member's top speed at 50 m. Once the gap is under 5 m, they go at the slowest member's top speed.
- **Run lets everyone run.** In Run, everyone goes at their own top speed, as in the original game. MeitouClient holds back the members at the front.
- **Same acceleration for everyone.** Everyone, animals and NPCs included, speeds up and turns like a human, so Garru no longer swing wide and fall behind.

These have switches in Settings, on the Mods page, except for keeping to the route, which is part of sharing one. All are on by default and act at once.

You can also change:

| Setting | Default | What it does |
| --- | --- | --- |
| Check this far ahead (metres) | 400 | How far ahead of the group the route is tested. Fast groups at high game speeds check farther when they need to. |
| Number of ghosts | 8 | How many places on each group's route are tested at once. 1 is only the farthest; more are spaced evenly along the path between the group and the farthest one. |
| Send a scout down new routes | On | After a move order or a reroute, one more ghost runs down the route from the front member, at 1.5 times the fastest member's speed, and disappears at the set distance. |
| Show ghosts | Off | Shows a green sphere for every ghost and scout, as big around as the group's largest member. |
| Start slowing down at (metres) | 10 | How far ahead of the next member behind someone must be before they slow down. |
| Stop slowing down at (metres) | 5 | How close that member must be before they go at the slowest member's top speed again. |
| Maximum slowdown (%) | 50 | The most anyone slows down, compared with the slowest member's top speed. 100% is a complete stop. |
| Reach maximum slowdown at (metres) | 50 | The gap at which they slow down by the maximum. |

## Install

1. Unzip the mod into Kenshi's `mods` folder, so that `mods/GroupPathfinding/GroupPathfinding.mod` exists. On Steam, that's `steamapps/common/Kenshi/mods`.
2. Enable GroupPathfinding in the launcher's mod list and start the game.

## Known limits

- A trip already under way when a save is loaded isn't grouped. Give the move order again.
- Made for single player, and not tested in multiplayer. On a server, groups don't share routes or wait for each other, but "Run at full speed" and "Same acceleration for everyone" still apply.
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
