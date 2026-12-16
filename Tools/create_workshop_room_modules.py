"""Regenerate/check the original reusable Workshop voxels (no marketplace assets).

The module catalog chooses a built-in physics/color preset; this file defines the
voxel geometry. Existing different assets are never overwritten by this tool.
"""
from pathlib import Path
import struct

ROOT = Path(__file__).resolve().parents[1]
DEST = ROOT / "Assets" / "_Project" / "Resources" / "AuthoredWorkshop" / "Modules"


def chunk(name: bytes, contents: bytes, children: bytes = b"") -> bytes:
    return name + struct.pack("<II", len(contents), len(children)) + contents + children


def vox(sx, sy, sz, occupied):
    # Author in Unity Y-up. The on-disk VOX convention is X, depth, Z-up.
    cells = bytearray()
    for z in range(sz):
        for y in range(sy):
            for x in range(sx):
                if occupied(x, y, z):
                    cells.extend((x, z, y, 1))
    chunks = chunk(b"SIZE", struct.pack("<iii", sx, sz, sy))
    chunks += chunk(b"XYZI", struct.pack("<I", len(cells) // 4) + cells)
    return b"VOX " + struct.pack("<I", 150) + chunk(b"MAIN", b"", chunks)


def main():
    shapes = {
        "floor": (140, 2, 140, lambda x, y, z: True),
        "wall": (42, 26, 3, lambda x, y, z: y < 24 or (x // 3) % 3 != 1),
        "frame": (28, 28, 4, lambda x, y, z: x < 5 or x >= 23 or y < 6 or y >= 23),
        "window": (16, 16, 2, lambda x, y, z: z == 0 or x in (0, 7, 8, 15) or y in (0, 7, 8, 15)),
        "heavy": (28, 24, 5, lambda x, y, z: y < 24 - abs(x - 14) // 4),
        "crate": (6, 6, 6, lambda x, y, z: x in (0, 5) or y in (0, 5) or z in (0, 5)),
        "marker": (12, 8, 2, lambda x, y, z: abs(2 * x - 11) <= min(11, (y + 1) * 2)),
        "pad": (12, 1, 12, lambda x, y, z: x in (0, 1, 10, 11) or z in (0, 1, 10, 11)),
    }
    DEST.mkdir(parents=True, exist_ok=True)
    for name, shape in shapes.items():
        data = vox(*shape)
        path = DEST / (name + ".vox")
        if path.exists():
            if path.read_bytes() != data:
                raise RuntimeError(f"Refusing to overwrite modified module: {path}")
        else:
            with path.open("xb") as stream:
                stream.write(data)
        print(f"{name}: {len(data)} bytes")


if __name__ == "__main__":
    main()
