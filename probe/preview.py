"""How long do previews of MKV and WebM with ten seconds between key frames take, and what makes them faster? (1.20.0, item 4; temporary)"""
import os, random, re, subprocess, time
D = "probe-out"; os.makedirs(D, exist_ok=True)
def run(a, **k): return subprocess.run(a, capture_output=True, **k)
SRC = "testsrc2=s=1920x1080:r={fps}:d=120,noise=alls=12:allf=t,format=yuv420p"
def make(name, fps, enc):
    r = run(["ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", SRC.format(fps=fps), "-g", str(fps * 10), "-keyint_min", str(fps * 10)] + enc + [f"{D}/{name}"])
    print(name, os.path.getsize(f"{D}/{name}") // 1024, "KiB", r.stderr.decode()[-300:], flush=True)
t = time.time()
make("h264.mkv", 25, ["-c:v", "libx264", "-preset", "medium", "-crf", "23", "-sc_threshold", "0"])
make("h264p60.mkv", 60, ["-c:v", "libx264", "-preset", "fast", "-crf", "24", "-sc_threshold", "0"])
make("vp9.webm", 25, ["-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "7", "-row-mt", "1", "-b:v", "4M"])
run(["ffmpeg", "-y", "-v", "error", "-i", f"{D}/h264.mkv", "-c", "copy", f"{D}/h264.mp4"])
print("made in", round(time.time() - t), "s; processors", os.cpu_count(), flush=True)
VF = "scale=w=240:h=134:flags=fast_bilinear,setsar=1"
def cmd(f, at, dec, vf=VF, extra=()):
    return ["ffmpeg", "-hide_banner", "-loglevel", "error", "-nostdin", *dec, "-ss", f"{at:.3f}", *extra, "-i", f"{D}/{f}", "-map", "0:V:0", "-an", "-sn", "-dn", "-frames:v", "1", "-vf", vf, "-f", "image2pipe", "-vcodec", "bmp", "pipe:1"]
WAYS = {
    "today": ["-threads", "2", "-flags2", "fast"],
    "4 threads": ["-threads", "4", "-flags2", "fast"],
    "2 threads, no loop filter": ["-threads", "2", "-flags2", "fast", "-skip_loop_filter", "all"],
    "4 threads, no loop filter": ["-threads", "4", "-flags2", "fast", "-skip_loop_filter", "all"],
    "2 threads, only reference pictures": ["-threads", "2", "-flags2", "fast", "-skip_frame", "noref"],
    "4 threads, only reference pictures, no loop filter": ["-threads", "4", "-flags2", "fast", "-skip_frame", "noref", "-skip_loop_filter", "all"],
    "only key frames, nearest before": ["-threads", "1", "-skip_frame", "nokey", "-noaccurate_seek"],
    "dxva2/d3d11va": ["-hwaccel", "auto", "-threads", "2"],
}
rnd = random.Random(3); places = [round(rnd.uniform(0.3, 119.0), 1) for _ in range(40)]
for f in ("h264.mkv", "h264p60.mkv", "vp9.webm", "h264.mp4"):
    print(f"\n{f}")
    for name, dec in WAYS.items():
        ms = []; empty = 0
        for p in places:
            t = time.perf_counter(); r = run(cmd(f, p, dec), creationflags=getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)); ms.append((time.perf_counter() - t) * 1000)
            empty += len(r.stdout) < 54
        # The time of the picture that is shown
        off = []
        for p in places[:12]:
            r = run(["ffmpeg", "-hide_banner", "-loglevel", "info", "-nostdin", "-copyts", *dec, "-ss", f"{p:.3f}", "-i", f"{D}/{f}", "-map", "0:V:0", "-frames:v", "1", "-vf", "showinfo=checksum=0", "-f", "null", "-"])
            m = re.search(rb"pts_time:\s*(-?[\d.]+)", r.stderr); off.append(float(m[1]) - p if m else None)
        ms.sort(); ok = [o for o in off if o is not None]
        print(f"  {name:52} median {ms[20]:6.0f} ms, 95% {ms[37]:6.0f}, slowest {ms[-1]:6.0f}; without a picture {empty}; picture {min(ok):+.2f} to {max(ok):+.2f} s" if ok else f"  {name}: no times, median {ms[20]:.0f}", flush=True)
t = []
for _ in range(20):
    a = time.perf_counter(); run(["ffmpeg", "-version"]); t.append((time.perf_counter() - a) * 1000)
t.sort(); print(f"\nffmpeg -version: median {t[10]:.0f} ms, slowest {t[-1]:.0f}")
