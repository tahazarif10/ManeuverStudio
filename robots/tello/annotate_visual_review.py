"""Annotate Blender review renders using their exported SI mesh measurements."""

import json
from pathlib import Path
import sys

import cv2
import numpy as np


WHITE = (235, 239, 244)
MUTED = (171, 187, 200)
ACCENT = (205, 217, 115)
INK = (201, 232, 248)
OUTLINE = (41, 32, 24)
PANEL = (31, 26, 22)
FONT = cv2.FONT_HERSHEY_SIMPLEX
HEADER = 128
FOOTER = 125


def label(image, value, point, scale=0.57, color=WHITE, weight=1):
    cv2.putText(image, value, point, FONT, scale, color, weight, cv2.LINE_AA)


def dimension(image, projection, x1, y1, x2, y2, text, horizontal=True):
    start, end = projection(x1, y1), projection(x2, y2)
    cv2.line(image, start, end, OUTLINE, 3, cv2.LINE_AA)
    cv2.line(image, start, end, INK, 1, cv2.LINE_AA)
    for x, y in (start, end):
        a, b = ((x, y - 6), (x, y + 6)) if horizontal else ((x - 6, y), (x + 6, y))
        cv2.line(image, a, b, OUTLINE, 4, cv2.LINE_AA)
        cv2.line(image, a, b, INK, 2, cv2.LINE_AA)
    if horizontal:
        width = cv2.getTextSize(text, FONT, 0.53, 1)[0][0]
        anchor = ((start[0] + end[0] - width) // 2, start[1] - 8)
    else:
        anchor = (start[0] + 11, (start[1] + end[1]) // 2)
    label(image, text, anchor, 0.53, OUTLINE, 3)
    label(image, text, anchor, 0.53, INK)


def review(source, output):
    data = json.loads((source / "measurements.json").read_text(encoding="utf-8"))
    body_x, body_y, body_z = data["airframe"]["size"]
    pitch_x, pitch_y = data["motor_spacing_xy"]
    sweep_x, sweep_y = data["swept_xy"]
    posed_x, posed_y, posed_z = data["posed_blades"]["size"]
    prop_d = data["propeller_diameters"][0]
    sections = {
        "front": ("Front", "Nose camera and status LED", f"{body_y:.1f} W  /  {body_z:.1f} H MM",
                  "Fixed airframe width and height"),
        "top": ("Top", "Dual spars and rotor planform", f"{pitch_x:.1f} X  /  {pitch_y:.1f} Y MM",
                "Measured visual motor centers"),
        "side": ("Side", "Can housings, skids and Micro USB", f"{body_x:.1f} L  /  {body_z:.1f} H MM",
                 "Fixed airframe length and height"),
        "perspective": ("Perspective", "Molded cover, open arms, battery latch and camera",
                        f"{posed_x:.2f} X  /  {posed_y:.2f} Y  /  {posed_z:.1f} Z MM", "Posed blade envelope"),
        "underside": ("Underside", "Cooling slots and internal positioning apertures",
                      f"{prop_d:.1f} MM", "Measured propeller diameter"),
    }
    output.mkdir(parents=True, exist_ok=True)
    for name, (title, subtitle, measure, description) in sections.items():
        render = cv2.imread(str(source / f"{name}.png"))
        if render is None:
            raise OSError(f"Missing Blender render for {name}")
        height, width = render.shape[:2]
        canvas = np.full((HEADER + height + FOOTER, width, 3), PANEL, dtype=np.uint8)
        canvas[HEADER:HEADER + height] = render
        label(canvas, "RYZE TELLO   /   TLW004", (30, 30), 0.56, ACCENT, 1)
        label(canvas, title, (29, 76), 1.10, WHITE, 2)
        label(canvas, subtitle, (30, 106), 0.59, MUTED)
        label(canvas, "ORIGINAL BLENDER MESH", (width - 277, 30), 0.52, MUTED)

        def project(x, y):
            scale = width / 203
            return round(width / 2 + x * scale), round(HEADER + height / 2 - y * scale)

        if name == "front":
            dimension(canvas, project, -body_y / 2, -40, body_y / 2, -40, f"{body_y:.1f} mm")
            dimension(canvas, project, -66, -20, -66, 21, f"{body_z:.1f} mm", False)
        if name == "side":
            dimension(canvas, project, -body_x / 2, -40, body_x / 2, -40, f"{body_x:.1f} mm")
            dimension(canvas, project, -67, -20, -67, 21, f"{body_z:.1f} mm", False)
        if name == "top":
            dimension(canvas, project, -pitch_y / 2, -66, pitch_y / 2, -66, f"{pitch_y:.1f} mm")
            dimension(canvas, project, -89, -pitch_x / 2, -89, pitch_x / 2, f"{pitch_x:.1f} mm", False)

        base = HEADER + height
        label(canvas, description, (30, base + 31), 0.55, MUTED)
        label(canvas, measure, (29, base + 71), 0.92, WHITE, 2)
        label(canvas, f"ROTATING BLADE ENVELOPE  {sweep_x:.1f} X  /  {sweep_y:.1f} Y MM",
              (30, base + 103), 0.56, ACCENT)
        if not cv2.imwrite(str(output / f"{name}.png"), canvas):
            raise OSError(f"Could not write {name} review image")


if __name__ == "__main__":
    review(Path(sys.argv[1]), Path(sys.argv[2]))
