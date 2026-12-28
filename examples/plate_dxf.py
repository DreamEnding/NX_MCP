"""Read a rectangular XY plate outline from ASCII DXF for manual review. No NX access."""

import argparse
import json
import math
from pathlib import Path


def extract(text: str) -> dict:
    lines = text.splitlines()
    pairs = [(int(a), b.strip()) for a, b in zip(lines[::2], lines[1::2], strict=True)]
    if pairs[-1:] != [(0, "EOF")] or pairs.count((0, "EOF")) != 1:
        raise ValueError("Incomplete drawing")
    units = [
        v for i, (k, v) in enumerate(pairs) if k == 70 and i and pairs[i - 1] == (9, "$INSUNITS")
    ]
    if units not in (["1"], ["4"]) or pairs.count((2, "ENTITIES")) != 1:
        raise ValueError("Expected one entities section and explicit inch or mm units")
    scale = 25.4 if units == ["1"] else 1
    start = pairs.index((2, "ENTITIES"))
    if pairs[start - 1] != (0, "SECTION"):
        raise ValueError("Invalid entities section")
    end = pairs.index((0, "ENDSEC"), start)
    entities = []
    for code, value in pairs[start + 1 : end]:
        if code == 0:
            if value not in ("LWPOLYLINE", "CIRCLE"):
                raise ValueError("Only a closed rectangle and optional circles are supported")
            entities.append((value, []))
        elif not entities:
            raise ValueError("Missing entity")
        elif code not in (5, 8, 62, 100, 330):
            entities[-1][1].append((code, value))

    points, holes = [], []
    for kind, fields in entities:
        keys = [k for k, _ in fields]
        numbers = [float(v) for _, v in fields]
        if not all(math.isfinite(n) for n in numbers):
            raise ValueError("Invalid coordinate")
        if kind == "LWPOLYLINE":
            if points or keys != [90, 70] + [10, 20] * 4 or numbers[:2] != [4, 1]:
                raise ValueError("Expected one closed four-vertex outline")
            points = list(zip(numbers[2::2], numbers[3::2], strict=True))
        else:
            if keys == [10, 20, 30, 40] and numbers[2] == 0:
                numbers.pop(2)
            elif keys != [10, 20, 40]:
                raise ValueError("Expected XY circles")
            holes.append(numbers)
    if len(set(points)) != 4 or len(holes) not in (0, 4):
        raise ValueError("Expected one rectangle and zero or four holes")
    for (x, y), (u, v) in zip(points, points[1:] + points[:1], strict=True):
        if x != u and y != v:
            raise ValueError("Expected axis-aligned edges")
    xs, ys = zip(*points, strict=True)
    length, width = max(xs) - min(xs), max(ys) - min(ys)
    result = {"length": length * scale, "width": width * scale, "thickness": None}
    if holes:
        radius = holes[0][2]
        margin = min(x for x, _, _ in holes) - min(xs)
        if not 0 < radius < margin or 2 * (margin + radius) >= min(length, width):
            raise ValueError("Invalid hole spacing")
        for x in (min(xs) + margin, max(xs) - margin):
            for y in (min(ys) + margin, max(ys) - margin):
                if not any(math.dist((x, y, radius), hole) * scale <= 1e-6 for hole in holes):
                    raise ValueError("Expected equal corner holes and margins")
        result.update(diameter=2 * radius * scale, margin=margin * scale)
    if any(v is not None and (not math.isfinite(v) or v <= 0) for v in result.values()):
        raise ValueError("Invalid dimensions")
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("drawing", type=Path)
    args = parser.parse_args()
    try:
        with args.drawing.open("rb") as stream:
            data = stream.read(1048577)
        if len(data) > 1048576:
            raise ValueError("Drawing exceeds 1 MiB")
        print(
            json.dumps(
                {"units": "mm", "review_required": True, "draft": extract(data.decode("ascii"))}
            )
        )
    except (ValueError, OSError) as error:
        parser.error(str(error))
