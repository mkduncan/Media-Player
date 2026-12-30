"""Which way of joining ranges keeps sound and picture together at each seam? (1.20.0, item 2; temporary)"""
import json, os, re, subprocess, sys
import numpy as np
W, H, FPS, SECS, SR = 640, 360, 25, 60, 48000
D = "probe-out"; os.makedirs(D, exist_ok=True)
def run(args, **kw):
    r = subprocess.run(args, capture_output=True, **kw)
    if r.returncode: print("FAILED", " ".join(map(str, args))[:400], r.stderr.decode(errors="replace")[-800:])
    return r
def picture(i):
    f = np.full((H, W), 60, np.uint8)
    f[:, :] = (np.add.outer(np.arange(H), np.arange(W)) // 4 + i * 3) % 120 + 40
    for b in range(12):
        v = 235 if (i >> b) & 1 else 16
        f[20:80, 20 + b * 48:20 + b * 48 + 40] = v
    return f
def make():
    rng = np.random.default_rng(1)
    for n in (1, 2):
        a = rng.normal(0, 1, SR * SECS)
        a = np.convolve(a, np.ones(6) / 6, "same"); a = (a / np.abs(a).max() * 20000).astype("<i2")
        a.tofile(f"{D}/a{n}.pcm")
    with open(f"{D}/s.srt", "w") as f:
        for k in range(SECS // 2):
            t = lambda x: f"00:{int(x) // 60:02}:{int(x) % 60:02},{int(round(x % 1 * 1000)):03}"
            f.write(f"{k + 1}\n{t(k * 2 + .25)} --> {t(k * 2 + 1.75)}\nLine {k}\n\n")
    raw = b"".join(picture(i).tobytes() for i in range(FPS * SECS))
    base = ["ffmpeg", "-y", "-v", "error", "-f", "rawvideo", "-pix_fmt", "gray", "-s", f"{W}x{H}", "-r", str(FPS), "-i", "-"]
    for n in (1, 2): base += ["-f", "s16le", "-ar", str(SR), "-ac", "1", "-i", f"{D}/a{n}.pcm"]
    base += ["-i", f"{D}/s.srt", "-pix_fmt", "yuv420p", "-g", "50", "-bf", "3"]
    run(base + ["-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "libx264", "-preset", "fast", "-c:a", "aac", "-c:s", "mov_text", f"{D}/h264.mp4"], input=raw)
    run(base + ["-map", "0", "-map", "1", "-map", "3", "-c:v", "libx265", "-x265-params", "log-level=error:keyint=50", "-tag:v", "hvc1", "-preset", "fast", "-c:a", "aac", "-c:s", "mov_text", f"{D}/hevc.mp4"], input=raw)
    run(base + ["-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "libx264", "-preset", "fast", "-c:a", "libopus", "-c:s", "srt", f"{D}/h264.mkv"], input=raw)
def key_before(src, t):
    r = run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,dts_time,flags", "-of", "json", src])
    ks = [(float(p["pts_time"]), float(p.get("dts_time", p["pts_time"]))) for p in json.loads(r.stdout)["packets"] if "K" in p["flags"]]
    return max(k for k in ks if k[0] <= t + .0005)
def part(src, a, b, exact, out):
    pre = ["ffmpeg", "-y", "-v", "error", "-nostdin"]
    post = ["-map_metadata", "0", "-avoid_negative_ts", "make_zero", out]
    if exact:
        return run(pre + ["-ss", f"{a:.6f}", "-i", src, "-t", f"{b - a:.6f}", "-map", "0", "-map", "-0:d?", "-c", "copy", "-copypriorss:a", "0", "-copypriorss:s", "0",
                          "-fps_mode", "passthrough", "-c:v", "libx264", "-crf", "18", "-preset", "fast", "-pix_fmt", "yuv420p"] + post)
    k = key_before(src, a); cut = max(0, min(k) - .002); lead = max(0, cut - 2)
    args = pre + (["-ss", f"{lead:.6f}"] if lead else []) + ["-i", src] + (["-ss", f"{cut - lead:.6f}"] if cut else []) + ["-t", f"{b - cut:.6f}"]
    return run(args + ["-map", "0", "-map", "-0:d?", "-c", "copy"] + post)
def decode_video(f):
    r = run(["ffmpeg", "-v", "info", "-nostdin", "-i", f, "-map", "0:v:0", "-fps_mode", "passthrough", "-vf", "format=gray,showinfo=checksum=0", "-f", "rawvideo", "-"])
    t = [float(x) for x in re.findall(rb"showinfo.*? pts_time:\s*(-?[\d.]+)", r.stderr)]
    n = len(r.stdout) // (W * H); fr = np.frombuffer(r.stdout[:n * W * H], np.uint8).reshape(n, H, W)
    ids = [sum((1 << b) for b in range(12) if x[35:65, 28 + b * 48:52 + b * 48].mean() > 125) for x in fr]
    return list(zip(ids, t)), re.findall(r"(?:non[- ]monoton|error|invalid|corrupt)[^\n]*", r.stderr.decode(errors="replace"), re.I)[:4]
def decode_audio(f, n):
    r = run(["ffmpeg", "-v", "info", "-nostdin", "-i", f, "-map", f"0:a:{n}", "-af", "aformat=s16:48000:mono,ashowinfo", "-f", "s16le", "-"])
    m = re.findall(rb"pts_time:\s*(-?[\d.]+).*?nb_samples:(\d+)", r.stderr)
    x = np.frombuffer(r.stdout, "<i2").astype(float); at = 0; out = []
    for t, k in m: out.append((float(t), x[at:at + int(k)])); at += int(k)
    return out
def audio_shift(frames, ref, lo, hi, guess):
    """Median and spread of (time in the output - time in the source) for sounds between lo and hi of the output."""
    res = []
    fs = [i for i, (t, s) in enumerate(frames) if lo <= t < hi and i + 3 < len(frames)]
    for i in fs[::max(1, len(fs) // 8)]:
        s = np.concatenate([frames[i + k][1] for k in range(4)]); t = frames[i][0]
        c = int((t - guess - .5) * SR); c0 = max(0, c); seg = ref[c0:c0 + SR + len(s)]
        if len(seg) <= len(s): continue
        cc = np.correlate(seg, s, "valid"); j = int(cc.argmax())
        q = cc[j] / (np.linalg.norm(seg[j:j + len(s)]) * np.linalg.norm(s) + 1e-9)
        if q > .5: res.append(t - (c0 + j) / SR)
    return res
def subs(f):
    r = run(["ffprobe", "-v", "error", "-select_streams", "s:0", "-show_entries", "packet=pts_time,duration_time,size", "-of", "json", f])
    x = run(["ffmpeg", "-v", "error", "-nostdin", "-i", f, "-map", "0:s:0", "-f", "srt", "-"]).stdout.decode()
    return [(m[1], m[2], m[3]) for m in re.finditer(r"([\d:,]+) --> ([\d:,]+)\s+(Line \d+)", x)]
def judge(name, f, src, ranges, exact):
    if not os.path.exists(f) or os.path.getsize(f) == 0: print(f"{name}: no file"); return
    v, bad = decode_video(f); ref = [np.fromfile(f"{D}/a{n}.pcm", "<i2").astype(float) for n in (1, 2)]
    want = []
    for a, b in ranges:
        s = a if exact else key_before(src, a)[0]
        want.append([i for i in range(int(np.ceil(round(s * FPS, 4))), int(np.ceil(round(b * FPS, 4))))])
    ids = [i for i, _ in v]; flat = [i for w in want for i in w]
    print(f"\n{name}: {len(ids)} pictures, wanted {len(flat)}, equal {ids == flat}; decoder says {bad}")
    if ids != flat:
        extra = [i for i in ids if i not in set(flat)]; lost = [i for i in flat if i not in set(ids)]
        dup = sorted({i for i in ids if ids.count(i) > 1})
        print(f"   not wanted {extra[:12]} ({len(extra)}), missing {lost[:12]} ({len(lost)}), twice {dup[:12]} ({len(dup)})")
    times = [t for _, t in v]; steps = np.diff(times)
    print(f"   picture times: {times[0]:.3f} to {times[-1]:.3f}; steps {steps.min() * 1000:.1f} to {steps.max() * 1000:.1f} ms; not rising {int((steps <= 0).sum())}")
    tracks = 1 if "hevc" in src else 2
    for n in range(tracks):
        au = decode_audio(f, n)
        for k, w in enumerate(want):
            got = [(i, t) for i, t in v if i in set(w)]
            got = [g for g in got if g[0] in set(w)]
            if not got: print(f"   part {k + 1}: no pictures"); continue
            vs = [t - i / FPS for i, t in got]; lo, hi = got[0][1], got[-1][1]
            r1 = audio_shift(au, ref[n], lo + .05, lo + 1.2, np.median(vs)); r2 = audio_shift(au, ref[n], hi - 1.2, hi - .1, np.median(vs))
            fmt = lambda r: "none" if not r else f"{(np.median(r) - np.median(vs)) * 1000:+.1f} ({(min(r) - np.median(vs)) * 1000:+.1f}..{(max(r) - np.median(vs)) * 1000:+.1f})"
            print(f"   sound {n + 1}, part {k + 1}: begins {fmt(r1)} ms, ends {fmt(r2)} ms after the picture")
    print("   subtitles", subs(f)[:14])
def concat_file(path, rows):
    with open(path, "w") as f:
        f.write("ffconcat version 1.0\n")
        for r in rows: f.write(r)
make()
print(run(["ffmpeg", "-version"]).stdout.decode().splitlines()[0])
R = [(3.4, 9.7), (41.0, 47.77), (20.12, 27.3)]
J = ["ffmpeg", "-y", "-v", "error", "-nostdin"]
for src in ("h264.mp4", "hevc.mp4", "h264.mkv"):
    s, ext = f"{D}/{src}", src[-4:]; full = os.path.abspath(s).replace("\\", "/")
    for exact in (False, True):
        tag = f"{src} {'exact' if exact else 'copy'}"
        ps = []
        for mid in ((ext, ".mkv") if ext == ".mp4" else (ext,)):
            rows = []
            for k, (a, b) in enumerate(R):
                p = f"{D}/{src[:4]}{ext[1:]}-{int(exact)}-{k}{mid}"; 
                extra = part(s, a, b, exact, p) if mid == ext or ext == ".mkv" else run(["ffmpeg", "-y", "-v", "error", "-nostdin", "-i", f"{D}/{src[:4]}{ext[1:]}-{int(exact)}-{k}{ext}", "-map", "0", "-map", "-0:d?", "-c", "copy", "-c:s", "srt", p])
                rows.append(f"file '{os.path.abspath(p)}'\n".replace("\\", "/"))
            concat_file(f"{D}/l.txt", rows); o = f"{D}/{src[:4]}{ext[1:]}-{int(exact)}-parts{mid[1:]}{ext}"
            r = run(J + ["-f", "concat", "-safe", "0", "-i", f"{D}/l.txt", "-map", "0", "-c", "copy"] + (["-c:s", "mov_text"] if mid != ext else []) + [o])
            judge(f"{tag}: finished parts ({mid}), concat demuxer", o, s, R, exact)
        if not exact:
            concat_file(f"{D}/l.txt", [f"file '{full}'\ninpoint {max(0, key_before(s, a)[0]):.6f}\noutpoint {b:.6f}\n" for a, b in R])
            o = f"{D}/{src[:4]}{ext[1:]}-inout{ext}"
            run(J + ["-f", "concat", "-safe", "0", "-i", f"{D}/l.txt", "-map", "0", "-map", "-0:d?", "-c", "copy", o]); judge(f"{tag}: one run, inpoint and outpoint", o, s, R, exact)
        else:
            t = 1 if "hevc" in src else 2; fc = ""
            for k, (a, b) in enumerate(R):
                fc += f"[0:v:0]trim={a}:{b},setpts=PTS-STARTPTS[v{k}];" + "".join(f"[0:a:{n}]atrim={a}:{b},asetpts=PTS-STARTPTS[a{k}{n}];" for n in range(t))
            fc += "".join(f"[v{k}]" + "".join(f"[a{k}{n}]" for n in range(t)) for k in range(3)) + f"concat=n=3:v=1:a={t}[v]" + "".join(f"[a{n}]" for n in range(t))
            o = f"{D}/{src[:4]}{ext[1:]}-filter{ext}"
            run(J + ["-i", s, "-filter_complex", fc, "-map", "[v]"] + sum((["-map", f"[a{n}]"] for n in range(t)), []) + ["-c:v", "libx264", "-crf", "18", "-preset", "fast", o]); judge(f"{tag}: one run, trim and concat filters (sound encoded, no subtitles)", o, s, R, exact)
