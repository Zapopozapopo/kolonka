// Kolonka A/V sync, MAIN world, document_start. Registered only for sites the user allowed, only while the toggle is on.
//
// Idea: Kolonka streams the PC's sound over AirPlay with a playout delay, so sound arrives `delay` after the picture.
// This moves the page's AUDIO SourceBuffers' timeline earlier by `delay` (timestampOffset / appendWindow), so the browser plays
// each sound `delay` before its picture and the AirPlay path brings it back in line. Video, decoding, DRM and page content are
// never read or changed. `kolonkaCore` is self-contained (it is also serialised into MSE-in-Worker wrappers, see below).
(() => {
  if (window.__kolonkaHooked) return;
  window.__kolonkaHooked = true;

  // ------------------------------------------------------------------------------------------------------------------
  function kolonkaCore() {
    const state = { delaySec: 0, firstDelaySec: null, buffers: 0, shifted: 0, skippedSequence: 0, muxed: 0, mimes: [], lastChange: 0 };
    const audioBuffers = new WeakSet();
    const audioList = [];                       // WeakRefs, for the pre-roll check
    const page = new WeakMap();                 // what the page believes: {off, ws, we}
    const st = (sb) => { let s = page.get(sb); if (!s) { s = { off: 0, ws: 0, we: Infinity }; page.set(sb, s); } return s; };

    const MS = self.MediaSource;
    const SB = self.SourceBuffer && self.SourceBuffer.prototype;
    if (!MS || !SB) return { state, setDelay() {}, audioRanges: () => [] };

    const origAdd = MS.prototype.addSourceBuffer;
    MS.prototype.addSourceBuffer = function (mime) {
      const sb = origAdd.apply(this, arguments);
      try {
        const m = String(mime);
        if (state.mimes.length < 6) state.mimes.push(m.slice(0, 80));     // codec strings only, for the popup/diagnostics
        // Classify by codec, not by container type (Twitch labels its audio buffer "video/mp4" with only mp4a).
        const hasA = /mp4a|opus|vorbis|ec-3|ac-3|flac|mp3|alac/i.test(m), hasV = /avc[1-4]|hev1|hvc1|vp0?[89]|vp9|av01|dvh[e1]|theora|mp4v/i.test(m);
        if (hasA && hasV) state.muxed++;                       // audio and video in ONE buffer: cannot be shifted separately
        if (/^audio\//i.test(m) || (hasA && !hasV)) {
          audioBuffers.add(sb); audioList.push(new WeakRef(sb)); state.buffers++;
        }
      } catch (e) { /* never break the page */ }
      return sb;
    };

    const d = (n) => Object.getOwnPropertyDescriptor(SB, n);
    const dOff = d("timestampOffset"), dWs = d("appendWindowStart"), dWe = d("appendWindowEnd");
    const hooked = (sb) => audioBuffers.has(sb) && sb.mode !== "sequence";   // sequence mode: the UA owns the offset, leave it alone

    // Real values for an audio buffer: page value moved earlier by the delay. Window start never below 0.
    const apply = (sb) => {
      if (!audioBuffers.has(sb) || sb.updating) return;
      if (sb.mode === "sequence") { state.skippedSequence++; return; }
      const s = st(sb), dl = state.delaySec;
      try {
        dOff.set.call(sb, s.off - dl);
        const we = s.we === Infinity ? Infinity : s.we - dl;
        const ws = Math.max(0, s.ws - dl);
        if (ws < we) { dWe.set.call(sb, we); dWs.set.call(sb, ws); }
      } catch (e) { /* wrong state/mode: leave as is */ }
    };
    const wrap = (desc, prop, key) => Object.defineProperty(SB, prop, {
      configurable: true, enumerable: true,
      get() { return hooked(this) ? st(this)[key] : desc.get.call(this); },
      set(v) {
        if (hooked(this)) { st(this)[key] = v; apply(this); } else desc.set.call(this, v);
      },
    });
    wrap(dOff, "timestampOffset", "off");
    wrap(dWs, "appendWindowStart", "ws");
    wrap(dWe, "appendWindowEnd", "we");

    // abort() resets the append window natively: forget the page's old window, or apply() would write it back.
    const origAbort = SB.abort;
    SB.abort = function () {
      const r = origAbort.apply(this, arguments);
      if (audioBuffers.has(this)) { const s = st(this); s.ws = 0; s.we = Infinity; apply(this); }
      return r;
    };

    const origAppend = SB.appendBuffer;
    SB.appendBuffer = function () {
      if (audioBuffers.has(this)) {
        // The page set its values while the real ones may have been written under a different delay: re-apply before every append.
        apply(this);
        if (state.delaySec > 0.0005 && this.mode !== "sequence") { state.shifted++; if (state.firstDelaySec === null) state.firstDelaySec = state.delaySec; }
        else if (state.firstDelaySec === null) state.firstDelaySec = 0;
      }
      return origAppend.apply(this, arguments);
    };

    return {
      state,
      setDelay(sec) {
        sec = Math.max(0, +sec || 0);
        if (Math.abs(sec - state.delaySec) < 0.005) return;      // ignore jitter
        state.delaySec = sec; state.lastChange = Date.now();
        for (const r of audioList) { const sb = r.deref(); if (sb) apply(sb); }   // applies to everything appended from now on
      },
      // Buffered audio ranges in the (shifted) timeline of the element, for the pre-roll after a seek.
      audioRanges() {
        const out = [];
        for (const r of audioList) {
          const sb = r.deref(); if (!sb) continue;
          try { for (let i = 0; i < sb.buffered.length; i++) out.push([sb.buffered.start(i), sb.buffered.end(i)]); } catch (e) { /* removed */ }
        }
        return out;
      },
    };
  }
  // ------------------------------------------------------------------------------------------------------------------

  const core = kolonkaCore();
  const CHANNEL = "kolonka-av-sync-" + Math.random().toString(36).slice(2);   // page -> its workers
  let bc = null, lastMs = 0;
  const workerStates = [];
  const workersOn = () => !!window.__kolonkaWorkers;   // set synchronously by workers-flag.js when the option is on
  const getBc = () => {
    if (!bc) { bc = new BroadcastChannel(CHANNEL); bc.onmessage = (m) => { if (m.data && m.data.workerStatus) workerStates.push(m.data.workerStatus); }; }
    return bc;
  };

  addEventListener("message", (e) => {
    if (e.source !== window || !e.data || e.data.__kolonka !== 1) return;
    lastMs = Math.max(0, +e.data.delayMs || 0);
    core.setDelay(lastMs / 1000);
    if (workersOn()) { try { getBc().postMessage(lastMs / 1000); } catch (err) { /* ignore */ } }
  });
  // Status for the popup (bridge forwards it). Cheap, only on request.
  const reply = () => {
    const w = workerStates.map((x) => ({ delayMs: Math.round(x.delaySec * 1000), audioBuffers: x.buffers, shiftedAppends: x.shifted, muxed: x.muxed, mimes: x.mimes }));
    window.postMessage({ __kolonka: 3, status: { hooked: true, delayMs: Math.round(core.state.delaySec * 1000), firstDelayMs: core.state.firstDelaySec === null ? null : Math.round(core.state.firstDelaySec * 1000), audioBuffers: core.state.buffers + w.reduce((n, x) => n + x.audioBuffers, 0), shiftedAppends: core.state.shifted, sequenceModeBuffers: core.state.skippedSequence, muxedBuffers: core.state.muxed + w.reduce((n, x) => n + x.muxed, 0), mimes: core.state.mimes.concat(...w.map((x) => x.mimes)), workers: workersOn(), workerStates: w, rewinds, note: lastRewindNote } }, "*");
  };
  addEventListener("message", (e) => {
    if (e.source !== window || !e.data || e.data.__kolonka !== 2) return;
    if (!workersOn()) return reply();
    workerStates.length = 0;
    try { getBc().postMessage("status"); } catch (err) { /* ignore */ }
    setTimeout(reply, 120);
  });

  // ---- Start/seek pre-roll -------------------------------------------------------------------------------------------
  // With the audio moved earlier, the sound of the first `delay` seconds after a seek to T would have to play BEFORE T and is lost.
  // If the page has already buffered video and audio before T, start `delay` earlier instead: the picture runs `delay` of silent
  // lead-in, then sound and picture are together from T on and nothing is clipped. (At the very start of a stream, T=0, nothing earlier
  // exists and the first `delay` of sound cannot be recovered; see docs/AV-SYNC-EXTENSION.md.)
  let rewinds = 0, lastRewindNote = '';
  const lastTime = new WeakMap(), selfSeek = new WeakSet(), lastRewind = new WeakMap();
  const inRange = (ranges, t) => ranges.filter(([a, b]) => t >= a - 0.02 && t <= b + 0.02);
  document.addEventListener("timeupdate", (e) => { if (e.target instanceof HTMLMediaElement) lastTime.set(e.target, e.target.currentTime); }, true);
  const seekFrom = new WeakMap();
  document.addEventListener("seeking", (e) => {                 // fires before the timeupdate for the new position
    if (e.target instanceof HTMLMediaElement && !seekFrom.has(e.target)) seekFrom.set(e.target, lastTime.get(e.target) ?? 0);
  }, true);
  document.addEventListener("seeked", (e) => {
    try {
      const v = e.target;
      if (!(v instanceof HTMLMediaElement)) return;
      const T = v.currentTime, prev = seekFrom.has(v) ? seekFrom.get(v) : (lastTime.get(v) ?? 0);
      seekFrom.delete(v); lastTime.set(v, T);
      if (selfSeek.has(v)) { selfSeek.delete(v); return; }
      const dl = core.state.delaySec;
      lastRewindNote = `seeked T=${T.toFixed(2)} prev=${prev.toFixed(2)} dl=${dl}`;
      if (dl < 0.05 || core.state.shifted === 0 || T <= 0.05) return;
      if (!(String(v.currentSrc).startsWith("blob:") || v.srcObject)) return;       // not MSE
      if (Math.abs(T - prev) < 1.0) return;                                           // a nudge over a gap, not a user seek
      if (Date.now() - (lastRewind.get(v) || 0) < 2000) return;
      const vb = []; for (let i = 0; i < v.buffered.length; i++) vb.push([v.buffered.start(i), v.buffered.end(i)]);
      const vr = inRange(vb, T)[0], ar = inRange(core.audioRanges(), T)[0];
      if (!vr) return;
      let target = Math.max(vr[0], T - dl);
      if (ar) target = Math.max(target, ar[0]);
      if (T - target < 0.02) return;
      selfSeek.add(v); lastRewind.set(v, Date.now()); rewinds++;
      v.currentTime = target;
    } catch (err) { lastRewindNote = 'error: ' + err; /* never break the page */ }
  }, true);

  // ---- MSE inside dedicated workers (Chrome 108+) ---------------------------------------------------------------------
  // Content scripts do not run in workers. Optional (on by default): wrap `new Worker(url)` so the same hook runs first inside the worker.
  // Only classic blob: workers are wrapped (what Twitch uses): their location is already a blob and the page's CSP already allows them.
  // The wrapper loads a private copy of the script, so a page that revokes its URL after `new Worker` keeps working, and the
  // script stays a script of its own (its "use strict" still counts).
  const OrigWorker = window.Worker;
  if (OrigWorker) {
    const blobs = new Map();                        // blob: URL -> Blob, only while the page keeps the URL alive
    const createUrl = URL.createObjectURL, revokeUrl = URL.revokeObjectURL;
    URL.createObjectURL = function (obj) {
      const u = createUrl.apply(this, arguments);
      if (obj instanceof Blob) blobs.set(u, obj);
      return u;
    };
    URL.revokeObjectURL = function (u) { blobs.delete(String(u)); return revokeUrl.apply(this, arguments); };
    const coreSrc = kolonkaCore.toString();
    window.Worker = new Proxy(OrigWorker, {
      construct(target, args, newTarget) {
        try {
          if (workersOn() && args.length) {
            const abs = new URL(String(args[0]), location.href);
            const isModule = args[1] && args[1].type === "module";
            const blob = blobs.get(String(args[0]));
            if (blob && !isModule) {
              const copy = createUrl.call(URL, blob);
              const boot = "(()=>{const __core=(" + coreSrc + ")();__core.setDelay(" + (lastMs / 1000) + ");" +
                "try{const __bc=new BroadcastChannel(" + JSON.stringify(CHANNEL) + ");__bc.onmessage=(m)=>{if(typeof m.data==='number')__core.setDelay(m.data);else if(m.data==='status')__bc.postMessage({workerStatus:__core.state});};}catch(e){}})();\n";
              const code = boot + "importScripts(" + JSON.stringify(copy) + ");URL.revokeObjectURL(" + JSON.stringify(copy) + ");";
              const url = createUrl.call(URL, new Blob([code], { type: "text/javascript" }));
              return Reflect.construct(target, [url, ...args.slice(1)], newTarget);
            }
          }
        } catch (err) { /* fall through to the original */ }
        return Reflect.construct(target, args, newTarget);
      },
    });
  }
})();
