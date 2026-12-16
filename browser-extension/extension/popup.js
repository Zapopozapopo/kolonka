const $ = (id) => document.getElementById(id);
const send = (m) => chrome.runtime.sendMessage(m);

// "https://www.youtube.com/watch" -> "*://*.youtube.com/*"; other hosts -> exact host.
function patternFor(url) {
  const u = new URL(url);
  const h = u.hostname.replace(/^www\./, "");
  return u.hostname.startsWith("www.") ? `*://*.${h}/*` : `*://${u.hostname}/*`;
}

async function refresh() {
  const st = await send({ type: "state" });
  $("on").checked = st.settings.enabled;
  const k = st.kolonka;
  $("kolonka").textContent = !st.settings.enabled ? "Off: does nothing." :
    !k || !k.reachable ? "Kolonka is not streaming (or not running): no shift applied." :
    `Kolonka is streaming: audio is moved ${k.delayMs} ms earlier on allowed sites.`;

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  const url = tab && tab.url && /^https?:/.test(tab.url) ? tab.url : null;
  $("allow").hidden = $("revoke").hidden = true; $("hook").textContent = "";
  if (!url) { $("site").textContent = "This page cannot be used (not a web page)."; return; }
  const pat = patternFor(url);
  const granted = await chrome.permissions.contains({ origins: [pat] });
  $("site").textContent = granted ? `Allowed on ${new URL(url).hostname}.` : `Not allowed on ${new URL(url).hostname}: the extension does nothing here.`;
  if (!granted) {
    $("allow").hidden = false; $("allow").textContent = "Allow on this site";
    $("allow").onclick = async () => {
      if (await chrome.permissions.request({ origins: [pat] })) { await send({ type: "reconcile" }); await refresh(); $("hook").textContent = "Reload the tab so it takes effect."; }
    };
  } else {
    $("revoke").hidden = false;
    $("revoke").onclick = async () => { await chrome.permissions.remove({ origins: [pat] }); refresh(); };
  }
  if (granted && st.settings.enabled) {
    try {
      const s = await chrome.tabs.sendMessage(tab.id, { type: "status" }, { frameId: 0 });
      if (!s || !s.hooked) $("hook").textContent = "Reload the tab so the extension can attach.";
      else if (!s.audioBuffers && s.muxedBuffers) $("hook").textContent = "This site sends audio and video muxed in one stream, so the audio cannot be moved separately: no effect here.";
      else if (!s.audioBuffers) $("hook").textContent = "Attached. This page has not used Media Source audio (no effect on plain video files).";
      else {
        const stale = s.firstDelayMs !== null && Math.abs(s.firstDelayMs - s.delayMs) > 20;
        $("hook").textContent = `Attached: ${s.audioBuffers} audio stream(s), shifting by ${s.delayMs} ms.` + (stale ? " The delay changed since this page started: reload for exact sync." : "");
      }
    } catch (e) { $("hook").textContent = "Reload the tab so the extension can attach."; }
  }
}
$("on").onchange = async () => { await chrome.storage.local.set({ enabled: $("on").checked }); setTimeout(refresh, 300); };
$("opts").onclick = (e) => { e.preventDefault(); chrome.runtime.openOptionsPage(); };
refresh();
