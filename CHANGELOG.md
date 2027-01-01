# Quality of Life 2.0.5

### Bug Fixes

- **Restored `Flatten (P)` Button in `Faces` Mode:** `Flatten (P)` and its mode selector now appear directly under **Shape editing** in both **Points** and **Faces** modes (previously hidden in `Faces` mode unless `Show all build tools` was enabled).

# Quality of Life 2.0.4

### Bug Fixes

- **Fixed X-Ray / Cutaway View Selecting Outside Faces Instead of Inside Faces:** In X-Ray view (`xRayMode`), **Better Picking 2.0** (`Faces` mode) now prioritizes back-facing interior faces first (matching vanilla Sprocket's X-Ray face picking), while keeping cutaway exterior faces reachable via `Alt+N` / `Alt+Scroll` cycling.

# Quality of Life 2.0.3

### Bug Fixes & Improvements

- **Fixed Pipe Studio Click-Route Placing Nodes Floating in Space:**
  - Replaced raw `Physics.Raycast` (which hit invisible trigger/bounding-box colliders around turrets, stowage baskets, hatches, and terrain) with exact 3D `EditMesh` face raycasting (`MeshSampling.RaycastFaces`) across all visible vehicle `PlateStructure`s, plus a non-trigger vehicle-part fallback (`QueryTriggerInteraction.Ignore`) for mantlets, barrels, wheels, hatches, and stowage.
  - Fixed `PlateStructure` frame resolution (`ResolveFrame`) to look up `PlateStructure` via `VehicleObject.Components` (`StructureToWorldSpace`) so pipe nodes on rotated turrets and add-ons stay locked directly to the armour surface.
  - Added a live 3D amber surface-target reticle + normal tick while in `+ Click-Route` mode (or holding `Shift`) so you can see the exact surface placement point before clicking.

# Quality of Life 2.0.2

### New Features & Overhauls

- **Rivet Studio 2.0:**
  - **Floating `RIVET STUDIO 2.0` Window (`Plate / Seam`, `Bolt Ring`, `Profile / Manage` tabs):** Accessible from `Build` / `3D Modeling & Selection`, Radial Wheel, Right-Click Menu, `Ctrl+Space` Search, and a compact `[Rivet Studio 2.0]` pill in native Rivet mode. Works directly in `Points`, `Edges`, `Faces`, or `Rivets` modes with live 3D Cyan + Amber mirror previews and single-step `Ctrl+Z` undo.
  - **1-Click Plate Perimeter & Edge-Seam Riveting:** Rivet selected armour faces or edge chains with `Single Row`, `Double Parallel`, `Double Zig-Zag`, and `Corners Only` styles, dihedral `Crease (°)` filtering (skips smooth internal subdivision quads), automatic narrow-strip center-spine collapse, corner double-rivet prevention, and existing-rivet overlap deduplication.
  - **Interactive 3D Bolt Circle & 1-Click Auto-Fitted Hole Collars:** Auto-fits bolt rings around selected circular hole edge loops, or hover any plate to stamp circular bolt rings live (`Scroll` adjusts radius, `Shift+Scroll` adjusts bolt count `3–48`).
  - **Live Profile `1–8` Editor & Selective Management:** Edit `Head Model`, `Diameter`, `Height`, `Spacing`, and `Padding` across Profiles `1–8`, plus 1-click **Restyle Selected Faces**, **Bake Auto → Manual**, and **Clear Selected Faces Only**.
  - **Viewport Rivet Assist & MirrorRivets 2.0:** Plate-edge-aligned `0°/45°/90°` snapping on compound-angled turret cheeks, `Ctrl+Scroll` live spacing in native Rivet `Add` mode, **Front-Only** default on `B` Box-Select (`Z` toggles `Front Only ↔ Through All`, `1–8` restyles boxed rivets to Profile `1–8`), and 3D point-on-face MirrorRivets 2.0 fallback (works cleanly on centered `X = 0` glacis plates and Boolean-cut plates).
- **Pipe Studio 2.0 Workflow & Bend Upgrades:**
  - **Anti-Pinch Circular Arc Bends & `Sharp Miter` Path Mode:** Upgraded `Mandrel Bent` to constant-curvature 3D circular arcs, added 3D bend-plane miter compensation + longitudinal ring non-crossing projection (eliminating inner-elbow squeezing and dark vertical slits on acute `90°–150°` turns), and added a 4th **`Sharp Miter`** path mode with crisp hard-edged welded stove-pipe seams.
  - **Full Gizmo Space Integration (`Global / Plate / Local / Normal / Ref`):** Pipe Studio's 3D `X/Y/Z` Move/Scale/Rotate gizmo now aligns live to the active Gizmo Space (including sloped armour plates in `Plate` mode and pipe centerline tangent + surface normal in `Normal` mode).
  - **Base-Game Mirror (`Symmetry`) Sync, Auto-Loop Finish & `Delete` Key:** Pipe Studio's `Mirror X` now syncs bidirectionally with Sprocket's base-game Mirror toggle; added `Auto-Loop: ON / OFF` (snap-to-close on start node, drag-to-close endpoints, or auto-close on Apply) and safe `Delete` / `Shift+Delete` node/pipe removal.
- **3D Weld Bead `Side` & `Mirror X` Controls:** Added `Side: Outward / Flipped` and `Mirror X: ON / OFF` (defaulting to Symmetry) toggles to the `WELD BEAD` popup.

### Bug Fixes

- **Fixed Pipe Studio Inner-Bend Squeezing & Self-Intersection Slits:** Removed the sample-spacing-dependent radial crush that flattened closely subdivided elbows.
- **Fixed Pipe Studio `[+]` Tip-Extend Overlap When Zoomed Out:** Enforced minimum screen-space clearance (`108 px` on the selected node) and hid cluttered midpoint handles on tiny zoomed-out segments.
- **Fixed 3D Weld Bead & Legacy Tube Inside-Out / Flipped Faces:** Corrected quad corner winding so all weld bead faces and new sealed torch end-caps face outward, and replaced hardcoded `+Y` opposing-normal fallback with mesh-centroid outward orientation.

# Quality of Life 2.0.1

### New Features & Overhauls

- **Pipe, Exhaust & Cable Studio 2.0:**
  - **Interactive 3D Viewport Gizmo:** Grab and drag `●` spine nodes directly in 3D, pull `◆` segment midpoints to insert & bend curves live, drag `⊕` tip handles to extend pipes, or `Shift + Click` / toggle `+ Click-Route` to route pipes and tow cables hugging armour surfaces.
  - **Native `[Scale] [Move] [Rotate]` Transform Widget Integration:** Switching Sprocket's bottom-left transform mode switches the 3D Red `X` / Green `Y` / Blue `Z` gizmo on the selected `●` pipe node live:
    - **Move:** Slide the selected node along exact `X`/`Y`/`Z` axes (`Shift` = 0.25× fine, `Ctrl` = 10 mm snap) or grab the center `●` for free / armour-surface glide (`S` / `Alt`).
    - **Scale:** Flare or taper the selected node's radius (`0.25×–3.0×`), or hold `Shift` to scale the entire pipe's diameter live.
    - **Rotate:** Drag the 3D `X`/`Y`/`Z` rings to bend/swing the downstream pipe branch around the selected node pivot in 3D, or hold `Shift` (or drag a tip node) to twist rectangular profiles / 45° slash-cut tips (`Ctrl` = 15° snap).
  - **8 Pipe Profiles & 7 End Fittings:** `Round`, `Hollow Exhaust`, `Box Duct`, `D-Profile Trim`, `Corrugated Hose`, `Twisted Cable`, `Finned Pipe`, and `Channel Bar`, plus `Flat Cap`, `Hollow Bore`, `Rounded Dome`, `Slash Cut 45°`, `Flared Bell`, `Bolted Flange`, `Tow Eye Loop`, mounting clamps, `Mandrel Bent` / `Smooth Spline` / `Catenary Sag` path modes, `+ Branch`, `Close Loop`, `Mirror X`, and in-session `Ctrl+Z` / `Ctrl+Y`.
  - **Non-Destructive In-Place Creation & Re-Editing:** Spawns pipes as standalone add-on parts (`New Add-on`) or inside the active mesh (`In This Mesh`) in a single `Ctrl+Z` undo step, and remembers pipe spines during the session so you can re-open and tweak any created pipe (`Update Pipe`).
- **Better Picking 2.0:**
  - **3D Surface-Depth & Silhouette Awareness:** Prioritizes front-facing, visible vertices, edges, and faces closest to the camera ray so clicks on dense or overlapping tank armour pick what you are actually pointing at instead of buried interior points.
  - **Sticky Focus, Precision Tuning & Selection Cycling:** Smooth hover stability, configurable pick radius and surface allowance in **Mod Options > Selection**, and cleaner edge/vertex/face disambiguation with selection memory.

### Bug Fixes

- **Fixed `"Unsupported blueprint version"` When Applying Pipe Studio:** Minimal 1-mesh procedural add-on stubs now reuse the live vehicle's exact header & `gameVersion` metadata instead of a hardcoded `"0.2"` stub header.
- **Migrated CAD Generator Popups to Pure `Update()` Hit-Rects:** Fixed click/scrub responsiveness across `CadGeneratorSessions` and `PipeGizmoSession` with zero `OnGUI` state mutations.

# Quality of Life 2.0.0

Major QoL 2.0 release built for Sprocket 0.2.55+ (Unity 6 HDRP / IL2CPP):

### New Features & Major Overhauls

- **Native Bottom Viewport Toolbar & Drop-Up Menus:** Cloned native Sprocket bottom-bar icon tiles with matching dark-charcoal / warm-bronze states, bold base-game-matched vector icons, native tooltips, scroll-wheel parameter tuning, and native-styled `[▲]` drop-up settings popovers:
  - **Left — Transform & Snap:** `[Gizmo Space][↻ Crease Plate][Proportional]` | `[0.5 mm Grid][Predict Snap][Relative Snap][Rotation Snap][▲]` | conditional `[↺ Reset All]`.
  - **Right — View & Lighting:** `[Isolate][Ortho][Turret Arcs][Hide Outline]` | `[Fullbright][Flashlight][No Shadows][▲]`.
  - Anchored strictly to native bottom-bar tiles (never shifts when opening Sprocket's `COM / Selection` menu) and automatically hides duplicate top-center status pills (toggleable in **Mod Options > General**).
- **Radial Wheel Quick Menu & Visual Customizer (`Ctrl + Left-Click`):** Procedural GL-rendered 8-slice radial wheel with blossoming outer sub-rings, Tap / Hold-and-Flick execution, scroll-to-adjust on parametric tools, `Shift+R` Repeat Last, Classic List fallback in **Mod Options > Quick Menu**, and a visual wheel-shaped **Customize Wheel...** editor.
- **Boolean 2.0, Core Topology Cleaner & 1-Click Fitted Cutter Box:**
  - All 6 Boolean modes (`Through-Hole`, `Recess`, `Overlap`, `Union`, `Cast Weld`, `Slice`) inside one live floating **BOOLEAN** popup with live 3D Amber intersection outline, instant mode switching, `Keep cutter` toggle, and `< 2 ms` post-weld seam scrubbing (`Cast Fillet`, `Chamfer`, `Weld Bead`).
  - **Core Topology Overhaul:** Universal `BooleanMeshCleaner` (priority welding, 1D ribbon zipper, `ZeroNormal` eliminator, collinear dissolve, quad re-pairing), `Auto (smart)` fill mode, pre-cut coincident snap & `+15 mm` flush-cap overshoot, figure-8 outline recovery, and 1-click **Heal Mesh (Duplicates & Zero-Area)** under **Mesh Health**.
  - **1-Click Cut Recess / Hole for This Part & Spawn Fitted Cutter Box:** Works directly on non-add-on parts (mantlets, hatches, cupolas, cannons) with oriented plate-aligned bounds and gun-barrel slab clamping.
  - **10×–20× Faster Boolean Execution:** Minimal-stub mesh deserialization (`~60 KB` instead of full vehicle) and in-place `VehicleOp` swaps with full `Ctrl+Z` undo.
- **Bridge / Loft 2.0 & Interactive 3D Curve Gizmo:** Unequal-count edge bridging, 3+ rib lofting, `Grid Fill`, `Canvas Boot`, `Start Angle (°)` / `End Angle (°)`, `Arch`, `Profile`, `Bulge` + direction flip, `Twist`, and interactive 3D viewport curve handles with live 60 FPS preview.
- **Cloth & Camo Net 2.0:** Live background-threaded 3D falling cloth preview (`Space` / click to freeze mid-drape) with 4 modes: **Shape-Preserving Tarp + Pinning**, **Camo Net 2.0** (3D Barracuda scrim / diamond / square with ragged borders), **Gun Mantlet Canvas Boot**, and **Conformable Rolled Tarp / Bedroll with Straps**.
- **3D Modeling Pack, Plate-Angle Transform Widgets & Angle Protractor:**
  - **Plate-Angle Transform Gizmo (`,` / `Alt+,`):** Aligns Sprocket's native Move/Rotate/Scale gizmo to sloped armour plates for **both vehicle parts and mesh creases**, plus `Global / Local / Normal / Ref` modes, `X·X` / `Y·Y` / `Z·Z` axis double-tap, and a 3D Amber reference face outline + 80 mm normal tick.
  - **3D Viewport Angle Protractor & `Set Exact Angle (°)`:** Live angle readout between edges/faces with exact-angle rotation.
  - **New Mesh & CAD Tools:** Interactive **Knife (`K`)** & **Bisect Plane Cut**, **Spin / Lathe**, **Edge-Path Tube / Pipe**, **Shell / Spaced Armour**, **3D RHA Weld Bead** generator, **Symmetrize (`+X ↔ -X`)**, **Tris-to-Quads**, **Poke Face**, **LoopTools** (`Relax`, `Space`, `Arc Bend`), **Smart Selection** (`Shortest Path`, `Edge Ring`, `Boundary Loop`, `Grow / Shrink`, `Checker / Louvre`), **Flush-Mount to Face**, **Shrinkwrap**, and **3D Reference Blueprints**.
- **Paint Per Part 2.0 (`Alt+P`):** Floating pure-GL HSV Paint Studio + live 3D **RMB Click-to-Paint / LMB Drag-Sweep Brush** (`Alt+RMB` eyedropper, 1 coalesced `Ctrl+Z` undo step per stroke), Smart Fill scopes (`Sweep`, `Same Type`, `Branch`, `Bucket`), 7 military Tank Material Styles, cross-vehicle saved swatches, `#RRGGBB` hex input, and native `Fuel`/`Powertrain` slot preservation.
- **Edge Rounding 2.0 (`Bevel`, `Smooth Edge`, `Fillet`):**
  - Warped-quad `2.5 mm` Fillet tolerance with automatic `Smooth Bevel` fallback, dent-free curved 3-way corner patches on sloped armour, **Clamp Overlap (`C`, default ON)**, auto-skip of `0°` coplanar diagonals, **Profile (`0–100%`)** (concave cove ↔ circular arc ↔ cast superellipse bulge), and up to **2,000 mm** rounding radius.
  - Compact mode-switched **Edge rounding** inspector with 1-click **Select sharp edges (`≥ 30°`)** & **Select Rounded Faces**, `< 0.2 ms` pure-C# live drag & 60 FPS popup scrub previews, `V` + Scroll segment adjustment (`1–16`), and live Mode switching inside the floating `EDGE ROUNDING` popup.
- **Drawing Sheet Studio & Edge Detection 2.0 (`F9`):**
  - Live interactive preview window with `Clean`, `Book Print`, `Vintage Manual`, and `Technical Blue` presets, custom `#RRGGBB` background color picker (with automatic bright-white ink on dark backgrounds), paper tone & grain, brightness/contrast/saturation/warmth, instant gun/turret arc toggles without re-capture, and 1:1 pan/zoom.
  - **Background Grid on All 4 Tabs:** `[Grid: OFF / Behind / Over]` (`Grid: Behind` stops grid lines cleanly behind the tank silhouette on `Colour`, `Lines`, `See-Through`, and `Blueprint`), plus **Grid strength** and **Grid darkness** sliders and **Line thickness (`1–4 px`)** WYSIWYG full-res export parity.
  - **CAD Edge Detection 2.0:** Tangent-plane hidden-line removal (fixes `130 mm` gun barrel & wheel silhouette self-occlusion), `Mesh.normals` smooth-vs-hard classification (keeps smooth cylinders rib-free while drawing `15°–49°` armour seams and `140°` acute wedge beaks), connected `< 75 mm` island rivet detection (`[Rivets: OFF / ON]`), 2-tier ISO 128 technical pen hierarchy (keeps track treads crisp), and an instant live **Crease angle (`5°–60°`)** slider.
- **Tabbed Inspector, Passive Performance Sweep & Unstable Update Channel:** Compact 4-tab `Quality of Life` card (`Build`, `Shape`, `Paint`, `Studio`), clickable 3D Proportional sphere tag, live 3D **Array / Radial Cloner** & **Scatter 2.0** popups with `Ctrl+Z` undo, in-place `Ctrl+Z` **Set Pivot / Origin**, live drag & popups for **Split Face**, **Circle**, **Merge Faces**, and **Set Length**, fuzzy `Ctrl+Space` search, transmission speed baseline pinning, 11 passive performance optimizations (zero `OnGUI` overhead during Combat/Test Drive, stationary-cursor mesh hover caching, zero-alloc gizmo/turret/bounds caching), and **Stable / Unstable** auto-updater channels (tracking ongoing offline/pre-release updates on `Unstable`).

### Bug Fixes & Stability

- **Fixed Boolean Topology Defects:** Eliminated zero-area sliver faces, duplicate vertex artifacts, mangled sloped-plate triangulation, and black normals on Boolean cuts, recesses, and unions.
- **Eliminated Boolean Freezes & Full Reloads on Large Vehicles:** Replaced slow full-blueprint reloads with minimal-stub in-place `VehicleOp` swaps (`~50–190 ms`) with full `Ctrl+Z` undo.
- **Eliminated Full Reloads on `Set Origin` and `Scatter`:** Both operations now apply instantaneously in-place with single-step `Ctrl+Z` undo instead of reloading the entire vehicle.
- **Fixed Cloth & Camo Net 1.x Limitations & Artifacts:** Resolved rotated add-on ribbon collapse, gun-barrel clipping, non-uniform scale distortion, whip antenna snagging, and slow post-drape reloads (post-drape tweaks now update live in `< 3 ms`).
- **Fixed Bridge 1.x Twist & Collapse:** Resolved unintended twisting and collapsed faces when bridging curved or unequal-count edge loops.
- **Fixed Silent Persistent Modes (`Proportional` & `0.5 mm Grid`):** Proportional Editing (`O`) and `0.5 mm` fine grid no longer stay silently active across sessions without a clear viewport indicator and 1-click reset.
- **Eliminated Drawing Sheet (`F9`) Re-Capture Overhead:** Toggling gun/turret motion arcs, presets, styling, or custom background colors now updates live in the Drawing Sheet Studio without slow full re-captures.
- **Improved Paint Per Part Safety & Workflow:** Replaced tedious per-part inspector clicking with a 3D viewport paint brush + Paint Studio while preserving native `Fuel` and `Powertrain` paint slots.
- **Full Unity 6 / IL2CPP Compatibility:** Replaced legacy IMGUI controls across all QoL floating windows, overlays, and tooltips with pure GL + native UI rendering for Sprocket 0.2.55+ (Unity 6 HDRP / IL2CPP).

# Quality of Life 1.13.2

- **Mirror rivets fix:** fixed runaway duplicate rivet spawning/crashes when riveting with Symmetry enabled, and ensured mirrored rivets apply reliably onto symmetric plates in a single `Ctrl+Z` undo step.
- **Rivet preview & snap:** shows a live cyan rivet preview on hover and drag (line, spacing dots, length/count badge, and amber mirrored preview when Symmetry is on) and automatically snaps rivet lines to straight angles (`0°`/`45°`/`90°`), parallel plate edges, and existing rivets (hold `Alt` to disable snap freely; toggleable in **Mod Options > Building**).
- **Rivet box-select delete (`B`):** press `B` in rivet mode and drag a box to highlight and delete all rivets inside (including generated rivets and mirrored partners) in a single `Ctrl+Z`-undoable step (`Esc` or Right-click cancels).

# Quality of Life 1.13.1

- **Hidden parts (`F2` / `F3`) fix:** stopped hidden parts from flashing solid on face selection or edits and made them truly unclickable (auto-deselects on `F2`, blocks hover/selection candidates, and enforces hidden/ghost state immediately on `ApplyOverlay` and every frame in `LateUpdate`).
- **Reorganized Mod Options:** cleaner 9-tab layout (`General`, `View & Light`, `Building`, `Selection`, `Snap Assist`, `Quick Menu`, `Photos`, `Keys`, `System`) so no page overflows and all keybind tabs live together under `Keys`.
- **Quick Menu overlap fix:** now defaults to `Ctrl + Left-Click` (configurable `Left` / `Right` / `Middle` + modifier in **Mod Options > Quick Menu**) and suppresses overlapping native selection clicks underneath.

# Quality of Life 1.13.0

- **Consistent drawing sheet sizing (F9):** constrains both sheet width and height, caps max scale so compact vehicles and the 1 m ruler stay proportional, isolates motion-arc padding per view, snaps scale for crisp grid/ruler ticks, aligns view labels and dimensions cleanly, and filters non-geometry renderers out of bounds.
- **Clearer UI text:** rewrote tooltips, settings descriptions, status messages, and panel labels into shorter, easier-to-understand plain English (all existing config keys preserved).
- **Next thicken edge hotkey (`Shift+E`) + 1 mm structure size:** cycle a selected corner's thicken edge from the keyboard, and view the active structure's overall `W × H × L` in whole millimetres in Precision & Measurements.
- **Live ground clearance & ground pressure:** shows hull-belly-to-track ground clearance (mm/cm) and nominal ground pressure (`kPa`, `kg/cm²`, `psi` + total track contact area in `m²`) in the Tracks panel (and ground clearance on the hull panel).
- **Live hover measurements:** shows hovered edge length (mm) and hovered face slope angle (°) next to the cursor in freeform mode (toggle in Mod Options > Selection).
- **Quick final-drive slider:** adjust the tracks' final drive ratio directly inside the Transmission panel's Speed & acceleration section.
- **Mirror rivets with Symmetry:** adding, moving, or deleting rivets with Mirror on mirrors the edit onto the opposite side in the same Ctrl+Z step (toggle in Mod Options > Build assist > Mirror).
- **Fixed F3 Isolate keybind on upgrade:** automatically migrates legacy `isolate = NumpadDivide` configs to `F3` so upgrading users get `F3` working immediately without resetting custom binds.

# Quality of Life 1.12.2

- **Part visibility (F2 / F3 / F4) replaces Exploded view:** removed Exploded view (F2 / F3 / F4) and replaced it with non-destructive part visibility controls that never move part transforms: **F2** hides selected parts (stackable), **F3** isolates only the selected parts (press again to toggle off), and **F4** shows all hidden parts.
- **Hidden part opacity (Mod Options):** added **Hide opacity (%)** in Settings > Mod Options (default 0%, completely invisible; 1–100% shows hidden parts as a semi-transparent ghost while keeping them click-through).

# Quality of Life 1.12.1

- **Drawing sheet wireframe fix:** the lines-only picture and the blue blueprint now use the same clean outlines as the colour sheet (part edges, depth steps, sharp corners), so flat plates no longer show their triangle seams. **Clean outlines** in the Drawing sheet settings switches all three back to the full wireframe; it now shows even with Drawing lines off.

# Quality of Life 1.12.0

Helpers for the game's new edge and vertex slide (Sprocket 0.2.57 experimental: Shift+V, or G twice). On stable they stay off and nothing changes. The switches are in Mod Options > Build assist > Slide:

- **Slide amount:** while sliding, the percent and the millimetres moved show beside the mouse.
- **Typed amount:** digits typed while sliding set the amount in percent (minus and a point work, Backspace removes one). Enter or a click confirms. The game's actions on those keys, and QoL's own hotkeys, wait until the slide ends.
- **Line up:** hold Apply prediction (N) while sliding to line the slid point up with the nearest other point or edge middle under the mouse.
- **Edge slide box:** after an edge slide, a box at the bottom left changes its amount, Even, Flip and Clamp afterwards, one undo step each.
- **Slide after cut:** Loop cut with one cut goes straight into sliding the new loop. Also in the mesh panel.

Also new:

- **Outlines on the game's buttons again:** hovering Fill, Merge, Split or Delete outlines what they would change, without pressing them. 1.11.1 had turned these outlines off because the game ran the edit on hover.

Fixes:

- **Pasted and mirrored guns keep their own laying drive.** A gun copied with QoL's clipboard, or by Turret mirror onto a twin turret, still pointed at the original gun's laying drive, trunnions and shield. The editor then logged an error every frame. Guns copied by earlier versions keep the old links.
- **Quieter log on experimental:** no more "Could not find method Execute" warnings at start.

# Quality of Life 1.11.3

Switches for what QoL adds to the editor's Mirror, for designs that differ on each side. They're in Mod Options > Build assist > Mirror, all on by default:

- **Turret mirror** (new): a turret placed with Mirror on gets its body, guns and parts copied onto its twin, and the pair is kept mirrored whenever either moves. Off: each side stays as you build it, so a turret can have, say, two different remote weapon stations.
- **Mirror split** (new): with Mirror on, Split cuts the mirrored edge too. Off: the game's own Split, which cuts one side only. Also in the mesh panel's Mirror fixes section.
- **Mirror merge** moved here from the Settings page.

# Quality of Life 1.11.2

Bug fixes only; no new tools or settings.

- **Mesh tools work on the stable branch again.** 1.11.1 was built against the experimental branch, whose mesh-edit call takes two more arguments, so on stable Flatten, Inset, Bevel and Smooth Edge turned themselves off (`MissingMethodException`). QoL now finds that call on whichever branch it runs.
- **Two hooks attach on experimental too:** undo history for proportional edits, and build prediction's history (both were written for the stable form of that call).
- **Updates stop repeating.** 1.11.1 still called itself 1.11.0, so the updater downloaded 1.11.1 again on every start.

# Quality of Life 1.11.1

Bug fixes only; no new tools or settings.

- **Hovering game mesh tools no longer edits the design.** Fill, Merge, Split and Delete no longer show a QoL hover outline or call the game's live edit actions while the mouse is over their buttons; QoL tool previews are unchanged.
- **Bridge handles turned and curved edge chains at any distance.** It pairs chains without an unintended half twist at wide angles, carries the strip around bends, gives partly-away-facing hooks more room, and accepts curved bridge faces. The existing flipped-side warning remains for genuinely reversed sides.

# Quality of Life 1.11.0

New tools and editor improvements:

- **Set origin** (Ctrl+right-click > Set origin): place a hand-made part's origin at the centre of its whole shape, the
  average position of selected points, or the centre of the selected geometry's bounds. Selecting edges or faces uses
  their points. The part stays in place, including its attachments and mirror twin.
- **Game keys** (Mod Options): rebind digital keyboard and mouse controls for the builder, driving, cameras and general
  controls. Uses the game's Apply, Accept and Cancel flow. Pointer motion, scrolling and analog axes are unchanged.
- **Builder camera speed** (1-100%) and **UI scale** (50-200%) in Mod Options. Camera changes do not affect driving.
- **Show only selected parts** (`Numpad /` by default): hide other parts and their pick colliders; press the key again
  or leave the editor to restore them.
- **Turret movement preview**: blue traverse, yellow gun elevation, green muzzle paths that clear the hull, and red
  paths that collide with it. Settings are in the turret ring and cannon panels.
- **Extrude along normal**: move selected faces by a distance along their shared normal, with side faces to the original
  outline. Negative distances extrude inward; Mirror and Ctrl+Z are supported.
- Cannon panels show **reload timing and firing rate** from available ammo racks; track panels show **track length**.
- **Rename factions** in the Workshop's Factions tab.
- The updater can install compatible QoL releases at startup after checking the release SHA-256, and also updates the
  matching Mod Manager copy. Automatic updates can be turned off in Mod Options > Compatibility.

Safety and diagnostics:

- Each newly opened design is checked for known Play crash risks and repairs the known-fixable turret links and tiny
  Horizontal faces. Before Play, QoL writes and flushes a `QOL_PLAY` design summary to the log.
- Harmony hooks with unverified small inline IL2CPP value arguments or returns are skipped on Windows x64 and listed in
  Mod Options > Compatibility, rather than risking an invalid native value conversion.
- Updater file replacement now restores the old file if installing a replacement fails; user `.old` backups are never
  cleaned up.

# Quality of Life 1.10.8

Bug fixes only; no new tools or settings.

- **Copied turrets crashed Play:** a turret copied with Alt kept the original turret's body and motor links, so Play crashed in the game's turret audio setup ("turret" null). Right after the copy, QoL now links the copy to its own body and motor (one design reload; Restore undoes it). Designs saved with such a turret are repaired the same way when opened, and every QoL design edit checks the links too. Turret to Add-on also works on such designs now.

# Quality of Life 1.10.7

Bug fixes only; no new tools or settings.

- **Play crash from tiny faces:** a Horizontal corner on a face too small for the game to give a normal (a triangle under about 5 mm2) made Play crash (NaN plate points, then PhysX). QoL now sets such corners straight in: on every design-level edit (Boolean cuts, merge, union, slice, drape, scatter, mirror side, set origin; the whole design is checked, so older bad corners are fixed too), on each new face of its mesh tools (bevel, fillet, loop cut, inset, subdivide, merged holes), and after each change to the shape being edited (points moved or scaled, the game's own Create Hole, Separate). Larger faces and other thickening modes are never touched. Each fix writes a `QOL_GUARD` line to the log.
- **Turret mirroring crash** (PR #28, by madisavage): a mirror twin made while placing a turret no longer takes over the original's traverse motor, so switching Mirror off mid-placement no longer crashes Play.
- **Linux deploy script** (PR #28): `tools/deploy.sh`, the Proton version of `deploy.ps1`.

# Quality of Life 1.10.6

- **Rotation angle** (new, Discord suggestion): while you turn a part or points with the game's rotation tool, the angle turned so far shows beside the mouse, rounded to the snap step when snapping. Mod Options → Rotation angle turns it off.
- **Extrude with proportional editing:** faces extrude again with proportional editing on. Extrude leaves the new faces exactly on the points they came from, and proportional editing dragged those base points along at full strength, so the faces only moved. A move whose points sit on points that stay (a fresh extrusion or copy) now moves only the selection.

# Quality of Life 1.10.5

Bug fixes only; no new tools or settings.

- **Make the mirror side a real add-on** on a turret off the centre line: the game shows such an add-on's mirror side across the centre of its turret (its nearest moving part: a turret ring, trunnions or gun barrel), not across the tank. QoL now does the same, so the new add-on lands on that turret where the mirror side was, instead of across the tank. Merge, Boolean cuts and Separate place mirror sides the same way.
- **Its done message** is shorter, so it fits the status bar: "Done: the mirror side is its own add-on. Mirror was switched off so each side moves alone."

# Quality of Life 1.10.4

Bug fixes only; no new tools or settings.

- **Point and edge picking:** accounts for every outer/inner triangle crossing of thick, warped plates. Points tucked just inside a nearby plate are easier to grab; deeper hidden geometry still needs X-ray.
- **Fresh clicks:** changed views, part transforms and reindexed meshes invalidate cached hover results. Clicks always check again.
- **Exploded view and Play:** parts collapse and exploded view switches off before the vehicle is built for play, preventing the save finalizer from spreading parts again before physics starts. Editor destruction also restores the view.

# Quality of Life 1.10.3

- **Point and edge picking:** points and edges in a crease, like under an overhang, can be picked (their own faces counted as hiding them).
- **Measurements and drawing sheet:** the vehicle's height comes from its shape, not the boxes round slanted plates (a tank 2.96 m tall showed 3.90 m).
- **Fullbright:** no white glare on glossy plates.
- **Select linked** (right-click menu, tool search) selects everything joined to the selection; it used to fail. **Invert selection** there works.
- **Fillet:** edges between two faces in one plane are left as they are, so select all and Fillet works.
- **Support report:** the user folder is hidden in file addresses too.
- **Text:** key names read "Ctrl+Shift+Space" (not left and right keys); stars and arrows the game's font lacks are replaced; clearer OBJ export note; a refused edit is logged as a warning, not an error.

# Quality of Life 1.10.2

- **Orthographic view:** the move, turn and scale arrows are easy to grab (their click areas were up to 50 times too big, so a click often took the wrong handle).

# Quality of Life 1.10.1

- **Orthographic view:** moving points and parts with the mouse or the arrows goes at normal speed (it jumped many times too far).

# Quality of Life 1.10.0

New:

- **Workshop** (`Ctrl+Shift+Space`): tool presets, saved part groups with geometry thumbnails, clipboard history, saved geometry selections, pinned checkpoints, recovery as a new vehicle file and a shareable support report.
- **Tool search** (`Ctrl+Space`): every action by name, with favourites and recent actions; **part patterns** repeat the selected parts along a line or round a circle.
- **Hover outlines:** with the mouse over a mesh tool's button (QoL's, and the game's Fill, Merge, Split and Delete), what it would make is outlined on the part (what Delete takes away, in red). Tools act at once, with no Confirm window; Ctrl+Z undoes them.
- **Hover highlight:** marks the point or edge a click would pick, and outlines the face under the mouse in Faces mode.
- **Point and edge picking:** the closest visible target within a screen radius; Alt+N cycles overlapping ones (Mod Options > Selection).
- **Precision** (structure inspector): measurements, exact lengths, sliding along edges, reference alignment, several loop cuts with an offset, connected or topology-distance falloff, mesh-health inspection and welding of selected duplicate points.
- **Smart corners** (mesh panel > Corners): each corner left on Auto gets the game's thickening way that meets the plates round it best, saved with the design.
- **Create Hole:** points at the four cardinal directions (32 segments by default; Ring switches back to Flat sides); touching flat faces get one hole through them (Hole per face: one each); hovering the button outlines the holes.
- **Split** (the game's edge cut) cuts both sides with Mirror on, in one edit.
- **Fillet:** spherical corners where three convex edges meet, smooth shading on the rounds, and Auto control edges with adjustable spacing.
- **Smooth Edge:** right-angle rounds are true cylinders with spherical corners (no dented junctions); rounds too wide for the faces are refused.
- **Drape as a net:** Holes (mm) sets the hole size, down to 2 mm.
- **Predictive build assist** (off by default, Mod Options > Build assist): movement guides to nearby points, edge middles and face centres; hold N to use one.
- **Relative snap** (Mod Options): snapped moves go in whole grid steps, so off-grid shapes keep their shape.
- **OBJ:** import streams large files with units, up axis, dimensions and a rotatable preview; export writes large files straight to disk.
- **Black box fix** (Mod Options, on by default): for graphics cards where smoke and fire show black boxes.
- **View settings** (orthographic views, backdrop, zoom in close) moved to Mod Options > Settings > View.

Fixes and safety:

- **Size limits:** Merge faces, Create Hole and OBJ import refuse results past the game's 65,535 points, edges, faces or corners per part, before anything changes.
- **Edits stay with their vehicle:** an edit, Restore or drawing started on one vehicle stops if another is opened first.
- **In-place edits** compare every part's whole shape (points, thickness, corners, weld marks, rivets) in their safety trial; anything off loads the planned design instead.
- **Align** and new faces: crossed (bow-tie) plates are refused.
- **Own paint** follows parts made by Separate, Scatter, Make mirror side real and turret twins; merged or deleted parts leave the paint lists.
- **Selection steps** (Select between splits, Select reported points, saved selections) undo with Ctrl+Z.
- **Mirror matching** picks the nearest point, so a seam with doubled points pairs the right faces.
- **Keep only the overlap** on open plates (a sawtooth of single plates) just trims them.
- **Thickening repair** before a mesh tool is put back if the tool is refused.
- **Pinned backups** are kept even when their note is damaged; saved part groups always show up in the list, and one too big to open can still be deleted.
- **Radial patterns** that would stack copies (a sweep past one turn) are refused.
- **Drawing sheet:** tall or long designs draw (the views shrink to fit the graphics card); F11 waits until a photo is done.
- **QoL windows** (Workshop, tool search, part patterns) always give the editor's keys back when they close.
- **Selection sets** skipped after a shape change load again once Ctrl+Z brings that shape back.
- **Drive recorder** (diagnostics) checks the game still keeps its drivetrain where it reads it, and stays off if not.
- **Lighter:** measurements, point and edge picking, hover outlines, the Workshop, part patterns, proportional editing and acceleration runs do much less work.

# Quality of Life 1.9.0

- **Right-click menu:** Ctrl + a right click that doesn't drag opens a Blender-style menu at the mouse with what
  fits the selection: the game's own actions (duplicate, flip, mirror, delete, the mesh edits) and QoL's tools, each
  with its key. Game actions run as if their key was tapped. Settings > Mod Options > Right-click menu chooses what
  opens it (Ctrl, Alt, Shift or Off) and which items show.
- **Drape as cloth:** an add-on's top becomes a sheet of cloth, or a camouflage net, dropped onto the vehicle until it
  settles (position-based cloth: springs, collisions, friction). Spacing, stiffness, net hole size, and Lands on:
  everything, only the selected parts, or all but them. Game parts with no shape (hatches, periscopes, wheels,
  tracks) catch it as boxes around them, open plates catch it from both sides, and after it settles every edge that
  pokes out between its points lifts the nearest spot of cloth clear of it. At most 4,000 points (it runs on the
  game's main thread).
- **Scatter add-ons over this:** copies of the other selected add-ons land at random on a part, standing on its faces
  (faces looking up only, or all), area-weighted, up to 300.
- **Boolean with this add-on:** besides the two cuts, **Keep only the overlap** (intersect), **Join into one shape**
  (union, seams welded) and **Slice in two** (the inside becomes a new add-on).
- **Make the mirror side a real add-on:** the copy the game shows on the other side becomes an add-on of its own, its
  points mirrored; a twin pair stops being a pair. Mirror turns off afterwards, as dragging with it on re-mirrors.
- **Set origin to the shape's middle** and **Parent to active** (the last selected part), from the menu.
- **Mirrored turrets:** moving one of a mirrored pair keeps its twin mirrored and centred, and each ring keeps its own
  traverse drive.
- **Create Hole:** the game's circle collapsed on faces looking straight forward or back (and shrank on faces tilted
  toward them); QoL makes the circle the game meant, so those faces get full-size holes.
- **Gear spacing:** the transmission's Smooth button keeps first and top gear and picks the spacing that reaches
  speed fastest (QoL's drivetrain maths times each), or the game's equal steps when nothing is at least 1% quicker.
- QoL's design maths mirrors only Flipped parts that have a mirror twin (Set origin moved standalone Flipped add-ons
  by twice their box's offset). A thicken edge of 0 stays "none" through merges.
- Shorter labels in QoL's panel sections and Mod Options: the game's label column holds about 14 characters, and
  longer ones overlapped the next row. Tooltips keep the full wording.
- Offline tests pass (cloth, scatter, union, slice, real mirror, turret mirror poses, the circle fix); built against
  0.2.56.2, with every game type and member checked present in 0.2.55.5 too.

# Quality of Life 1.8.8

- One build for **Sprocket 0.2.55.5 and 0.2.56**. 0.2.56 moved the engine panel into
  `Sprocket.EngineDesigner.Editor.dll`, and 1.8.6/1.8.7 named it there, so on 0.2.55.5 Speed & acceleration
  failed every frame and QoL's panel sections were gone after leaving the editor once. QoL now finds the engine
  panel while the game runs, in whichever assembly has it.
- Leaving the editor tidies up each tool on its own: one that fails no longer stops the rest.
- A tool that needs something this Sprocket version doesn't have turns itself off for the session with one
  warning instead of an error every frame. The "same error again" line names the error.
- Merge add-ons refuses a merge that would give one part more than 65,535 faces, corners, edges or points, and
  says so. The game can't load a shape that big: the merge used to fail without a word.
- Every game type and member QoL uses is checked present in both versions' interop assemblies; the offline
  tests pass. Gameplay on both versions remains unverified.

# Quality of Life 1.8.7

- Works with the **Sprocket Mod API** (furryaxw/SprocketModAPI) when it is installed, and exactly as before
  without it. QoL appears in the API's Mod menu with its name and description, its settings are on its page
  there (kept in step with the config file both ways), and its 25 keys are in the API's keybinding window.
- A key changed in QoL's own window carries over to the API's; after that a key rebound in either window is
  the same key in both. QoL still reads the keys itself, so Ctrl keeps meaning "the other way" (back, left,
  from below).
- Mod ID `hans21223.quality-of-life` (saved keys and settings in the API are kept under it).
- Offline checks pass with and without the API present; gameplay remains unverified.

# Quality of Life 1.8.6

- Rebuild for **Sprocket 0.2.56.0**. The game moved its engine editor types into
  `Sprocket.EngineDesigner.Editor.dll`; QoL now references that assembly for the engine inspector
  and its Speed & acceleration section.
- All 68 hooks match the fresh game interop, and 51 relevant native methods retain their instruction
  logic after address relocation. Offline compilation and native/API checks pass; gameplay remains
  unverified. The 1.8.5 hole, mesh and photo fixes are retained.
- Use 1.8.5 with **Sprocket 0.2.55.5**. The new engine editor assembly is absent from that build.

# Quality of Life 1.8.5

- Fix Create Hole collapsing into a point and leaving crossed or overlapping plates. Reject a collapsed ring
  or a selection spanning several faces before removing the original face. Check every hole boundary edge
  and the complete filled area, and restore the original shape if either mirrored cut fails. Undo and redo
  keep a valid mesh. Hole geometry regressions pass offline; native editor behavior still needs playtesting.
- Fix plate structures failing to load after Merge faces and other mesh edits. Removed faces and edges now use
  the game's deletion helpers, which unlink their corner and point connections before compacting the mesh.
  Surviving corners keep only thickening edges that still belong to their point.
- Check the whole mesh's connections before editing and after rebuilding, including the game's triangle/quad
  limit, rather than reporting success from the new faces alone.
- Split selected faces now rebuilds neighbouring borders as triangles and quads. The previous single expanded
  neighbour could have five or more corners and fail during the next edit or reload. The split remains local;
  neighbouring plate shape, shared borders and thickness are preserved.

- **Settings > Mod Options > Photos:** choose Screen, 2K, 4K, 6K or 8K for F8 photographs. The long edge is
  2560 / 3840 / 5760 / 7680 pixels, keeping the original aspect ratio. Screen remains the default.
- Choose **Render** to draw the actual photo camera to a target at the chosen resolution for one frame, or
  **Upscale** to resize the finished screenshot. Native render retains the game's camera-specific vehicle/effect
  path without changing the window size. Restore its output target, rect, aspect and dynamic-resolution setting.
- Keep maximum-quality capture, temporary settings/overlay restoration and opaque RGB output. Cancelled and
  timed-out captures release their render targets. Reject render dimensions above the GPU texture limit before
  changing settings. Size/aspect/colour regression tests and drawing PNG checks pass; native capture awaits testing.

# Quality of Life 1.8.4.1

- **Drawing sheet top speed** now comes from the same drivetrain maths as the Speed & acceleration panel (forward and reverse). It used to take the rev limit at the wheel's radius, capped by the track panel's speed limit, which read too fast.
- **Shortcuts box can be moved:** drag it by its title bar; it stays where you put it. While the mouse is over it, the editor's camera and clicks leave it alone. Mod Options > Settings puts it back beside the part panel.

# Quality of Life 1.8.4

- **Speed & acceleration, rebuilt on the game's own drivetrain:** the estimate now runs the game's engine, gearbox, clutch, sprocket and track maths step by step, as its own physics jobs do, with every input read from the design: the engine's torque curve, rev limiter and inertia, the gearbox and its shift times, each track's sprocket radius, belt bending and drag, the belts' grip and slip, rolling resistance (including the share that loads the belts) and the vehicle's mass. Against recorded test drives: top speed within 0.1%, each gear's acceleration within about 3%, 0-60 km/h within about 2% (the first 10-20 km/h read slower, as the tank's launch rocking isn't modelled). The panel shows every gear's own top speed (marked when the engine can't reach its rev limit in that gear), the top speed with its rpm and track slip, and 0-20 / 0-40 / 0-60 km/h times, worked out in the background. No test drive is needed first any more.
- **Every Quality of Life key can be changed:** F1-F11, the numpad views, P, T, I, V, U, O and Ctrl+J. Panels and hints show the keys as you bound them.
- **Mod Options tab in the game's Settings:** after Controls, drawn with the game's own fields, with three pages: Tool keys, Editing keys and Settings (hotkeys box, part mass markers, mirror merge, rotation snap, exploded view spread, flashlight and fullbright brightness, design backups kept). Click a key, then press the new one; Esc cancels, Backspace leaves it without a key, keys shared by two actions show red. **F11** opens the same keys in a window anywhere.
- **Section names:** "Drawing sheet" and "OBJ export / import" no longer name their key (it can be changed). Folded sections stay folded.
- **Diagnostics:** an optional drive recorder (Mod Options > Settings, off by default) writes your vehicle's drivetrain to `BepInEx\SprocketQoL-drives` while you drive, to check the speed figures against the game.

# Quality of Life 1.8.3

- **OBJ export menu (F10):** choose categories or individual parts, with search, paging and quick selection buttons. Exterior parts start selected; engines, powertrain, transmissions, ammunition, internal fuel tanks, crew, gunner sights, turret traverse motors and laying drives start unselected.
- **Preserved placement:** export geometry in a shared tank coordinate frame, in metres with Y-up, retaining relative positions, rotations, scale and mirrored geometry. Material and texture files accompany the OBJ; keep them together. Close exploded view before export.
- **OBJ import to the faction library:** save one editable plate-structure blueprint in the chosen faction's `Blueprints\Plate Structures` folder. OBJ objects become disconnected pieces with their relative positions retained; choose the blueprint name, scale and whole-mm plate thickness. Import does not change the open tank or create a complete vehicle. Existing files are preserved.
- **Real-world OBJ files import:** faces with no area (slivers, collapsed or self-crossing polygons, which most models and the game's own export contain) are left out and counted instead of rejecting the whole file. A very large import (over 50,000 faces) is flagged as possibly slow to open in the game. Scale and thickness accept a comma or a point.
- **Faces around cuts and holes, reworked:** **light fill** and **smooth fill** (formerly light/smooth rings) now use Delaunay refinement (Ruppert/Chew with Üngör's off-centres, as in Shewchuk's Triangle): points go inside the face wherever a triangle would be a long sliver, for any outline (notches through a plate's edge, several holes, holes near corners), where the old rings only handled one hole in the middle of a face and everything else fell back to fans. Points are smoothed, triangles paired into quads with augmenting chains (far fewer leftover triangles), and smooth fill adds a ring of quads along curved edges. **Fewest points** stays a constrained Delaunay triangulation: with no added points that is already the best possible (Blender gives the same). Fills are now mirror-exact: a face and its mirror twin, or a face across the centre line, get matching points and faces, so the editor's Mirror keeps pairing them. Edges shared with neighbouring faces are never split, so a hole very close to a long plate edge can still leave thin faces there.
- **Create Hole circles sit square to the part:** the circle used to start from the face's first corner, tilting it a few degrees (differently on each side). It now has a flat top and bottom, 4 segments make an upright square, and mirrored faces get mirror-image circles.
- **Drawing sheet settings in one section:** appearance, movement limits and blue blueprint options are under one **Drawing sheet (F9)** heading.
- **Fixes:** Hole quality's "rectangle box" layout was ignored by Create Hole (it made smooth rings). The drawing sheet's top speed now uses the engine's rev limit and its L/ figure the gun's total length, both matching the Speed & acceleration and Cannon panels. F10 outside the editor no longer shows a message.
- **Import scope:** OBJ import restores geometry, not textures or functioning tank mechanisms. Geometry, format and export-policy checks run offline; native menu behavior, appearance and loading the imported plate structure still need in-game testing.

# Quality of Life 1.8.2

- **Fillet:** round selected edges with a circular curve tangent to both adjoining faces. Set the radius and segments; Mirror and one-step Undo apply. A radius that cannot fit is rejected before changing the mesh.
- **Individual add-on paint:** retain extra paint presets and part assignments when saving and reloading a design, including resetting a part to vehicle paint. Previously missing paint cannot be recovered from a save that no longer contains it.
- **Mirrored turrets:** disconnect deleted rings from their traverse motors, avoid duplicate movement callbacks, repair shared or crossed drives when completing mirrored placement, and isolate nested-copy bookkeeping.
- **Mass markers:** the COM view filter hides part mass diamonds as well as the vehicle marker. The separate Part mass markers setting controls the diamonds while COM is enabled.
- **Editor UI:** shorter names, clearer tooltips, grouped foldouts, width-aware help and a shortcut panel that follows the inspector and supports paging. Existing foldout preferences are retained.
- **Geometry and clipboard reliability:** reject invalid mesh results and stale selections before applying edits; preserve surrounding edge flags, corner thickness, paint, settings and implicit mirror images. Cutting an independent attachment no longer expands to an unrelated turret.
- **Drawing and photo reliability:** prevent overlapping F8/F9 captures and conflicting edits, restore render targets and temporary settings on failure, validate PNG data and replace files only after writing a complete temporary image.
- **Performance:** cache repeated acceleration predictions, paint lookups and renderer scans; avoid repeated face merge and fill work. Acceleration estimates no longer shift into a gear that cannot pull.

Generated/Standard shape controls use the game's original tools; the experimental expansion is not included.

Validation uses the Sprocket 0.2.55.5 / Unity 6 interop wrappers and focused offline regression suites. Native placement, Undo, save/reload appearance and actual UI rendering still need in-game testing.
