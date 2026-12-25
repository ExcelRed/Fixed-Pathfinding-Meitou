# Changelog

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
