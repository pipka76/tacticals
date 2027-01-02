# Art style

**Toy soldiers on a sunny table.** Chunky low-poly models in clean, warm, slightly too bright colours. Cartoony, in the
direction of Tiny Troopers 2: our own models and designs, with the same kind of charm.

| Now | Draft of this style |
|---|---|
| ![now](ArtStyle/now.png) | ![draft](ArtStyle/draft.png) |

Same models, same camera. Only the colours, the baked shade and the light differ. (The draft is a test render; the game's
assets have not been changed yet.)

## The five rules

1. **No painted textures.** A surface is one flat colour from the palette below. No photo textures, noise, scratches,
   roughness or normal maps. Detail is modelled, or it is left out. The one exception is [decals](#decals).
2. **Three things make depth:** flat-shaded facets, a soft baked shade (darker at the bottom, lighter on top), and the sun.
3. **Nothing is metallic.** Metallic 0, roughness 0.9 everywhere. Metal is a colour (`Steel`, `Gunmetal`), not a reflection.
   Our metals are at 0.5-0.8 today, which is why the tank and heli look nearly black.
4. **Nothing is black or white.** The darkest is `Rubber`, the lightest `Snow`. Shadows lean blue, lights lean yellow.
5. **It must read from the battle camera.** Look at it at 60 px high. If a detail can't be seen there, make it bigger or drop it.

Who gets attention, most to least: **team colour → units → things you can use (crates, turrets) → structures → trees →
ground.** Saturation and contrast follow that order, so the ground is always the calmest thing on screen.

## Palette

Use these exact material names in Blender, one Blender material per row.

| Material | Colour | For | Replaces today |
|---|---|---|---|
| `TeamColour` | white, tinted in code | uniform, helmet, flag, parachute, vehicle markings | `TeamColour` (grey #888888) |
| `Armour` | `#a39a5c` | hulls, turrets, gun shields, barrels | `Metal`, `TurretMetal`, `Turret2`, `MEtalc` |
| `ArmourDark` | `#747043` | second tone: hatches, panels, grenade and rocket bodies | `CanMEtal`, `HangarMask` |
| `Gunmetal` | `#4d5257` | tracks, machine guns, rifles | `TurretMetal` on guns |
| `Steel` | `#9aa3a6` | hubs, pistons, pins, wire, fence | `PistMEtal`, `FenceMetal`, `FenceRimMetal`, `wire` |
| `Rubber` | `#33343a` | tyres, lenses, eyes, slits | `Material.003`, `Black`, `Lens` |
| `Brass` | `#e0a63c` | shells, bullets, rocket tip | `Bullet`, `BulletTip`, `RocketTip` |
| `Skin` | `#e3a982` | faces, hands | `SoldierSkin` |
| `Leather` | `#6b4630` | boots, belts, grips | `Leather` |
| `Canvas` | `#b9a36a` | tents, covers | `Material` in the tent |
| `SandBag` | `#d9bd8a` | sandbags | `SandBag` |
| `Wood` | `#b87a45` | crates, planks, towers | `Wood`, `box1` |
| `DarkWood` | `#7a4a2c` | trunks, beams, crate insides | `DarkWood`, `box2` |
| `Concrete` | `#b9b4a6` | bunkers, tower legs | `Concrede`, `Material` in the tower |
| `Stone` | `#9a958c` | rocks, fire ring | `Stone` |
| `Dirt` | `#8a5f3c` | trench walls, craters | `Dirt` |
| `Roof` | `#c4523a` | roofs, the rare warm accent | `Roof` |
| `Leaf` | `#3f8a4a` | tree crowns | `Leaf3` |
| `Decal` | `decals.png` | stars, numbers, stripes, icons | |
| `Snow` | `#f4f1e8` | the lightest light, if ever needed | |

A new colour needs a reason: try an existing row first. At most **4 materials on a prop, 6 on a vehicle.**

**Names the code depends on.** Don't rename these in a model without changing the code:
`TeamColour` (`Soldier.TintTeamColour`), `SandBag` and `Dirt` (`Trench`), and a tree's trunk must contain `Wood`, its crown
`Leaf` (`ForestTree`). The soldier's uniform is found by position, as surface **2** of `SoldierMesh`, so keep his material order.

### Team colours

| Team | Now | New | Why |
|---|---|---|---|
| Blue | `#182e65` | `#4a86dc` | now too dark, reads as black from above |
| Red | `#ff0000` | `#dc4a3c` | pure red flattens the facets |
| Green | `#00ff00` | `#35c78f` | moved to mint, away from grass and trees |
| Yellow | `#ffff00` | `#f4c430` | golden, away from sand |
| Villagers | `#73542e` | `#8f6a3e` | stays plain |

They are set in `Soldier.cs` (`BlueTeamColor`, `TeamColor`, and the same colours again in `ApplyTeamColor`). Flags, parachutes
and a network battle's own-team HUD icons follow `TeamColor`. Nothing else in the world may use these colours.

## How to make a model's "texture"

1. **Model chunky.** Exaggerate what identifies it (helmet, barrel, rotor), thicken thin parts to at least 5 cm, and bevel big
   edges with one segment. Shade Flat; no subdivision.
2. **Assign palette materials** per face. Split by what the part *is*: a tank's tracks are `Gunmetal`, its hull `Armour`.
3. **Bake the shade** with the script below. It writes a vertex colour that multiplies the flat colour, so no UVs and no image
   are needed, and team tinting still works.
4. **Export glTF (.glb)**, not FBX: *Data → Mesh → Vertex Colors → Use: Active*.
5. **In Godot, check every material has *Vertex Color → Use as Albedo* on.** Godot 4.7 leaves it off on the first surface of
   each mesh (see [To build](#to-build-first)).
6. **Look at it in battle**, on grass, next to a soldier, zoomed out.

Select the objects in Blender's Object Mode and run this in the Scripting tab:

```python
import bpy
from mathutils import Vector

PALETTE = {
    "TeamColour": "ffffff", "Armour": "a39a5c", "ArmourDark": "747043", "Gunmetal": "4d5257", "Steel": "9aa3a6",
    "Rubber": "33343a", "Brass": "e0a63c", "Skin": "e3a982", "Leather": "6b4630", "Canvas": "b9a36a",
    "SandBag": "d9bd8a", "Wood": "b87a45", "DarkWood": "7a4a2c", "Concrete": "b9b4a6", "Stone": "9a958c",
    "Dirt": "8a5f3c", "Roof": "c4523a", "Leaf": "3f8a4a", "Snow": "f4f1e8",
}

def linear(hex_colour):
    values = [int(hex_colour[i:i + 2], 16) / 255 for i in (0, 2, 4)]
    return [v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4 for v in values]

meshes = [o for o in bpy.context.selected_objects if o.type == "MESH"]

for material in {s.material for o in meshes for s in o.material_slots if s.material}:
    if material.name not in PALETTE:
        print("Not in the palette:", material.name)
        continue
    bsdf = next(n for n in material.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (*linear(PALETTE[material.name]), 1)
    bsdf.inputs["Metallic"].default_value = 0
    bsdf.inputs["Roughness"].default_value = 0.9

heights = [(o.matrix_world @ Vector(c)).z for o in meshes for c in o.bound_box]
low, high = min(heights), max(heights)

for mesh, world in {o.data: o.matrix_world for o in meshes}.items():
    shade = mesh.color_attributes.get("Shade") or mesh.color_attributes.new("Shade", "FLOAT_COLOR", "CORNER")
    mesh.color_attributes.active_color = shade
    normals = world.to_3x3().inverted().transposed()
    for face in mesh.polygons:
        up = max(0, (normals @ face.normal).normalized().z)
        for i in face.loop_indices:
            z = (world @ mesh.vertices[mesh.loops[i].vertex_index].co).z
            t = min(1, 1.6 * (z - low) / max(high - low, 0.0001))
            v = (0.62 + 0.38 * t) * (0.86 + 0.14 * up)
            shade.data[i].color = (v, v * (0.97 + 0.03 * v), v * (0.92 + 0.08 * v), 1)
```

Select everything that belongs to one unit together (hull, turret, barrel), so they share one gradient.

Model colours are changed in Blender and exported again, never overridden in Godot or by code (team colours aside).

## Decals

Small flat images for what would be silly to model: a star, a unit number, hazard stripes, a crate's icon. One or two colours,
hard edges, no wear or dirt, at most two or three on a model, big enough to read from the battle camera. They all share one
image (`decals.png`), on small separate faces just above the surface, with their own material `Decal`. That material is the
only one on a model with an image.

## What to remodel

Colour alone makes the models fit together; the charm comes from their shapes. In this order:

1. **Tank:** the most visible and the plainest. Shorter, taller, rounder turret, fat barrel, visible wheels in the tracks, a
   proper hatch, a team band, a star. Room for it: 668 triangles now, up to 2 500.
2. **Heli:** one colour and no windows now. Big bubble cockpit, stubby tail, thick rotor blades, team-coloured doors.
3. **Soldier:** the proportions are already good. Rebuild at up to 3 000 triangles (10 336 now) with a bigger helmet, hands and
   boots. Keep the skeleton, mesh name and material order, so animations and team tinting still work.
4. **Metal fence:** posts and a few thick wires instead of 32 692 triangles of mesh.
5. **Artillery, turret, tower:** thicken the thin parts, add team markings.

Trees, crate, sandbags and tent only need the new colours.

## Part by part

### Soldiers
- Big head and helmet, big hands and boots, short legs: about 3 heads tall. Helmet and torso carry the team colour, since those
  are what the camera sees.
- Face: skin plus two `Rubber` eyes. No mouth, no stubble.
- Gear is a silhouette, not a texture: a rocket tube or binoculars must be recognisable by shape.
- Villagers: the same body, brown clothes. Ideally no helmet, so they never read as an army.

### Vehicles and artillery
- Two tones (`Armour`, `ArmourDark`) plus `Gunmetal` running gear. Squat and wide, barrel about a third too thick.
- **Give each one a `TeamColour` area seen from above:** turret-top band, heli tail band and doors, gun-shield stripe. Tank,
  heli and artillery have none today, so nothing on the model says whose it is. Empty ones show neutral grey.
- Glass: `Rubber`, with one lighter facet modelled as the glint.
- Wrecks: same model, every colour at 35% brightness; the existing fire and smoke do the rest.

### Weapons, ammo, crates
- `Gunmetal` bodies and `Brass` ammo: brass is how ammo says "pick me up".
- Crates are light `Wood` frames over `DarkWood` boards, with the content's icon on the lid as a decal.

### Structures
- Player-built things are `Wood`, `SandBag` and `Steel`; permanent ones are `Concrete`. Openings are `Rubber`, so a slit reads as a hole.
- The turret already has `TeamColour` parts, but no code tints them yet. Towers get a small flag or band.
- Construction stays as it is: blue see-through blueprint, yellow progress.

### Ground
- Flat height bands, hard edges, no ground texture. New `Minimap.BandColors`, low to high:
  `#6f9f48` `#7eac4f` `#90b858` `#a5bf64` `#bcc272` `#cdbf86` `#dccfa8`. Only the lowest has been tried in a render; tune the rest in game.
- `Plains` gives ground and grass the brightness of `BandColors[0]`, so both get exactly the colours the minimap shows.
- Grass tufts take their band's colour, at most 15% darker. They are trim, not detail: short, few, clumped.
- Sand `#f0dcaa`. Dirt, craters and trench walls are `Dirt`. Scorch marks have a faceted edge, not a blurry one.

### Trees and plants
- Keep the stacked conifers; they already fit. Crown `Leaf`, trunk `DarkWood`.
- Vary each tree's brightness by ±8% and its hue a little towards yellow or blue, so a forest isn't one flat mass.
- New plants: round bushes and stumps before flowers. Never alpha-card leaves.

### Water
- Three flat steps: foam `#eef8f5`, shallow `#5cc4c0`, deep `#2f7fa8`, with hard edges between them.
- Drop the small ripple normal maps and the gloss (roughness 0.04 → 0.6): that realistic sea is the least cartoony thing we
  have. Keep the big slow waves and make them faceted.

### Light and sky
- Sun: warm `#fff0d2`, energy 1.15, pitch -52°, yaw -38°, soft shadow edge (`shadow_blur` 1.5). Shadows reach 260 m
  (`directional_shadow_max_distance`), since the ground is about 130 m away at the furthest zoom.
- Ambient: a flat colour, `#b4c8ea`, energy 0.55, so shadows are blue rather than black. Sky `#a9d3e6`.
- One setup for every level: Plains and Campain Demo have it, the menu background not yet.

### Effects
- Solid low-poly pieces that shrink away; no soft see-through puffs (tried for smoke, looked wrong).
- Fire goes `#fff2a0` → `#ff9a2e` → `#d9482b`, then smoke `#6b6660` → `#b5b0a8`. Few big pieces, quick pop, slow smoke.
- Muzzle flash: one star-shaped mesh, two frames. Dust: the colour of the ground it came from.
- Smoke screens stay near white, so they read as a tool and not as a fire.

### Fog of war
- Stays flat and faceted. Tint it blue (`#2a3a55`) rather than black.

### Minimap and icons
- White side-view silhouettes with one drop shadow, from `Tools/minimap_icons.py`. Rounded parts get few segments, like the models.
- The minimap uses the world's colours: change `BandColors` and both follow.

### Battle HUD
- Dark panels `#1f2a1e` at 80% with square corners, instead of today's neutral `#1f1f1f`, so the HUD belongs to the menus.
- Colour means something: team colour, amber = attention, red = enemy or fire. Everything else is white or faded.

### Menus
- "Field Tabs" stays: sand `#f6f4ef`, olive `#4f6b3a`, dark green `#2e4423`, text `#1f2a1e`, square corners, green left stripe.
- The 3D background is the opposite of the game: a flat sand-coloured sky over nearly black grass. Give it the battle light and palette.
- The old PNG buttons in `Assets/UI` (`BattleButton`, `*Unit`, …) are not in this style. Don't copy from them.

## Budgets

| | Triangles | Now |
|---|---|---|
| Small prop, weapon | 50-500 | crate 840 |
| Soldier | up to 3 000 | 10 336 |
| Tree | up to 600 | 260-580 |
| Vehicle, gun | 700-2 500 | tank 668, heli 1 038, artillery about 4 400 |
| Structure | 300-2 500 | trench 3 882, **metal fence 32 692** |

## To build first

In this order, since each step makes the next easier to judge:

1. **Light and ground:** done, except the new `BandColors` and the menu background.
2. **Team colours** in `Soldier.cs`.
3. **Import script:** an `EditorScenePostImport` in C# that turns `VertexColorUseAsAlbedo` on for every surface with vertex
   colours. Tried in GDScript in a scratch project: it fixes the first-surface problem from step 5 above.
4. **Tank as the pilot model:** palette, shade, team band, and code to tint it (`ApplyTeamColor` does nothing for vehicles yet).
   Judge it in battle, adjust this guide, then do the rest.
5. Heli, artillery, turret → soldier → crates and structures → water → menu background.

## Checklist

- [ ] Only palette materials, metallic 0, no images except `Decal`
- [ ] Shade baked and visible in Godot on **every** surface
- [ ] `TeamColour` visible from above, if it can belong to a team
- [ ] Recognisable at 60 px high, in front of grass and of forest
- [ ] Brighter than the ground, less saturated than the team colours
- [ ] Mesh and node names unchanged, if it replaces an existing model
