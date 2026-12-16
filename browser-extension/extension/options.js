const $ = (id) => document.getElementById(id);
const send = (m) => chrome.runtime.sendMessage(m);
const DEFAULT_SITES = ["*://*.youtube.com/*", "*://*.youtube-nocookie.com/*", "*://*.twitch.tv/*"];

async function render() {
  const st = await send({ type: "state" });
  $("workers").checked = st.settings.workers;
  $("port").value = st.settings.port;
  const ul = $("sites"); ul.textContent = "";
  if (!st.origins.length) {
    const li = document.createElement("li"); li.className = "muted";
    li.textContent = "None yet: the extension does nothing anywhere."; ul.append(li);
  }
  for (const o of st.origins) {
    const li = document.createElement("li"); li.textContent = o + " ";
    const b = document.createElement("button"); b.textContent = "Remove";
    b.onclick = async () => { await chrome.permissions.remove({ origins: [o] }); render(); };
    li.append(b); ul.append(li);
  }
}
$("yt").onclick = async () => { await chrome.permissions.request({ origins: DEFAULT_SITES }); render(); };
$("add").onclick = async () => {
  const h = $("host").value.trim().replace(/^https?:\/\//, "").replace(/\/.*$/, "");
  if (!/^[a-z0-9.-]+\.[a-z]{2,}$/i.test(h)) { alert("Enter a host name such as example.com"); return; }
  await chrome.permissions.request({ origins: [`*://*.${h.replace(/^www\./, "")}/*`] }); $("host").value = ""; render();
};
$("workers").onchange = () => chrome.storage.local.set({ workers: $("workers").checked });
$("port").onchange = () => { const p = parseInt($("port").value, 10); if (p >= 1024 && p <= 65535) chrome.storage.local.set({ port: p }); };
render();
