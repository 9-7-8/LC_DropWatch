# DropWatch

A small diagnostic mod for Lethal Company (v81). It helps find what freezes or crashes the game when players pick up or put
down items. It is a tool for tracking down a problem, not something to keep in a pack.

## What you get

- **A trace of every grab and drop.** It logs entry and exit, with times, of every grab, drop, fall and hit-ground method,
  every item's own version of them, and every other mod's patches on them, named by mod. Each line is written to disk at
  once, to `BepInEx/DropWatch.log` (the previous run is kept as `DropWatch-prev.log`).
- **A watchdog.** When the game stops responding it writes `STALL ... Open: A -> B -> C`, naming the code it is stuck in.
  After 8 seconds stuck on a moon it saves one minidump (`DropWatch-*.dmp`).
- **The source of NavMesh floods.** It names what triggers floods of "Failed to create agent because it is not close
  enough to the NavMesh".

## After a freeze or crash

Send `DropWatch.log` (or `DropWatch-prev.log` after a relaunch), any `DropWatch-*.dmp`, and `Player.log` (or
`Player-prev.log`).

## What it needs

- Lethal Company v81 and BepInEx 5.
- Client-side only: install it on the computer that freezes. Nothing is sent over the network and no game behaviour changes.

## Settings

In the BepInEx config file. The defaults are right for most cases.

- `Watchdog / StallSeconds` (default 2): write a STALL line when no frame has run for this long.
- `Watchdog / DumpAfterSeconds` (default 8), `Dump` (on), `DumpOnlyOnMoon` (on): when the one minidump is written.
- `Wrap / ItemOverrides` (on), `ModPatches` (on): also trace each item's own methods and other mods' patches.
- `Wrap / ExtraMethods`: more methods to trace, as `Full.Type.Name:Method`, comma separated.

## Install

Unzip the release into the game folder, or import it in a mod manager. To check it loaded: the log shows
"wrapped N new methods (... 0 failed)" at the main menu.

## Licence

GPL-3.0 ([LICENSE](https://github.com/9-7-8/LC_DropWatch/blob/HEAD/LICENSE)).
