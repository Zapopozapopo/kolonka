// MSE inside a dedicated worker: creates the MediaSource, hands its handle to the page, appends the whole files.
async function load(url) {
  const buf = new Uint8Array(await (await fetch(new URL(url, self.BASE || self.location.href))).arrayBuffer());
  return buf;
}
const updateend = (sb) => new Promise(r => sb.addEventListener('updateend', r, { once: true }));
(async () => {
  const ms = new MediaSource();
  postMessage(ms.handle, [ms.handle]);
  await new Promise(r => ms.addEventListener('sourceopen', r, { once: true }));
  const sv = ms.addSourceBuffer('video/mp4; codecs="avc1.4d401f"'), sa = ms.addSourceBuffer('audio/mp4; codecs="mp4a.40.2"');
  await new Promise(r => setTimeout(r, 1500));   // a real player needs a moment (manifest, init) before the first append; lets the delay reach the worker
  const [vb, ab] = await Promise.all([load('video.mp4'), load('audio.mp4')]);
  const feed = async (sb, buf) => { for (let i = 0; i < buf.length; i += 400000) { sb.appendBuffer(buf.subarray(i, i + 400000)); await updateend(sb); } };
  await Promise.all([feed(sv, vb), feed(sa, ab)]);
  ms.endOfStream();
})();
