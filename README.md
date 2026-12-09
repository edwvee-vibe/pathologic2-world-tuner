# World Tuner for Pathologic 2

Pathologic 2 has an extremely dense fog that gets right in your eyes, and a short draw distance even with every
setting at maximum. The main goal of this [BepInEx](https://github.com/BepInEx/BepInEx) mod is to let you push the fog
back (this is not Silent Hill) and to fix the draw distance. Besides that, it lets you edit other hidden parameters to
fine-tune the world.

It does this by opening up the game's own hidden settings in an in-game window (**F6**) and tries not to invent things:
almost everything it changes is a value the game already has (weather templates, camera draw distances, house loading
distances, crowd and lamp settings and so on), just not exposed in the menu.

**Help with presets and research of the settings is welcome.** The author tried to find compromise values for the fog
and the draw distance, but there are many parameters, not all of them are clear-cut, raising them can hurt the frame
rate and its stability a lot, and there was no way to test on weaker hardware. On installation the fog and the draw
distance are set to the **Enhanced** presets; on a powerful computer the author suggests trying **Enough fog** and
**Enough far**. **Game** on any tab brings back the game's values. The grey post-filter of low stamina is off by default
(Screen Effects tab): low stamina is the norm in this game, so the effect only gets in the way of enjoying the picture.

**It also fixes a lighting bug of the game itself: props in houses that look flat-white**, as if highlighted for
interaction (boarded windows, crates, furniture). The game (on Unity 2022) never rebuilds the light probes of the house
scenes it streams in, so interior props can get the light of some other place (in a test: railway carriages across the
town). The mod rebuilds them on a worker thread when you enter or leave a house: it costs a few hundredths of a
millisecond on the main thread. On by default. Longer draw distances make the bug more likely, as more scenes with light
probes get loaded from the street. See *Interior lighting* below.

**It also fixes the near rain missing in parts of the town, especially in the steppe.** The game places each falling
drop with a ray that hits only some objects (paving, porches, roofs), not the ground, so over bare ground the drops are
put deep underground and are not seen at all, and the rain shows only in patches. With the fix they land on the ground
and on the landmarks too. On by default. See *Rain look* in *Weather* below.

**It also improves ambient occlusion and adds it to NPC skin.** The game's SSAO runs at its lowest quality, and it never
reaches skin at all: faces, hands and the bare bodies of half-dressed characters use a skin shader that is drawn after
the pass the occlusion goes into, so NPCs often look too flat, especially in overcast weather. The mod raises the SSAO
quality and draws its own subtle occlusion on all skin and only on skin (eye sockets, the nose, the neck under the
collar, arms against the body, knees), keeping the skin tone as it is in the game. On by default. See *Render
quality* below.

The mod also gives a better **free camera** (**F9**) than the developers' one, and can **record a walk and play it
back** (**F11** / **Shift+F11**) for repeatable comparisons of settings.

Everything is changed in memory at runtime. The mod does not modify game files, and saves stay clean.

## Features

- **Interior lighting fix**: flat-white props in houses (the game's light probes are rebuilt on entering a house). On by default.
- **Fog**: density, start distance, height fog level and sky haze, one setting for every weather or a separate one for
  each weather; volumetric light can be kept as in the game; compensation for infected districts.
- **Draw distance**: how far objects, trees and people are drawn, how far real houses and districts are loaded,
  LOD bias, shadow distance, grass, terrain detail.
- **Weather**: switch to any of the game's weathers, lock the weather against the game's scripts, wet or dry streets.
- **Sky**: clouds, day and night light, sun, moon and stars, colours; the town's latitude, longitude, time zone and date.
- **Life & lights**: street crowds, lamps, the player's lantern, birds, falling leaves.
- **Free camera** (**F9**) and **image** (post-processing): fly with the world stopped or running, houses load around
  the camera, depth of field, the engine's colour filters (exposure, contrast, saturation, white balance, bloom,
  vignette, chromatic aberration and more).
- **Render quality**: what the game's graphics menu only switches on and off: ambient occlusion samples, radius and
  blur, contact shadow rays, the sun's shadow map size and soft-shadow samples, volumetric light samples, 16x anisotropic
  filtering, ambient occlusion on NPC skin (faces, hands, bare bodies); an A/B button and the frame time to see what each gives and costs.
- **Memory & loading**: hitch monitor, a recorder of what the game loads while you walk, the game's memory cleanup, garbage collector, loading and texture streaming.
- **Route recording and playback** (**F11** / **Shift+F11**): the same walk, with doors, again and again, optionally
  with the load recorder and as unattended runs that load a save by themselves.
- Also: **time of day**, **physics rate** (30 Hz in the game, 5-1000 Hz), **update rates** (the sun and its shadows,
  weather changes and birds move every frame instead of 5/5/30 times a second), player movement speeds (faster than the game
  switches physics to 120 Hz, on by default), a smoother stop when
  running ends (off by default) and no field-of-view kick on landing after a jump (removed by default).

**Presets** on the Fog, Distance, Sky, Life & Lights, Memory & Loading, Render Quality tabs and for the image: a drop-down with
built-in presets and your own, saved as shareable text files in `BepInEx\config\pathologic2-world-tuner-<tab>-presets\`.
Any preset except *Game* can be deleted (built-in ones are hidden and come back with *Restore built-in*).

## Requirements

- **Pathologic 2** for Windows. Written for game versions 2.1.31563 and 2.1.31648 (Unity 2022.3).
- **BepInEx 5, 64-bit (x64)**, tested with 5.4.23. BepInEx 6 is not supported.

## Installation

1. Install BepInEx 5 x64 into the game folder (next to `Pathologic.exe`) and start the game once.
2. Extract `Pathologic2WorldTuner-<version>.zip` into the game folder (or build it from source, see below). The plugin
   ends up in `BepInEx\plugins\pathologic2-world-tuner\Pathologic2WorldTuner.dll`.
3. Start the game. `BepInEx\LogOutput.log` should contain a line like
   `Pathologic 2 World Tuner 1.3.0: MenuKey=F6, Fog.Mode=Global`.

To uninstall, delete the `BepInEx\plugins\pathologic2-world-tuner` folder.

## Usage

Press **F6** to open or close the window (Esc also closes it). While it is open the game gets no mouse or keyboard input.
Every slider has a **Game** button that returns the game's value. Settings are saved to
`BepInEx\config\pathologic2.worldtuner.cfg` and applied on every start; weather and time of day are one-off actions.

### Fog

Pushes the game's fog back. Presets: *Game*, *Enhanced* (the default), *Enough fog*, *No fog*, *Thick*. The fog in the
main menu and in the town behaves somewhat differently, so judge a setting in the town.

**Infected districts**: the plague particles and haze of infected districts are noticeable only with the fog on, and
the game has no fog of its own for them. So there are settings to compensate: by default the fog goes back to the
game's inside an infected district (fading in and out over 5 s) and the plague veil is a little stronger (x1.1); there
are also ground fog there and multipliers of the plague particles and the veil.

**Rain**: with a lighter fog the rain is also hard to see, as its far part shows mostly against the fog. Its settings are
on the Weather tab (*Rain look*). The cheapest fix is to bring the far rain curtain as close to the player as it goes.

Every weather has its own fog (density, start distance, height) and sky haze. Modes:

- **Off**: as in the game.
- **Global**: one set of multipliers and offsets applied to every weather.
- **Per weather**: a separate set for each weather. Buttons copy a setting to all weathers or take it from Global.

| Setting | Meaning |
|---|---|
| Density | Multiplier of the fog density. 0 = no distance fog. |
| Start distance | Meters added to where the fog starts: no fog closer than this, the far view stays hazy. |
| Height fog level | Level up to which the height fog lies (60 m in the game). |
| Sky haze | Multiplier of the weather's "fogginess" (hazy horizon). |
| Keep volumetric light | The game scales light shafts with the fog density. On: they stay as in the game whatever the density. |
| Fog shader | Multipliers of the camera's fog shader (distance and height parts) and switches to turn either part off. |

The mod edits the weather templates in memory, so the change shows at once and also applies to weathers the game
switches to later. Saves store only which weather is active, not the fog values.

### Draw distance

The author noticed that for the same house several settings matter, depending on where the house is relative to the
player (drawn as an object, as a district proxy, or loaded as a real house). The settings still need research and
tuning. The easiest way to see a difference is to climb one of the Stairs into the Sky and switch the fog off.

What limits the view in Pathologic 2 is not the LOD setting:

- most objects (trees, fences, house facades, people) are cut at **150 m** by per-layer camera distances;
- real houses are separate scenes, loaded at **30–95 m** (special buildings up to 200 m); farther away you see
  low-poly district proxies;
- grass is drawn to 30–50 m, the sharp ground texture to 20 m.

| Group | Sliders |
|---|---|
| Rendering | Objects/trees/people, infection decals, interiors, key buildings and proxies, terrain, camera far clip |
| World streaming | Houses, landmark buildings, districts (multipliers of the load/unload distances), load distance while indoors |
| Detail | LOD bias, shadow distance, grass, sharp ground texture distance, terrain mesh error, reflection distance |

Presets **Game / Enhanced / Enough far / Max** set the whole tab at once (*Max*: every slider at its maximum, very
heavy). Streaming sliders apply when released: larger values
load more houses at once, which costs CPU time and memory and causes hitches while walking. Start with Houses x2–3.

### Interior lighting

At the bottom of the Distance tab. Props in houses that are not baked into the lightmaps (boarded windows, crates,
furniture, small things) are lit by the light probes of the house scene. When a scene is loaded additively, Unity 2022
does not rebuild the probe set by itself: it raises `LightProbes.needsRetetrahedralization` and waits for the game to
call `LightProbes.Tetrahedralize`, which Pathologic 2 never does. So the props keep the probes of whatever scene was built
last, somewhere else in the town, and look flat-white. Only interiors have light probes (the streets have none), and
interiors load through their doors, so this happens on entering a house.

- *Rebuild light probes after every scene change* (`[LightProbes] RebuildOnChange`, on): rebuild in every frame in which
  a scene with light probes was loaded or unloaded, in practice on entering or leaving a house.
- *On a worker thread* (`Async`, on): `TetrahedralizeAsync`. Measured: about 19 ms in the background for ~2000 probes of
  a house, 0.05 ms on the main thread; for 2-3 frames after the door the props keep the old light (not visible in tests).
  Off: synchronous, about 13 ms on the main thread on each entry.
- *Rebuild now* does it once; the window shows the probe count and the last rebuild time. `LogEvents` writes every
  rebuild to `LogOutput.log` (`Light probes rebuilt (...): 1889 probes, async: ready after 18.5 ms / 2 frame(s) ...`).

### Weather

Switch the weather.

Works like the game's console command `change_weather`: the picked weather is blended in on the base weather layer
over the chosen time. The game's scripts keep changing the weather on their own schedule, so the next scripted change
replaces it. The window also shows the four weather layers (base, planned events, district, cutscene) and their weights:
when an upper layer is active, it covers the base layer.

Below the layers:

- **Weather lock** (not saved): *Base layer* stops the game's scripts from changing the everyday weather; *All layers*
  also blocks storms and district or cutscene weather and their weights. The weather you pick in the window still works,
  and loading a save still restores its weather.
- **Wet streets**: *Fixed* holds the ground wetness and the puddles at the chosen levels, with or without rain.
- **Rain look**: the game draws rain in two parts. The *far curtain* is a streak texture over everything farther than
  25 m (fading in up to 50 m, a finer layer up to 100 m), tinted by the sky light; it is what shows against fog, and with a
  lighter fog its start can look like a band. Its opacity, lightness (colour multiplier: against a dark background it looks
  almost like opacity) and start distance (from 0.5 m; a tick on the slider marks the game's 25 m) can be changed.
  *Near drops* are the falling streaks and splashes within ~25 m: opacity and density. **Density costs frame rate**: every
  drop is a ray cast when its mesh is rebuilt (one of 64 meshes each frame) and is drawn as 9 vertices. On a weak computer,
  near drops density at 0 wins a little frame rate; the missing near rain can be made up for by bringing the far curtain
  right up to the player.

  **Fix patchy near rain** (on by default, `[Rain] FixPatchyDrops`). Without it the near rain is missing in parts of
  the town, most of all in the steppe.
  - *How the game places a drop.* It picks a random spot within 25 m of the camera and casts a ray down to it from 87.5 m
    above (tilted by the wind) to find what the drop hits. The drop then falls from 50 m above that point down to it and
    splashes there.
  - *Why some drops are lost.* The ray only checks the colliders on the layers in the rain's layer mask, and the game's
    mask holds just one layer, *Default*. Paving, porches, roofs, fences and many props are on it. The ground of the town
    is not: it is a terrain collider on the *Terrain* layer. The landmarks are on *Key Building*. Over bare ground the
    ray finds nothing, and the game puts the drop's end 87.5 m below the camera. Falling from 50 m above that point, the
    drop stays at least 37.5 m underground all the way down: neither its streak nor its splash is ever seen. So the near
    rain falls only where something with a Default collider happens to be underfoot, and nowhere else. Paved streets
    and yards break up into patches; the steppe, which is almost all bare terrain, has hardly any near rain at all.
  - *The fix* adds the *Terrain* and *Key Building* layers to the rain's layer mask, so the drops land on the ground and
    on the landmarks as well, with splashes everywhere. The number of rays stays the same, so it costs nothing. It
    takes about a second to show, as the game rebuilds one of its 64 drop meshes per frame. Turned off, the game's mask
    comes back.

### Sky

The sky editor: multipliers on top of the game's weathers and the town's place and date for the sun, moon and stars.
Its effect on the look and on performance has not been researched.

Multipliers on top of every weather (the game keeps blending the weathers as usual): cloud coverage, opacity,
brightness, size, sharpness, light through clouds, colour and glow; for day and for night separately the sun- or
moonlight, ambient light, shadow strength, sky reflections, sky brightness and contrast (day also Rayleigh, Mie and the
glow around the sun); sun, moon and star size and brightness; warmth and saturation of the light, sky, ambient light, fog
and clouds; rain strength and wind (cloud drift). Moonlight x6–x10 gives clearly lighter nights.

**Where and when**: the game puts the town at 52° N, 85° E with clocks at UTC+8 and starts the sky on 15 August 1915.
The tab changes the latitude, longitude, time zone and shifts the sky's date, and shows today's dawn and dusk.
The tab's presets include *Noon at 12:00* (time zone = longitude / 15), *White nights*, *Polar day*, *Polar night* and
*Equator*. Only the sky moves: street lamps, crowds and quests follow the clock, not the sun.

### Life & lights

The world around the player: street crowds, lamps, the player's lantern, birds and leaves. The author has not looked
closely at how these settings affect performance.

- **Street crowds**: passers-by appear in a ring 50–75 m around the player and are removed beyond 100 m, at most 500 at
  once. With a longer draw distance they pop up in plain view; moving the ring farther hides that, but points inside the
  inner radius stay empty until you walk away. More distance means more NPCs at once (CPU). Works in a running game only.
- **Street lamps**: lamps drop their shadows beyond 15-25 m and dim with the distance to the camera; both distances can be
  multiplied. Point-light shadows are expensive: x2 and above may cost a lot of GPU time in lit streets.
- **Lantern** (two point lights): range, brightness, colour warmth, shadows (Game / Off / Hard / Soft).
- **Birds**: number of birds per flock (birds are added or removed one at a time). Each bird costs some CPU.
- **Falling leaves**: rate and radius around the player.

### Free camera

The game has a free flight mode through the console, but when you fly away from where you were, the world stops loading
around the camera, and it cannot stop the world. This camera can do both, and the Free Camera & Image tab also has the
engine's built-in colour filters (see *Image*).

Press **F9** (or the button on the Free Camera & Image tab) during normal play. WASD moves, Q/E go up and down, the mouse looks,
Shift and Ctrl change the speed, the wheel sets the speed, +/- zoom, Z/C roll, R levels the camera, H shows or hides the
interface, Esc leaves. Close the mod's window to fly. By default the world stops (game speed 0), the interface and the player's
hands are hidden; all three are switches. The camera uses the game's own slot for the developers' fly camera, so the
player stands still and cannot interact. A cutscene, a dialog or loading a save switches it off. Houses load around the
player; with *Load houses around the camera* they load where the camera is (flying fast means hitches and more memory). NPCs who look at the player keep doing so (the game would drop that pose).
Stopping the world also stops shader time; *Keep dithering moving while stopped* (on by default) shifts it by a few
milliseconds every frame, so dithered hair keeps being smoothed by TAA/DLSS. Use Steam's F12 for screenshots.

Depth of field: Off, only in the free camera, or always; focus distance (or auto focus on the centre of the screen),
aperture, focal length, blur size.

### Image

Applied after the game's own effects, every frame, to the game camera's post-processing (Post Processing Stack v1).
**Screen effects** scales how much the player's state (tiredness, infection, pain) shifts colour and chromatic
aberration: 0 keeps the picture neutral. Effects that are off in the game (for example grain) cannot be scaled. With
every slider at Game the mod does not touch post-processing at all. Presets: *Vivid*, *Bleak*, *Plague*, *Old photo*,
*Noir*. TAA sharpness is in the DLSS mod.

### Screen effects

How strongly the screen effects on the player show: hits, falls, low health, infection, infected district, twyrine,
dreams, focus mode, stealth and others (20 sources found in the game's effect graphs), and six kinds of change for all
of them at once (blur, waves, field-of-view kicks, chromatic aberration, colour shifts, vignette); x0-x3 each, the final
strength is source x kind. While the tab is open, the sources whose effect is on the screen now are marked *(active)*.
Low stamina is off by default. Low health stays until you heal. The grey streaks at the screen edges while infected are most likely
drawn by the interface, not by these effects.

### Render quality

**In short: what is worth changing is already set by default** (the *Recommended* preset: AO High, 16x anisotropic
filtering, skin occlusion). The rest of the tab is for tinkering: those changes are either a matter of taste, or cost a
lot of frame time for a gain in quality that is hard to notice.

The game's graphics menu switches these effects on and off; their quality is fixed in the scene, mostly low:

| Setting | Game | Notes |
|---|---|---|
| Ambient occlusion samples (Amplify Occlusion, menu: SSAO) | Low (lowest of four) | High costs about twice Low; Very high more |
| AO intensity / radius / contrast | 0.8 / 1.5 m / 4 | contrast is the power exponent: 4 gives dark, hard edges |
| AO blur passes / radius / sharpness | 1 / 2 / 10 | a second pass hides the noise left |
| AO fade | from 100 m over 50 m | |
| Contact shadow ray samples (NGSS, menu: Contact shadows) | 16 | NGSS's own default is 64; fewer gaps in thin shadows |
| Contact shadow length / softness / thickness | 1 / 0.25 / 0.1 | |
| Sun shadow map size | chosen by Unity (up to 4096) | 8192: sharper, steadier far shadows; about 128-256 MB of video memory |
| Sun soft-shadow filter / blocker samples (NGSS) | 24 / 12 at the highest menu shadow quality | NGSS's own default 48 / 16 |
| Volumetric light samples per ray | 3 | 6-12: shafts and lamp glow shimmer less |
| Anisotropic filtering | the menu's switch (Unity forces 9x) | 16x on every texture, almost free |
| Skin occlusion (all NPC skin: faces, hands, bare bodies) | none: the skin shader is forward-only, the game's SSAO never reaches it | the mod's own occlusion, only on skin pixels: intensity, radius (10-15 cm for faces), samples, distance; dialog close-ups optional (off by default) |
| Dialog close-ups: key and back light shadows | hard, hardly visible | Soft goes through the game's NGSS lighting shader: thin, visible shadows of the nose and hair strands (experimental) |
| Dialog close-ups: shadow map size of those lights | chosen by Unity | 256 / 512 (wider, blurrier edges with Soft) up to 4096 |

Presets: *Recommended* (AO High, 16x, skin occlusion on; applied once on the first start of 1.4.0), *Enhanced*
(AO High, more samples everywhere, 16x, skin occlusion) and *Ultra* (AO Very high, 8192 shadow map, NGSS 48/16,
volumetric 12, skin occlusion). *Game* puts back everything as in the game. The skin occlusion is subtle by default
(intensity 0.54): stronger reads as a darker skin tone rather than shade. **Compare with the game (A/B)** puts the game's values back while it is pressed in, next to the frame
time (and the GPU time where Unity reports it). An effect that is off in the game's menu stays off; the tab says so.
Texture streaming is on the Memory & loading tab, reflection distance on the Distance tab.

### Memory & loading

The author has not noticed a clear effect from these settings.

- **Hitch monitor**: frame times, and every frame longer than a threshold with what happened in it (garbage
  collection, the game's memory cleanup, scenes loaded or unloaded). Runs while the tab is open, or always if switched
  on; can write hitches to `LogOutput.log` with the local time (`Hitch at 21:14:03.512: 90 ms (game memory cleanup)`),
  to match them with a frame-time graph or the game's `Player.log`.
- **Load recorder**: press *Start recording*, close the window, walk or run across the town, then *Stop recording*.
  Files go to `BepInEx\WorldTunerRecordings\<date_time>\`:
  - `frames.csv`: every frame with its length, split into the engine's steps: waiting for the GPU, asset loading
    (`preload_ms`: loaded scenes and assets are finished here), physics, scripts, coroutines, animation, late scripts,
    rendering, present and the rest. Also what ran in it: the game's scene loader, binding a loaded scene to the
    game's objects, blocking resource loads, NPC and prop spawns, garbage collections, the game's cleanup, and the
    names of the scenes loaded or unloaded. For a spike (a frame at least twice as long as usual and 8+ ms longer),
    the `spike` column names the engine steps that took longer than usual: `step +extra (time)`.
  - `phases.csv`: one line per engine step (about 130 of them): average and longest time, and how much of all spike
    time it caused. The steps that caused the most spike time come first.
  - `events.csv`: every scene request, load, unload and binding, prefab spawns, blocking loads, and every spike
    with its breakdown. Each line has the local time, the game day and your position.
  - `scenes.csv`: one line per scene, with the time from request to load, the length of the frame it appeared in,
    binding time, unload frame, the number of objects, renderers and scripts, and what it brought into memory that
    was not there before (textures, meshes, materials, shader variants, sounds, with sizes). Written every 30 s and on stop.
  - `scripts.csv`: the scripts in each scene. `resources.csv`: resources the game asked for, with counts.
  - `systems.csv`: the game's own update systems by type, with their time; `components.csv`: wake-up time
    (`Awake`/`OnEnable`/`Start`) of the game's components in district scenes.
  - `render.csv`: the engine's render counters per frame (set-pass calls, batches, draw calls, visible skinned meshes,
    shadow casters, triangles, texture mips waiting to load).

  The hooks exist only while recording. Splitting frames into steps adds about 0.2 ms per frame (a marker before
  each step). Listing a scene's assets takes a few ms, a few frames after the scene appears. That time has its own
  column and is not counted as the game's. Both can be switched off. A key for
  start/stop can be set in the config (`[Recorder] Key`, none by default).
- **The game's memory cleanup**: the game keeps the garbage collector off. When a game starts, when you enter a house
  or change location, and every 1000 s of game time it pauses the game with a small loading icon, unloads unused
  assets and collects all garbage. The timer can be changed or switched off; "Clean up now" runs it at once.
- **Garbage collector**: Game (off between cleanups) or Incremental (Unity's collector always on in small slices,
  an experiment), and its time slice.
- **Loading**: what limits how fast houses appear is how often each house checks its distance to the player (once a
  second in the game; can be set down to 0.05 s, the checks are cheap) and that scenes load strictly one at a time
  (parallel loading is an experiment: the developers turned it off). Background loading priority (the game uses Low)
  and GPU upload time and buffer are there too, but hardly matter here: a house scene loads in 0.02-0.03 s.
- **Texture streaming**: the budget for streamed textures and how far textures may be lowered to fit it, with the
  memory the textures want now.

### Route recording and playback

For comparing settings on exactly the same walk. No window: keys and the config section `[Route]`.

- **F11** starts and stops recording. Every frame the player's position, facing and camera pitch go to
  `BepInEx\WorldTunerRoutes\route_<date_time>.csv`; entering and leaving houses and opening doors (the game's E on a
  door) go to `route_<date_time>.doors.csv` next to it.
- **Shift+F11** plays the newest route back (by file time, so a copied or trimmed route becomes the one played) or stops
  it. The player is moved along the recorded points (the game's own walking, gravity and falling are skipped meanwhile),
  and at the recorded moments the same doors are used, so houses load as when you walked. If the player is more than
  30 m from the start, they are teleported there first (saves are always inside houses). Dialogs, looting and fights are
  not recorded.
- `ThereAndBack`: play to the end and back the same way, with the doors in reverse.
- `RecordLoadsWithReplay` (on): the load recorder (Memory & Loading) runs together with the playback and stops 2 s
  after its end.
- Unattended runs: `AutoLoadSave` (a save folder name or its beginning, e.g. `11-11-01`) loads that save from the main
  menu after `AutoLoadSaveDelay` s; `AutoReplay` plays the newest route `AutoReplayDelay` s after the player can move;
  `AutoReplayRuns` repeats it, reloading the same save in the running game; `AutoReplayImmortal` and
  `AutoReplayGameHour` make the player immortal and move the game time forward. The end is written to `LogOutput.log`
  (`Route: all N runs done`), so a script can wait for it and close the game.

A route is a sequence of positions: if the game goes somewhere else (a cutscene, a dialog), the playback waits and then
catches up by time. Use the same save the route was recorded from.

### Time of day

Sets the solar time: sky, sun, street lamps and the day/night street crowds. Quests run on the separate game time,
which is not changed. **Stop the clock** freezes the solar time. While a save is written, the mod puts back the game's
solar time and clock speed, so saves are not affected. Sleeping or a script may set the time again on their own.

### Physics rate

The game steps physics 30 times per second (`Time.fixedDeltaTime` = 0.0333 s). The player's movement, blocking, the combat
camera kicks, the animators of walking NPCs and ragdolls all advance in these steps. The slider covers 10–240 Hz, buttons
and the **Exact** field accept 5–1000 Hz. Game code works in seconds, so speeds and timings stay the same; the CPU cost
per second grows with the rate, and game speed multiplies the number of steps per frame. While the Time tab is open, the
window shows the measured steps per frame and the time the physics part of the frame takes. With **Game** selected the
mod does not touch the value at all. Ragdolls and combat were tuned for 30 Hz.

### Update rates

Some visible things are moved less often than the picture is drawn, by the game's throttled updaters (delays from
`ExternalOptimizationSettings.xml`):

| Row | In the game | What steps |
|---|---|---|
| Sun and sun shadows | 5 times a second (`EnvironmentUpdateDelay` 0.2) | the sun, the moon and every shadow they cast; also where the rain and falling leaves are centred |
| Weather changes | 5 times a second (`WeatherUpdateDelay` 0.2) | fog, clouds and sky colours while one weather blends into another |
| Bird flight | 30 times a second per bird (`FlockMoveDelay` 0.033) | the random flocks over the town |

Each row: **Game**, **Every frame** (the default), or 120/90/60/30/10 times a second. *Every frame* costs next to nothing for the sun, something
only during weather changes, and a little CPU time for the birds (about 500 of them). With *Every frame* the mod also
updates the sun and the weather in frames the game skips because it marks them as hitches (asset or AI loading).
Saved and applied in every game session; with **Game** the game's value is put back.

### Player movement speed

Walk, run, backwards, sneak, jump, gravity and a multiplier for the speeds with a weapon out; all only for the player.
The player moves in physics steps, so at the game's 30 Hz a fast player moves in visible jumps. With the check box
(on by default), setting any movement speed above the game's raises the physics rate to 120 Hz (a higher rate set by
hand is kept); when every value is back to the game's, the game's physics rate is put back, but only if it is still
120 Hz.

### Config

`BepInEx\config\pathologic2.worldtuner.cfg`: sections `General` (window key, input blocking), `Weather`, `Fog`
(`Mode`, `KeepVolumetricLight`), `Fog.Global`, `Fog.<weather>`, `Fog.Advanced`, `Distance.Rendering`,
`Distance.Streaming`, `Distance.Detail`, `Player` (with `AutoPhysicsRate`), `Physics` (`Rate`), `UpdateRates`, `Photo`, `Image`, `Memory`, `Loading`, `Monitor`,
`Sky.Clouds`, `Sky.Day`, `Sky.Night`, `Sky.Bodies`, `Sky.Colors`, `Sky.Elements`, `Sky.Place`, `Sky.Wetness`, `Life`, `Lantern`,
`Plague` (infected districts), `Rain` (rain look), `Presets` (deleted built-in presets, first-start flag), `LightProbes` (interior lighting),
`Recorder`, `Route`, `Debug` (diagnostics, all off: `ProfileCoroutines`, `ProfileUpdates`, `ProfileActivation` log slow
coroutines, `Update`s and component wake-ups of the game and of plugins; `FrameRateCap`). In the file, `-1` means "as in the game" for absolute values and `1` for
multipliers. Edit the file with the game closed (or use the window).

## How it works

- Weather: `WeatherController` blends four layers of `WeatherSnapshot` templates; the mod calls
  `BlendTo` on the base layer like `change_weather` does.
- Sky: a postfix on `WeatherSnapshotUtility.CopyFrom` (the game copies the blended weather into `TOD_Sky`, `RainManager`,
  `LeafManager` and the wind only when the weather changes) scales the copied values; installed only while a value is not
  at Game. A change re-runs the game's copy, which restores the game's values first. The date is
  `GameSettingsData.OffsetTime` (used only by the sky). Weather lock: prefixes on the script component's
  `SetWeatherSample*` / `SetWeatherLayerWeight*`. Wetness: `RainManager.terrainWetness/puddleWetness` every frame (Fixed only).
  Rain look: the far curtain is `Rain.Wall` (shader `Rain/Wall`); its opacity is `_Params.z` rewritten in a `LateUpdate`
  postfix (only while not x1), its lightness `_Color`, its start distance the scale of its cylinder. The near drops are
  `Rain.Drops` (`maxParticles`, `_StreakTint`/`_SplashTint` alpha). The patchy-rain fix is `RainManager.rainColliders`
  (`Default` in the game) plus layers 23 *Terrain* and 20 *Key Building*.
  The game's smooth updaters (weather, environment, house loaders) accumulate scaled time and stop at game speed 0; while the
  world is stopped the mod runs the weather and environment updates itself twice a second, so sky and time changes still show.
- Life: `ExternalOptimizationSettings.CrowdSpawnMin/MaxDistance`, `CrowdDestroyDistance`, `MaxOutdoorCrowdEntityCount`;
  `LightCameraShadowDistance.shadowDistance` and the `rangeCurve` of `LightCameraDistance` (stretched along the distance
  axis; lamps enabled later get it in an `OnEnable` prefix); the `Light` components under `PivotPlayer.FlashlightLight`
  (and `LightFlicker.baseIntensity`); `FlockController._childAmount`.
- Fog: the `Fog` and `Day/Night.Fogginess` fields of the snapshot templates are rewritten from the stored originals; finished
  blends hold copies, which are updated too, then the weather is re-applied (`FogController.CopyFrom`). A prefix on
  `VolumetricLightDensity.ApplyDensity` feeds the game's density to volumetric light when it is kept.
- Draw distance: `Camera.layerCullDistances` and `farClipPlane` of the game camera; fields `loadDistance`,
  `unloadDistance`, `loadIndoorDistance` of the `LoadByDistance*` components (rescanned after scene loads);
  `QualitySettings.lodBias/shadowDistance` (re-applied after the game's settings are applied); `_DrawDistance` of the grass
  materials; `Terrain.basemapDistance/heightmapPixelError`; `PlanarReflectionCapture.RelativeWorldCullingDistance`.
- Interior lighting: `LightProbes.needsRetetrahedralization` → `LightProbes.TetrahedralizeAsync` (or `Tetrahedralize`)
  once per frame; completion from `LightProbes.tetrahedralizationCompleted`.
- Routes: a prefix on `FirstPersonCameraController.Update` places the player and the camera pitch, a prefix on
  `PlayerMoveController.FixedUpdate` skips the game's walking; doors through `InteractableComponent.BeginInteract`
  (recorded by a prefix, replayed on the door the player looks at or on the entity with the recorded id); the teleport is
  `NavigationComponent.TeleportTo`, as the developers' map teleport.
- Time: `TimeService.SolarTime` and `SolarTimeFactor`; `TimeService.Save` is wrapped to write the game's values.
- Physics rate: `Time.fixedDeltaTime`, written once when the setting changes (the game never sets it).
- Update rates: the delay inside `UpdateService.EnvironmentUpdater`, `WeatherUpdater` (`DelayUpdater.delay`) and
  `FlockMoveUpdater` (`SmoothUpdater` → `ReduceUpdateProxy.delay`), written when the setting changes or a new updater
  appears. A `DelayUpdater` skips frames with `OptimizationService.FrameHasSpike`; for those a component with execution
  order 32000 (after the game's `Update`, before `TOD_Sky.LateUpdate`) calls `EnvironmentService.ComputeUpdate` /
  `WeatherController.ComputeUpdate` itself, only while that row is set to every frame.
- Free camera: `CameraService.Kind = Fly`; a prefix replaces `FlyCameraController.Update` while it is on (installed on
  entering, removed on leaving). The game does not control the player in Fly mode by itself; the mod
  leaves the game's input alone except Esc, which leaves the free camera (the pause menu would put Fly back on closing).
  Held keys are read from Windows (`GetAsyncKeyState`). The game drops NPC look-at IK whenever the camera is not the
  first-person one (NPCs looking at the player snap out of their pose); a postfix on `IKController.OnPreLookAtIKUpdate`
  keeps it while flying.
- Image: a postfix on `PostProcessingOverrideController.LateUpdate` puts the mod's own model instances with adjusted
  settings into the rebuilt `_Override` profile; installed only while a setting differs from the game's.
- Memory: `ExternalOptimizationSettings.MemoryStrategyTimeEventPeriod` and the timer of `MemoryStrategyService`;
  `GarbageCollector.GCMode` and `incrementalTimeSliceNanoseconds`; `Application.backgroundLoadingPriority`;
  `QualitySettings.asyncUpload*` and `streamingMipmaps*` (re-applied after the game applies its graphics settings).
- Render quality: fields of `AmplifyOcclusionEffect` and `NGSS_ContactShadows` on the game camera, `NGSS_Directional`
  `NGSS_FILTER_SAMPLERS/TEST_SAMPLERS` (re-applied after `GraphicsSettingsApplier.ApplyQualitySettings`, which writes them
  from the menu's shadow quality), `Light.shadowCustomResolution` of the sun, `Texture.SetGlobalAnisotropicFilteringLimits`.
  The game's values are taken from each object the first time it is seen. Volumetric light: a postfix on
  `VolumetricLight.VolumetricLightRenderer_PreRenderEvent` (which sets `_SampleCount` = 3 every frame), installed only while
  the setting is not Game. Dialog close-ups: a postfix on `DialogCameraController.InternalInitialise` (the rig of three spot
  lights that light only the speaker, created for every dialog) sets `Light.shadows` and `shadowCustomResolution`.
  Skin occlusion: a command buffer at `AfterForwardOpaque` of the game camera and the dialog camera draws the visible
  renderers with the skin shader (`PreIntegratedSkin`) into a mask (camera-space normal and eye depth, depth-tested against
  the camera's depth), computes scalable AO (as in Post Processing Stack v2) for mask pixels from `_CameraDepthTexture`
  merged with the mask depth, blurs it inside the mask and multiplies the image there. The shader is in an AssetBundle
  built with Unity 2022.3.62f3 and embedded in the DLL; nothing is written to disk.

## Building from source

Requirements: the .NET SDK (any recent version; the project targets .NET Framework 4.7.2 through reference
assemblies) and the game with BepInEx 5 installed. The game folder provides the referenced assemblies.

```powershell
# builds dist\Pathologic2WorldTuner.dll and the archive dist\Pathologic2WorldTuner-<version>.zip
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 [-GameDir "D:\Games\Pathologic"]

# copies the DLL into <game>\BepInEx\plugins\pathologic2-world-tuner\ (-Uninstall removes it)
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 [-GameDir "D:\Games\Pathologic"] [-Uninstall]
```

The default game path is `C:\Program Files (x86)\Steam\steamapps\common\Pathologic`.

The skin occlusion shader (`unity\Assets\WorldTuner\SkinAO.shader`) is built into `res\worldtuner-shaders`, which is
kept in the repository; rebuild it only after changing the shader. It needs Unity 2022.3.62f3 (the game's version) with
Windows build support:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build-shaders.ps1 [-Unity "C:\Program Files\Unity 2022.3.62f3\Editor\Unity.exe"]
```

## About this mod

This mod is vibe-coded. The investigation (decompiling the game code, reading the game assets) and the code were done
by an AI assistant ([Claude Code](https://claude.com/claude-code)) under the direction of
[edwvee](https://github.com/edwvee). Bug reports and pull requests are welcome.

## License

[MIT](LICENSE). Pathologic 2 is © Ice-Pick Lodge. This project is not affiliated with Ice-Pick Lodge or tinyBuild.
