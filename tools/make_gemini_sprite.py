"""Default Gemini art.

The corner logo stays the four-point mark. The pet is a separate walking
figure in the same blue-purple colors, so the two are not the same shape.
"""
import math
import os


def to_rgb565(r, g, b):
    val = ((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3)
    return ((val & 0xFF) << 8) | (val >> 8)


def star_hit(x, y, radius, softness):
    if radius <= 0:
        return 0
    nx = abs(x) / radius
    ny = abs(y) / radius
    # p < 1 pulls the shape into a four-point star.
    d = nx ** 0.52 + ny ** 0.52
    if d >= 1 + softness:
        return 0
    if d <= 1:
        return 1
    return max(0, 1 - (d - 1) / softness)


def paint(size, scale, spin, spark):
    pixels = []
    cx = cy = (size - 1) / 2
    outer = size * 0.36 * scale
    for y in range(size):
        for x in range(size):
            dx = (x - cx) * math.cos(spin) + (y - cy) * math.sin(spin)
            dy = -(x - cx) * math.sin(spin) + (y - cy) * math.cos(spin)
            core = star_hit(dx, dy, outer * 0.34, 0.08)
            mid = star_hit(dx, dy, outer * 0.68, 0.06)
            body = star_hit(dx, dy, outer, 0.05)
            sx = cx + math.cos(spark) * size * 0.34
            sy = cy + math.sin(spark) * size * 0.22
            dot = max(0, 1 - math.hypot(x - sx, y - sy) / max(2.2, size * 0.045))
            if body <= 0 and dot <= 0:
                pixels.append((0, 0, 0))
                continue
            if core > 0.4:
                r, g, b = 255, 236, 246
            elif mid > 0.35:
                r, g, b = 168, 112, 255
            else:
                r, g, b = 75, 139, 255
            cover = max(body, dot)
            if dot > body:
                r, g, b = 255, 122, 162
            pixels.append((int(r * cover), int(g * cover), int(b * cover)))
    return pixels


def write_header(frames, size, var_name, path):
    with open(path, "w", newline="\n") as f:
        f.write("#pragma once\n#include <Arduino.h>\n\n")
        f.write(f"#define {var_name.upper()}_W {size}\n")
        f.write(f"#define {var_name.upper()}_H {size}\n")
        f.write(f"#define {var_name.upper()}_FRAMES {len(frames)}\n\n")
        for i, frame in enumerate(frames):
            f.write(f"const uint16_t {var_name}_{i}[{size * size}] PROGMEM = {{\n")
            vals = [str(to_rgb565(r, g, b)) for (r, g, b) in frame]
            for row in range(0, len(vals), 16):
                f.write(",".join(vals[row:row + 16]) + ",\n")
            f.write("};\n\n")
        f.write(f"const uint16_t* const {var_name}_frames[{var_name.upper()}_FRAMES] = {{\n")
        f.write(",".join(f"{var_name}_{i}" for i in range(len(frames))))
        f.write("\n};\n")
    print(f"wrote {path}: {len(frames)} frames at {size}x{size}")


def cover(x, y, cx, cy, rx, ry):
    if rx <= 0 or ry <= 0:
        return 0
    d = ((x - cx) / rx) ** 2 + ((y - cy) / ry) ** 2
    if d >= 1.12:
        return 0
    if d <= 1:
        return 1
    return max(0, (1.12 - d) / 0.12)


def pet_frame(step):
    """A round figure with a face and alternating feet. Not the corner star."""
    size = 120
    pixels = [(0, 0, 0)] * (size * size)
    bob = (0, -4, -6, -3, 0, 2)[step]
    shift = (-6, -3, 0, 3, 6, 3)[step]
    lift = ((7, 0), (9, 0), (3, 2), (0, 7), (0, 9), (2, 3))[step]
    blink = step == 3
    cx = 60 + shift
    cy = 58 + bob

    def put(x, y, color, amount):
        if amount <= 0 or not (0 <= x < size and 0 <= y < size):
            return
        i = y * size + x
        old = pixels[i]
        pixels[i] = tuple(int(old[c] * (1 - amount) + color[c] * amount) for c in range(3))

    for y in range(size):
        for x in range(size):
            # feet first, then body, then face
            for side, up in ((-16, lift[0]), (16, lift[1])):
                foot = cover(x, y, cx + side, cy + 38 - up, 11, 6)
                if foot:
                    put(x, y, (55, 70, 150), foot)
            body = cover(x, y, cx, cy, 30, 34)
            if body:
                shade = (y - (cy - 34)) / 68
                color = (
                    int(75 + shade * 90),
                    int(145 - shade * 40),
                    int(255 - shade * 30),
                )
                put(x, y, color, body)
            belly = cover(x, y, cx, cy + 12, 16, 16)
            if belly:
                put(x, y, (214, 196, 255), belly * 0.9)
            if blink:
                for ex in (-10, 10):
                    eye = cover(x, y, cx + ex, cy - 6, 7, 1.4)
                    if eye:
                        put(x, y, (35, 30, 70), eye)
            else:
                for ex in (-10, 10):
                    white = cover(x, y, cx + ex, cy - 6, 7, 8)
                    pupil = cover(x, y, cx + ex + shift * 0.15, cy - 5, 3.2, 3.6)
                    if white:
                        put(x, y, (255, 255, 255), white)
                    if pupil:
                        put(x, y, (35, 30, 70), pupil)
    return pixels


def main():
    root = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "firmware", "include", "img"))
    frames = [pet_frame(step) for step in range(6)]
    write_header(frames, 120, "gemini_sprite", os.path.join(root, "gemini_sprite.h"))


if __name__ == "__main__":
    main()
