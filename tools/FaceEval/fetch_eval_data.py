#!/usr/bin/env python3
"""
Fetches checksum-verified CC-BY-4.0 evaluation datasets for Media Player's FaceEval harness
into artifacts/face-eval/datasets/ (ignored by Git; never committed).

Dataset sources & licenses:
  - HuggingFaceM4/FairFace (validation split, configs 1.25 and 0.25) downloaded directly from
    immutable LFS Parquet files pinned at commit SHA 54d573cdb8b5af490ba8da9da2799628f6e5c496
    and verified against the committed source-image manifest tools/FaceEval/fairface-source-checksums.json.
    License: CC-BY-4.0 (Karkkainen & Joo, WACV 2021; https://huggingface.co/datasets/HuggingFaceM4/FairFace)
  - Detection scenes, disjoint grouping-calibration clips (grouping_cal/), 32s+ grouping-scoring clips
    (grouping/), labelled-pairs verification benchmark (pairs_cal/), and video edge-case clips are
    deterministically composed from disjoint FairFace 1.25 validation portraits (CC-BY-4.0).

Usage:
  python tools/FaceEval/fetch_eval_data.py [--out artifacts/face-eval/datasets] [--cal 700] [--test 700] [--fast]
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import random
import subprocess
import sys
import tempfile
from pathlib import Path

HF_DATASET = "HuggingFaceM4/FairFace"
# Pinned immutable HuggingFace dataset repository commit SHA (EVL-R11).
HF_REVISION = "54d573cdb8b5af490ba8da9da2799628f6e5c496"
HF_RESOLVE_BASE = f"https://huggingface.co/datasets/{HF_DATASET}/resolve/{HF_REVISION}"

# Exact pinned LFS Parquet paths and SHA-256 digests at HF_REVISION.
PARQUET_SPECS: dict[str, tuple[str, str]] = {
    "1.25": (
        "1.25/validation-00000-of-00001-09e3e67bb00ab4ec.parquet",
        "ce47863c011f355ef7ab63d70420d9d4b36fce03cf1621a26597955da21968bb",
    ),
    "0.25": (
        "0.25/validation-00000-of-00001-951dbd63c8724ee1.parquet",
        "d0cfac2888356b3d3fa3d837bc30961d8c860934e4c5df862e8cb87812bfa137",
    ),
}

DEFAULT_SOURCE_MANIFEST = Path(__file__).resolve().parent / "fairface-source-checksums.json"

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
# Face height/width sits centered around ~[130, 126, 318, 322] in 448x448.
FAIRFACE_125_REL_BOX = (128.0 / 448.0, 124.0 / 448.0, 192.0 / 448.0, 200.0 / 448.0)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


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
        pool_range = (POOL_START, 100)
    else:
        if cal_count > CALIBRATION_RESERVED_END:
            raise ValueError(f"--cal cannot exceed reserved calibration ceiling {CALIBRATION_RESERVED_END}.")
        cal_range = (CALIBRATION_START, cal_count)
        test_range = (TEST_START, test_count)
        pool_range = (max(POOL_START, TEST_START + test_count), max(pool_count, 240))

    assert_disjoint_splits(
        list(range(cal_range[0], cal_range[0] + cal_range[1])),
        list(range(test_range[0], test_range[0] + test_range[1])),
        list(range(pool_range[0], pool_range[0] + pool_range[1])),
    )
    return {"cal": cal_range, "test": test_range, "pool": pool_range}


def verify_checksum_manifest(
    dataset_root: Path,
    manifest_path: Path,
    subset_rel_paths: list[str] | None = None,
) -> tuple[bool, list[str]]:
    """
    Verifies SHA-256 of files against a committed source checksum manifest (relative_path -> expected_hex).
    When subset_rel_paths is supplied (e.g., --fast mode), every listed file MUST appear in the manifest
    and match its SHA-256 digest. When omitted (--verify-only), every entry in the manifest is verified.
    """
    errors: list[str] = []
    if not manifest_path.exists():
        return False, [f"Checksum manifest not found: {manifest_path}"]
    data = json.loads(manifest_path.read_text(encoding="utf-8"))
    files_map: dict[str, str] = data.get("files", data)
    if not isinstance(files_map, dict) or not files_map:
        return False, ["Checksum manifest contains no file entries."]

    targets = sorted(subset_rel_paths) if subset_rel_paths is not None else sorted(files_map.keys())
    if not targets:
        return False, ["No target files specified for checksum verification."]

    for rel_path in targets:
        expected_sha = files_map.get(rel_path)
        if not expected_sha:
            errors.append(f"UNPINNED FILE (missing from manifest): {rel_path}")
            continue
        target = dataset_root / rel_path
        if not target.exists():
            errors.append(f"MISSING: {rel_path}")
            continue
        actual_sha = sha256_file(target)
        if actual_sha.lower() != str(expected_sha).lower():
            errors.append(f"SHA-256 MISMATCH for {rel_path}: expected {expected_sha}, got {actual_sha}")
    return len(errors) == 0, errors


def ensure_pinned_parquet(config: str, parquet_dir: Path) -> tuple[Path, str]:
    """Downloads (if absent) and verifies the pinned LFS Parquet file at HF_REVISION."""
    if config not in PARQUET_SPECS:
        raise ValueError(f"Unsupported FairFace config: {config}")
    rel_url, expected_sha = PARQUET_SPECS[config]
    parquet_dir.mkdir(parents=True, exist_ok=True)
    dest = parquet_dir / f"fairface_{config.replace('.', '')}_val.parquet"

    if dest.exists():
        actual = sha256_file(dest)
        if actual.lower() == expected_sha.lower():
            return dest, actual
        print(f"Cached {dest.name} SHA-256 mismatch ({actual[:12]} != {expected_sha[:12]}); re-downloading...", file=sys.stderr)

    import requests

    url = f"{HF_RESOLVE_BASE}/{rel_url}"
    print(f"  Downloading pinned Parquet: {url}")
    tmp = dest.with_suffix(".parquet.tmp")
    session = requests.Session()
    for attempt in range(3):
        try:
            with session.get(url, stream=True, timeout=180) as r:
                r.raise_for_status()
                with tmp.open("wb") as f:
                    for chunk in r.iter_content(chunk_size=1024 * 1024):
                        if chunk:
                            f.write(chunk)
            actual = sha256_file(tmp)
            if actual.lower() != expected_sha.lower():
                tmp.unlink(missing_ok=True)
                raise RuntimeError(
                    f"Pinned Parquet SHA-256 mismatch for {rel_url}: expected {expected_sha}, got {actual}"
                )
            tmp.replace(dest)
            return dest, actual
        except Exception:
            tmp.unlink(missing_ok=True)
            if attempt == 2:
                raise
    raise RuntimeError(f"Failed downloading {url}")


def extract_parquet_split(
    table,
    start: int,
    count: int,
    img_dir: Path,
) -> list[dict]:
    """Extracts exact original JPEG bytes and labels for rows [start, start + count) from a verified Parquet table."""
    from PIL import Image

    img_dir.mkdir(parents=True, exist_ok=True)
    end = start + count
    if end > table.num_rows:
        raise ValueError(f"Requested range [{start}, {end}) exceeds Parquet row count {table.num_rows}.")

    col_img = table["image"]
    col_age = table["age"]
    col_gender = table["gender"]
    col_race = table["race"]

    records: list[dict] = []
    for row_idx in range(start, end):
        img_struct = col_img[row_idx].as_py()
        raw_bytes: bytes = img_struct["bytes"] if isinstance(img_struct, dict) else img_struct
        orig_path: str = (img_struct.get("path") or "") if isinstance(img_struct, dict) else ""
        fname = f"val_{row_idx:05d}.jpg"
        dest = img_dir / fname
        expected_digest = sha256_bytes(raw_bytes)

        # Write exact source bytes atomically only when absent or out of sync.
        if not dest.exists() or sha256_file(dest) != expected_digest:
            tmp = dest.with_suffix(".jpg.tmp")
            tmp.write_bytes(raw_bytes)
            tmp.replace(dest)

        with Image.open(io.BytesIO(raw_bytes)) as im:
            w, h = im.size

        records.append(
            {
                "row_idx": row_idx,
                "file": fname,
                "source_path": orig_path,
                "age": HF_AGE_NAMES[int(col_age[row_idx].as_py())],
                "gender": HF_GENDER_NAMES[int(col_gender[row_idx].as_py())],
                "race": HF_RACE_NAMES[int(col_race[row_idx].as_py())],
                "width": int(w),
                "height": int(h),
                "sha256": expected_digest,
            }
        )
    return records


def verify_cross_config_row_identity(recs_125: list[dict], recs_025: list[dict]) -> None:
    """Asserts that every row index shared between 1.25 and 0.25 carries identical source_path and demographic labels."""
    by_idx_125 = {r["row_idx"]: r for r in recs_125}
    for r0 in recs_025:
        r1 = by_idx_125.get(r0["row_idx"])
        if r1 is None:
            continue
        key0 = (r0.get("source_path"), r0["age"], r0["gender"], r0["race"])
        key1 = (r1.get("source_path"), r1["age"], r1["gender"], r1["race"])
        if key0 != key1:
            raise ValueError(
                f"FairFace 1.25 vs 0.25 row-identity mismatch at row_idx={r0['row_idx']}: 1.25={key1} vs 0.25={key0}"
            )


def make_textured_background(w: int, h: int, rng: random.Random):
    import numpy as np
    from PIL import Image, ImageDraw, ImageFilter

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
    canvas,
    portrait,
    dest_x: int,
    dest_y: int,
    tile_size: int,
    rel_box: tuple[float, float, float, float] | None = None,
) -> tuple[float, float, float, float]:
    from PIL import Image, ImageDraw, ImageFilter

    resized = portrait.resize((tile_size, tile_size), Image.Resampling.BICUBIC)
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
                        break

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
        "revision": HF_REVISION,
        "source_rows": sorted({r["row_idx"] for r in pool_records}),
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
        escaped_last = str(frame_paths[-1].resolve()).replace("'", "'\\''")
        lines.append(f"file '{escaped_last}'\n")
        concat_file.write_text("".join(lines), encoding="utf-8")

        cmd = [
            "ffmpeg",
            "-y",
            "-nostdin",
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
            "-preset",
            "veryfast",
            "-g",
            str(max(4, fps * 2)),
            "-pix_fmt",
            "yuv420p",
            "-crf",
            "22",
        ]
        if extra_args:
            cmd.extend(extra_args)
        cmd.append(str(out_mp4))
        subprocess.run(cmd, check=True)


def augment_portrait(portrait, rng: random.Random, low_quality: bool = False, variant: int = -1):
    from PIL import Image, ImageEnhance, ImageFilter

    img = portrait.copy()
    if variant >= 0:
        # Structured pose/lighting/scale/blur variations for labelled verification pairs (D-12).
        if variant == 0:
            return img
        if variant == 1:
            img = img.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
            img = img.rotate(rng.uniform(-9.0, 9.0), resample=Image.Resampling.BICUBIC, fillcolor=(36, 36, 36))
            img = ImageEnhance.Brightness(img).enhance(rng.uniform(0.75, 0.90))
            return img
        if variant == 2:
            img = img.rotate(rng.uniform(6.0, 14.0) * rng.choice([-1, 1]), resample=Image.Resampling.BICUBIC, fillcolor=(45, 45, 45))
            img = ImageEnhance.Brightness(img).enhance(rng.uniform(1.10, 1.28))
            img = ImageEnhance.Contrast(img).enhance(rng.uniform(0.82, 1.18))
            return img
        # variant == 3: downscale + mild blur + color/brightness shift (video compression simulation)
        small = img.resize((192, 192), Image.Resampling.BILINEAR).resize(img.size, Image.Resampling.BICUBIC)
        small = small.filter(ImageFilter.GaussianBlur(radius=1.1))
        small = ImageEnhance.Color(small).enhance(rng.uniform(0.75, 1.15))
        return ImageEnhance.Brightness(small).enhance(rng.uniform(0.80, 1.15))

    angle = rng.uniform(-11.0, 11.0) if not low_quality else rng.uniform(-22.0, 22.0)
    img = img.rotate(angle, resample=Image.Resampling.BICUBIC, fillcolor=(40, 40, 40))
    bright = rng.uniform(0.78, 1.22) if not low_quality else rng.uniform(0.45, 0.65)
    img = ImageEnhance.Brightness(img).enhance(bright)
    contrast = rng.uniform(0.88, 1.16)
    img = ImageEnhance.Contrast(img).enhance(contrast)
    if low_quality:
        img = img.filter(ImageFilter.GaussianBlur(radius=4.5))
    return img


def build_labelled_pairs_benchmark(
    identity_records: list[dict],
    pool_dir: Path,
    out_dir: Path,
    seed: int = 20261209,
    variants_per_identity: int = 4,
) -> dict:
    """
    Builds a disjoint labelled-pairs verification benchmark (D-12) from N distinct FairFace identities
    with multi-view augmentations (flip, rotation, lighting, blur/resampling) so SFace/ArcFace cosine
    thresholds can be fitted at 1%, 0.5%, and 0.1% FMR with >= 10,000 impostor pairs.
    """
    from PIL import Image

    out_dir.mkdir(parents=True, exist_ok=True)
    rng = random.Random(seed)
    items = []
    for rec in identity_records:
        portrait = Image.open(pool_dir / rec["file"]).convert("RGB")
        person_id = f"pair_person_{rec['row_idx']}"
        for v in range(variants_per_identity):
            aug = augment_portrait(portrait, rng, variant=v)
            fname = f"p_{rec['row_idx']:05d}_v{v}.jpg"
            dest = out_dir / fname
            aug.save(dest, quality=88 if v == 3 else 93)
            items.append(
                {
                    "person_id": person_id,
                    "source_row": rec["row_idx"],
                    "variant": v,
                    "file": fname,
                    "age": rec["age"],
                    "gender": rec["gender"],
                    "race": rec["race"],
                }
            )

    n_ids = len(identity_records)
    genuine_pairs = n_ids * (variants_per_identity * (variants_per_identity - 1) // 2)
    total_images = len(items)
    impostor_pairs = (total_images * (total_images - 1) // 2) - genuine_pairs
    meta = {
        "dataset": "FairFace-1.25-Labelled-Verification-Pairs",
        "license": "CC-BY-4.0",
        "source": HF_DATASET,
        "revision": HF_REVISION,
        "identities": n_ids,
        "variants_per_identity": variants_per_identity,
        "expected_genuine_pairs": genuine_pairs,
        "expected_impostor_pairs": impostor_pairs,
        "source_rows": sorted({r["row_idx"] for r in identity_records}),
        "items": items,
    }
    (out_dir / "pairs_cal_manifest.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
    return meta


def _render_grouping_scenarios(
    ids: list[dict],
    pool_dir: Path,
    out_dir: Path,
    seed: int,
    long_clips: bool,
    dataset_name: str,
    manifest_name: str,
    include_edge_cases: bool,
    edge_person: dict | None = None,
) -> dict:
    from PIL import Image

    out_dir.mkdir(parents=True, exist_ok=True)
    rng = random.Random(seed)
    clips_meta = []
    portraits = [Image.open(pool_dir / r["file"]).convert("RGB") for r in ids]
    # Center-crop FairFace 1.25 portraits to [0.18, 0.82] (~0.50 face margin) before pasting into synthetic
    # multi-subject scenes so bystander faces on the outer edges of group photos (e.g., val_01533/01534/01538)
    # are not pasted as unlabelled human subjects while keeping identical target face scale on canvas.
    crop_lo, crop_hi = 0.18, 0.82
    crop_span = crop_hi - crop_lo
    cropped_rel_box = (
        (FAIRFACE_125_REL_BOX[0] - crop_lo) / crop_span,
        (FAIRFACE_125_REL_BOX[1] - crop_lo) / crop_span,
        FAIRFACE_125_REL_BOX[2] / crop_span,
        FAIRFACE_125_REL_BOX[3] / crop_span,
    )
    single_subject_portraits = []
    for p in portraits:
        pw, ph = p.size
        single_subject_portraits.append(
            p.crop((int(round(pw * crop_lo)), int(round(ph * crop_lo)), int(round(pw * crop_hi)), int(round(ph * crop_hi))))
        )

    # When long_clips=True, repeat multi-shot blocks so every scoring clip spans >= 32 seconds (64-72 frames @ 2fps),
    # genuinely exercising PlaylistFaceScanner's >= 30s seek-burst path (App2-E1, App2-B1).
    rep = 4 if long_clips else 1

    base_scenarios = [
        (
            "two_person_dialogue",
            [
                (3, [(0, "center", 320, False)]),
                (3, [(1, "center", 320, False)]),
                (4, [(0, "left", 280, False), (1, "right", 280, False)]),
                (2, []),
                (3, [(0, "right", 300, False)]),
                (3, [(1, "left", 300, False)]),
            ] * rep,
        ),
        (
            "panel_four_people",
            [
                (3, [(2, "left", 260, False), (3, "right", 260, False)]),
                (3, [(4, "left", 260, False), (5, "right", 260, False)]),
                (3, [(2, "left", 250, False), (4, "right", 250, False)]),
                (3, [(3, "left", 250, False), (5, "right", 250, False)]),
                (4, [(2, "q1", 220, False), (3, "q2", 220, False), (4, "q3", 220, False), (5, "q4", 220, False)]),
            ] * rep,
        ),
        (
            "single_subject_reappearance",
            [
                (5, [(6, "center", 340, False)]),
                (3, []),
                (2, [(6, "left", 240, True)]),
                (6, [(6, "right", 310, False)]),
            ] * rep,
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
            ] * rep,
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

    for clip_name, shots in base_scenarios:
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
                    aug = augment_portrait(single_subject_portraits[id_idx], rng, low_quality=low_q)
                    paste_size = max(48, int(round(tile_size * crop_span)))
                    pad_xy = (tile_size - paste_size) // 2
                    bx, by, bw, bh = paste_feathered_portrait(
                        canvas,
                        aug,
                        jx + pad_xy,
                        jy + pad_xy,
                        paste_size,
                        rel_box=cropped_rel_box,
                    )
                    unique_ids.add(id_idx)
                    gt_faces.append(
                        {
                            "person_id": f"person_{ids[id_idx]['row_idx']}",
                            "source_row": ids[id_idx]["row_idx"],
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
                "true_person_ids": sorted(f"person_{ids[i]['row_idx']}" for i in unique_ids),
                "frames": gt_frames,
            }
        )

    edge_cases = []
    if include_edge_cases and edge_person is not None:
        edge_portrait = Image.open(pool_dir / edge_person["file"]).convert("RGB")
        edge_canvas = make_textured_background(960, 540, random.Random(777))
        paste_feathered_portrait(edge_canvas, edge_portrait, 300, 90, 360)
        edge_frame = out_dir / "edge_base.png"
        edge_canvas.save(edge_frame)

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

        pc_mp4 = out_dir / "edge_fullrange_yuv.mp4"
        subprocess.run(
            [
                "ffmpeg", "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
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
        "dataset": dataset_name,
        "license": "CC-BY-4.0",
        "source": HF_DATASET,
        "revision": HF_REVISION,
        "source_rows": sorted({r["row_idx"] for r in ids}),
        "clips": clips_meta,
        "video_edge_cases": edge_cases,
    }
    (out_dir / manifest_name).write_text(json.dumps(meta, indent=2), encoding="utf-8")
    return meta


def main() -> int:
    parser = argparse.ArgumentParser(description="Fetch pinned, checksum-verified CC-BY-4.0 evaluation datasets for FaceEval.")
    parser.add_argument("--out", default="artifacts/face-eval/datasets", help="Output dataset root directory")
    parser.add_argument("--cal", type=int, default=700, help="Number of FairFace validation images for calibration split (rows 0..699)")
    parser.add_argument("--test", type=int, default=700, help="Number of FairFace validation images for held-out test split (rows 700..)")
    parser.add_argument("--fast", action="store_true", help="Compact disjoint subset (cal 0..139, test 700..839, pool 1400..1499) for CI accuracy-floor checks")
    parser.add_argument("--portrait-boxes", default=None, help="Optional JSON mapping FairFace row_idx -> [rx, ry, rw, rh] per-portrait boxes")
    parser.add_argument(
        "--checksum-manifest",
        default=str(DEFAULT_SOURCE_MANIFEST),
        help="Committed source-image SHA-256 manifest to verify against (defaults to tools/FaceEval/fairface-source-checksums.json; exits 1 if missing or mismatched)",
    )
    parser.add_argument("--write-source-manifest", default=None, help="Maintainer option: write/refresh the source-image SHA-256 manifest instead of verifying against it")
    parser.add_argument("--verify-only", action="store_true", help="Verify existing files under --out against --checksum-manifest without downloading (stdlib-only)")
    args = parser.parse_args()

    out_root = Path(args.out)

    if args.verify_only:
        manifest_path = Path(args.checksum_manifest)
        ok, errs = verify_checksum_manifest(out_root, manifest_path)
        if not ok:
            print("SHA-256 DATASET VERIFICATION FAILED:", file=sys.stderr)
            for e in errs[:30]:
                print(f"  - {e}", file=sys.stderr)
            if len(errs) > 30:
                print(f"  ... ({len(errs) - 30} additional errors omitted)", file=sys.stderr)
            return 1
        print(f"SHA-256 dataset verification PASSED ({manifest_path}).")
        return 0

    import pyarrow.parquet as pq

    ranges = plan_split_ranges(args.cal, args.test, 240, fast=args.fast)
    cal_start, cal_count = ranges["cal"]
    test_start, test_count = ranges["test"]
    pool_start, pool_count = ranges["pool"]
    tight_count = 140 if args.fast else min(350, test_count)

    out_root.mkdir(parents=True, exist_ok=True)
    parquet_dir = out_root / "_parquet"
    print(f"[1/5] Ensuring pinned FairFace Parquet files @ revision {HF_REVISION[:12]}...")
    parquet_125, sha_p125 = ensure_pinned_parquet("1.25", parquet_dir)
    parquet_025, sha_p025 = ensure_pinned_parquet("0.25", parquet_dir)

    print(f"[2/5] Extracting exact FairFace 1.25 & 0.25 source JPEGs (cal={cal_start}..{cal_start+cal_count-1}, test={test_start}..{test_start+test_count-1}, pool={pool_start}..{pool_start+pool_count-1})...")
    table_125 = pq.read_table(parquet_125, columns=["image", "age", "gender", "race"])
    table_025 = pq.read_table(parquet_025, columns=["image", "age", "gender", "race"])

    dir_125 = out_root / "fairface_val_125"
    dir_025 = out_root / "fairface_val_025"

    cal_recs = extract_parquet_split(table_125, cal_start, cal_count, dir_125)
    test_recs = extract_parquet_split(table_125, test_start, test_count, dir_125)
    pool_recs = extract_parquet_split(table_125, pool_start, pool_count, dir_125)

    assert_disjoint_splits(
        [r["row_idx"] for r in cal_recs],
        [r["row_idx"] for r in test_recs],
        [r["row_idx"] for r in pool_recs],
    )

    cal_recs_025 = extract_parquet_split(table_025, cal_start, tight_count, dir_025)
    recs_025 = extract_parquet_split(table_025, test_start, tight_count, dir_025)
    verify_cross_config_row_identity(cal_recs, cal_recs_025)
    verify_cross_config_row_identity(test_recs, recs_025)

    source_files_map: dict[str, str] = {
        "_parquet/fairface_125_val.parquet": sha_p125,
        "_parquet/fairface_025_val.parquet": sha_p025,
    }
    for rec in cal_recs + test_recs + pool_recs:
        source_files_map[f"fairface_val_125/{rec['file']}"] = rec["sha256"]
    for rec in cal_recs_025 + recs_025:
        source_files_map[f"fairface_val_025/{rec['file']}"] = rec["sha256"]

    if args.write_source_manifest:
        write_path = Path(args.write_source_manifest)
        write_path.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            "dataset": HF_DATASET,
            "revision": HF_REVISION,
            "license": "CC-BY-4.0",
            "parquet_files": {
                k: {"path": v[0], "sha256": v[1]} for k, v in PARQUET_SPECS.items()
            },
            "files": dict(sorted(source_files_map.items())),
        }
        write_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
        print(f"Wrote committed source checksum manifest ({len(source_files_map)} entries): {write_path}")

    # Enforce committed source-image manifest BY DEFAULT (App2-C1).
    manifest_path = Path(args.write_source_manifest or args.checksum_manifest)
    ok, errs = verify_checksum_manifest(out_root, manifest_path, subset_rel_paths=list(source_files_map.keys()))
    if not ok:
        print("SHA-256 SOURCE DATASET VERIFICATION FAILED:", file=sys.stderr)
        for e in errs[:30]:
            print(f"  - {e}", file=sys.stderr)
        return 1
    manifest_sha = sha256_file(manifest_path)
    print(f"[3/5] Verified {len(source_files_map)} pinned source files against {manifest_path.name} (sha256={manifest_sha[:16]}).")

    attr_manifest = {
        "dataset": HF_DATASET,
        "revision": HF_REVISION,
        "license": "CC-BY-4.0",
        "split": "validation",
        "source_manifest_sha256": manifest_sha,
        "calibration_125": cal_recs,
        "calibration_025": cal_recs_025,
        "test_125": test_recs,
        "test_025": recs_025,
    }
    (out_root / "attributes_manifest.json").write_text(json.dumps(attr_manifest, indent=2), encoding="utf-8")

    # Partition pool strictly into disjoint subsets: detection | grouping_cal | grouping (32s+ scoring) | edge | pairs_cal.
    if args.fast:
        det_pool = pool_recs[0:60]
        grp_cal_ids = pool_recs[60:72]
        grp_test_ids = pool_recs[72:84]
        edge_person = pool_recs[84]
        pairs_ids = pool_recs[60:100]  # 40 disjoint identities (outside test & detection!)
    else:
        det_pool = pool_recs[0:120]
        grp_cal_ids = pool_recs[120:132]
        grp_test_ids = pool_recs[132:144]
        edge_person = pool_recs[144]
        pairs_ids = pool_recs[145:225]  # 80 disjoint identities (strictly disjoint from det, grp_cal, grp_test, cal, test!)

    # Assert grouping calibration identities and grouping scoring identities never overlap (App2-A3).
    if {r["row_idx"] for r in grp_cal_ids} & {r["row_idx"] for r in grp_test_ids}:
        raise ValueError("grouping_cal and grouping scoring clips share an identity!")

    portrait_boxes = None
    if args.portrait_boxes and Path(args.portrait_boxes).exists():
        raw_boxes = json.loads(Path(args.portrait_boxes).read_text(encoding="utf-8"))
        portrait_boxes = {int(k): tuple(v) for k, v in raw_boxes.items()}

    print("[4/5] Building deterministic multi-scale detection & labelled-pairs verification benchmarks...")
    det_meta = build_detection_benchmark(det_pool, dir_125, out_root / "detection", portrait_boxes=portrait_boxes)
    pairs_meta = build_labelled_pairs_benchmark(pairs_ids, dir_125, out_root / "pairs_cal")

    print("[5/5] Building disjoint grouping-calibration clips & 32s+ grouping-scoring MP4 clips...")
    grp_cal_meta = _render_grouping_scenarios(
        grp_cal_ids,
        dir_125,
        out_root / "grouping_cal",
        seed=20261208,
        long_clips=False,
        dataset_name="FairFace-1.25-MultiShot-Grouping-Cal",
        manifest_name="grouping_cal_manifest.json",
        include_edge_cases=False,
    )
    grp_meta = _render_grouping_scenarios(
        grp_test_ids,
        dir_125,
        out_root / "grouping",
        seed=20261207,
        long_clips=True,
        dataset_name="FairFace-1.25-MultiShot-Grouping-32s",
        manifest_name="grouping_manifest.json",
        include_edge_cases=True,
        edge_person=edge_person,
    )

    summary = {
        "dataset": HF_DATASET,
        "revision": HF_REVISION,
        "license": "CC-BY-4.0",
        "source_manifest_path": str(manifest_path.name),
        "source_manifest_sha256": manifest_sha,
        "parquet_sha256": {"1.25": sha_p125, "0.25": sha_p025},
        "calibration_range": [cal_start, cal_start + cal_count - 1],
        "test_range": [test_start, test_start + test_count - 1],
        "pool_range": [pool_start, pool_start + pool_count - 1],
        "calibration_count": len(cal_recs),
        "calibration_025_count": len(cal_recs_025),
        "test_125_count": len(test_recs),
        "test_025_count": len(recs_025),
        "detection_scenes": len(det_meta["scenes"]),
        "pairs_cal_identities": pairs_meta["identities"],
        "pairs_cal_impostor_pairs": pairs_meta["expected_impostor_pairs"],
        "grouping_cal_clips": len(grp_cal_meta["clips"]),
        "grouping_clips": len(grp_meta["clips"]),
        "grouping_min_duration_ms": min(c["duration_ms"] for c in grp_meta["clips"]),
        "video_edge_cases": len(grp_meta["video_edge_cases"]),
        "manifests_sha256": {
            "attributes_manifest.json": sha256_file(out_root / "attributes_manifest.json"),
            "detection/detection_manifest.json": sha256_file(out_root / "detection" / "detection_manifest.json"),
            "pairs_cal/pairs_cal_manifest.json": sha256_file(out_root / "pairs_cal" / "pairs_cal_manifest.json"),
            "grouping_cal/grouping_cal_manifest.json": sha256_file(out_root / "grouping_cal" / "grouping_cal_manifest.json"),
            "grouping/grouping_manifest.json": sha256_file(out_root / "grouping" / "grouping_manifest.json"),
        },
    }
    (out_root / "dataset_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print("Dataset ready:", json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
