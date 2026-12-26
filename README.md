# Sherpa/Pathfinder System [SPS]

**Download:** [SE2-Sherpa-Pathfinder-System_v1.0.zip](https://github.com/BLUNT-POV/SE2-Sherpa-Pathfinder-System/releases/download/v1.0/SE2-Sherpa-Pathfinder-System_v1.0.zip)

[![YouTube](https://img.shields.io/badge/-FF0000?style=flat&logo=youtube&logoColor=white)](https://youtu.be/lYVYcWB2TZk) **[Watch Part 1: Sherpa on YouTube](https://youtu.be/lYVYcWB2TZk)**

[![YouTube](https://img.shields.io/badge/-FF0000?style=flat&logo=youtube&logoColor=white)](https://youtu.be/74A2l-i3rS0) **[Watch Part 2: Pathfinder on YouTube](https://youtu.be/74A2l-i3rS0)**

## What it does

Sherpa/Pathfinder System [SPS] is a Space Engineers 2 plugin for wheeled vehicles. **Sherpa** upgrades the drivetrain with five steering modes (Front, Rear, All Wheel, Crab, Skid), a tipping gauge that shows your own vehicle in its real shapes and paint, with limits built from its real centre of mass, smarter braking and climb help. A **Physics Overlay** shows the centre of mass while you build. **Pathfinder** is a terrain navigation & GPS system: it plans a safe route to your GPS stops around holes, drops, cliffs and slopes your vehicle can't take, and shows it on screen and on a minimap. It's not an autopilot; you are the driver.


## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

**Download:** [SE2-Sherpa-Pathfinder-System_v1.0.zip](https://github.com/BLUNT-POV/SE2-Sherpa-Pathfinder-System/releases/download/v1.0/SE2-Sherpa-Pathfinder-System_v1.0.zip)

Download the zip from the [Releases page](https://github.com/BLUNT-POV/SE2-Sherpa-Pathfinder-System/releases). Unzip it into `C:\Games\SPS`, or into your existing plugins folder if you already have one. Then run it one of two ways:

- **Option 1: double-click `launch.cmd`** in that folder. It finds Space Engineers 2 through Steam and
  starts it with the plugin. If it can't find Steam, open PowerShell in that folder and run this once:
  `powershell -ExecutionPolicy Bypass -File .\find-game.ps1 -SteamDir "<folder containing steam.exe>"`
- **Option 2: start from Steam.** Right-click Space Engineers 2 in your Steam Library > Properties >
  Launch Options, and add `-plugins:"C:\Games\SPS\SE2Drivetrain.dll"` (if you used your own plugins folder, put its path there instead).

**Using GPS HUD Control and Sherpa together from Steam?** Put both in one `-plugins:` entry with a `;` between them.
With two separate entries, only the first plugin starts.
`-plugins:"C:\Games\SE2GPSControl\SE2GPSControl.dll;C:\Games\SPS\SE2Drivetrain.dll"`

In game: load a world, sit in a wheeled vehicle's seat and press [Num7] to set it up (see SPS Keys below), then drive it.

## Overview

### SPS Keys

The same groups as on the Key Panel, where each key stands at the right end of its row:

**Systems**

- [Num7] - Sherpa On / Off; in a new vehicle it sets the vehicle up
- [Num1] - Pathfinder on / off

**Display**

- [Num8] - Key Panel show / hide
- [Num/] - Gauge (Inclinometer) show / hide
- [Num9] - Specs & Metrics panel (see below)
- [Num6] - Physics Overlay on / off: centre of mass, seated and on foot (see below)

**Driving**

- [Num5] - next steering mode of the vehicle you are driving (Sherpa On)
- [Space] - brake (see below)

**Route**

- [Num.] - Show Route on / off: Off hides the route and its messages and keeps your destination and stops; hazard warnings stay on. On plans it again from where you are
- [Num2] - continue to the next stop
- [Num0] - skip stop / cancel leaving
- [Num3] - show/hide the route info card
- [Num4] - minimap on / off; [Num+] / [Num-] zoom (250 m, 500 m, 1 km, 2 km)
- [Num*] - Pathfinder's white posts on / off (remembered for the next start)

![The Key Panel with Sherpa and Pathfinder On](docs/key-panel.png)

### Sherpa (drivetrain)

*Drivetrain overhaul for Space Engineers 2.*

Sherpa is the drivetrain half of the plugin. It adds the ability to change steering to the following settings: 

- **Front** - Front wheel turning, standard drive.
- **Rear** - Rear wheel turning, forklift style.
- **All Wheel** - Front, mid shift, and rear wheel turning enabling tighter turning radius.
- **Crab** - All wheels turn the same direction for angled drive.
- **Skid** - Skid steering enabling pivot by rotating wheels in opposite direction. Like tank treads.

![The five steering modes seen from above: Skid, Front, Rear, All Wheel and Crab](docs/steering-modes.webp)

[Num5] cycles the modes in this order (Sherpa On [Num7]); every vehicle starts in Front.

Vehicles you don't set up drive exactly like the stock game, except that [Space] brakes (see below). Every vehicle starts stock, with Sherpa [Num7] and Pathfinder [Num1] Off. On a vehicle that was never set up, a [Num8] "Key Panel: show" button stays on screen (it fades when not used); press it to see the keys and choose. A vehicle is set up as soon as Sherpa [Num7] or Pathfinder [Num1] is switched on ([Num1] leaves Sherpa Off), by assigning the [SPS] tag to the control seat you are sitting in. It can be reassigned by clearing the tag and switching Sherpa on from a different seat. Only one seat can be the driver seat.

To keep a vehicle stock turn off Sherpa [Num7]

**The Gauge (Inclinometer)** ([Num/] show / hide): a roll and pitch dial at the bottom centre of the screen. Sherpa scans the vehicle and finds where its centre of mass really sits against its wheels, giving its own tipping limit to each side and nose up / down. A heavy side or a heavy rear shows as a lower limit that way. The dial's green / amber / red zones and its pointers use those limits. CAUTION (70 % of the limit), DANGER (90 %) or CRASH DETECTED appears above the dial only in trouble, with Roll and Pitch numbers below. It works parked.

![The Gauge with the Utility Rover: seen from behind on the roll arc, from the right on the pitch arc](docs/gauge.png)

**The picture**: your own vehicle from behind on the roll arc and from the right on the pitch arc, drawn from its real block shapes in their paint. It appears a moment after the scan; until then, or if the blocks can't be read, a plain outline shows. Turrets show their real base (in its paint) and gun (unpainted, as in the game), level and facing the way they were placed; the gun does not follow your aim. Rebuild the vehicle and it rescans by itself once the build holds still for 2 seconds; a power off and on (Y) or Sherpa off and on (Num7) rescans too. A new paint job shows after a rescan. The picture never changes while driving.

**Anti-roll**: gauged in the Inclinometer [Num/], based on the centre of gravity of the current vehicle. Suspension is not modified.

**Braking** (Sherpa On [Num7]):
- **Soft Brake**: hold [Space] to slow down smoothly. On flat ground the brake builds up while you are above about 43 km/h (14 km/h in reverse); below that it is only a light drag, so slowing further takes longer. For a quick stop use [S]. It is shared by the load on each wheel and eases off if the nose dives. On flat ground nothing shows on screen.
- **Hill Descent**: hold [Space] going downhill. It holds a speed cap that drops the steeper the slope gets, drops further while you steer or when the vehicle is near its tipping limit, and is lowest rolling backwards. The cap shows on screen ("Hill Descent" with km/h).
- **Rolling Brake** (Skid): let go of the throttle and Skid Steer slows itself. Downhill it holds a speed cap, so it replaces Hill Descent. In Skid, [Space] does not brake.
- **Hard Turn** (Skid): at speed, hold steering for half a second and Skid Steer first slows to a speed it can turn at, then carves ("Hard Turn - Slowing"). Downhill turns that are faster than the hill descent speed brake first too.
- **Anti-lock**: on Sherpa's own braking (Soft Brake, Hill Descent, Rolling Brake) above about 11 km/h, wheels that nearly stop turning get their brake eased, so they keep steering. Not on [S], and not with Sherpa Off.

With Sherpa Off [Num7], or on a vehicle you never set up, [Space] is a plain full brake. [S] is the game's own brake. P stays the parking brake.

**Automatic brake lights**: on any wheeled vehicle (no [SPS] needed), put LCDs, lights or both in a block group and name the group `[Brake]`, `[Brakes]`, `[Brake Lights]`, `Rear [brake]`, etc. (capitals don't matter).
They turn red whenever the wheels really brake: [S] (not while reversing), [Space], the rolling brake in Skid, and while
the parking brake (P) is on. Otherwise LCDs are black and lights are off. Text on an LCD stays. Works with Sherpa On or Off [Num7].
Take a block out of the group and it gets back the colour it had when it joined, unless you have reloaded the world since.

**All wheels drive**, as in the stock game, in every steering mode. (Automatic AWD, which drove the rear wheels and brought the
front in on slip, was removed: in a climb test it was about 3x slower to full speed than stock.) With Sherpa On, a vehicle that
bogs down on a hill gets extra motor torque, and wheelspin is held back (traction control).

### Pathfinder (how to use it)

Pathfinder is a terrain navigation & GPS system. It navigates a safe path to drive and warns about dangerous ground. It only gives advice, it never steers for you. It finds terrain hazards, not flora: the route is laid once
around holes, drops, cliffs and slopes your vehicle can't take, and steering between flora
is left to you. The line only changes for unforeseen terrain or when you leave the route.

**It is a terrain GPS, not a road navigation system.** There are no roads out here, so there can be many ways to a destination.
The line shows a way that suits your vehicle, and it may go the long way round to stay on safer ground. The markers show you the
rest: red is dangerous, yellow is difficult. If you see a way you like better, take it: leave the line and Pathfinder plans a new one
from where you are. To steer the route yourself, add a GPS point as a stop along the way you want to go.

1. Sit in any wheeled vehicle and press [Num1]. A new vehicle starts with Pathfinder Off; [Num1] sets it up, with Sherpa left OFF.
2. **Warnings work whenever Pathfinder is ON**, with or without a destination, ahead of you and in a 200 m circle
   around the vehicle. Holes, sinkholes, cliffs, big drops and steep banks get:
   - a red line along the top edge,
   - a faint red net hung from that line like a curtain, at most 100 m down and fading out toward the bottom (steep banks too),
   - white guard posts (2.5 m high, about every 4 m) along the edges (hills hide them like any solid object); [Num*] turns them off and on,
   - edges lower on the same cliff are not marked while you are well above them, and nothing is marked on ground so far below you that you could only fall to it; at that level it is marked as usual (the route always avoids it),
   - a net laid over a whole rock like a blanket, with one red line round its foot (rocks up to about 60 m across),
   - a dashed amber outline round difficult ground: a climb that may need a run-up, or a steep side slope to cross with care (past 70 % of its
     sideways tipping angle; with no easier way the route may cross it up to 80 %, in orange). Each outline is drawn whole, also beside red ground, and on hillsides below you that can be reached without crossing red,
   - a "CAUTION ... Ahead" notice (Drop, Hole, Steep bank or Boulder; the nearest one only) when your route passes within 5 m of one, or when one is straight ahead and you have no route,
     have left it or are driving away from it. It goes away while you are parked and comes back at once if you
     drive off towards the hazard.
   The markers are drawn once and stay still. Those first seen from far away may sharpen once when you get closer (inside
   about 80 m); after that they change only where the ground itself changes, for example when you dig. The limits they
   go by are fixed per vehicle and measured again only when you change its blocks or cargo.
3. **To get a route:**
   - Make a GPS point where you want to go (map: click to add one), or use one you already have.
   - While seated, open the map, find the GPS list and click your point.
   - A Pathfinder question appears ("Set Pathfinder route to ...?"). Click Yes.
     With a route already set you can choose Add as Stop or Go There Instead (up to 10 stops).
     Closing the map (Esc) with a question open cancels it; the route stays as it was.
   - "Route Ready" when the route is planned.
   - If there is no safe way to the destination, no line is drawn and you see "No Safe Route to ...". Your destination and
     stops are kept, the hazard warnings stay on, and Pathfinder tries again each time you have driven another 100 m.
     The route may double back or go a long way round, but only when that gets you there.
4. **Follow the line:**
   - Green = easy ground. Orange = harder (steeper or rougher, but your vehicle can do it).
   - Dashed pale blue further on = the long route, not yet scanned up close. Subject to change as necessary.
   - Cyan pole = your destination.
   The line stays put on the ground; it does not swing around when you steer.
5. **If you leave the line** by more than 50 m, or a hazard blocks it, you see
   "Recalculating..." and a new line.
   While there is no safe way, a dimmed "No Safe Route - Use Caution" stays on screen until one is found.
   After 3 tries without getting closer it shows "No Safe Route" with the reason, then a dimmed "No Safe Route - Use Caution" stays on
   screen until a route is found. It is advice: you can still drive on.
6. **Stops** (added with Add as Stop): at each stop "Arrived … Press [Num2] to continue" shows and
   Pathfinder waits. [Num2] continues to the next stop; [Num0] skips a stop or cancels leaving.
7. **To finish:** within 100 m of a stop or the destination, Pathfinder switches to a detailed route right up to
   the point and stops re-planning the long route. "Arrived" shows within 30 m of the target. To stop early, click the same GPS point
   on the map again and answer Yes to "Stop Pathfinder route to ...?".

Currently, only your own GPS points can be picked (not mission or system markers).

#### Legend: what the lines and posts mean

| In the world | What it is | What it means |
|:---:|---|---|
| ![green line](docs/legend/route-easy.svg) | **Green line** | Your route, easy ground |
| ![orange line](docs/legend/route-hard.svg) | **Orange line** | Your route, harder ground (steeper or rougher, but your vehicle can do it) |
| ![dashed pale blue line](docs/legend/route-far.svg) | **Dashed pale blue line** | The long route, not scanned up close yet, so it may change |
| ![tall cyan pole](docs/legend/destination.svg) | **Tall cyan pole** | Your destination |
| ![thin cyan pole](docs/legend/stop.svg) | **Thin cyan pole** | A later stop |
| ![red line](docs/legend/hazard-edge.svg) | **Red line** | Danger: the edge of a hole, cliff, big drop or steep bank |
| ![dark red net](docs/legend/hazard-net.svg) | **Faint red net** | The wall below that edge (at most 100 m down, fading out) |
| ![white posts](docs/legend/guard-posts.svg) | **White posts** | Guard posts along the edge, so you see it sooner ([Num*] on / off) |
| ![net over a rock](docs/legend/rock-net.svg) | **Net over a rock** | A big rock: drive around it |
| ![dashed amber outline](docs/legend/difficult-climb.svg) | **Dashed amber outline** | Difficult ground: a climb that may need a run-up, or a steep side slope |

On the minimap [Num4] (needs Pathfinder On): white arrow = you, grey = where you have driven, green / orange = the route,
thin orange = the long route, cyan dots = stops and destination, red lines = edges and rocks within 200 m, dashed amber = difficult ground,
red dots = hazards you passed earlier. With very many hazards the farthest ones are left off the minimap.

#### How steep a route may climb

Pathfinder works out how steep a vehicle can climb from its weight, wheel torque and wheel size (the
[Num9] panel shows it: "Pathfinder plans climbs up to ..."). The route also stays inside the angles where
the vehicle's centre of gravity would tip it over: climbs at most 90 % of the backward flip angle, descents
at most the forward flip angle (never over 35°), and side slopes at most 70 % of the sideways tip angle.
The long-range (dashed pale blue) plan uses 80 % of the climb limit, because its coarse grid can hide
short steep bits. The limits assume firm ground; they don't know sand from rock.

### Specs & Metrics [Num9]

![The Specs & Metrics panel after a drive](docs/specs-metrics.webp)

- **Lagometer** (top, for testing): a line graph of frame time, Pathfinder scan time and draw time. Its headline says
  whether lag comes from Sherpa (and which part: ray scanning, route planning, hazard search, hazard shapes
  or drawing) or from outside Sherpa (game / graphics).
- **Vehicle Specs**: weight, centre of mass height above the ground, your own suspension stiffness, the tip limits
  (sideways, nose up, nose down), the warning and assist angles, and the climb limit Pathfinder plans with.
- **Sherpa Detected and Activated - This Session**: bars counting what Sherpa did this game session -
  Safety (skids caught, tip saves), Hills (descents held, climbs helped),
  Navigation (hazards avoided, stops reached, km on route).
- **What It Lets You Do, by Steering Mode**: per mode, climbs made / tried, the steepest climb and controlled descent,
  incidents per 10 km, how much of the downhill driving stayed in control, seconds stuck per km, and how much of the time
  the wheels gripped under throttle. A climb counts when it is 10° or steeper over at least 10 m. A mode fills in after
  50 m of driving in it.
- The tip limits are for standing on a slope; fast cornering and bumps tip a vehicle sooner.

### Physics Overlay [Num6]

For building and checking vehicles: shows where a vehicle's centre of mass is. It only shows; it changes nothing.
Works on any vehicle or grid, also half-built and not set up. Only the main grid counts (turrets and other subgrids not).

- **The symbol**: a round dot in black and white quarters with a dark rim and a faint halo, readable on any paint or ground.
  On foot it is a flat, slightly see-through screen symbol on the vehicle: it grows as you walk closer, from about 24 px far away to at most about 64 px (at 1080p).
- **On foot**: the symbol at the centre of mass of the vehicle you look at, visible through the blocks. It stays
  on that vehicle until you look at another one. On foot a short Key Panel is always shown with [Num6]; with the overlay on, [Num9] opens the Vehicle Specs of
  that vehicle (weight, centre of mass height, tip limits, climb limit), updating as you build. Tip limits need wheels on both
  sides, front and back.
- **Seated**: the symbol shows in both Gauge pictures (rear view: left / right and height; side view: forward / back and height).
  No dot in the world.

### HUD size (with GPS HUD Control)

With SE2 - GPS HUD Control loaded, Sherpa's panels (Key Panel, the left panel with Lagometer, Vehicle Specs and Sherpa Metrics,
the on-foot Key Panel) and the on-foot CoM symbol follow its HUD size (100 / 75 / 50 %), each shrinking towards its own edge.
The Gauge keeps its size. Without GPS HUD Control everything stays at 100 %.

Sherpa's panels and the CoM symbol follow the game's own HUD: they hide whenever the game hides its HUD (Esc menu,
dialogs such as Exit To Windows, loading / unloading screens, and the game's hide-HUD key).

## Known limits

- Prototype: single player only unless stated otherwise. Has not been tested in Multiplayer at this time.
- A new steering mode [Num5] takes effect with your next steering or throttle input.
- Trailers are not compatible because they are subgrids.
- Wheel suspension is not modified from normal while [SPS] is active.
- Vehicles can still flip forwards, backwards or sideways. Speed, terrain, turns, etc. still count!
- Hills/crests taken too fast can launch the vehicle and potentially crash.
- Pathfinder doesn't check belly clearance: a very wide or low vehicle can ground out on terrain and is not subject to special pathing.
- Pathfinder scans the ground in detail within 200 m. Further out it plans from the planet's original ground, so terrain modifications show only when you get closer.
- Runs on Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\Drivetrain\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## License

MIT, see `LICENSE` (`LICENSE.txt` in the zip): use, change and share it, and keep the copyright line and the licence text.

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

Special thanks to SRSalisbury, whose [SE2ShipExport](https://github.com/srsalisbury/SE2ShipExport) made the vehicle picture on the Gauge
possible. It came out so much better than before! The code that reads block shapes is based on it, MIT licence - see
`BlockShapes-LICENSE.txt`.

The code in `SE2Core` comes from Keen Software House's prototype-engineers skill, also MIT licence - see
`SE2Core/LICENSE.txt` (`SE2Core-LICENSE.txt` in the zip).

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
