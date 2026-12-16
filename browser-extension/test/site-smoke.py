# Real-site smoke test (needs internet; fresh throwaway profile, no accounts, Chrome started with --mute-audio).
#   uv run --python 3.12 --with playwright python browser-extension/test/site-smoke.py <url> <host-pattern> [delayMs]
# e.g. ... "https://www.youtube.com/watch?v=jNQXAC9IVRw" "*://*.youtube.com/*" 800
# It copies the extension to a temp folder and adds the site to host_permissions there (a real install uses the optional permission prompt,
# which automation cannot click), then reports whether the hook attached, whether playback progressed, whether the site spawned workers.
import asyncio, sys, os, json, shutil, tempfile, threading, time
from http.server import BaseHTTPRequestHandler, HTTPServer
from playwright.async_api import async_playwright

URL, PATTERN = sys.argv[1], sys.argv[2]
DELAY = int(sys.argv[3]) if len(sys.argv) > 3 else 800
WORKERS = len(sys.argv) > 4 and sys.argv[4] == "workers"
HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.abspath(os.path.join(HERE, "..", "extension"))
PORT = 47398

class H(BaseHTTPRequestHandler):
    def do_GET(self):
        b = json.dumps({"streaming": True, "delayMs": DELAY}).encode()
        self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(b))); self.end_headers(); self.wfile.write(b)
    def log_message(self, *a): pass

PROBE = """
(() => {
  window.__probe = { workers: [], ms: 0 };
  const W = window.Worker; window.Worker = new Proxy(W, { construct(t, a, n) { try { window.__probe.workers.push(String(a[0]).slice(0, 120)); } catch (e) {} return Reflect.construct(t, a, n); } });
})();
"""

async def main():
    tmp = tempfile.mkdtemp(prefix="kolonka-ext-"); ext = os.path.join(tmp, "extension"); shutil.copytree(SRC, ext)
    m = json.load(open(os.path.join(ext, "manifest.json"))); m["host_permissions"].append(PATTERN)
    json.dump(m, open(os.path.join(ext, "manifest.json"), "w"))
    threading.Thread(target=HTTPServer(("127.0.0.1", PORT), H).serve_forever, daemon=True).start()
    async with async_playwright() as p:
        ctx = await p.chromium.launch_persistent_context(tempfile.mkdtemp(prefix="kolonka-prof-"), channel="chrome", headless=False,
            args=["--enable-unsafe-extension-debugging", "--no-first-run", "--mute-audio", "--autoplay-policy=no-user-gesture-required"], ignore_default_args=["--disable-extensions"])
        cdp = await ctx.browser.new_browser_cdp_session(); await cdp.send("Extensions.loadUnpacked", {"path": ext})
        sw = ctx.service_workers[0] if ctx.service_workers else await ctx.wait_for_event("serviceworker")
        await sw.evaluate("(p) => chrome.storage.local.set({enabled: true, port: p[0], workers: p[1]})", [PORT, WORKERS])
        for _ in range(50):
            if await sw.evaluate("chrome.scripting.getRegisteredContentScripts().then(x => x.length)") == (3 if WORKERS else 2): break
            await asyncio.sleep(0.1)
        page = ctx.pages[0] if ctx.pages else await ctx.new_page()
        await page.add_init_script(PROBE)
        await page.goto(URL, wait_until="domcontentloaded")
        await asyncio.sleep(3)
        for sel in ['button:has-text("Reject all")', 'button:has-text("Accept all")']:
            try: await page.click(sel, timeout=1500); break
            except Exception: pass
        await page.evaluate("document.querySelector('video') && document.querySelector('video').play().catch(()=>{})")
        await asyncio.sleep(12)
        res = await page.evaluate("""() => { const v = document.querySelector('video'); const q = v && v.getVideoPlaybackQuality();
            return { video: !!v, t: v && v.currentTime, paused: v && v.paused, src: v && String(v.currentSrc).slice(0, 12), srcObject: !!(v && v.srcObject),
                     dropped: q && q.droppedVideoFrames, bufferedAhead: v && v.buffered.length ? +(v.buffered.end(v.buffered.length-1) - v.currentTime).toFixed(2) : null, ranges: v && Array.from({length: v.buffered.length}, (_, i) => [+v.buffered.start(i).toFixed(2), +v.buffered.end(i).toFixed(2)]), total: q && q.totalVideoFrames, readyState: v && v.readyState, probe: window.__probe, hooked: !!window.__kolonkaHooked } }""")
        st = None
        try:
            page.on("console", lambda m: None)
            st = await page.evaluate("new Promise(r => { addEventListener('message', e => { if (e.data && e.data.__kolonka === 3) r(e.data.status); }); postMessage({__kolonka:2},'*'); setTimeout(() => r(null), 1500); })")
        except Exception as e: st = repr(e)
        print(json.dumps({"url": URL, "delay": DELAY, "page": res, "hook_status": st}, indent=1))
        t1 = await page.evaluate("document.querySelector('video') && document.querySelector('video').currentTime"); await asyncio.sleep(5)
        t2 = await page.evaluate("document.querySelector('video') && document.querySelector('video').currentTime")
        print("playback advanced in 5 s:", round((t2 or 0) - (t1 or 0), 2))
        await ctx.close()
asyncio.run(main())
