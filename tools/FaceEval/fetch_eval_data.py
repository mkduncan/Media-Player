#!/usr/bin/env python3
"""
Fetches checksum-verified CC-BY-4.0 evaluation datasets for Media Player's FaceEval harness
into artifacts/face-eval/datasets/ (ignored by Git; never committed).

Dataset sources & licenses:
  - HuggingFaceM4/FairFace (validation split, configs 1.25 and 0.25)
    License: CC-BY-4.0 (Karkkainen & Joo, WACV 2021; https://huggingface.co/datasets/HuggingFaceM4/FairFace)
  - Detection scenes & multi-person MP4 grouping clips are deterministically composed from
    disjoint FairFace 1.25 validation portraits (CC-BY-4.0) with exact ground-truth boxes and identities.

Usage:
  python tools/FaceEval/fetch_eval_data.py [--out artifacts/face-eval/datasets] [--cal 700] [--test 700] [--fast]
"""

from __future__ import annotations

import argparse
import concurrent.futures
import hashlib
import json
import math
import os
import random
import subprocess
import sys
import tempfile
from pathlib import Path

HF_DATASET = "HuggingFaceM4/FairFace"
# Pinned immutable HuggingFace dataset repository commit SHA (EVL-R11).
HF_REVISION = "54d573cdb8b5af490ba8da9da2799628f6e5c496"
HF_ROWS_URL = "https://datasets-server.huggingface.co/rows"

# Calibration always occupies rows [0, 700). Held-out test rows ALWAYS start at >= 700,
# including in --fast CI mode, so test rows never overlap calibration rows (EVL-R3).
CALIBRATION_START = 0
CALIBRATION_RESERVED_END = 700
TEST_START = 700
POOL_START = 1400

# Exact label maps from HuggingFaceM4/FairFace cardData
HF_AGE_NAMES = ["0-2", "3-9", "10-19", "20-29", "30-39", "40-49", "50-59", "60-69", "70+"]
HF_GENDER_NAMES = ["Male", "Female"]
HF_RACE_NAMES = [
    "East Asian",
    "Indian",
    "Black",
    "White",
    "Middle Eastern",
    "Latino/Hispanic",
    "Southeast Asian",
]

# FairFace 1.25 images are 448x448 with margin=1.25 around the dlib face chip.
# Face height/width sits centered around ~[130, 126, 318, 322] in 448x448 (verified empirically).
FAIRFACE_125_REL_BOX = (128.0 / 448.0, 124.0 / 448.0, 192.0 / 448.0, 200.0 / 448.0)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def assert_disjoint_splits(
    cal_indices: list[int],
    test_indices: list[int],
    pool_indices: list[int],
) -> None:
    """Fails loudly if any two splits share a validation row index or if test rows overlap calibration [0..699]."""
    cal_set = set(cal_indices)
    test_set = set(test_indices)
    pool_set = set(pool_indices)
    if cal_set & test_set:
        raise ValueError(f"Calibration and test splits overlap on {len(cal_set & test_set)} row(s).")
    if cal_set & pool_set:
        raise ValueError(f"Calibration and pool splits overlap on {len(cal_set & pool_set)} row(s).")
    if test_set & pool_set:
        raise ValueError(f"Test and pool splits overlap on {len(test_set & pool_set)} row(s).")
    leaked_cal = [idx for idx in test_indices if idx < CALIBRATION_RESERVED_END]
    if leaked_cal:
        raise ValueError(
            f"Test split leaks into reserved calibration range [0..{CALIBRATION_RESERVED_END - 1}]: "
            f"first offending row_idx={leaked_cal[0]}"
        )


def plan_split_ranges(cal_count: int, test_count: int, pool_count: int, fast: bool) -> dict[str, tuple[int, int]]:
    """Returns deterministic (start, count) index ranges guaranteeing strict disjointness in both full and --fast modes."""
    if fast:
        cal_range = (CALIBRATION_START, 140)
        test_range = (TEST_START, 140)
        pool_range = (POOL_START, 60)
    else:
        if cal_count > CALIBRATION_RESERVED_END:
            raise ValueError(f"--cal cannot exceed reserved calibration ceiling {CALIBRATION_RESERVED_END}.")
        cal_range = (CALIBRATION_START, cal_count)
        test_range = (TEST_START, test_count)
        pool_range = (max(POOL_START, TEST_START + test_count), pool_count)

    assert_disjoint_splits(
        list(range(cal_range[0], cal_range[0] + cal_range[1])),
        list(range(test_range[0], test_range[0] + test_range[1])),
        list(range(pool_range[0], pool_range[0] + pool_range[1])),
    )
    return {"cal": cal_range, "test": test_range, "pool": pool_range}


def verify_checksum_manifest(dataset_root: Path, manifest_path: Path) -> tuple[bool, list[str]]:
    """Verifies SHA-256 of every file listed in a checksum manifest (relative_path -> expected_hex)."""
    errors: list[str] = []
    if not manifest_path.exists():
        return False, [f"Checksum manifest not found: {manifest_path}"]
    data = json.loads(manifest_path.read_text(encoding="utf-8"))
    files_map: dict[str, str] = data.get("files", data)
    if not isinstance(files_map, dict) or not files_map:
        return False, ["Checksum manifest contains no file entries."]

    for rel_path, expected_sha in sorted(files_map.items()):
        target = dataset_root / rel_path
        if not target.exists():
            errors.append(f"MISSING: {rel_path}")
            continue
        actual_sha = sha256_file(target)
        if actual_sha.lower() != str(expected_sha).lower():
            errors.append(f"SHA-256 MISMATCH for {rel_path}: expected {expected_sha}, got {actual_sha}")
    return len(errors) == 0, errors


def fetch_hf_rows(config: str, start: int, count: int) -> list[dict]:
    import requests
    rows: list[dict] = []
    session = requests.Session()
    offset = start
    end = start + count
    while offset < end:
        batch = min(100, end - offset)
        params = {
            "dataset": HF_DATASET,
            "config": config,
            "split": "validation",
            "offset": offset,
            "length": batch,
            "revision": HF_REVISION,
        }
        resp = session.get(HF_ROWS_URL, params=params, timeout=30)
        resp.raise_for_status()
        payload = resp.json()
        for item in payload.get("rows", []):
            row = item["row"]
            rows.append(
                {
                    "row_idx": int(item["row_idx"]),
                    "age": HF_AGE_NAMES[int(row["age"])],
                    "gender": HF_GENDER_NAMES[int(row["gender"])],
                    "race": HF_RACE_NAMES[int(row["race"])],
                    "src": row["image"]["src"],
                    "width": int(row["image"]["width"]),
                    "height": int(row["image"]["height"]),
                }
            )
        offset += batch
    return rows


def download_image(url: str, dest: Path, session: requests.Session) -> str:
    if dest.exists() and dest.stat().st_size > 256:
        return sha256_file(dest)
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp = dest.with_suffix(dest.suffix + ".tmp")
    for attempt in range(3):
        try:
            r = session.get(url, timeout=30)
            r.raise_for_status()
            tmp.write_bytes(r.content)
            tmp.replace(dest)
            return sha256_file(dest)
        except Exception:
            if attempt == 2:
                raise
    raise RuntimeError(f"Failed downloading {url}")


def download_split(
    config: str,
    rows: list[dict],
    img_dir: Path,
    workers: int = 12,
) -> list[dict]:
    import requests
    img_dir.mkdir(parents=True, exist_ok=True)
    session = requests.Session()
    adapter = requests.adapters.HTTPAdapter(pool_connections=workers, pool_maxsize=workers)
    session.mount("https://", adapter)

    def _job(row: dict) -> dict:
        fname = f"val_{row['row_idx']:05d}.jpg"
        dest = img_dir / fname
        digest = download_image(row["src"], dest, session)
        return {
            "row_idx": row["row_idx"],
            "file": fname,
            "age": row["age"],
            "gender": row["gender"],
            "race": row["race"],
            "width": row["width"],
            "height": row["height"],
            "sha256": digest,
        }

    records: list[dict] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as ex:
        for rec in ex.map(_job, rows):
            records.append(rec)
    records.sort(key=lambda r: r["row_idx"])
    return records


def make_textured_background(w: int, h: int, rng: random.Random) -> Image.Image:
    import numpy as np
    from PIL import Image, ImageDraw, ImageFilter
    # Smooth gradient + subtle textured rectangles (realistic non-face background)
    c1 = np.array([rng.randint(25, 110), rng.randint(25, 110), rng.randint(25, 110)], dtype=np.float32)
    c2 = np.array([rng.randint(110, 210), rng.randint(110, 210), rng.randint(110, 210)], dtype=np.float32)
    yy = np.linspace(0.0, 1.0, h, dtype=np.float32)[:, None, None]
    xx = np.linspace(0.0, 1.0, w, dtype=np.float32)[None, :, None]
    blend = 0.6 * yy + 0.4 * xx
    arr = np.clip(c1 * (1.0 - blend) + c2 * blend, 0, 255).astype(np.uint8)
    img = Image.fromarray(arr, mode="RGB")
    draw = ImageDraw.Draw(img)
    for _ in range(8):
        x0 = rng.randint(0, w - 40)
        y0 = rng.randint(0, h - 40)
        x1 = min(w, x0 + rng.randint(30, w // 3))
        y1 = min(h, y0 + rng.randint(30, h // 3))
        col = (rng.randint(20, 220), rng.randint(20, 220), rng.randint(20, 220))
        draw.rectangle([x0, y0, x1, y1], fill=col)
    return img.filter(ImageFilter.GaussianBlur(radius=6))


def paste_feathered_portrait(
    canvas: Image.Image,
    portrait: Image.Image,
    dest_x: int,
    dest_y: int,
    tile_size: int,
    rel_box: tuple[float, float, float, float] | None = None,
) -> tuple[float, float, float, float]:
    from PIL import Image, ImageDraw, ImageFilter
    resized = portrait.resize((tile_size, tile_size), Image.Resampling.BICUBIC)
    # Soft vignette mask so portrait edges blend smoothly without artificial sharp square borders
    mask = Image.new("L", (tile_size, tile_size), 0)
    mdraw = ImageDraw.Draw(mask)
    pad = max(2, tile_size // 12)
    mdraw.ellipse([pad, pad, tile_size - pad, tile_size - pad], fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(radius=max(1.5, tile_size / 18.0)))
    canvas.paste(resized, (dest_x, dest_y), mask)

    rx, ry, rw, rh = rel_box if rel_box is not None else FAIRFACE_125_REL_BOX
    return (
        dest_x + rx * tile_size,
        dest_y + ry * tile_size,
        rw * tile_size,
        rh * tile_size,
    )


def build_detection_benchmark(
    pool_records: list[dict],
    pool_dir: Path,
    out_dir: Path,
    seed: int = 20261206,
    portrait_boxes: dict[int, tuple[float, float, float, float]] | None = None,
) -> dict:
    """
    Creates 70 deterministic multi-scale face-detection benchmark scenes (60 positive + 10 negative)
    derived from CC-BY-4.0 FairFace 1.25 portraits, covering Tiny (<32px), Small (32-64px),
    Medium (64-128px), and Large (>=128px) faces at 1280x720.
    """
    from PIL import Image
    out_dir.mkdir(parents=True, exist_ok=True)
    rng = random.Random(seed)
    scenes = []

    # Tile sizes yield face widths ~ tile_size * 0.428:
    #   tile 64 -> face ~27px (Tiny <32px)
    #   tile 112 -> face ~48px (Small 32-64px)
    #   tile 220 -> face ~94px (Medium 64-128px)
    #   tile 360 -> face ~154px (Large >=128px)
    strata = [
        ("tiny", 64, 15, 3),
        ("small", 112, 15, 3),
        ("medium", 220, 15, 2),
        ("large", 360, 15, 2),
    ]

    pool_idx = 0
    scene_id = 0
    for bucket, tile_size, num_scenes, faces_per_scene in strata:
        for _ in range(num_scenes):
            w, h = 1280, 720
            canvas = make_textured_background(w, h, rng)
            placed_tiles: list[tuple[int, int, int]] = []
            gt_boxes = []

            for _f in range(faces_per_scene):
                rec = pool_records[pool_idx % len(pool_records)]
                pool_idx += 1
                portrait = Image.open(pool_dir / rec["file"]).convert("RGB")

                # Find non-overlapping placement
                placed = False
                for _try in range(40):
                    tx = rng.randint(16, w - tile_size - 16)
                    ty = rng.randint(16, h - tile_size - 16)
                    if all(
                        abs(tx - ox) >= tile_size + 12 or abs(ty - oy) >= tile_size + 12
                        for ox, oy, _ in placed_tiles
                    ):
                        placed_tiles.append((tx, ty, tile_size))
                        rel_box = portrait_boxes.get(rec["row_idx"]) if portrait_boxes else None
                        bx, by, bw, bh = paste_feathered_portrait(canvas, portrait, tx, ty, tile_size, rel_box=rel_box)
                        gt_boxes.append(
                            {
                                "x": round(bx, 2),
                                "y": round(by, 2),
                                "width": round(bw, 2),
                                "height": round(bh, 2),
                                "size_bucket": bucket,
                                "source_row": rec["row_idx"],
                            }
                        )
                        placed = True
                        break
                if not placed:
                    continue

            fname = f"det_{scene_id:03d}_{bucket}.jpg"
            dest = out_dir / fname
            canvas.save(dest, quality=92)
            scenes.append(
                {
                    "id": f"det_{scene_id:03d}",
                    "file": fname,
                    "width": w,
                    "height": h,
                    "bucket": bucket,
                    "sha256": sha256_file(dest),
                    "boxes": gt_boxes,
                }
            )
            scene_id += 1

    # 10 negative (0-face) scenes
    for _ in range(10):
        w, h = 1280, 720
        canvas = make_textured_background(w, h, rng)
        fname = f"det_{scene_id:03d}_negative.jpg"
        dest = out_dir / fname
        canvas.save(dest, quality=92)
        scenes.append(
            {
                "id": f"det_{scene_id:03d}",
                "file": fname,
                "width": w,
                "height": h,
                "bucket": "negative",
                "sha256": sha256_file(dest),
                "boxes": [],
            }
        )
        scene_id += 1

    meta = {
        "dataset": "FairFace-1.25-MultiScale-Detection",
        "license": "CC-BY-4.0",
        "source": HF_DATASET,
        "scenes": scenes,
    }
    (out_dir / "detection_manifest.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
    return meta


def render_mp4_from_frames(frame_paths: list[Path], out_mp4: Path, fps: int = 2, extra_args: list[str] | None = None) -> None:
    out_mp4.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as td:
        concat_file = Path(td) / "concat.txt"
        dur = 1.0 / fps
        lines = []
        for fp in frame_paths:
            escaped = str(fp.resolve()).replace("'", "'\\''")
            lines.append(f"file '{escaped}'\n")
            lines.append(f"duration {dur:.4f}\n")
        # Repeat last frame per ffmpeg concat demuxer spec
        escaped_last = str(frame_paths[-1].resolve()).replace("'", "'\\''")
        lines.append(f"file '{escaped_last}'\n")
        concat_file.write_text("".join(lines), encoding="utf-8")

        cmd = [
            "ffmpeg",
            "-y",
            "-hide_banner",
            "-loglevel",
            "error",
            "-f",
            "concat",
            "-safe",
            "0",
            "-i",
            str(concat_file),
            "-fps_mode",
            "vfr",
            "-c:v",
            "libx264",
            "-pix_fmt",
            "yuv420p",
            "-crf",
            "20",
        ]
        if extra_args:
            cmd.extend(extra_args)
        cmd.append(str(out_mp4))
        subprocess.run(cmd, check=True)


def augment_portrait(portrait: Image.Image, rng: random.Random, low_quality: bool = False) -> Image.Image:
    from PIL import Image, ImageEnhance, ImageFilter
    img = portrait.copy()
    angle = rng.uniform(-10.0, 10.0) if not low_quality else rng.uniform(-22.0, 22.0)
    img = img.rotate(angle, resample=Image.Resampling.BICUBIC, fillcolor=(40, 40, 40))
    bright = rng.uniform(0.82, 1.18) if not low_quality else rng.uniform(0.45, 0.65)
    img = ImageEnhance.Brightness(img).enhance(bright)
    contrast = rng.uniform(0.90, 1.15)
    img = ImageEnhance.Contrast(img).enhance(contrast)
    if low_quality:
        img = img.filter(ImageFilter.GaussianBlur(radius=4.5))
    return img


def build_grouping_benchmark(
    identity_records: list[dict],
    pool_dir: Path,
    out_dir: Path,
    seed: int = 20261207,
) -> dict:
    """
    Creates 4 multi-shot MP4 grouping benchmark clips + 5 video edge-case clips (rotation metadata,
    anamorphic SAR, letterboxed, 10-bit HDR PQ, limited/full-range YUV) derived from CC-BY-4.0 FairFace 1.25 portraits.
    """
    from PIL import Image
    out_dir.mkdir(parents=True, exist_ok=True)
    rng = random.Random(seed)
    clips_meta = []

    # Select distinct identities across diverse demographics
    ids = identity_records[:16]
    portraits = [Image.open(pool_dir / r["file"]).convert("RGB") for r in ids]

    # Define 4 multi-person scenarios: (name, shots: list of (num_frames, [(id_idx, slot, scale, low_quality), ...]))
    scenarios = [
        (
            "two_person_dialogue",
            [
                (3, [(0, "center", 320, False)]),
                (3, [(1, "center", 320, False)]),
                (4, [(0, "left", 280, False), (1, "right", 280, False)]),
                (2, []),  # scene cut / blank transition
                (3, [(0, "right", 300, False)]),
                (3, [(1, "left", 300, False)]),
            ],
        ),
        (
            "panel_four_people",
            [
                (3, [(2, "left", 260, False), (3, "right", 260, False)]),
                (3, [(4, "left", 260, False), (5, "right", 260, False)]),
                (3, [(2, "left", 250, False), (4, "right", 250, False)]),
                (3, [(3, "left", 250, False), (5, "right", 250, False)]),
                (4, [(2, "q1", 220, False), (3, "q2", 220, False), (4, "q3", 220, False), (5, "q4", 220, False)]),
            ],
        ),
        (
            "single_subject_reappearance",
            [
                (4, [(6, "center", 340, False)]),
                (3, []),  # occlusion / transition
                (2, [(6, "left", 240, True)]),  # brief blurry dark frame
                (4, [(6, "right", 310, False)]),
            ],
        ),
        (
            "challenging_five_subjects",
            [
                (3, [(7, "left", 260, False), (8, "right", 260, False)]),
                (3, [(9, "center", 300, False)]),
                (2, [(7, "left", 220, True), (10, "right", 260, False)]),
                (3, [(10, "left", 280, False), (11, "right", 280, False)]),
                (3, [(8, "left", 260, False), (9, "right", 260, False)]),
                (3, [(7, "left", 260, False), (11, "right", 260, False)]),
            ],
        ),
    ]

    slot_positions = {
        "center": (460, 180),
        "left": (190, 190),
        "right": (760, 190),
        "q1": (70, 220),
        "q2": (360, 220),
        "q3": (660, 220),
        "q4": (950, 220),
    }

    for clip_name, shots in scenarios:
        frame_dir = out_dir / f"{clip_name}_frames"
        frame_dir.mkdir(parents=True, exist_ok=True)
        frame_paths: list[Path] = []
        gt_frames = []
        unique_ids = set()
        f_idx = 0

        for shot_idx, (num_frames, cast) in enumerate(shots):
            bg_seed = rng.randint(1, 100000)
            for _ in range(num_frames):
                w, h = 1280, 720
                canvas = make_textured_background(w, h, random.Random(bg_seed))
                gt_faces = []
                for id_idx, slot, tile_size, low_q in cast:
                    sx, sy = slot_positions[slot]
                    jx = sx + rng.randint(-15, 15)
                    jy = sy + rng.randint(-15, 15)
                    aug = augment_portrait(portraits[id_idx], rng, low_quality=low_q)
                    bx, by, bw, bh = paste_feathered_portrait(canvas, aug, jx, jy, tile_size)
                    unique_ids.add(id_idx)
                    gt_faces.append(
                        {
                            "person_id": f"person_{id_idx}",
                            "age": ids[id_idx]["age"],
                            "gender": ids[id_idx]["gender"],
                            "race": ids[id_idx]["race"],
                            "x": round(bx, 2),
                            "y": round(by, 2),
                            "width": round(bw, 2),
                            "height": round(bh, 2),
                            "low_quality": low_q,
                        }
                    )
                fp = frame_dir / f"f_{f_idx:04d}.png"
                canvas.save(fp)
                frame_paths.append(fp)
                gt_frames.append({"frame_index": f_idx, "shot_index": shot_idx, "faces": gt_faces})
                f_idx += 1

        mp4_path = out_dir / f"{clip_name}.mp4"
        render_mp4_from_frames(frame_paths, mp4_path, fps=2)
        clips_meta.append(
            {
                "name": clip_name,
                "video_file": mp4_path.name,
                "sha256": sha256_file(mp4_path),
                "duration_ms": int(len(frame_paths) * 500),
                "true_subject_count": len(unique_ids),
                "true_person_ids": sorted(f"person_{i}" for i in unique_ids),
                "frames": gt_frames,
            }
        )

    # Video edge-case stress clips (each contains 1 clear known CC-BY-4.0 subject)
    edge_person = ids[12]
    edge_portrait = portraits[12]
    edge_canvas = make_textured_background(960, 540, random.Random(777))
    paste_feathered_portrait(edge_canvas, edge_portrait, 300, 90, 360)
    edge_frame = out_dir / "edge_base.png"
    edge_canvas.save(edge_frame)

    edge_cases = []
    # 1. Rotation metadata (encoded sideways 90 CCW, MP4 Display Matrix display_rotation=-90 -> upright)
    rot_frame = out_dir / "edge_rot_src.png"
    edge_canvas.rotate(90, expand=True).save(rot_frame)
    rot_raw_mp4 = out_dir / "edge_rotated_90_raw.mp4"
    rot_mp4 = out_dir / "edge_rotated_90.mp4"
    subprocess.run(
        [
            "ffmpeg", "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-loop", "1", "-t", "2", "-i", str(rot_frame),
            "-c:v", "libx264", "-pix_fmt", "yuv420p",
            str(rot_raw_mp4),
        ],
        check=True,
    )
    subprocess.run(
        [
            "ffmpeg", "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-display_rotation:v:0", "-90", "-i", str(rot_raw_mp4),
            "-c", "copy",
            str(rot_mp4),
        ],
        check=True,
    )
    rot_raw_mp4.unlink(missing_ok=True)
    edge_cases.append({"name": "rotated_90", "video_file": rot_mp4.name, "expected_subjects": 1, "expected_gender": edge_person["gender"]})

    # 2. Anamorphic pixel aspect ratio (SAR 4:3 stored as 720x540 -> displays 960x540)
    anam_mp4 = out_dir / "edge_anamorphic_sar.mp4"
    subprocess.run(
        [
            "ffmpeg", "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-loop", "1", "-t", "2", "-i", str(edge_frame),
            "-vf", "scale=720:540,setsar=4/3",
            "-c:v", "libx264", "-pix_fmt", "yuv420p",
            str(anam_mp4),
        ],
        check=True,
    )
    edge_cases.append({"name": "anamorphic_sar", "video_file": anam_mp4.name, "expected_subjects": 1, "expected_gender": edge_person["gender"]})

    # 3. Letterboxed 16:9 inside 4:3 (thick black bars top & bottom)
    lb_mp4 = out_dir / "edge_letterboxed.mp4"
    subprocess.run(
        [
            "ffmpeg", "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-loop", "1", "-t", "2", "-i", str(edge_frame),
            "-vf", "pad=960:720:0:90:black",
            "-c:v", "libx264", "-pix_fmt", "yuv420p",
            str(lb_mp4),
        ],
        check=True,
    )
    edge_cases.append({"name": "letterboxed", "video_file": lb_mp4.name, "expected_subjects": 1, "expected_gender": edge_person["gender"]})

    # 4. 10-bit HDR PQ (bt2020nc / smpte2084 / yuv420p10le)
    hdr_mp4 = out_dir / "edge_hdr10.mp4"
    subprocess.run(
        [
            "ffmpeg", "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-loop", "1", "-t", "2", "-i", str(edge_frame),
            "-vf", "scale=in_range=full:out_range=tv,format=yuv420p10le",
            "-c:v", "libx264", "-profile:v", "high10",
            "-x264-params", "colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:fullrange=off",
            "-colorspace", "bt2020nc", "-color_primaries", "bt2020", "-color_trc", "smpte2084", "-color_range", "tv",
            str(hdr_mp4),
        ],
        check=True,
    )
    edge_cases.append({"name": "hdr10_pq", "video_file": hdr_mp4.name, "expected_subjects": 1, "expected_gender": edge_person["gender"]})

    # 5. Full-range YUV (yuvj420p / pc)
    pc_mp4 = out_dir / "edge_fullrange_yuv.mp4"
    subprocess.run(
        [
            "ffmpeg", "-y", "-hide_banner", "-loglevel", "error",
            "-loop", "1", "-t", "2", "-i", str(edge_frame),
            "-vf", "scale=out_range=full,format=yuv420p",
            "-color_range", "pc",
            "-c:v", "libx264",
            str(pc_mp4),
        ],
        check=True,
    )
    edge_cases.append({"name": "fullrange_yuv", "video_file": pc_mp4.name, "expected_subjects": 1, "expected_gender": edge_person["gender"]})

    meta = {
        "dataset": "FairFace-1.25-MultiShot-Grouping",
        "license": "CC-BY-4.0",
        "source": HF_DATASET,
        "clips": clips_meta,
        "video_edge_cases": edge_cases,
    }
    (out_dir / "grouping_manifest.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
    return meta


def main() -> int:
    parser = argparse.ArgumentParser(description="Fetch checksum-verified CC-BY-4.0 evaluation datasets for FaceEval.")
    parser.add_argument("--out", default="artifacts/face-eval/datasets", help="Output dataset root directory")
    parser.add_argument("--cal", type=int, default=700, help="Number of FairFace validation images for calibration split (rows 0..699)")
    parser.add_argument("--test", type=int, default=700, help="Number of FairFace validation images for held-out test split (rows 700..)")
    parser.add_argument("--fast", action="store_true", help="Compact disjoint subset (cal 0..139, test 700..839, pool 1400..1459) for CI accuracy-floor checks")
    parser.add_argument("--portrait-boxes", default=None, help="Optional JSON mapping FairFace row_idx -> [rx, ry, rw, rh] per-portrait boxes")
    parser.add_argument("--checksum-manifest", default=None, help="Optional SHA-256 checksum manifest to verify against (exits 1 on any mismatch)")
    parser.add_argument("--verify-only", action="store_true", help="Verify existing files under --out against --checksum-manifest without downloading")
    args = parser.parse_args()

    out_root = Path(args.out)

    if args.verify_only:
        if not args.checksum_manifest:
            print("ERROR: --verify-only requires --checksum-manifest <path>", file=sys.stderr)
            return 2
        ok, errs = verify_checksum_manifest(out_root, Path(args.checksum_manifest))
        if not ok:
            print("SHA-256 DATASET VERIFICATION FAILED:", file=sys.stderr)
            for e in errs:
                print(f"  - {e}", file=sys.stderr)
            return 1
        print(f"SHA-256 dataset verification PASSED ({args.checksum_manifest}).")
        return 0

    ranges = plan_split_ranges(args.cal, args.test, 120, fast=args.fast)
    cal_start, cal_count = ranges["cal"]
    test_start, test_count = ranges["test"]
    pool_start, pool_count = ranges["pool"]
    tight_count = 140 if args.fast else min(350, test_count)

    out_root.mkdir(parents=True, exist_ok=True)
    dir_125 = out_root / "fairface_val_125"

    print(f"[1/4] Fetching FairFace 1.25 validation splits @ revision {HF_REVISION[:12]} (cal={cal_start}..{cal_start+cal_count-1}, test={test_start}..{test_start+test_count-1}, pool={pool_start}..{pool_start+pool_count-1})...")
    cal_rows = fetch_hf_rows("1.25", cal_start, cal_count)
    test_rows = fetch_hf_rows("1.25", test_start, test_count)
    pool_rows = fetch_hf_rows("1.25", pool_start, pool_count)

    assert_disjoint_splits(
        [r["row_idx"] for r in cal_rows],
        [r["row_idx"] for r in test_rows],
        [r["row_idx"] for r in pool_rows],
    )

    print(f"[2/4] Downloading {len(cal_rows) + len(test_rows) + len(pool_rows)} FairFace 1.25 validation images...")
    cal_recs = download_split("1.25", cal_rows, dir_125)
    test_recs = download_split("1.25", test_rows, dir_125)
    pool_recs = download_split("1.25", pool_rows, dir_125)

    print(f"[3/4] Fetching {tight_count} matching FairFace 0.25 tight aligned crops for calibration (start={cal_start}) and test (start={test_start}) splits...")
    rows_cal_025 = fetch_hf_rows("0.25", cal_start, tight_count)
    rows_025 = fetch_hf_rows("0.25", test_start, tight_count)
    dir_025 = out_root / "fairface_val_025"
    cal_recs_025 = download_split("0.25", rows_cal_025, dir_025)
    recs_025 = download_split("0.25", rows_025, dir_025)

    attr_manifest = {
        "dataset": HF_DATASET,
        "revision": HF_REVISION,
        "license": "CC-BY-4.0",
        "split": "validation",
        "calibration_125": cal_recs,
        "calibration_025": cal_recs_025,
        "test_125": test_recs,
        "test_025": recs_025,
    }
    (out_root / "attributes_manifest.json").write_text(json.dumps(attr_manifest, indent=2), encoding="utf-8")

    portrait_boxes = None
    if args.portrait_boxes and Path(args.portrait_boxes).exists():
        raw_boxes = json.loads(Path(args.portrait_boxes).read_text(encoding="utf-8"))
        portrait_boxes = {int(k): tuple(v) for k, v in raw_boxes.items()}

    print("[4/4] Building deterministic multi-scale detection & multi-shot MP4 grouping benchmarks...")
    det_meta = build_detection_benchmark(pool_recs, dir_125, out_root / "detection", portrait_boxes=portrait_boxes)
    grp_meta = build_grouping_benchmark(pool_recs, dir_125, out_root / "grouping")

    summary = {
        "dataset": HF_DATASET,
        "revision": HF_REVISION,
        "license": "CC-BY-4.0",
        "calibration_range": [cal_start, cal_start + cal_count - 1],
        "test_range": [test_start, test_start + test_count - 1],
        "pool_range": [pool_start, pool_start + pool_count - 1],
        "calibration_count": len(cal_recs),
        "calibration_025_count": len(cal_recs_025),
        "test_125_count": len(test_recs),
        "test_025_count": len(recs_025),
        "detection_scenes": len(det_meta["scenes"]),
        "grouping_clips": len(grp_meta["clips"]),
        "video_edge_cases": len(grp_meta["video_edge_cases"]),
        "manifests_sha256": {
            "attributes_manifest.json": sha256_file(out_root / "attributes_manifest.json"),
            "detection/detection_manifest.json": sha256_file(out_root / "detection" / "detection_manifest.json"),
            "grouping/grouping_manifest.json": sha256_file(out_root / "grouping" / "grouping_manifest.json"),
        },
    }
    (out_root / "dataset_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")

    checksum_files: dict[str, str] = {}
    for rec in cal_recs + test_recs + pool_recs:
        checksum_files[f"fairface_val_125/{rec['file']}"] = rec["sha256"]
    for rec in cal_recs_025 + recs_025:
        checksum_files[f"fairface_val_025/{rec['file']}"] = rec["sha256"]
    for scene in det_meta["scenes"]:
        checksum_files[f"detection/{scene['file']}"] = scene["sha256"]
    for clip in grp_meta["clips"]:
        checksum_files[f"grouping/{clip['video_file']}"] = clip["sha256"]
    for rel_manifest, digest in summary["manifests_sha256"].items():
        checksum_files[rel_manifest] = digest
    (out_root / "checksums.json").write_text(
        json.dumps({"dataset": HF_DATASET, "revision": HF_REVISION, "files": dict(sorted(checksum_files.items()))}, indent=2),
        encoding="utf-8",
    )

    if args.checksum_manifest:
        ok, errs = verify_checksum_manifest(out_root, Path(args.checksum_manifest))
        if not ok:
            print("SHA-256 DATASET VERIFICATION FAILED:", file=sys.stderr)
            for e in errs:
                print(f"  - {e}", file=sys.stderr)
            return 1

    print("Dataset ready:", json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
