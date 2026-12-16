// Service worker. Does nothing unless the toolbar toggle is ON; when ON it asks the Kolonka tray app (127.0.0.1, loopback)
// how much sound lateness to compensate, and only for sites the user granted.
//   GET http://127.0.0.1:<port>/av-sync -> {"streaming":true,"delayMs":843}
const DEFAULTS = { enabled: false, workers: true, port: 47321, devAllowLocal: false };
const SCRIPT_IDS = ["kolonka-main", "kolonka-bridge", "kolonka-workers"];
let cache = { at: 0, value: null };

const getSettings = async () => ({ ...DEFAULTS, ...(await chrome.storage.local.get(Object.keys(DEFAULTS))) });

async function queryKolonka(port) {
  if (Date.now() - cache.at < 500 && cache.value && cache.port === port) return cache.value;
  let value = { reachable: false, streaming: false, delayMs: 0 };
  try {
    const r = await fetch(`http://127.0.0.1:${port}/av-sync`, { cache: "no-store", signal: AbortSignal.timeout(1500) });
    if (r.ok) {
      const j = await r.json();
      const streaming = j.streaming === true;
      value = { reachable: true, streaming, delayMs: streaming ? Math.max(0, Math.min(10000, +j.delayMs || 0)) : 0 };
    }
  } catch (e) { /* Kolonka not running or not streaming: the endpoint is closed */ }
  cache = { at: Date.now(), value, port };
  return value;
}

// Origins the user granted (never the loopback permission itself, unless the dev switch is on for the test harness).
async function grantedPatterns(s) {
  const all = await chrome.permissions.getAll();
  return (all.origins || []).filter((o) => s.devAllowLocal || !/^https?:\/\/(127\.0\.0\.1|localhost|\[::1\])\//.test(o));
}

async function reconcile() {
  const s = await getSettings();
  const matches = s.enabled ? await grantedPatterns(s) : [];
  const existing = new Set((await chrome.scripting.getRegisteredContentScripts({ ids: SCRIPT_IDS })).map((x) => x.id));
  if (!matches.length) {
    if (existing.size) await chrome.scripting.unregisterContentScripts({ ids: [...existing] });
  } else {
    const common = { matches, runAt: "document_start", allFrames: true, persistAcrossSessions: true };
    const defs = [
      { id: "kolonka-main", js: ["inject.js"], world: "MAIN", ...common },
      { id: "kolonka-bridge", js: ["bridge.js"], ...common },
    ];
    if (s.workers) defs.push({ id: "kolonka-workers", js: ["workers-flag.js"], world: "MAIN", ...common });
    else if (existing.has("kolonka-workers")) await chrome.scripting.unregisterContentScripts({ ids: ["kolonka-workers"] });
    for (const d of defs) {
      if (existing.has(d.id)) await chrome.scripting.updateContentScripts([d]);
      else await chrome.scripting.registerContentScripts([d]);
    }
  }
  await updateBadge(s);
}

async function updateBadge(s) {
  s = s || (await getSettings());
  let text = "", color = "#888";
  if (s.enabled) {
    const k = await queryKolonka(s.port);
    text = k.streaming ? "ON" : "·"; color = k.streaming ? "#2e7d32" : "#888";
  }
  await chrome.action.setBadgeText({ text });
  await chrome.action.setBadgeBackgroundColor({ color });
}

// A tab opened before its site was removed still runs the bridge: answer it with "no delay".
async function stillGranted(sender) {
  try {
    const u = new URL(sender.origin || sender.url);
    return await chrome.permissions.contains({ origins: [`${u.protocol}//${u.hostname}/*`] });
  } catch (e) { return false; }
}

chrome.runtime.onMessage.addListener((msg, sender, send) => {
  if (!msg) return;
  if (msg.type === "get") {
    getSettings().then(async (s) => {
      if (!s.enabled || !(await stillGranted(sender))) return send({ delayMs: 0 });
      const k = await queryKolonka(s.port);
      send({ delayMs: k.delayMs });
      updateBadge(s);
    });
    return true;
  }
  if (msg.type === "state") {                      // popup/options
    getSettings().then(async (s) => send({ settings: s, kolonka: s.enabled ? await queryKolonka(s.port) : null, origins: await grantedPatterns(s) }));
    return true;
  }
  if (msg.type === "reconcile") { reconcile().then(() => send(true), () => send(false)); return true; }
});

chrome.storage.onChanged.addListener((_c, area) => { if (area === "local") reconcile(); });
chrome.permissions.onAdded.addListener(reconcile);
chrome.permissions.onRemoved.addListener(reconcile);
chrome.runtime.onInstalled.addListener(reconcile);
chrome.runtime.onStartup.addListener(reconcile);
