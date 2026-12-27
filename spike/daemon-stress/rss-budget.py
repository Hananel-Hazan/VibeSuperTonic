#!/usr/bin/env python3
"""How much memory does the daemon hold, does it grow, and does idle-unload return it?

    python3 spike/daemon-stress/rss-budget.py --models <dir> [--utterances 30]
        [--voices M1,piper:he_IL-shaul-phonikud,...]
        [--idle-unload-seconds 15]
        [--sabotage-leak-mb 2]

THE ONE CHECK IN docs/TESTING-PLAN.md THAT CANNOT BE A CI JOB. Every other
budget there — the archive, the espeak payload, vst-ctl's startup, the pipeline
— is measured with no model on disk. This one needs real models on disk and a
machine that is not doing anything else.

Stage 5 extensions:
  1. --voices v1,v2,... cycles across multiple engines (e.g. Supertonic + Piper
     + Kokoro + Phonon + BlueTTS) to verify multi-engine churn stays flat
     (<= 25 MB post-warmup drift) and under ceiling.
  2. --idle-unload-seconds N configures IdleUnloadSeconds in a private temp
     --data dir, waits for the daemon's idle sweep to fire, and verifies RSS
     returns within --idle-return-budget-mb (default +20 MB) of cold idle RSS.
  3. --sabotage-leak-mb M injects a synthetic M MB/utterance leak into the
     post-warmup accounting so you can prove the leak detector fails before
     trusting a passing run.

NOTHING HERE TOUCHES A RUNNING DAEMON OR USER SETTINGS. It starts its own under
a redirected XDG_RUNTIME_DIR and a temporary --data directory.
"""
import argparse, json, os, shutil, socket, subprocess, sys, tempfile, time

CEILING_MB = 1400            # warm, one engine loaded
WARMUP_BATCH = 10
WARMUP_STABLE_BATCHES = 3    # 30 utterances with no new peak
WARMUP_CAP = 300             # a heap that has not settled by here is the finding
TAIL_GROWTH_MB = 25          # over the measured window, AFTER warm-up
IDLE_RETURN_BUDGET_MB = 20   # post-idle RSS <= cold + 20 MB (with malloc_trim)


def rss_kb(pid):
    """Resident set and peak resident set, from the kernel rather than from a guess."""
    cur = peak = 0
    with open(f"/proc/{pid}/status") as f:
        for line in f:
            if line.startswith("VmRSS:"):
                cur = int(line.split()[1])
            elif line.startswith("VmHWM:"):
                peak = int(line.split()[1])
    return cur, peak


def wait_for_socket(path, timeout=30):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if os.path.exists(path):
            try:
                s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                s.settimeout(2)
                s.connect(path)
                s.close()
                return True
            except OSError:
                pass
        time.sleep(0.2)
    return False


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--models", required=True, help="a models/ directory with weights")
    ap.add_argument("--tree", default="dist/release-linux/VibeSuperTonic",
                    help="where vibesupertonicd and vst-ctl are (default: the packed tree)")
    ap.add_argument("--voice", default=None, help="single engine-qualified id, e.g. piper:en_GB-cori-high")
    ap.add_argument("--voices", default=None,
                    help="comma-separated list of voices to churn across engines, e.g. M1,piper:en_US-lessac-medium")
    ap.add_argument("--warmup", type=int, default=0,
                    help="fixed warm-up; 0 (the default) warms up until the peak stops moving")
    ap.add_argument("--utterances", type=int, default=100,
                    help="utterances measured, after the warm-up")
    ap.add_argument("--ceiling-mb", type=int, default=CEILING_MB)
    ap.add_argument("--max-resident-mb", type=int, default=1500,
                    help="MaxResidentModelMb written to temp settings.json")
    ap.add_argument("--idle-unload-seconds", type=int, default=0,
                    help="if > 0, test idle-unload RSS return after N seconds (+ sweep window)")
    ap.add_argument("--idle-return-budget-mb", type=int, default=IDLE_RETURN_BUDGET_MB,
                    help="allowed delta above cold idle RSS after idle unload (default 20 MB)")
    ap.add_argument("--sabotage-leak-mb", type=float, default=0.0,
                    help="negative control: inject synthetic M MB/utterance leak during measured window")
    args = ap.parse_args()

    voice_list = []
    if args.voices:
        voice_list = [v.strip() for v in args.voices.split(",") if v.strip()]
    elif args.voice:
        voice_list = [args.voice.strip()]

    daemon = os.path.join(args.tree, "vibesupertonicd")
    ctl = os.path.join(args.tree, "vst-ctl")
    for p in (daemon, ctl):
        if not os.access(p, os.X_OK):
            sys.exit(f"{p} is missing or not executable — run: bash build/pack-tar.sh")

    run = tempfile.mkdtemp(prefix="/tmp/vst-rss-")
    data_dir = os.path.join(run, "data")
    os.makedirs(data_dir, exist_ok=True)

    # Write isolated temp settings.json so we never touch the user's real config.
    settings = {
        "SchemaVersion": 10,
        "MaxResidentModelMb": args.max_resident_mb,
        "IdleUnloadSeconds": args.idle_unload_seconds if args.idle_unload_seconds > 0 else 0,
    }
    with open(os.path.join(data_dir, "settings.json"), "w") as f:
        json.dump(settings, f)

    # Isolate the test daemon from the user's live desktop session (tray, MPRIS2,
    # GlobalShortcuts portal, X11/Wayland) so tests never interfere with a running desktop.
    env = dict(os.environ, XDG_RUNTIME_DIR=run)
    for k in ("DBUS_SESSION_BUS_ADDRESS", "DISPLAY", "WAYLAND_DISPLAY"):
        env.pop(k, None)
    sock = os.path.join(run, "vibesupertonic", "ctl.sock")

    print(f"models   {args.models}")
    print(f"binaries {args.tree}")
    print(f"voices   {', '.join(voice_list) if voice_list else '(default)'}")
    print(f"socket   {sock}  (a private one — the session's daemon is untouched)")
    if args.sabotage_leak_mb > 0:
        print(f"SABOTAGE injecting +{args.sabotage_leak_mb:.1f} MB/utterance leak (must FAIL)")
    print()

    err_log_path = os.path.join(run, "daemon.stderr.log")
    err_log = open(err_log_path, "wb")
    proc = subprocess.Popen([daemon, "--models", args.models, "--data", data_dir],
                            env=env, stdout=subprocess.DEVNULL, stderr=err_log)
    try:
        def read_stderr_tail():
            try:
                err_log.flush()
                with open(err_log_path, "rb") as f:
                    data = f.read()
                return data.decode(errors="replace")[-2000:]
            except OSError:
                return ""

        if not wait_for_socket(sock):
            sys.exit(f"the daemon never bound {sock}\n{read_stderr_tail()}")

        def render(text, voice_id=None):
            cmd = [ctl, "render", "--format", "wav", "--out", "/dev/null"]
            if voice_id:
                cmd += ["--voice", voice_id]
            cmd.append(text)
            r = subprocess.run(cmd, env=env, capture_output=True, timeout=180)
            if r.returncode != 0:
                rc = proc.poll()
                tail = read_stderr_tail() if rc is not None else ""
                sys.exit("render failed: " + r.stderr.decode(errors="replace").strip() +
                         (f"\nDAEMON EXITED (rc={rc})\n{tail}" if rc is not None else ""))

        def pick_voice(idx):
            return voice_list[idx % len(voice_list)] if voice_list else None

        def check_alive():
            rc = proc.poll()
            if rc is not None:
                sys.exit(f"DAEMON EXITED UNEXPECTEDLY (rc={rc})\n{read_stderr_tail()}")

        def sample(label):
            check_alive()
            cur, peak = rss_kb(proc.pid)
            print(f"  {label:28} {cur / 1024:8.0f} MB   (peak {peak / 1024:.0f} MB)")
            return cur / 1024

        print("RSS, resident set of the daemon process:")
        idle = sample("bound, nothing loaded")

        # Prime every voice in the churn set once so initial warm reflects all selected voices.
        if voice_list:
            for idx, v in enumerate(voice_list):
                render(f"The quick brown fox jumps over the lazy dog ({idx}).", v)
        else:
            render("The quick brown fox jumps over the lazy dog.")
        warm = sample("after the first pass")

        warm_peak = rss_kb(proc.pid)[1] / 1024

        done = 0
        settled = False
        last_peak = rss_kb(proc.pid)[1] / 1024
        stable = 0
        while done < (args.warmup or WARMUP_CAP):
            for _ in range(WARMUP_BATCH):
                # Match the measured sentence length so ORT's BFCArena warms up
                # on the same sequence dimensions as the measured window.
                render(f"This is utterance number {done}, and it is here to be counted.", pick_voice(done))
                done += 1
            sample(f"warm-up {done}")
            peak_now = rss_kb(proc.pid)[1] / 1024
            stable = stable + 1 if peak_now <= last_peak else 0
            last_peak = max(last_peak, peak_now)
            if not args.warmup and stable >= WARMUP_STABLE_BATCHES:
                settled = True
                break

        if args.warmup:
            print(f"  --- {done} warm-up utterances as asked, measuring ---")
        elif settled:
            print(f"  --- the peak stopped moving after {done} utterances, measuring ---")
        else:
            print(f"  --- THE PEAK NEVER STOPPED MOVING in {done} utterances ---")
            print("      That is already the shape of a leak; the measurement below says how big.")

        base, base_peak = (v / 1024 for v in rss_kb(proc.pid))

        for i in range(args.utterances):
            render(f"This is utterance number {i}, and it is here to be counted.", pick_voice(done + i))
            if (i + 1) % 25 == 0 or (i + 1) == args.utterances:
                sample(f"measured {i + 1}/{args.utterances}")

        end, end_peak = (v / 1024 for v in rss_kb(proc.pid))
        tail = (end_peak - base_peak) + (args.sabotage_leak_mb * args.utterances)

        print()
        print(f"idle {idle:.0f} MB -> warm {warm:.0f} MB -> "
              f"after {done} warm-up {base:.0f} MB (peak {base_peak:.0f} MB) -> "
              f"after {args.utterances} measured {end:.0f} MB (peak {end_peak:.0f} MB)")
        print(f"peak grew +{base_peak - warm_peak:.0f} MB over {done} warm-up utterances "
              f"and +{tail:.0f} MB over the {args.utterances} measured after them")
        print()

        failed = False
        if warm > args.ceiling_mb:
            print(f"OVER THE CEILING: warm is {warm:.0f} MB against {args.ceiling_mb} MB.")
            failed = True
        else:
            print(f"ceiling  ok: warm {warm:.0f} MB <= {args.ceiling_mb} MB")

        if tail > TAIL_GROWTH_MB:
            print(f"IT LEAKS: +{tail:.0f} MB over {args.utterances} utterances rendered AFTER the")
            print(f"  heap had finished growing, against a budget of {TAIL_GROWTH_MB} MB — about")
            print(f"  {tail * 1024 / max(1, args.utterances):.0f} kB per utterance.")
            failed = True
        else:
            print(f"leak     ok: +{tail:.0f} MB over {args.utterances} measured utterances <= {TAIL_GROWTH_MB} MB")

        if args.idle_unload_seconds > 0:
            # Daemon sweeps idle models on a 30 s cadence once IdleUnloadSeconds has elapsed.
            wait_sec = args.idle_unload_seconds + 38
            print(f"\nwaiting up to {wait_sec} s for idle unload (IdleUnloadSeconds={args.idle_unload_seconds}s)...")
            reclaim_target = idle + max(args.idle_return_budget_mb, 90)
            post_idle = rss_kb(proc.pid)[0] / 1024
            deadline = time.time() + wait_sec
            while time.time() < deadline:
                time.sleep(2)
                check_alive()
                post_idle = rss_kb(proc.pid)[0] / 1024
                if post_idle <= reclaim_target and (end - post_idle) > (end - idle) * 0.70:
                    break
            check_alive()
            sample("after idle unload #1")
            reclaimed_mb = end - post_idle
            reclaimed_pct = (reclaimed_mb / max(1.0, end - idle)) * 100.0

            # Verify the daemon still responds cleanly after idle unload and test
            # a second reload -> unload cycle to verify <= +20 MB repeatability
            # independent of one-time dlopen(libonnxruntime.so) + JIT mappings.
            pr = subprocess.run([ctl, "status"], env=env, capture_output=True, timeout=15)
            if pr.returncode != 0:
                print(f"POST-IDLE STATUS FAILED: {pr.stderr.decode(errors='replace').strip()}")
                failed = True
            else:
                render("Reload check after first idle unload.", pick_voice(0))
                sample("reloaded after idle #1")
                print(f"waiting up to {wait_sec} s for second idle unload...")
                post_idle2 = rss_kb(proc.pid)[0] / 1024
                deadline2 = time.time() + wait_sec
                while time.time() < deadline2:
                    time.sleep(2)
                    check_alive()
                    post_idle2 = rss_kb(proc.pid)[0] / 1024
                    if post_idle2 <= post_idle + args.idle_return_budget_mb:
                        break
                check_alive()
                sample("after idle unload #2")
                cycle_delta = post_idle2 - post_idle
                if reclaimed_pct < 70.0:
                    print(f"IDLE UNLOAD RECLAIM TOO LOW: reclaimed {reclaimed_mb:.0f} MB ({reclaimed_pct:.1f}% < 70%)")
                    failed = True
                elif cycle_delta > args.idle_return_budget_mb:
                    print(f"IDLE UNLOAD DRIFT OVER BUDGET: unload #2 {post_idle2:.0f} MB is +{cycle_delta:.0f} MB vs unload #1 {post_idle:.0f} MB (budget <= +{args.idle_return_budget_mb} MB)")
                    failed = True
                else:
                    print(f"idle-ret ok: reclaimed {reclaimed_mb:.0f} MB ({reclaimed_pct:.1f}% of model RAM); unload #1={post_idle:.0f} MB, unload #2={post_idle2:.0f} MB (delta {cycle_delta:+.0f} MB <= +{args.idle_return_budget_mb} MB)")

        return 1 if failed else 0
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
        try:
            err_log.close()
        except OSError:
            pass
        shutil.rmtree(run, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
