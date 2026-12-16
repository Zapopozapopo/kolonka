// Isolated world. Only job: pass the current delay from the extension to the page hook (inject.js, MAIN world) with window.postMessage,
// and relay the hook's status to the popup. It reads nothing from the page.
(() => {
  if (window.__kolonkaBridge) return;
  window.__kolonkaBridge = true;
  let status = null;
  addEventListener("message", (e) => {
    if (e.source === window && e.data && e.data.__kolonka === 3) status = e.data.status;
  });
  const post = (ms) => window.postMessage({ __kolonka: 1, delayMs: ms }, "*");
  async function tick() {
    let ms = 0;
    try {
      const r = await chrome.runtime.sendMessage({ type: "get" });
      if (r) ms = r.delayMs || 0;
    } catch (e) { /* extension reloaded or removed: stop shifting */ }
    post(ms);
  }
  tick();
  setInterval(tick, 1000);
  chrome.runtime.onMessage.addListener((msg, _s, send) => {
    if (msg && msg.type === "status") {
      status = null;
      window.postMessage({ __kolonka: 2 }, "*");
      setTimeout(() => send(status || { hooked: false }), 60);
      return true;
    }
  });
})();
