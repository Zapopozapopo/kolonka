using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Kolonka.Core.Pairing;

public static class HapCrypto
{
    public static byte[] Hkdf(byte[] ikm, string salt, string info, int length = 32) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, length, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));

    /// <summary>12-byte nonce: 4 zero bytes + 8 byte little-endian counter.</summary>
    public static byte[] CounterNonce(ulong counter)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(n.AsSpan(4), counter);
        return n;
    }

    /// <summary>12-byte nonce: 4 zero bytes + 8 ASCII bytes (e.g. "PV-Msg02").</summary>
    public static byte[] TextNonce(string s)
    {
        var n = new byte[12];
        Encoding.ASCII.GetBytes(s).CopyTo(n, 4);
        return n;
    }

    /// <summary>Returns ciphertext || 16-byte tag.</summary>
    public static byte[] Seal(byte[] key, byte[] nonce, byte[] plain, byte[]? aad = null)
    {
        var res = new byte[plain.Length + 16];
        using var c = new ChaCha20Poly1305(key);
        c.Encrypt(nonce, plain, res.AsSpan(0, plain.Length), res.AsSpan(plain.Length), aad);
        return res;
    }

    public static byte[] Open(byte[] key, byte[] nonce, byte[] sealedData, byte[]? aad = null)
    {
        if (sealedData.Length < 16) throw new CryptographicException("Sealed data too short");
        int n = sealedData.Length - 16;
        var plain = new byte[n];
        using var c = new ChaCha20Poly1305(key);
        c.Decrypt(nonce, sealedData.AsSpan(0, n), sealedData.AsSpan(n), plain, aad);
        return plain;
    }
}

/// <summary>
/// HAP encrypted framing over a stream. Each frame: 2-byte LE plaintext length (max 1024), ciphertext,
/// 16-byte tag; AAD is the 2 length bytes; nonce is a per-direction little-endian counter.
/// </summary>
public sealed class HapEncryptedStream : Stream
{
    public const int MaxFrame = 1024;
    readonly Stream _inner;
    readonly byte[] _writeKey, _readKey;
    ulong _wCtr, _rCtr;
    byte[] _rBuf = Array.Empty<byte>();
    int _rPos;

    public HapEncryptedStream(Stream inner, byte[] writeKey, byte[] readKey)
    {
        _inner = inner; _writeKey = writeKey; _readKey = readKey;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            int n = Math.Min(count, MaxFrame);
            var aad = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(aad, (ushort)n);
            var sealedData = HapCrypto.Seal(_writeKey, HapCrypto.CounterNonce(_wCtr++), buffer.AsSpan(offset, n).ToArray(), aad);
            var frame = new byte[2 + sealedData.Length];
            aad.CopyTo(frame, 0);
            sealedData.CopyTo(frame, 2);
            _inner.Write(frame, 0, frame.Length);
            offset += n; count -= n;
        }
        _inner.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        // A zero-length frame carries no data; it must not be mistaken for end-of-stream.
        while (_rPos >= _rBuf.Length)
        {
            var hdr = new byte[2];
            if (!ReadExact(hdr, 2)) return 0;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(hdr);
            var body = new byte[len + 16];
            if (!ReadExact(body, body.Length)) throw new EndOfStreamException("Truncated encrypted frame");
            _rBuf = HapCrypto.Open(_readKey, HapCrypto.CounterNonce(_rCtr++), body, hdr);
            _rPos = 0;
        }
        return TakeBuffered(buffer.AsSpan(offset, count));
    }

    int TakeBuffered(Span<byte> dest)
    {
        int take = Math.Min(dest.Length, _rBuf.Length - _rPos);
        _rBuf.AsSpan(_rPos, take).CopyTo(dest);
        _rPos += take;
        return take;
    }

    // Real async I/O: the Stream base class would run the blocking Read/Write on the thread pool and ignore the cancellation token,
    // which silently disabled the control-channel read timeouts (a vanished receiver then blocked until the OS gave up on the socket).
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        while (_rPos >= _rBuf.Length)
        {
            var hdr = new byte[2];
            if (!await ReadExactAsync(hdr, ct).ConfigureAwait(false)) return 0;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(hdr);
            var body = new byte[len + 16];
            if (!await ReadExactAsync(body, ct).ConfigureAwait(false)) throw new EndOfStreamException("Truncated encrypted frame");
            _rBuf = HapCrypto.Open(_readKey, HapCrypto.CounterNonce(_rCtr++), body, hdr);
            _rPos = 0;
        }
        return TakeBuffered(buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        var src = buffer;
        while (!src.IsEmpty)
        {
            int n = Math.Min(src.Length, MaxFrame);
            var aad = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(aad, (ushort)n);
            var sealedData = HapCrypto.Seal(_writeKey, HapCrypto.CounterNonce(_wCtr++), src.Span[..n].ToArray(), aad);
            var frame = new byte[2 + sealedData.Length];
            aad.CopyTo(frame, 0);
            sealedData.CopyTo(frame, 2);
            await _inner.WriteAsync(frame, ct).ConfigureAwait(false);
            src = src[n..];
        }
        await _inner.FlushAsync(ct).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

    async ValueTask<bool> ReadExactAsync(byte[] buf, CancellationToken ct)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int r = await _inner.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
            if (r == 0) { if (got == 0) return false; throw new EndOfStreamException(); }
            got += r;
        }
        return true;
    }

    bool ReadExact(byte[] buf, int n)
    {
        int got = 0;
        while (got < n)
        {
            int r = _inner.Read(buf, got, n - got);
            if (r == 0) { if (got == 0) return false; throw new EndOfStreamException(); }
            got += r;
        }
        return true;
    }

    public override void Flush() => _inner.Flush();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
}
