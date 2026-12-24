# DropWatch

A small diagnostic mod for Lethal Company (v81). It helps find what freezes or crashes the game when players pick up or put down items.

- Logs entry and exit, with times, of every grab, drop, fall and hit-ground method, every item's override of them, and every other mod's patches on them, named by mod. Each line is written to disk at once, to `BepInEx/DropWatch.log` (the previous run is kept as `DropWatch-prev.log`).
- A watchdog notices when the game stops responding and writes `STALL ... Open: A -> B -> C`, naming the code it is stuck in. After 8 seconds stuck on a moon it saves one minidump (`DropWatch-*.dmp`).
- It also names what triggers floods of "Failed to create agent because it is not close enough to the NavMesh".
- Client-side only; nothing is sent over the network. It changes no game behaviour.

**After a freeze or crash**, send: `DropWatch.log` (or `DropWatch-prev.log` after a relaunch), any `DropWatch-*.dmp`, and `Player.log` (or `Player-prev.log`).

Check it loaded: the log shows "wrapped N new methods (... 0 failed)" at the main menu.

Licence: GPL-3.0.
