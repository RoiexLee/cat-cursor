#!/usr/bin/env python3
"""
Cross-platform CI test for Character Pack v1 loading and security validation.
Generates synthetic, copyright-free valid and malformed packs in a temporary
directory and invokes `<executable> --check-pack <path>` on Windows or macOS.
"""
import json
import os
import struct
import subprocess
import sys
import tempfile
import wave
import zipfile
import zlib
from pathlib import Path


def make_png(width: int = 8, height: int = 8, rgba=(255, 160, 200, 255)) -> bytes:
    """Create a minimal valid RGBA PNG using only Python stdlib."""
    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    raw = bytearray()
    row = bytes(rgba) * width
    for _ in range(height):
        raw.append(0)  # filter type 0
        raw.extend(row)
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(bytes(raw)))
        + chunk(b"IEND", b"")
    )


def make_wav(path: Path, frames: int = 22050, sample_rate: int = 44100) -> None:
    """Create a valid 44.1 kHz 16-bit mono PCM WAV file."""
    with wave.open(str(path), "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(b"\x00\x00" * frames)


def make_humanoid_joints():
    """Return the exact 46-joint humanoid skeleton plus 1 valid hair joint."""
    joints = [None] * 46
    joints[0] = {"name": "Hips", "parent": -1, "pivot": [0.0, 0.24, 0.0]}
    joints[1] = {"name": "Spine", "parent": 0, "pivot": [0.0, 0.34, 0.0]}
    joints[2] = {"name": "Spine1", "parent": 1, "pivot": [0.0, 0.40, 0.0]}
    joints[37] = {"name": "Head", "parent": 2, "pivot": [0.0, 0.50, 0.0]}

    for side, arm, hip, sx in [("Left", 3, 42, -1.0), ("Right", 20, 38, 1.0)]:
        joints[arm] = {"name": f"{side}Arm", "parent": 2, "pivot": [0.06 * sx, 0.44, 0.0]}
        joints[arm + 1] = {"name": f"{side}ForeArm", "parent": arm, "pivot": [0.15 * sx, 0.44, 0.0]}
        joints[arm + 2] = {"name": f"{side}Hand", "parent": arm + 1, "pivot": [0.24 * sx, 0.44, 0.0]}
        for n, finger in enumerate(["Thumb", "Index", "Middle", "Ring", "Pinky"]):
            idx = arm + 3 + n * 2
            joints[idx] = {"name": f"{side}Hand{finger}1", "parent": arm + 2, "pivot": [0.27 * sx, 0.44, 0.0]}
            joints[idx + 1] = {"name": f"{side}Hand{finger}2", "parent": idx, "pivot": [0.30 * sx, 0.44, 0.0]}
        # Fill remaining non-validated humanoid slots (Item / twists) in valid parent-first order
        for slot, sname, sparent in [
            (arm + 13, f"{side}HandItem", arm + 2),
            (arm + 14, f"{side}ForeArm_twist", arm + 1),
            (arm + 15, f"{side}Hand_twist", arm + 1),
            (arm + 16, f"{side}Arm_twist", arm),
        ]:
            joints[slot] = {"name": sname, "parent": sparent, "pivot": [0.18 * sx, 0.44, 0.0]}

        joints[hip] = {"name": f"{side}UpLeg", "parent": 0, "pivot": [0.06 * sx, 0.22, 0.0]}
        joints[hip + 1] = {"name": f"{side}Leg", "parent": hip, "pivot": [0.06 * sx, 0.11, 0.0]}
        joints[hip + 2] = {"name": f"{side}Foot", "parent": hip + 1, "pivot": [0.06 * sx, 0.03, 0.0]}
        joints[hip + 3] = {"name": f"{side}Foot_end", "parent": hip + 2, "pivot": [0.06 * sx, 0.01, 0.01]}

    # Append 1 valid head-attached hair joint (index 46)
    joints.append({"name": "EX_C_hair_N_01", "parent": 37, "pivot": [0.0, 0.65, -0.10]})
    return joints


def make_mesh_bytes(joint_index: int = 0) -> bytes:
    """Create 3 vertices (64 bytes each) + 9 uint16 triangle indices (3 parts x 1 tri)."""
    buf = bytearray()
    verts = [
        (0.0, 0.1, 0.0, 0.1, 0.0, 0.0, 1.0, 0.1),
        (0.1, 0.1, 0.0, 0.9, 0.0, 0.0, 1.0, 0.1),
        (0.0, 0.6, 0.0, 0.5, 0.0, 0.0, 1.0, 0.9),
    ]
    for px, py, pz, u, nx, ny, nz, v in verts:
        buf.extend(struct.pack("<4f", px, py, pz, u))
        buf.extend(struct.pack("<4f", nx, ny, nz, v))
        buf.extend(struct.pack("<4f", 1.0, 0.0, 0.0, 0.0))
        buf.extend(struct.pack("<4I", joint_index, 0, 0, 0))
    for _ in range(3):
        buf.extend(struct.pack("<3H", 0, 1, 2))
    return bytes(buf)


def build_valid_pack(root: Path, char_id: int = 101, version: int = 1, include_props: bool = False) -> None:
    model_dir = root / "Models" / str(char_id)
    voices_dir = root / "Voices"
    model_dir.mkdir(parents=True, exist_ok=True)
    voices_dir.mkdir(parents=True, exist_ok=True)

    manifest = {
        "format": version,
        "featured": char_id,
        "characters": [
            {
                "id": char_id,
                "chinese": "测试角色",
                "japanese": "テストキャラ",
                "english": "Test Character",
                "color": "33AAEE",
                "groups": {"en": "Test Group", "zh-Hans": "测试分组"},
                "unitSearchNames": ["TG", "Test"],
                "fur": "33AAEE",
                "fur2": "2277BB",
                "accent": "FF66AA",
            }
        ],
        "cheer": {"en": "Yay!", "zh-Hans": "太棒了！", "ja": "やったー！"},
    }
    if include_props:
        props_dir = root / "Props"
        props_dir.mkdir(parents=True, exist_ok=True)
        (props_dir / "stick.png").write_bytes(make_png(16, 16, (255, 255, 255, 255)))
        (props_dir / "stick-glow.png").write_bytes(make_png(16, 16, (255, 255, 255, 200)))
        (props_dir / "orb.png").write_bytes(make_png(16, 16, (100, 220, 255, 255)))
        manifest["props"] = [
            {
                "id": "stick",
                "kind": "cheer",
                "names": {"en": "Glowstick", "zh-Hans": "应援棒"},
                "image": "Props/stick.png",
                "glow": "Props/stick-glow.png",
                "tintByCharacter": True,
            },
            {
                "id": "orb",
                "kind": "ball",
                "names": {"en": "Crystal", "zh-Hans": "音符水晶"},
                "image": "Props/orb.png",
            },
        ]
    (root / "pack.json").write_text(json.dumps(manifest), encoding="utf-8")

    sample = {
        "sway": 0.0, "height": 1.0, "leftY": -0.98, "leftZ": -0.1,
        "rightY": -0.98, "rightZ": -0.1, "nod": 0.0, "turn": 0.0,
        "leftArm": 0.5, "rightArm": 0.5,
    }
    rig = {
        "number": char_id,
        "vertices": 3,
        "counts": [3, 3, 3],
        "joints": make_humanoid_joints(),
        "hair": [46],
        "tracks": {k: [sample, sample] for k in ["idle", "walk", "run", "pose", "surprise", "joy"]},
    }
    (model_dir / "rig.json").write_text(json.dumps(rig), encoding="utf-8")
    (model_dir / "mesh.bin").write_bytes(make_mesh_bytes(0))

    png = make_png()
    for name in ["body", "eye", "mouth", "eye_mask", "portrait", "thumb"]:
        (model_dir / f"{name}.png").write_bytes(png)

    frames = 22050
    make_wav(voices_dir / f"voice-sekai-{char_id}-0-f1.wav", frames=frames)
    mouth_len = (frames + 1469) // 1470
    voices = [
        {
            "number": char_id,
            "partner": 0,
            "key": "f1",
            "frames": frames,
            "lead": frames,
            "reply": 0,
            "mouth": [5] * mouth_len,
            "captions": {"en": "Hello!", "zh-Hans": "你好！"},
        }
    ]
    (voices_dir / "voices.json").write_text(json.dumps(voices), encoding="utf-8")


def zip_dir(src: Path, dest_zip: Path, prefix: str = "") -> None:
    with zipfile.ZipFile(dest_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for p in sorted(src.rglob("*")):
            if p.is_file():
                rel = p.relative_to(src).as_posix()
                arcname = f"{prefix}/{rel}" if prefix else rel
                zf.write(p, arcname)


def run_check(exe: str, target: Path, env: dict) -> subprocess.CompletedProcess:
    return subprocess.run(
        [exe, "--check-pack", str(target)],
        capture_output=True,
        text=True,
        env=env,
        timeout=60,
    )


def main() -> int:
    if len(sys.argv) != 2:
        print(f"Usage: {sys.argv[0]} <path-to-CatCursor-executable>", file=sys.stderr)
        return 2
    exe = sys.argv[1]
    if not os.path.isfile(exe):
        print(f"Executable not found: {exe}", file=sys.stderr)
        return 2

    failures = 0

    def check(label: str, cond: bool, detail: str = "") -> None:
        nonlocal failures
        status = "PASS" if cond else "FAIL"
        print(f"{status} {label}" + (f" ({detail})" if detail else ""))
        if not cond:
            failures += 1

    with tempfile.TemporaryDirectory(prefix="catcursor-ci-pack-") as tmp:
        tmp_path = Path(tmp)
        env = os.environ.copy()
        env["CATCURSOR_DIR"] = str(tmp_path / "settings")

        # 1. Valid v1 folder (backwards compatibility)
        valid_dir = tmp_path / "valid.cursorpack"
        build_valid_pack(valid_dir)
        r = run_check(exe, valid_dir, env)
        check(
            "valid v1 pack folder passes",
            r.returncode == 0 and "Pack OK: format=v1, characters=1, props=0, solos=1, duets=0" in r.stdout,
            f"rc={r.returncode} out={r.stdout.strip()!r} err={r.stderr.strip()!r}",
        )

        # 2. Valid zip (root level)
        valid_zip = tmp_path / "valid.cursorpack.zip"
        zip_dir(valid_dir, valid_zip)
        r = run_check(exe, valid_zip, env)
        check(
            "valid pack zip passes",
            r.returncode == 0 and "Pack OK: format=v1, characters=1, props=0, solos=1, duets=0" in r.stdout,
            f"rc={r.returncode} out={r.stdout.strip()!r} err={r.stderr.strip()!r}",
        )

        # 3. Valid zip with single wrapper directory
        wrapped_zip = tmp_path / "wrapped.zip"
        zip_dir(valid_dir, wrapped_zip, prefix="inner.cursorpack")
        r = run_check(exe, wrapped_zip, env)
        check(
            "wrapped pack zip passes",
            r.returncode == 0 and "Pack OK: format=v1, characters=1, props=0, solos=1, duets=0" in r.stdout,
            f"rc={r.returncode} out={r.stdout.strip()!r} err={r.stderr.strip()!r}",
        )

        # 3b. Valid v2 pack with custom props
        v2_dir = tmp_path / "valid-v2.cursorpack"
        build_valid_pack(v2_dir, version=2, include_props=True)
        r = run_check(exe, v2_dir, env)
        check(
            "valid v2 pack with props passes",
            r.returncode == 0 and "Pack OK: format=v2, characters=1, props=2, solos=1, duets=0" in r.stdout,
            f"rc={r.returncode} out={r.stdout.strip()!r} err={r.stderr.strip()!r}",
        )

        # 3c. Prop path traversal must fail
        bad_prop_dir = tmp_path / "bad-prop-traversal"
        build_valid_pack(bad_prop_dir, version=2, include_props=True)
        mpath = bad_prop_dir / "pack.json"
        mdata = json.loads(mpath.read_text(encoding="utf-8"))
        mdata["props"][0]["image"] = "../escape.png"
        mpath.write_text(json.dumps(mdata), encoding="utf-8")
        r = run_check(exe, bad_prop_dir, env)
        check("prop path traversal rejected", r.returncode != 0, f"rc={r.returncode}")

        # 4. Missing pack.json must fail
        empty_dir = tmp_path / "missing-manifest"
        empty_dir.mkdir()
        r = run_check(exe, empty_dir, env)
        check("missing pack.json rejected", r.returncode != 0, f"rc={r.returncode}")

        # 5. Out-of-bounds joint index in mesh.bin must fail
        bad_mesh = tmp_path / "bad-mesh"
        build_valid_pack(bad_mesh)
        (bad_mesh / "Models/101/mesh.bin").write_bytes(make_mesh_bytes(joint_index=999))
        r = run_check(exe, bad_mesh, env)
        check("out-of-bounds mesh joint rejected", r.returncode != 0, f"rc={r.returncode}")

        # 6. Invalid voice key ("random") must fail
        bad_key = tmp_path / "bad-key"
        build_valid_pack(bad_key)
        vpath = bad_key / "Voices/voices.json"
        vdata = json.loads(vpath.read_text(encoding="utf-8"))
        vdata[0]["key"] = "random"
        vpath.write_text(json.dumps(vdata), encoding="utf-8")
        r = run_check(exe, bad_key, env)
        check("reserved voice key rejected", r.returncode != 0, f"rc={r.returncode}")

        # 7. Corrupt WAV audio must fail
        bad_wav = tmp_path / "bad-wav"
        build_valid_pack(bad_wav)
        (bad_wav / "Voices/voice-sekai-101-0-f1.wav").write_bytes(b"NOT_A_WAVE_FILE")
        r = run_check(exe, bad_wav, env)
        check("corrupt wav rejected", r.returncode != 0, f"rc={r.returncode}")

        # 8. Zip-Slip archive must fail
        slip_zip = tmp_path / "zip-slip.zip"
        with zipfile.ZipFile(slip_zip, "w") as zf:
            zf.writestr("../escape.txt", "boom")
            zf.writestr("pack.json", "{}")
        r = run_check(exe, slip_zip, env)
        check("zip-slip archive rejected", r.returncode != 0, f"rc={r.returncode}")

    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
