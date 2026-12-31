#!/usr/bin/env python3
"""
Generates the minimap icons in Assets/UI/Minimap/ (Soldier, Tank, Heli, Artillery, Parachute, Skull, Flag, Camp, Waypoint) and the
command icons in Assets/UI/Commands/ (Move, Patrol, Board, Exit, Deploy, Land, Spot, Fire, Build, Smoke) and the
crate content icons in Assets/UI/Crates/ (SmallTower, BrowningTurret, Grenades, Sandbags, Trench), all in the same style.

Style: side view (after the old Assets/UI/*Icon.drawio.svg), flat low-poly shapes - rounded parts
are polygons with a few segments - in plain white with one soft drop shadow. White, so Godot tints
them per team through the icon's modulate (Scenes/Menus/MinimapUnitIcon.tscn). Plain SVG only: no
CSS, no text, which Godot's SVG importer would not render.

Every icon is a list of shapes on a 64x64 canvas (y grows downwards). Edit the coordinates in
ICONS / COMMAND_ICONS and run from the repository root:

    python3 Tools/minimap_icons.py            # writes Assets/UI/Minimap, Commands and Crates/*.svg
    python3 Tools/minimap_icons.py some/dir   # or all of them into one other folder

Godot reimports the changed SVGs the next time the editor or game starts.
"""
import math
import os
import sys

SHADOW_OFFSET = 2
SHADOW_OPACITY = 0.35


def arc(cx, cy, rx, ry, a0, a1, segments):
    """Points along an ellipse from angle a0 to a1 (degrees; 0 = right, 90 = down)."""
    return [(cx + rx * math.cos(math.radians(a0 + (a1 - a0) * i / segments)),
             cy + ry * math.sin(math.radians(a0 + (a1 - a0) * i / segments)))
            for i in range(segments + 1)]


def ring(cx, cy, r, segments):
    """A low-poly circle."""
    return arc(cx, cy, r, r, 0, 360, segments)[:-1]


def dome(left, right, base_y, height, segments):
    """A low-poly half-ellipse standing on the line base_y, from x=left to x=right."""
    cx, rx = (left + right) / 2, (right - left) / 2
    return [(left, base_y)] + arc(cx, base_y, rx, height, 180, 360, segments)[1:-1] + [(right, base_y)]


def bar(p0, p1, width):
    """A straight beam of the given width from p0 to p1 (barrels, rotor blades, skids...)."""
    dx, dy = p1[0] - p0[0], p1[1] - p0[1]
    n = math.hypot(dx, dy)
    nx, ny = -dy / n * width / 2, dx / n * width / 2
    return [(p0[0] + nx, p0[1] + ny), (p1[0] + nx, p1[1] + ny),
            (p1[0] - nx, p1[1] - ny), (p0[0] - nx, p0[1] - ny)]


def box(x0, y0, x1, y1):
    return [(x0, y0), (x1, y0), (x1, y1), (x0, y1)]


def band(cx, cy, r_out, r_in, a0, a1, segments):
    """A thick low-poly circular arc between radii r_in and r_out, from angle a0 to a1."""
    return arc(cx, cy, r_out, r_out, a0, a1, segments) + arc(cx, cy, r_in, r_in, a1, a0, segments)


def band_head(cx, cy, r_out, r_in, a, length, spread=5):
    """An arrowhead closing a band() at angle a, pointing on along the circle (towards growing angles)."""
    rad = math.radians(a)
    ux, uy = math.cos(rad), math.sin(rad)
    tx, ty = -uy, ux
    r_mid = (r_out + r_in) / 2
    return [(cx + ux * (r_out + spread), cy + uy * (r_out + spread)),
            (cx + ux * r_mid + tx * length, cy + uy * r_mid + ty * length),
            (cx + ux * (r_in - spread), cy + uy * (r_in - spread))]


def tilt(shape, degrees=30, cx=32, cy=32):
    """A shape turned clockwise by degrees about (cx, cy)."""
    a = math.radians(degrees)
    def turn(p):
        x, y = p[0] - cx, p[1] - cy
        return (cx + x * math.cos(a) - y * math.sin(a), cy + x * math.sin(a) + y * math.cos(a))
    if isinstance(shape, dict):
        return {"outline": [turn(p) for p in shape["outline"]], "holes": [[turn(p) for p in h] for h in shape["holes"]]}
    return [turn(p) for p in shape]


def with_holes(outline, *holes):
    """A shape with cut-outs (eye sockets...); the shadow shows through the holes."""
    return {"outline": outline, "holes": list(holes)}


ICONS = {
    # Helmeted head in profile: face, helmet dome, brim.
    "Soldier": [
        [(16, 34), (48, 34), (47, 46), (41, 55), (32, 58), (23, 55), (17, 46)],
        dome(5, 59, 31, 25, 6),
        box(3, 29, 61, 34),
    ],
    # Barrel angled up to the right, dome turret, hexagonal hull.
    "Tank": [
        bar((40, 22), (62, 13), 5),
        dome(19, 45, 30, 15, 5),
        [(3, 41), (14, 30), (50, 30), (61, 41), (50, 54), (14, 54)],
    ],
    # Rotor on a mast, tail boom and fin, skids on struts, body with the nose to the right.
    "Heli": [
        bar((4, 9), (62, 9), 4),
        box(37, 10, 41, 20),
        bar((6, 26), (26, 26), 5),
        bar((5, 16), (5, 34), 5),
        box(34, 38, 36, 45),
        box(48, 38, 50, 45),
        bar((24, 46), (58, 46), 4),
        [(22, 19), (50, 19), (57, 22), (61, 28), (58, 35), (51, 39), (22, 39)],
    ],
    # Trail leg, barrel up to the right, shield plate across the barrel right by the wheel,
    # wheel in front.
    "Artillery": [
        bar((3, 56), (26, 46), 6),
        bar((24, 42), (54, 22), 6),
        bar((29, 27), (39, 42), 5),
        ring(22, 44, 14, 8),
    ],
    # Badge beside a soldier coming down under a parachute (minimap and overhead): canopy, lines
    # meeting at the harness.
    "Parachute": [
        dome(4, 60, 30, 24, 6),
        bar((7, 29), (30, 56), 4),
        bar((32, 29), (32, 56), 4),
        bar((57, 29), (34, 56), 4),
        box(27, 53, 37, 61),
    ],
    # Map pin the player puts on the big map, also its palette button; the tip at the bottom is the spot.
    "Waypoint": [
        with_holes(arc(32, 23, 21, 21, 150, 390, 8) + [(32, 62)], ring(32, 23, 8, 8)),
    ],
    # A player's base (where the army started): pole on a foot, the cloth waving to the right.
    "Flag": [
        bar((16, 5), (16, 57), 5),
        box(8, 55, 26, 61),
        [(18, 7), (30, 4), (42, 9), (54, 6), (61, 9), (56, 19), (61, 30), (52, 33), (41, 29),
         (29, 34), (18, 32)],
    ],
    # The villagers' camp: a ridge tent from the front, its flaps open, the poles crossing on top.
    "Camp": [
        with_holes([(32, 12), (60, 56), (4, 56)], [(32, 28), (43, 56), (21, 56)]),
        bar((34, 16), (27, 5), 4),
        bar((30, 16), (37, 5), 4),
    ],
    # Shown where a soldier died. Front view: cranium and jaw, eye sockets, nose, teeth gaps.
    "Skull": [
        with_holes(
            dome(8, 56, 32, 27, 8) + [(54, 40), (47, 45), (47, 56), (17, 56), (17, 45), (10, 40)],
            ring(22, 32, 6.5, 6),
            ring(42, 32, 6.5, 6),
            [(32, 38), (35.5, 45), (28.5, 45)],
            box(25, 49, 27, 55),
            box(31, 49, 33, 55),
            box(37, 49, 39, 55),
        ),
    ],
}

# A vehicle / building seen from the side as an open-topped hull, for board and exit.
HULL = [(6, 34), (15, 34), (15, 50), (49, 50), (49, 34), (58, 34), (58, 59), (6, 59)]

# Order buttons. Same style, so they can be tinted the same way.
COMMAND_ICONS = {
    # Arrow to the right.
    "Move": [
        box(5, 26, 36, 38),
        [(34, 11), (60, 32), (34, 53)],
    ],
    # Two arrows chasing each other round a loop: there and back, again and again.
    "Patrol": [
        band(32, 32, 26, 16, 195, 324, 5),
        band_head(32, 32, 26, 16, 320, 13),
        band(32, 32, 26, 16, 15, 144, 5),
        band_head(32, 32, 26, 16, 140, 13),
    ],
    # Arrow down into the hull.
    "Board": [
        box(26, 3, 38, 26),
        [(16, 24), (48, 24), (32, 46)],
        HULL,
    ],
    # Arrow up out of the hull.
    "Exit": [
        box(26, 22, 38, 46),
        [(16, 24), (48, 24), (32, 3)],
        HULL,
    ],
    # Heli: everyone but the crew jumps with a parachute. Canopy, lines, load.
    "Deploy": [
        dome(4, 60, 28, 22, 6),
        bar((6, 27), (27, 46), 3),
        bar((32, 27), (32, 46), 3),
        bar((58, 27), (37, 46), 3),
        box(24, 43, 40, 59),
    ],
    # Heli: touch down, nobody gets out. A heliport: circle with an H.
    "Land": [
        with_holes(ring(32, 32, 29, 12), ring(32, 32, 23, 12)),
        box(20, 18, 27, 46),
        box(37, 18, 44, 46),
        box(27, 29, 37, 35),
    ],
    # Soldiers watch but hold fire. Binoculars from the front: eyepieces, bridge, barrels, lenses.
    "Spot": [
        box(11, 7, 25, 17),
        box(39, 7, 53, 17),
        box(27, 22, 37, 32),
        box(7, 17, 29, 36),
        box(35, 17, 57, 36),
        with_holes(ring(18, 45, 13, 10), ring(18, 45, 7, 8)),
        with_holes(ring(46, 45, 13, 10), ring(46, 45, 7, 8)),
    ],
    # Artillery fire on a spot. Crosshair.
    "Fire": [
        with_holes(ring(32, 32, 24, 12), ring(32, 32, 18, 12)),
        bar((32, 2), (32, 20), 6),
        bar((32, 44), (32, 62), 6),
        bar((2, 32), (20, 32), 6),
        bar((44, 32), (62, 32), 6),
        ring(32, 32, 5, 6),
    ],
    # Soldiers unpack a crate or work on a structure. Hammer: handle up to the right, head across
    # its end, claw curling back from the head's left end.
    "Build": [
        bar((8, 58), (40, 22), 7),
        bar((22, 10), (54, 37), 12),
        [(22, 10), (13, 14), (8, 22), (17, 18), (26, 15)],
    ],
    # A smoke screen. Billowing cloud, flat at the bottom, with a gap over a lower bank of it.
    "Smoke": [
        [(4, 44), (5, 35), (12, 30), (15, 19), (25, 11), (37, 11), (46, 18), (49, 26), (57, 30), (60, 38), (59, 44)],
        box(10, 48, 48, 53),
        box(20, 57, 56, 62),
    ],
}

# What a crate holds, floating over it while one of ours drags it (OverheadIcons). Named after
# CrateContent: SMALL_TOWER -> SmallTower.
CRATE_ICONS = {
    # Watchtower: pointed roof, cabin posts and parapet, platform, splayed legs with a cross brace.
    "SmallTower": [
        [(6, 16), (32, 3), (58, 16)],
        box(14, 16, 18, 31),
        box(46, 16, 50, 31),
        box(14, 23, 50, 31),
        box(8, 31, 56, 36),
        bar((18, 36), (10, 61), 5),
        bar((46, 36), (54, 61), 5),
        bar((15.4, 44), (53, 58), 3),
        bar((48.6, 44), (11, 58), 3),
    ],
    # Machine gun on a tripod, muzzle to the right: stock, receiver with handle, cooling jacket,
    # barrel tip, three tripod legs from the pivot.
    "BrowningTurret": [
        [(4, 20), (14, 18), (14, 30), (7, 34)],
        box(14, 17, 36, 31),
        box(20, 13, 28, 17),
        with_holes(box(34, 19, 56, 29), box(38, 22, 41, 26), box(44, 22, 47, 26), box(50, 22, 53, 26)),
        bar((54, 24), (62, 24), 3),
        box(23, 31, 29, 40),
        bar((26, 39), (8, 61), 4),
        bar((26, 39), (46, 61), 4),
        bar((26, 39), (26, 61), 4),
    ],
    # Hand grenade: grooved body, fuse head, lever down the side, pull ring.
    "Grenades": [
        with_holes(ring(30, 41, 19, 10), box(15, 35, 45, 37), box(15, 45, 45, 47)),
        box(24, 16, 36, 24),
        [(36, 16), (44, 18), (51, 31), (48, 33), (41, 22), (36, 21)],
        with_holes(ring(17, 15, 7, 8), ring(17, 15, 4, 8)),
    ],
    # Sandbag wall: three courses of bags, laid half a bag over each other, a gap between each.
    "Sandbags": [
        box(4, 48, 21, 60), box(23, 48, 41, 60), box(43, 48, 60, 60),
        box(12, 34, 31, 46), box(33, 34, 52, 46),
        box(21, 20, 43, 32),
    ],
    # Shovel, leaning to the right: D-grip at the top, shaft, collar, pointed blade at the bottom.
    "Trench": [
        tilt(with_holes(box(24, 2, 40, 13), box(28, 5, 36, 10))),
        tilt(box(29.5, 13, 34.5, 40)),
        tilt(box(27, 38, 37, 44)),
        tilt([(19, 43), (45, 43), (45, 54), (32, 62), (19, 54)]),
    ],
    # Rocket, flying up to the right: fat warhead with a pointed nose, thin motor tube, tail fins.
    "Rockets": [
        tilt([(32, 0), (40, 11), (40, 21), (35, 28), (29, 28), (24, 21), (24, 11)]),
        tilt(box(28.5, 30, 35.5, 57)),
        tilt([(26, 42), (26, 54), (18, 60), (18, 50)]),
        tilt([(38, 42), (38, 54), (46, 60), (46, 50)]),
    ],
}

GROUPS = [
    (os.path.join("Assets", "UI", "Minimap"), "Minimap", ICONS),
    (os.path.join("Assets", "UI", "Commands"), "Command", COMMAND_ICONS),
    (os.path.join("Assets", "UI", "Crates"), "Crate content", CRATE_ICONS),
]


def points(shape, offset=0):
    return " ".join(f"{x + offset:.1f},{y + offset:.1f}" for x, y in shape)


def element(shape, offset=0):
    if isinstance(shape, dict):
        rings = [shape["outline"]] + shape["holes"]
        d = " ".join("M" + " L".join(points([p], offset) for p in r) + " Z" for r in rings)
        return f'<path fill-rule="evenodd" d="{d}"/>'
    return f'<polygon points="{points(shape, offset)}"/>'


def svg(shapes, kind):
    shadow = "\n".join(f'    {element(s, SHADOW_OFFSET)}' for s in shapes)
    body = "\n".join(f'    {element(s)}' for s in shapes)
    return f'''<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64" viewBox="0 0 64 64">
  <!-- {kind} icon, generated by Tools/minimap_icons.py - edit that, not this file.
       Flat white, tinted per team by the icon's modulate in Godot. -->
  <g fill="#000000" opacity="{SHADOW_OPACITY}">
{shadow}
  </g>
  <g fill="#ffffff">
{body}
  </g>
</svg>
'''


def main():
    for out, kind, icons in GROUPS:
        out = sys.argv[1] if len(sys.argv) > 1 else out
        os.makedirs(out, exist_ok=True)
        for name, shapes in icons.items():
            path = os.path.join(out, f"{name}.svg")
            with open(path, "w") as f:
                f.write(svg(shapes, kind))
            print(path)


if __name__ == "__main__":
    main()
