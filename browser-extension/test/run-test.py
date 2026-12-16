# Drives Playwright's Chromium (branded Chrome/Edge ignore --load-extension) with the real extension against testpage/index.html.
#   uv run --python 3.12 --with playwright python browser-extension/test/run-test.py [scenario ...]
# One-time: python -m playwright install chromium ; powershell -File testpage/make-media.ps1 (needs ffmpeg).
# The page is silent (audio goes to an analyser, not the speakers). A stub stands in for Kolonka's /av-sync endpoint (port 47399, not the real 47321).
import asyncio, sys, os, subprocess, tempfile, statistics, json, time, threading, math, shutil
from http.server import BaseHTTPRequestHandler, HTTPServer
from playwright.async_api import async_playwright

HERE = os.path.dirname(os.path.abspath(__file__))
EXT_SRC = os.path.abspath(os.path.join(HERE, "..", "extension"))
CHANNEL = os.environ.get("KOLONKA_TEST_CHANNEL", "chrome")   # real Chrome; msedge also works
STUB_PORT, PAGE_PORT = 47399, 8765
stub = {"streaming": True, "delayMs": 0, "hits": 0}

class H(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/av-sync": self.send_response(404); self.end_headers(); return
        stub["hits"] += 1
        b = json.dumps({"streaming": stub["streaming"], "delayMs": stub["delayMs"] if stub["streaming"] else 0}).encode()
        self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(b))); self.end_headers(); self.wfile.write(b)
    def log_message(self, *a): pass

def wrap(x):  # to (-0.5, 0.5]
    return x - math.floor(x + 0.5)

async def launch(p, storage, grant_local=True):
    prof = tempfile.mkdtemp(prefix="kolonka-prof-")
    # Branded Chrome ignores --load-extension; Extensions.loadUnpacked over CDP works (needs --enable-unsafe-extension-debugging). Throwaway profile.
    args = ["--autoplay-policy=no-user-gesture-required", "--enable-unsafe-extension-debugging", "--no-first-run"]
    ctx = await p.chromium.launch_persistent_context(prof, channel=CHANNEL, headless=False, args=args, ignore_default_args=["--disable-extensions"])
    cdp = await ctx.browser.new_browser_cdp_session()
    await cdp.send("Extensions.loadUnpacked", {"path": EXT_SRC})
    sw = ctx.service_workers[0] if ctx.service_workers else await ctx.wait_for_event("serviceworker")
    if storage is not None:
        s = dict(storage); s.setdefault("port", STUB_PORT); s["devAllowLocal"] = grant_local
        await sw.evaluate("(s) => chrome.storage.local.set(s)", s)
        for _ in range(50):   # wait until reconcile registered (or removed) the content scripts
            n = await sw.evaluate("chrome.scripting.getRegisteredContentScripts().then(x => x.length)")
            if n == ((3 if storage.get("workers", True) else 2) if storage.get("enabled") and grant_local else 0): break
            await asyncio.sleep(0.1)
    return ctx, sw

async def play(ctx, query="", until=None, actions=None, max_s=60):
    page = ctx.pages[0] if ctx.pages else await ctx.new_page()
    await page.goto(f"http://127.0.0.1:{PAGE_PORT}/testpage/index.html{query}")
    t0 = time.time()
    while time.time() - t0 < max_s:
        if actions:
            for at, fn in list(actions):
                if time.time() - t0 >= at: actions.remove((at, fn)); fn()
        if await page.evaluate("window.__r.done"): break
        await asyncio.sleep(0.2)
    hooked = await page.evaluate("!!window.__kolonkaHooked")
    r = await page.evaluate("(()=>{const q=document.getElementById('v').getVideoPlaybackQuality();return Object.assign(window.__r,{quality:{dropped:q.droppedVideoFrames,total:q.totalVideoFrames}})})()")
    return r, hooked

def steady_leads(r, delay_ms):
    skip = int(math.ceil(delay_ms / 1000.0 - 1e-9))
    fts = [f["t"] for f in r["flashes"]]
    return [fts[i + skip] - b["t"] for i, b in enumerate(r["beeps"][:-1]) if i + skip < len(fts)]

def summarize(name, r, hooked, delay_ms, extra=None):
    leads = steady_leads(r, delay_ms)
    d = dict(case=name, hooked=hooked, n=len(leads), lead_ms=round(statistics.median(leads), 1) if leads else None,
             stdev=round(statistics.pstdev(leads), 1) if len(leads) > 1 else None, beeps=len(r["beeps"]), flashes=len(r["flashes"]),
             first_beep_media=round(r["beeps"][0]["media"], 2) if r["beeps"] else None, waiting=r["waiting"],
             dropped=(r["quality"] or {}).get("dropped"), total=(r["quality"] or {}).get("total"), err=r["err"])
    if extra: d.update(extra)
    return d

async def scen_baseline(p):
    stub.update(streaming=True, delayMs=0)
    ctx, sw = await launch(p, None)  # extension loaded but never configured -> disabled
    # a truly extension-free run: same browser, no extension content scripts exist because nothing is registered
    r, hooked = await play(ctx); await ctx.close()
    return summarize("baseline (extension installed, default OFF, Kolonka says 0)", r, hooked, 0)

async def scen_default_off(p):
    stub.update(streaming=True, delayMs=800, hits=0)
    ctx, sw = await launch(p, None); h0 = stub["hits"]
    r, hooked = await play(ctx); await ctx.close()
    return summarize("default OFF while Kolonka streams 800 ms", r, hooked, 0, dict(kolonka_requests=stub["hits"] - h0))

async def scen_not_streaming(p):
    stub.update(streaming=False, delayMs=800)
    ctx, sw = await launch(p, {"enabled": True})
    r, hooked = await play(ctx); await ctx.close()
    return summarize("ON but Kolonka not streaming", r, hooked, 0)

async def scen_no_site_permission(p):
    stub.update(streaming=True, delayMs=800)
    ctx, sw = await launch(p, {"enabled": True}, grant_local=False)   # no site granted -> no script registered
    r, hooked = await play(ctx); await ctx.close()
    return summarize("ON, streaming 800, site NOT granted", r, hooked, 0)

async def scen_steady(p, d):
    stub.update(streaming=True, delayMs=d)
    ctx, sw = await launch(p, {"enabled": True})
    r, hooked = await play(ctx); await ctx.close()
    return summarize(f"ON, streaming {d} ms", r, hooked, d)

async def scen_change(p):
    stub.update(streaming=True, delayMs=0)
    ctx, sw = await launch(p, {"enabled": True})
    acts = [(7, lambda: stub.update(delayMs=600)), (17, lambda: stub.update(delayMs=0))]
    r, hooked = await play(ctx, actions=acts)
    status = [x["s"] for x in r["hookStatus"] if x["s"]][-1:]
    await ctx.close()
    t0 = r["beeps"][0]["t"] if r["beeps"] else 0
    series = [(round((b["t"] - t0) / 1000, 1), round(wrap(-(b["media"] + 0.05)) * 1000 / 50) * 50) for b in r["beeps"]]
    return dict(case="mid-stream 0 -> 600 ms at ~7 s, 600 -> 0 at ~17 s", hooked=hooked, shift_per_beep_ms=series, err=r["err"], waiting=r["waiting"], hook_status=status)

async def scen_seek(p, d, flush):
    stub.update(streaming=True, delayMs=d)
    ctx, sw = await launch(p, {"enabled": True})
    r, hooked = await play(ctx, f"?seekAt=6&seekTo=15.5{'&flush=1' if flush else ''}")
    status = [x["s"] for x in r["hookStatus"] if x["s"]][-1:]
    await ctx.close()
    seek_wall = None
    heard = [(round(b["t"] / 1000, 1), round(b["media"] + d / 1000)) for b in r["beeps"]]
    after = [n for (_, n) in heard if n > 15]
    return dict(case=f"seek to 15.5 s at ~6 s, delay {d} ms, {'refill from segment' if flush else 'buffers kept'}", hooked=hooked,
                first_content_second_heard_after_seek=after[:1], expected_if_nothing_lost=16, seeks=r["seeks"], hook_status=status, waiting=r["waiting"], err=r["err"],
                heard_content_seconds=[n for (_, n) in heard])

async def scen_worker(p, d, workers_on):
    stub.update(streaming=True, delayMs=d)
    ctx, sw = await launch(p, {"enabled": True, "workers": workers_on})
    r, hooked = await play(ctx, "?worker=1")
    await ctx.close()
    return summarize(f"MSE in worker, delay {d} ms, worker hook {'ON' if workers_on else 'off'}", r, hooked, d)

SCEN = {
    "baseline": lambda p: scen_baseline(p), "defaultoff": lambda p: scen_default_off(p), "notstreaming": lambda p: scen_not_streaming(p),
    "nosite": lambda p: scen_no_site_permission(p), "d500": lambda p: scen_steady(p, 500), "d2000": lambda p: scen_steady(p, 2000),
    "change": lambda p: scen_change(p), "seek": lambda p: scen_seek(p, 800, False), "seekflush": lambda p: scen_seek(p, 800, True),
    "worker": lambda p: scen_worker(p, 800, True), "workeroff": lambda p: scen_worker(p, 800, False),
}

async def main():
    srv = subprocess.Popen([sys.executable, "-m", "http.server", str(PAGE_PORT), "--bind", "127.0.0.1", "--directory", os.path.join(HERE)],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    stubsrv = HTTPServer(("127.0.0.1", STUB_PORT), H); threading.Thread(target=stubsrv.serve_forever, daemon=True).start()
    time.sleep(1)
    names = sys.argv[1:] or list(SCEN)
    try:
        async with async_playwright() as p:
            for n in names:
                try: print(json.dumps(await SCEN[n](p)), flush=True)
                except Exception as e: print(json.dumps({"case": n, "error": repr(e)}), flush=True)
    finally:
        srv.terminate(); stubsrv.shutdown()
asyncio.run(main())
