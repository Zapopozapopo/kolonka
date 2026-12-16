# Kolonka A/V sync browser extension

Chrome/Edge (Manifest V3) extension that, while Kolonka streams, plays a page's audio earlier than its video by Kolonka's delay so picture and AirPlay sound line up. Off until switched on, acts only on sites you allow, reads no page content. Full description, measurements and limits: [`docs/AV-SYNC-EXTENSION.md`](../docs/AV-SYNC-EXTENSION.md).

- `extension/`: the extension. Load it with `chrome://extensions` -> Developer mode -> Load unpacked.
- `test/`: Playwright harness (`run-test.py`), real-site smoke (`site-smoke.py`), test page and media generator, icon generator.
- Kolonka side: `src/Kolonka.AppCore/Services/AvSyncServer.cs` (`GET http://127.0.0.1:47321/av-sync`).

MIT, like the rest of the repository; no third-party code.
