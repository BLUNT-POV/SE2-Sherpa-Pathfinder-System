# Sherpa/Pathfinder System [SPS]

## What it does

SPS is a Space Engineers 2 plugin for wheeled vehicles. **Sherpa** upgrades the drivetrain with five steering modes (Front, Rear, All Wheel, Crab, Skid), a tipping gauge built from your vehicle's real centre of mass, smarter braking and automatic AWD. **Pathfinder** is a terrain navigation & GPS system: it plans a safe route to your GPS stops around holes, drops, cliffs and slopes your vehicle can't take, and shows it on screen and on a minimap. It only advises; you always steer.


## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

Unzip into `C:\Games\SPS`, or into your existing plugins folder if you already have one. Then run it one of two ways:

- **Option 1: double-click `launch.cmd`** in that folder. It finds Space Engineers 2 through Steam and
  starts it with the plugin. If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"`
  once in PowerShell.
- **Option 2: start from Steam.** Right-click Space Engineers 2 in your Steam Library > Properties >
  Launch Options, and add `-plugins:"C:\Games\SPS\SE2Drivetrain.dll"` (if you used your own plugins folder, put its path there instead).

**Using GPS Control and Sherpa together from Steam?** Put both in one `-plugins:` entry with a `;` between them.
With two separate entries, only the first plugin starts.
`-plugins:"C:\Games\GPSControl\SE2GPSControl.dll;C:\Games\SPS\SE2Drivetrain.dll"`

In game: load a world, sit in a wheeled vehicle's seat and press [Num7] to set it up (see SPS Keys below), then drive it.

## Overview

### SPS Keys

- [Num7] - Sherpa ON / OFF; in a new vehicle it sets the vehicle up
- [Num5] - next steering mode of the vehicle you are driving (Sherpa ON)
- [Num6] - AWD AUTO / LOCK
- [Num8] - Gauge (Inclinometer) and Key Panel show / hide
- [Num9] - Specs & Metrics panel (see below)
- [Num1] - Pathfinder on / off
- [Num2] - continue to the next stop
- [Num0] - skip stop / cancel leaving
- [Num3] - show/hide the route info card
- [Num4] - minimap on / off; [Num+] / [Num-] zoom (250 m, 500 m, 1 km, 2 km)
- [Space] - brake (see below)

![The Key Panel with Sherpa and Pathfinder ON](docs/key-panel.png)

### Sherpa (drivetrain)

*Drivetrain overhaul for Space Engineers 2.*

Sherpa is the drivetrain half of the plugin. It adds the ability to change steering to the following settings: 

- **Front** - Front wheel turning, standard drive.
- **Rear** - Rear wheel turning, forklift style.
- **All Wheel** - Front, mid shift, and rear wheel turning enabling tighter turning radius.
- **Crab** - All wheels turn the same direction for angled drive.
- **Skid** - Skid steering enabling pivot by rotating wheels in opposite direction. Like tank treads.

![The five steering modes seen from above: Skid, Front, Rear, All Wheel and Crab](docs/steering-modes.webp)

[Num5] cycles the modes in this order (Sherpa ON [Num7]); every vehicle starts in Front.

Vehicles you don't set up drive exactly like the stock game, except that [Space] brakes (see below). Every vehicle starts stock, with Sherpa [Num7] and Pathfinder [Num1] OFF. On a vehicle that was never set up, a [Num8] "Key Panel: show" button stays on screen (it fades when not used); press it to see the keys and choose. A vehicle is set up as soon as Sherpa [Num7] or Pathfinder [Num1] is switched on ([Num1] leaves Sherpa OFF), by assigning the [SPS] tag to the control seat you are sitting in. It can be reassigned by clearing the tag and switching Sherpa on from a different seat. Only one seat can be the driver seat.

To keep a vehicle stock turn off Sherpa [Num7]

**The Gauge (Inclinometer)** ([Num8] show / hide): a roll and pitch dial at the bottom centre of the screen. Sherpa scans the vehicle and finds where its centre of mass really sits against its wheels, giving its own tipping limit to each side and nose up / down. A heavy side or a heavy rear shows as a lower limit that way. The dial's green / amber / red zones and its pointers use those limits. CAUTION (70 % of the limit), DANGER (90 %) or CRASH DETECTED appears above the dial only in trouble, with ROLL and PITCH numbers below. It works parked.

![The Gauge: level on the left, CRASH DETECTED on the right after rolling 150 degrees to the left](docs/gauge.png)

**The icon**: a rear view on the roll arc and a side view on the pitch arc, tall or low, picked from the scanned shape. Rebuild the vehicle and it rescans by itself once the build holds still for 2 seconds; a power off and on (Y) rescans too. The icon never changes while driving.

**Anti-roll**: gauged in the Inclinometer [Num8], based on the centre of gravity of the current vehicle. Suspension is not modified.

**New Braking Features** (Sherpa ON [Num7]):
- **Hill descent**: hold [Space] on a slope to keep your speed down (in Skid the rolling brake does it).
- **Hard turn in Skid**: steering held too long above the vehicle's turn speed slows it down ("HARD TURN - SLOWING").
- **Downhill turns in Skid** faster than the hill-descent speed brake first.
- **Anti-lock**: a wheel that locks gets its brake eased so it keeps steering.
- **Rolling brake** in Skid: letting go of the throttle slows you down.

**[Space]**: with Sherpa ON [Num7], hold [Space] for a soft brake (with hill descent on slopes).
In Skid, [Space] does not brake: the rolling brake slows you when you let go of
the throttle. With Sherpa OFF [Num7], or on a vehicle you never set up, [Space] is a plain full brake. P stays the parking brake.

**Automatic brake lights**: on any wheeled vehicle (no [SPS] needed), put LCDs, lights or both in a block group and name the group `[Brake]`, `[Brakes]`, `[Brake Lights]`, `Rear [brake]`, etc. (capitals don't matter).
They turn red whenever the wheels really brake: [S] (not while reversing), [Space], the rolling brake in Skid, and while
the parking brake (P) is on. Otherwise LCDs are black and lights are off. Text on an LCD stays. Works with Sherpa ON or OFF [Num7].
Take a block out of the group and it gets back the colour it had when it joined, unless you have reloaded the world since.

**Automatic AWD** [Num6]: [SPS] vehicles drive on the rear wheels; the front wheels join by
themselves when the rear slips or the vehicle is stuck, and drop out again 3 s later. Skid always drives all wheels. [Num6]
switches between AUTO and LOCK (all wheels always). The lamp under the dial [Num8] shows AWD AUTO (rear
drive), AWD (front engaged) or AWD LOCK.

### Pathfinder (how to use it)

Pathfinder is a terrain navigation & GPS system. It navigates a safe path to drive and warns about dangerous ground. It only gives advice, it never steers for you. It finds terrain hazards, not flora: the route is laid once
around holes, drops, cliffs and slopes your vehicle can't take, and steering between flora
is left to you. The line only changes for unforeseen terrain or when you leave the route.

1. Sit in any wheeled vehicle and press [Num1]. A new vehicle starts with Pathfinder OFF; [Num1] sets it up, with Sherpa left OFF.
2. **Warnings work whenever Pathfinder is ON**, with or without a destination, ahead of you and in a 200 m circle
   around the vehicle. Holes, sinkholes, cliffs, big drops and steep banks get:
   - a red line along the top edge,
   - a dark red net hung from that line down the wall, showing its shape (the nearest 12 edges; steep banks get the line only),
   - white guard posts (2.5 m high, every 4 m) along the edges (hills hide them like any solid object),
   - a net laid over a whole rock like a blanket, with one red line round its foot (rocks up to about 60 m across),
   - a dashed amber outline round a difficult climb: steeper than this vehicle climbs steadily, so it may need a run-up,
   - a "CAUTION ... ahead" notice (Drop, Hole, Steep bank or Boulder; the nearest one only) when your route passes within 5 m of one, or when one is straight ahead and you have no route,
     have left it or are driving away from it. It goes away while you are parked and comes back at once if you
     drive off towards the hazard.
3. **To get a route:**
   - Make a GPS point where you want to go (map: click to add one), or use one you already have.
   - While seated, open the map, find the GPS list and click your point.
   - A PATHFINDER question appears ("Set Pathfinder route to ...?"). Click YES.
     With a route already set you can choose ADD AS STOP or GO THERE INSTEAD (up to 10 stops).
   - "ROUTE READY" when the route is planned.
4. **Follow the line:**
   - Green = easy ground. Orange = harder (steeper or rougher, but your vehicle can do it).
   - Dashed pale blue further on = the long route, not yet scanned up close. Subject to change as necessary.
   - Cyan pole = your destination.
   The line stays put on the ground; it does not swing around when you steer.
5. **If you leave the line** by more than 50 m, or a hazard blocks it, you see
   "RECALCULATING..." and a new line.
6. **Stops** (added with ADD AS STOP): at each stop "ARRIVED … Press [Num2] to continue" shows and
   Pathfinder waits. [Num2] continues to the next stop; [Num0] skips a stop or cancels leaving.
7. **To finish:** within 100 m of a stop or the destination, Pathfinder switches to a detailed route right up to
   the point and stops re-planning the long route. "ARRIVED" shows within 30 m of the target. To stop early, click the same GPS point
   on the map again and answer YES to "Stop Pathfinder route to ...?".

Currently, only your own GPS points can be picked (not mission or system markers).

#### Legend: what the lines and posts mean

| In the world | What it is | What it means |
|:---:|---|---|
| ![green line](docs/legend/route-easy.svg) | **Green line** | Your route, easy ground |
| ![orange line](docs/legend/route-hard.svg) | **Orange line** | Your route, harder ground (steeper or rougher, but your vehicle can do it) |
| ![green arrow](docs/legend/edge-arrow.svg) | **Green arrow at the screen edge** | Your route is out of view, that way |
| ![dashed pale blue line](docs/legend/route-far.svg) | **Dashed pale blue line** | The long route, not scanned up close yet, so it may change |
| ![tall cyan pole](docs/legend/destination.svg) | **Tall cyan pole** | Your destination |
| ![thin cyan pole](docs/legend/stop.svg) | **Thin cyan pole** | A later stop |
| ![red pole](docs/legend/no-way.svg) | **Tall red pole** | No way through: the route ends here |
| ![red line](docs/legend/hazard-edge.svg) | **Red line** | Danger: the edge of a hole, cliff, big drop or steep bank |
| ![dark red net](docs/legend/hazard-net.svg) | **Dark red net** | The shape of the wall below that edge |
| ![white posts](docs/legend/guard-posts.svg) | **White posts** | Guard posts along the edge, so you see it sooner |
| ![net over a rock](docs/legend/rock-net.svg) | **Net over a rock** | A big rock: drive around it |
| ![dashed amber outline](docs/legend/difficult-climb.svg) | **Dashed amber outline** | A difficult climb: may need a run-up |

On the minimap [Num4] (needs Pathfinder ON): white arrow = you, grey = where you have driven, green / orange = the route,
thin orange = the long route, cyan dots = stops and destination, red lines = edges and rocks within 200 m, dashed amber = difficult climbs,
red dots = hazards you passed earlier.

#### How steep a route may climb

Pathfinder works out how steep a vehicle can climb from its weight, wheel torque and wheel size (the
[Num9] panel shows it: "Pathfinder plans climbs up to ..."). The route also stays inside the angles where
the vehicle's centre of gravity would tip it over: climbs at most 90 % of the backward flip angle, descents
at most the forward flip angle (never over 35°), and side slopes at most 70 % of the sideways tip angle.
The long-range (dashed pale blue) plan uses 80 % of the climb limit, because its coarse grid can hide
short steep bits. The limits assume firm ground; they don't know sand from rock.

### Specs & Metrics [Num9]

- **LAGOMETER** (top, for testing): a line graph of frame time, Pathfinder scan time and draw time. Its headline says
  whether lag comes from Sherpa (and which part: ray scanning, route planning, hazard search, hazard shapes
  or drawing) or from outside Sherpa (game / graphics).
- **VEHICLE SPECS**: your own suspension stiffness, the tip limits (sideways, nose up, nose down), the
  warning and assist angles, and the climb limit Pathfinder plans with.
- **SHERPA DETECTED AND ACTIVATED - this session**: bars counting what Sherpa did this game session -
  Safety (skids caught, tip saves), Hills (descents held, climbs helped), Traction (auto AWD on),
  Navigation (hazards avoided, stops reached, km on route).
- **WHAT IT LETS YOU DO, by steering mode**: per mode, climbs made / tried, steepest climb, incidents per
  10 km, downhill control, stuck time and grip. A mode fills in after 50 m of driving in it.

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

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
