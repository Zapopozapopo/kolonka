# Writes ../extension/icons/{16,32,48,128}.png (green square, white play triangle and sound arc). Stdlib only.
import zlib, struct, os

def png(n):
    rows = []
    for y in range(n):
        row = bytearray([0])
        for x in range(n):
            u, v = (x + .5) / n, (y + .5) / n
            inside = min(u, 1 - u, v, 1 - v) > 0.04
            tri = 0.22 < u < 0.60 and abs(v - 0.5) < 0.26 * (1 - (u - 0.22) / 0.38)
            r = ((u - 0.60) ** 2 + (v - 0.5) ** 2) ** .5
            wave = u > 0.62 and (abs(r - 0.14) < 0.03 or abs(r - 0.26) < 0.03)
            if not inside: row += bytes([0, 0, 0, 0])
            elif tri or wave: row += bytes([255, 255, 255, 255])
            else: row += bytes([46, 125, 50, 255])
        rows.append(bytes(row))
    raw = b"".join(rows)
    def chunk(t, d):
        c = struct.pack(">I", len(d)) + t + d
        return c + struct.pack(">I", zlib.crc32(t + d))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", n, n, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")

d = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "extension", "icons")
os.makedirs(d, exist_ok=True)
for n in (16, 32, 48, 128):
    open(os.path.join(d, f"{n}.png"), "wb").write(png(n))
