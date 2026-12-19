Quality of Life 1.13.2 - editor tools for Sprocket 0.2.55.5 to 0.2.57 (stable and experimental)
https://github.com/Hans21223/Sprocket-Quality-of-Life
Support / Donate: https://ko-fi.com/kan2409

NEW IN 1.13.2
- Fixed Mirror rivets runaway duplicate spawning/crashes with Symmetry on, and ensured mirrored rivets apply reliably in one Ctrl+Z undo step.
- Added Rivet preview & snap: live cyan preview on hover and drag (line, spacing dots, length/count badge, amber mirror preview) and snapping to straight angles (0/45/90 deg), parallel plate edges, and existing rivets. Hold Alt to disable snap freely; toggleable in Mod Options > Building.
- Added B box-select delete in rivet mode: press B and drag a box to delete rivets (including generated rivets and mirrored partners) in one Ctrl+Z step (Esc or Right-click cancels).

NEW IN 1.13.1
- Fixed F2/F3 hidden parts flashing solid on face selection/edits and remaining clickable (now auto-deselects on F2,
  blocks hover, and enforces hidden/ghost state every frame before rendering).
- Reorganized Mod Options into 9 cleaner tabs (General, View & Light, Building, Selection, Snap Assist, Quick Menu,
  Photos, Keys, System).
- Quick Menu now defaults to Ctrl + Left-Click (configurable Left / Right / Middle + modifier in Mod Options > Quick Menu)
  and suppresses overlapping native selection clicks underneath.

NEW IN 1.13.0
- Consistent F9 drawing sheet sizing (dual-axis scaling, max-scale cap, per-view motion padding, snapped grid/ruler ticks).
- Clearer, simpler plain-English labels, tooltips, and settings descriptions across QoL.
- Next thicken edge hotkey (Shift+E) + 1 mm structure W x H x L readout in Precision & Measurements.
- Live ground clearance (mm/cm) and ground pressure (kPa, kg/cm^2, psi + contact area) in the Tracks panel.
- Live hover measurements: hovered edge length (mm) and face slope angle (deg) beside the cursor (Mod Options > Selection).
- Quick Final drive slider inside the Transmission panel's Speed & acceleration section.
- Mirror rivets with Symmetry (single Ctrl+Z step; toggle in Mod Options > Build assist > Mirror).
- Fixed F3 Isolate not working for upgrading users whose config still had the old NumpadDivide default.

NEW IN 1.12.2
- Part visibility (F2 / F3 / F4) replaces Exploded view: F2 hides selected parts (stackable), F3 isolates only the
  selected parts, and F4 shows all hidden parts.
- Hide opacity (%) in Mod Options > Settings (default 0%, completely invisible; 1-100% renders hidden parts as a
  semi-transparent ghost while keeping them click-through).

NEW IN 1.12.1
- Drawing sheet: the lines-only picture and blue blueprint use the colour sheet's clean outlines (no triangle seams on flat plates).

NEW IN 1.12.0
- Slide amount: percent and millimetres beside the mouse while using the game's edge or vertex slide (experimental 0.2.57).
- Typed slide amount: type digits while sliding to set it in percent; Enter or a click confirms.
- Line up: hold N while sliding to line the point up with the nearest other point.
- Edge slide box: change an edge slide's amount, Even, Flip and Clamp afterwards. Mod Options > Build assist > Slide.
- Slide after cut: Loop cut with one cut goes straight into a slide.
- Hovering the game's Fill, Merge, Split and Delete outlines them again, without pressing them.
- Fixed: pasted or mirrored guns now keep their own laying drive (the editor logged an error every frame).

NEW IN 1.11.3
- Mod Options > Build assist > Mirror: switches for what QoL adds to the editor's Mirror, all on by default.
- Turret mirror: off leaves each side of a mirrored turret as you build it (asymmetric turrets).
- Mirror split: off lets Split cut one side only with Mirror on, as the game does.
- Mirror merge moved there from Settings.

FIXED IN 1.11.2
- Flatten, Inset, Bevel and Smooth Edge work on the stable branch again (1.11.1 turned them off there).
- Undo history for proportional edits and build prediction hook in on the experimental branch too.
- Updates no longer repeat on every start (1.11.1 still called itself 1.11.0).

FIXED IN 1.11.1
- Hovering the game's Fill, Merge, Split or Delete mesh-tool buttons no longer edits the live design. Their QoL hover outline is disabled; QoL tool previews are unchanged.
- Bridge pairs turned edge chains without an unwanted half twist, carries strips around bends, and gives hooks more room at a partly-away-facing end at any distance.
- Bug fixes only; no new tools or settings.

NEW IN 1.11.0
- Set origin from Ctrl+right-click: whole-shape centre, selected point average, or selected bounds centre. Parts stay in place.
- Mod Options > Game keys: rebind digital keyboard and mouse controls for builder, driving, cameras and general controls. Uses the game's Apply / Accept / Cancel flow.
- Mod Options > Settings: builder camera speed (1-100%) and UI scale (50-200%). Driving camera is unchanged.
- Show only selected parts (Numpad / by default); toggling again or leaving the editor restores the rest.
- Turret preview: blue traverse, yellow gun elevation, green clear muzzle path and red path into the hull. Enable or disable it in the ring and cannon panels.
- Extrude along normal: move selected faces outward or inward with side faces to their outline. Mirror and Ctrl+Z work.
- Cannon reload timing and shots per minute; track length in the Tracks panel.
- Rename factions in Workshop > Factions.
- Optional startup updater checks the release SHA-256 and updates this game's Mod Manager copy too. Turn it off in Mod Options > Compatibility.
- Known Play crash risks are checked when a design opens; known-fixable cases are repaired. A design summary is flushed to the log before Play.
- Safer native hook attachment: unverified small inline IL2CPP values on Windows x64 are skipped and reported.

FIXED IN 1.10.8
- Play crash after copying a turret with Alt; designs saved that way are repaired when opened.
- Bug fixes only; no new tools or settings.

FIXED IN 1.10.7
- Play crash from tiny faces: Horizontal corners on faces too small for a normal are set straight in.
- Play crash after switching Mirror off while placing a turret.
- Bug fixes only; no new tools or settings.

NEW IN 1.10.6
- Rotation angle: the angle turned so far shows beside the mouse while rotating (Mod Options turns it off).
- Extrude works with proportional editing on.

FIXED IN 1.10.5
- Make the mirror side a real add-on works on turrets off the centre line (the copy lands on that turret).
- Its done message is short enough to read in full.
- Bug fixes only; no new tools or settings.

FIXED IN 1.10.4
- Point and edge picking around thick, warped plates and nearby seams.
- Clicks check again after view, transform and mesh changes.
- Exploded view closes before Play starts physics and when the editor component is destroyed.
- Bug fixes only; no new tools or settings.

NEW IN 1.10.3
- Measurements and drawing sheet: the vehicle's true height (slanted plates made it look taller).
- Point and edge picking works in creases, like under an overhang.
- Fullbright: no white glare on glossy plates.
- Select linked and Invert selection work from the right-click menu and tool search.
- Fillet skips edges between faces in one plane (select all, then Fillet).
- Support report hides the user folder in file addresses too.
- Readable key names and labels.

NEW IN 1.10.2
- Orthographic view: the move, turn and scale arrows are easy to grab.

NEW IN 1.10.1
- Orthographic view: moving points and parts with the mouse or arrows goes at normal speed.

NEW IN 1.10.0
- Workshop (Ctrl+Shift+Space): tool presets, saved part groups, clipboard history, saved selections, checkpoints.
- Tool search (Ctrl+Space): every action by name, favourites, and part patterns (lines and circles of copies).
- Hover outlines: hover a mesh tool's button to see what it will make. Tools act at once; Ctrl+Z undoes.
- Hover highlight: the point, edge or face under the mouse is marked. Mod Options > Selection
- Precision (structure inspector): measurements, exact length, slide, alignment, loop cuts, mesh health.
- Smart corners: Auto corners pick the thickening that meets the plates best. Mesh panel > Corners
- Create Hole: one hole through touching faces, cardinal points, outlines on hover.
- Split cuts both sides with Mirror on.
- Fillet and Smooth Edge: spherical corners, smooth shading, no dented junctions.
- Drape as a net: holes down to 2 mm. Add-on panel > Drape as cloth
- Predictive build assist (off by default): hold N to snap a move to nearby geometry. Mod Options > Build assist
- Relative snap: snapped moves go in whole grid steps. Mod Options
- OBJ import and export handle large files; import shows units, up axis and size.
- Black box fix for smoke and fire on older graphics cards (on by default). Mod Options
- Safer edits: size limits checked first, edits stay with their vehicle, own paint follows copied parts.
- Many fixes; QoL does much less work in the background.

NEW IN 1.9.0
- Right-click menu: Ctrl + right click (without dragging) in the editor opens a Blender-style menu with what fits
  the selection: the game's own actions and QoL's tools, each with its key. Settings > Mod Options > Right-click
  menu: open it with Ctrl, Alt or Shift (or Off), and choose which items it shows.
- Drape as cloth (add-on panel or menu): the add-on's top becomes a cloth sheet or a camouflage net dropped onto
  the vehicle until it settles. Spacing, stiffness, net holes, and which parts it lands on. Hatches, periscopes,
  tracks and other game parts catch it as boxes; edges poking out between its points lift it over them.
- Scatter add-ons over this: copies of the selected add-ons land at random on a part (faces looking up, or all).
- Boolean with this add-on: besides the cuts, Keep only the overlap (intersect), Join into one shape (union) and
  Slice in two.
- Make the mirror side a real add-on; Set origin to the shape's middle and Parent to active (in the menu).
- Mirrored turrets: moving one keeps its twin mirrored and centred, each ring on its own traverse drive.
- Create Hole cuts faces looking straight forward or back (the game's circle collapsed there), and sloped front
  plates get full-size holes.
- The transmission's Smooth button spaces the gears for the quickest acceleration, keeping first and top gear.
- Shorter labels in QoL's panel sections and Mod Options, so text no longer overlaps.

NEW IN 1.8.8
- One build for Sprocket 0.2.55.5 and 0.2.56. QoL finds the engine panel (moved to another file in 0.2.56) while
  the game runs, so Speed & acceleration works on both, and QoL's panel sections no longer vanish on 0.2.55.5
  after leaving the editor.
- Merge add-ons refuses a merge that would give one part more than 65,535 faces, corners, edges or points (the
  game can't load a part that big) and says so, instead of silently doing nothing.
- A tool that can't run on this Sprocket version turns itself off with one warning in the log, not an error
  every frame.

NEW IN 1.8.7
- Works with the Sprocket Mod API (github.com/furryaxw/SprocketModAPI) when it is installed: QoL in its Mod
  menu (Settings > General > MODS) with its settings, and every QoL key in its keybinding window (Settings >
  Keymapping > MOD KEYBINDINGS). Keys and settings stay the same in both places. Without the API: no change.

NEW IN 1.8.5
- Create Hole rejects collapsed rings and selections across several faces before cutting. Surrounding faces
  must keep every hole edge and cover the remaining plate without overlaps. A failed mirrored cut restores
  the original shape for undo and redo. Native editor behavior still needs playtesting.
- Fixed invalid plate thickening references after Merge faces and other mesh edits. Deleted topology is fully
  unlinked, and surviving corners cannot keep edges removed from the structure.
- Mesh tools check the whole structure's connections and reject unsupported faces before committing an edit.
- Split selected faces keeps neighbouring borders connected using loadable triangles and quads.

- Settings > Mod Options > Photos: F8 saves at Screen, 2K, 4K, 6K or 8K (long edge 2560/3840/5760/7680 pixels).
  Render draws the actual photo camera at the chosen size; Upscale resizes the finished screenshot.
  The photo keeps its proportions and opaque RGB colours. The window resolution is unchanged.
  Graphics, overlay and camera output return afterward. Screen remains the default.

NEW IN 1.8.4.1
- The drawing sheet's top speed uses the same drivetrain maths as the Speed & acceleration panel.
- The Shortcuts box can be dragged by its title bar and stays there (Mod Options > Settings puts it back).

NEW IN 1.8.4
- Speed & acceleration runs the game's own drivetrain maths step by step, read from the design: top speed within
  0.1% of a test drive, each gear within about 3%. Every gear's top speed, 0-20/40/60 km/h times. No test drive needed.
- Every Quality of Life key can be changed: Settings > Mod Options (Tool keys, Editing keys), or the F11 window.
- Mod Options > Settings: hotkeys box, part mass markers, mirror merge, rotation snap, exploded spread, flashlight,
  fullbright, backups kept, and an optional drive recorder (off by default).

PREVIOUSLY IN 1.8.3
- F10 opens a menu to export selected tank parts to OBJ, or import OBJ as a saved plate-structure blueprint.
- Light and smooth fills around cuts and holes work for any outline, mirror-exact on both sides.
- Create Hole circles sit square to the part.

OBJ IMPORT AND EXPORT (F10)
F10 opens the OBJ export/import menu; a button also appears in structure panels.
Choose export categories or individual parts, with search, paging and Defaults/All/None/editor selection.
Defaults include the tank exterior, tracks, guns, fittings, baskets, antennas, external fuel tanks and decals.
Engines, powertrain, transmissions, ammunition, internal fuel tanks, crew, gunner sights, turret traverse motors
and laying drives start unchecked. You can include them individually or by category.
All geometry uses one tank coordinate frame in metres, Y-up; relative positions, rotations, scale and mirrors stay.
Export makes an OBJ, MTL and texture folder; keep them together. Choose a new filename; existing files are kept.
Import model: choose an OBJ, faction, blueprint name, scale and whole-mm plate thickness. The editable structure
is saved in Documents\My Games\Sprocket\Factions\<faction>\Blueprints\Plate Structures. OBJ objects become
disconnected pieces of one editable structure, keeping their relative positions. Add it from the game's
plate-structure library.
Import preserves the open tank and existing files. OBJ import contains geometry, not textures or functioning
tank mechanisms. OBJ geometry, parser, classification and import checks run offline. Native menu/export and
loading the saved plate structure still need in-game testing.

FILLET
In Edges mode, select edges with two flat adjoining faces on a hand-made structure.
Set Radius (mm) and Fillet segments (2-16, default 4), then click Fillet.
Auto controls adds support loops on the flat and rounded sides; Spacing (mm) defaults to 1 mm.
Smaller spacing holds the border tighter during subdivision. Turn it off for simpler topology.
A radius that cannot fit and unsupported junctions are rejected without changing the shape.
Smooth Edge remains available with its separate cutback-width controls.

POINT AND EDGE SELECTION
QoL picks the nearest visible point or edge within 12 screen pixels, at any zoom.
Hidden geometry is skipped unless X-ray is enabled. Your usual selection commands still apply.
Settings > Mod Options > Selection adjusts the click radius (4-30 pixels) or restores the game's picker.

ADVANCED PREDICTIVE MODE
Off by default. Enable Settings > Mod Options > Build assist > Predict moves.
While moving points, edges or faces, a marker previews nearby stationary points, edge midpoints and face centres.
Hold N to apply the shown target and confirm the move normally. Release N for free or grid movement.
Change Apply prediction under Editing keys; Build assist sets the pixel range and which target types are suggested.
Uses axis or plane locks, Mirror, X-ray and proportional editing; Ctrl+Z undoes the move.
Suggestions use geometry, without learning or collecting player behaviour.

SMOOTH EDGE AND SPLITTING
Smooth Edge uses Smooth (mm) (the width cut back) and Smooth segments to create a curved bevel.
Split selected edges makes straight cuts through adjoining quads.
In Faces mode, Split selected faces makes straight strips only on selected faces; choose direction A/B.
Select between splits selects the new faces inside the last split, excluding neighbours.
These tools follow Mirror and use normal Undo.

Built and tested with focused offline regression suites. Native placement, Undo, paint appearance and UI rendering
still need in-game testing. Previously lost paint cannot be restored from a save that no longer contains it.

Adds new sections to the vehicle editor's own panels. Every section folds away (click its header) and stays
folded.

INSTALL
A BepInEx mod (not a MelonLoader one). Install the Sprocket Mod Loader first: the official BepInEx freezes this
Sprocket version. https://github.com/Hans21223/Sprocket-Mod-Loader (its Mod Manager: Install mod loader).
Then add this zip in the Mod Manager (Add mod, then enable it), or copy SprocketQoL.dll into
Sprocket\BepInEx\plugins.

STRUCTURE TOOLS (hand-made structures and add-ons)
- Merge faces: select faces in Faces edit mode, press Merge selected faces. They become as few quads as possible.
  Lines that run on into neighbouring faces are taken out too, so nothing comes apart.
  With Mirror on, the mirrored faces merge too.
- Separate (Blender's P): select faces (or the points around them) in edit mode, press Separate selected into a new
  add-on. They become a new add-on in the same place, with their armour and rivets; mirrored parts give their twin one
  too. From an add-on it happens in place and Ctrl+Z undoes it; from a hull or turret the design reloads (Restore).
  Separate picked pieces: for a shape already in pieces that don't touch, click one face on each piece to split off
  and each whole piece becomes its own add-on.
- Hole quality: segments and size for the Create Hole tool. Holes come out round and face the right way; the fill
  around them uses the fewest points by default (light or smooth fill, or the game's own fan, to choose from).
- Bridge (Blender's Bridge Edge Loops): in Edges mode select the open edges of two plates (or two loops) and press
  Bridge: a strip of faces joins them. Cuts: rows across it; Smooth 0 straight, 100 curves round like a fillet.
- Circle: select points round a loop and press Circle: they spread evenly round a true circle (loop cut first for a
  rounder, higher-poly one).
- Fix mirror: Mirror only pairs points that match to a fraction of a mm. Fix mirror makes near pairs exact again
  (within 5 mm by default), puts near-middle points on the middle, and selects points with no mirror image (where
  the sides differ: merged, split or filled on one side only).
- Rotation snap: Mesh tools' Rotation snap sets the step turns snap to while the game's rotation snap is
  on (points and whole parts): 7.5 makes a 48-sided circle, 5 a 72-sided one. 0 keeps the game's step.
- Merge (M) both sides: with Mirror on, merging points merges their mirror images too, in one step (Ctrl+Z undoes
  both). Turn it off in Mirror fixes.
- Split both sides: with Mirror on, the game's Split (its edge cut) splits the mirrored edge too, in one step
  (Ctrl+Z undoes both). Turn Mirror off to split one side only.
- Turret to Add-on: turns a turret into a fixed add-on. Guns, crew and attached parts stay where they are.
- Mesh tools (Blender-style; Mirror applies; Ctrl+Z undoes each; each is checked first and not done if it would crack
  the shape, turn or squash a face, or lay faces over each other; rivets on rebuilt faces stay, here and in Merge
  faces and Create Hole): P flatten selected points onto one plane
  (or one height / side / length), T loop cut through the ring of quads a selected edge crosses, I inset selected
  faces, V bevel selected edges into chamfer strips, U select linked flat faces, O proportional editing (moving
  points pulls their neighbours, radius in the panel). Also a 0.5 mm snap grid, Relative snap (a snapped move
  goes in whole grid steps, so a shape off the grid keeps its shape), and Numpad 5 for an
  orthographic view (spawn pad and ground hidden; Ortho backdrop: plain grey / white / black, no sky or map, or scene; Numpad + / - zoom it; it never cuts into the vehicle; it snaps to front / side / top,
  Numpad 1 / 3 / 7, Ctrl for back / other side / from below, Numpad 9 the opposite view). In a straight view it
  shows the vehicle's width and height as dimension lines, to the centimetre (Measurements; antennas not
  counted). The game's fog is off in orthographic view and the move / turn / scale arrows keep a normal size.
- Part visibility: F2 hides the selected parts (stackable), F3 isolates only the selected parts, and F4 shows all
  hidden parts again. Colliders and decals go off so clicks pass through; Hide opacity (%) in Mod Options > Settings
  (default 0%) can render hidden parts as a semi-transparent ghost.
- F5 turns shadows off (with a headlight from the camera, so no side is black) and back on.
- F6 turns on a flashlight that points where the mouse points (F6 again turns it off); its brightness is
  in Mesh tools.
- F7 fullbright: even light from every side and corner (14 lights), no shadows (F7 again turns it off); its
  brightness is in Mesh tools.
- Black box fix (Mod Options > Settings, on by default): on some graphics cards smoke and fire show black boxes,
  bad pixels that bloom and anti-aliasing smear. This turns on the cameras' Stop NaNs, which removes them first.
- F8 in photo mode takes a photo at the best graphics settings without leaving photo mode (settings and
  overlay come back after). Saved in Documents\My Games\Sprocket\Photos.
  Local build 1.7.9.7 saves opaque RGB photos: smoke retains its rendered colour instead of becoming transparent
  or dark when an image viewer blends the render target's leftover alpha. Existing photos are unchanged.
- F9 drawing sheet: a technical drawing of the vehicle from above, the front, the side and the back, all at one
  scale, with its length, width and height and a 1 m ruler (antennas left out), and under it the vehicle's name,
  horsepower and top speed, its guns (name, caliber, L/xx) and its description. Saved three times in
  Documents\My Games\Sprocket\Photos: lines only (black on white), in colour (with its decals) with the lines
  over it, and see-through (the armour as glass).
  Lines only, colour and the blue blueprint use clean outlines around visible parts and sharp corners,
  filtering flat triangle seams, shallow facets and isolated speckles. See-through keeps its silhouette-only overlay.
  In Drawing sheet, turn off "Clean outlines" (lines only, colour, blueprint) or "Silhouette" (see-through)
  to get the full wireframe back. Turn off "Drawing lines" to omit all added lines from both coloured exports.
  These choices are saved between sessions.
- Own paint: a structure's panel can give the part (and the selected parts) its own paint job ("Own paint 1"
  to "Own paint 9"), with its colours, camo and wear right in the panel. Saved with the design; Ctrl+Z
  undoes each change.
- Zoom in close: the camera can come within a few centimetres of small parts (Mod Options > Settings > View, on by default).
- Turrets can be copied with Alt like other parts, with everything on them (turret body, guns...), and
  mirrored with Mirror on: the twin gets the body, guns and the rest too (the design reloads once). Moving one
  turret of a mirrored pair keeps the other its mirror image.
- Right-click menu: Ctrl + right click (no drag) for the game's actions and QoL's tools that fit the selection.
  Settings > Mod Options > Right-click menu: what opens it, and which items show.
- Hotkeys box beside the panel: the mesh editing keys, including hidden ones like B (box select) and
  C (circle select). x closes it, F1 shows or hides it.
- Move or scale without height: while moving or scaling, Shift+Z locks to the two flat axes
  (Shift+X / Shift+Y leave out that axis instead).

ADD-ON TOOLS
- Merge add-ons: folds the selected add-ons into one, keeping their shape, position and armour.
  Ctrl+J (like Blender's join) merges all selected add-ons into the last one you selected; that can be a
  turret or hull too. Mirror twins merge together: on both sides when the target has a twin, or both
  into a centre part.
- Boolean cut: uses an add-on to cut a hole, or a pocket with walls and a floor, into the structure under it.
  Any closed shape works, and rivets move onto the new faces. Mirrored plates (twin pairs, or one part shown on
  both sides) share one shape, so they're cut on both sides and stay mirrored. The add-on must be a closed shape. The fill around the cut uses the
  fewest points by default (Fill: rectangle box to enclose the cut in a clean rectangular box, or light / smooth fill for faces without long thin slivers).
  Also Keep only the overlap (intersect), Join into one shape (union) and Slice in two (the inside becomes a new
  add-on). Where the plates don't enclose a space (single open plates), Keep only the overlap just trims them and a
  recess is a plain hole.
- Drape as cloth: the add-on's top becomes a cloth sheet or net dropped onto the vehicle until it settles (at most
  4,000 points; a big sheet takes several seconds). Ctrl+Z undoes it.
- Scatter add-ons over this: select the add-ons to scatter, then the part last; up to 300 copies land at random on
  it. Restore undoes it.
- Make the mirror side a real add-on: the copy the game shows on the other side becomes an add-on of its own.

INFO
- Gun length: L/xx in calibers from the muzzle to the breech face (barrel + chamber holding the whole round),
  with the barrel alone and the round's length; a muzzle brake isn't counted.
- Speed & acceleration (transmission and engine panels): every gear's top speed, the top speed with its rpm and
  track slip, the most power below the rev limit, and the time from standing to 20, 40, 60... km/h on flat ground,
  from the game's own engine, gearbox, clutch, sprocket and track maths with the design's own parts.

Merges, cuts and face edits happen in place, and Ctrl+Z undoes them. Each edit also saves a backup of the design
to BepInEx\SprocketQoLBackups\ (the newest 50 are kept; "Backups kept" in the config). Merge faces and Boolean
cut are new: save a copy of your tank before using them.

Found a bug? Open an issue on GitHub with a screenshot and your BepInEx\LogOutput.log.

GAME PROFILE
This binary runs on Sprocket 0.2.55.5 and 0.2.56 (built against 0.2.56.2).
1.8.8 finds the engine panel at runtime: every game type and member QoL uses is checked offline against both
versions' assemblies. 1.8.7 added the optional Sprocket Mod API bridge (Mod menu settings, keybinding window).
Use Sprocket Mod Loader 1.2.3 or later.
