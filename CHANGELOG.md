# Changelog

## 0.9.1

Everything since 0.8.1.

### Added

- **Remember dead ends:** Dead ends your groups find are kept in your save, with the size of character they stop. If the best route would go through one, the mod first checks whether it's still blocked, and forgets it if it isn't. Closed doors are never saved. On by default.

### Changed

- **Groups keep to their route:** A group that isn't blocked only changes to another route if it saves at least 5% of the distance left and at least 20 m.
- **New defaults:** The route is checked 400 m ahead (was 100) by 8 ghosts (was 1), and a scout runs down each new route (was off). In Group speed, members start slowing down at 10 m (was 20), stop at 5 m (was 10), and reach the maximum slowdown at 50 m (was 100).
- A single error no longer turns off a feature for the rest of the session. It only turns off if the errors keep coming.
- The mod's description in the mod list no longer says it is only for MeitouClient 0.47.1. It works on 0.46.0 and later, as before.

### Fixed

- Groups could walk round a wall and then turn back into the dead end they had just left, sometimes over and over. Routes are now checked against the walls on every part of the map that is loaded.
- Someone who couldn't get onto the group's route could switch between two routes for a long time. They no longer go back to a route they gave up on unless something has changed, and they wait longer between tries, up to 20 seconds.
- When the largest member couldn't get past a spot and there was no way round it, the group kept to that route. It now looks for a completely different one.
- The README said the mod does nothing on servers. "Run at full speed" and "Same acceleration for everyone" do apply there.

## 0.8.1

Everything since 0.4.0.

### Added

- **Settings for Group speed:** Choose when members start and stop slowing down for those behind, how much they slow down at most, and at what distance they reach that.
- **Run at full speed:** In Run, everyone goes at their own top speed, as in the original game, so fast members can pull ahead. On by default.
- **Choose how far ahead the route is checked:** 20 to 400 m, 100 m by default. It was fixed at 40 m.
- **More ghosts:** A ghost walks the route ahead of each group to find spots that would stop its largest member. You can now have up to 20, spaced evenly along the path, so they also catch something that gets in the way after the farthest one has passed. The default is 1.
- **Scout:** Sends one more ghost down each new route, at 1.5 times the speed of the group's fastest member. Off by default.
- **Show ghosts:** Shows every ghost and scout as a green sphere, as big around as the group's largest member. Off by default.

### Changed

- **Works on more versions:** Loads on MeitouClient 0.46.0 and later, instead of only 0.47.1. Tested on 0.46.0, 0.47.1 and 0.49.1. If a later version breaks something a feature needs, the features that rely on it turn off and the log says which.
- **Members no longer come to a full stop to wait:** At most they slow to half the slowest member's top speed, at 100 m ahead. You can still allow a full stop in the settings.
- **Groups spread out a little more:** Members start slowing down at 20 m instead of 5 m, and stop at 10 m instead of 2 m.

### Fixed

- After a reroute, one member could run off while the others crawled.
- The route check often stopped short at the edge of a zone or on roads. The mod now loads the zones the ghosts need and plans the route further ahead.
