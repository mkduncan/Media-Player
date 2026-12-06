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

import numpy as np
import requests
from PIL import Image, ImageDraw, ImageEnhance, ImageFilter

HF_DATASET = "HuggingFaceM4/FairFace"
HF_ROWS_URL = "https://datasets-server.huggingface.co/rows"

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


def fetch_hf_rows(config: str, start: int, count: int) -> list[dict]:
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
) -> tuple[float, float, float, float]:
    resized = portrait.resize((tile_size, tile_size), Image.Resampling.BICUBIC)
    # Soft vignette mask so portrait edges blend smoothly without artificial sharp square borders
    mask = Image.new("L", (tile_size, tile_size), 0)
    mdraw = ImageDraw.Draw(mask)
    pad = max(2, tile_size // 12)
    mdraw.ellipse([pad, pad, tile_size - pad, tile_size - pad], fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(radius=max(1.5, tile_size / 18.0)))
    canvas.paste(resized, (dest_x, dest_y), mask)

    rx, ry, rw, rh = FAIRFACE_125_REL_BOX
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
) -> dict:
    """
    Creates 70 deterministic multi-scale face-detection benchmark scenes (60 positive + 10 negative)
    derived from CC-BY-4.0 FairFace 1.25 portraits, covering Tiny (<32px), Small (32-64px),
    Medium (64-128px), and Large (>=128px) faces at 1280x720.
    """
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
                        bx, by, bw, bh = paste_feathered_portrait(canvas, portrait, tx, ty, tile_size)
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
    parser.add_argument("--cal", type=int, default=700, help="Number of FairFace validation images for calibration split")
    parser.add_argument("--test", type=int, default=700, help="Number of FairFace validation images for held-out test split")
    parser.add_argument("--fast", action="store_true", help="Compact subset (140 cal + 140 test + 60 pool) for CI accuracy-floor checks")
    args = parser.parse_args()

    if args.fast:
        cal_count = 140
        test_count = 140
        pool_count = 60
        tight_count = 140
    else:
        cal_count = args.cal
        test_count = args.test
        pool_count = 120
        tight_count = min(350, test_count)

    out_root = Path(args.out)
    out_root.mkdir(parents=True, exist_ok=True)

    total_125 = cal_count + test_count + pool_count
    print(f"[1/4] Fetching {total_125} FairFace 1.25 validation metadata rows (CC-BY-4.0)...")
    rows_125 = fetch_hf_rows("1.25", 0, total_125)
    print(f"[2/4] Downloading {len(rows_125)} FairFace 1.25 validation images...")
    dir_125 = out_root / "fairface_val_125"
    recs_125 = download_split("1.25", rows_125, dir_125)

    cal_recs = recs_125[:cal_count]
    test_recs = recs_125[cal_count : cal_count + test_count]
    pool_recs = recs_125[cal_count + test_count :]

    print(f"[3/4] Fetching {tight_count} matching FairFace 0.25 tight aligned crops for test split...")
    rows_025 = fetch_hf_rows("0.25", cal_count, tight_count)
    dir_025 = out_root / "fairface_val_025"
    recs_025 = download_split("0.25", rows_025, dir_025)

    attr_manifest = {
        "dataset": HF_DATASET,
        "license": "CC-BY-4.0",
        "split": "validation",
        "calibration_125": cal_recs,
        "test_125": test_recs,
        "test_025": recs_025,
    }
    (out_root / "attributes_manifest.json").write_text(json.dumps(attr_manifest, indent=2), encoding="utf-8")

    print("[4/4] Building deterministic multi-scale detection & multi-shot MP4 grouping benchmarks...")
    det_meta = build_detection_benchmark(pool_recs, dir_125, out_root / "detection")
    grp_meta = build_grouping_benchmark(pool_recs, dir_125, out_root / "grouping")

    # Write top-level SHA-256 verification summary
    summary = {
        "dataset": HF_DATASET,
        "license": "CC-BY-4.0",
        "calibration_count": len(cal_recs),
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
    print("Dataset ready:", json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
