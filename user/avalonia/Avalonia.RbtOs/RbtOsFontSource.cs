using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Avalonia.RbtOs;

/// <summary>
/// Metadata describing a single font face exposed by rbt-os <c>Fonts/1</c>.
/// Matches the wire format <c>handle|family|weight|italic</c> emitted by <c>lib/graphics/fonts.fs</c>.
/// </summary>
public readonly record struct RbtOsFontFaceInfo(int Handle, string Family, int Weight, bool Italic);

/// <summary>
/// Metadata describing a read-only <c>Blob/1</c> capability.
/// Matches the wire format <c>size|digestHex|contentType|ro</c> emitted by <c>services/storage/blob.fs</c>.
/// </summary>
public readonly record struct RbtOsBlobStat(long Size, string DigestHex, string ContentType, bool ReadOnly);

/// <summary>
/// Read-only, non-RAM-pinned <c>Blob/1</c> client handle.
/// Reads fetch only the requested <c>[offset, offset + length)</c> range.
/// </summary>
public interface IRbtOsBlob : IDisposable
{
    long Size { get; }
    RbtOsBlobStat Stat();
    string Digest();
    byte[] Read(long offset, int length);
    IRbtOsBlob Slice(long offset, long length);
}

/// <summary>
/// Client abstraction over rbt-os <c>Fonts/1</c> returning <c>Blob/1</c> handles
/// for system TTF faces instead of embedding font files in user assemblies.
/// </summary>
public interface IRbtOsFontProvider
{
    bool IsAvailable { get; }
    string? LastError { get; }
    IReadOnlyList<RbtOsFontFaceInfo> ListFaces();
    RbtOsFontFaceInfo? DefaultFace();
    RbtOsFontFaceInfo? MatchFace(string spec);
    IRbtOsBlob? OpenFace(int handle);
}

public static class RbtOsBlobReader
{
    /// <summary>
    /// Default chunk size matching <c>Blob.SafeRpcChunkBytes</c> (32768 bytes)
    /// over the unified <c>OsChan</c> (<c>CHN1</c>) CapRpc transport.
    /// </summary>
    public const int DefaultChunkBytes = 32768;

    /// <summary>
    /// Maximum font face size accepted when materializing a Skia stream (8 MiB).
    /// </summary>
    public const int DefaultMaxBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Reads an entire <see cref="IRbtOsBlob"/> in bounded chunks via <see cref="IRbtOsBlob.Read"/>.
    /// </summary>
    public static byte[] ReadAllChunked(
        IRbtOsBlob blob,
        int chunkSize = DefaultChunkBytes,
        int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be positive.");
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Max bytes must be non-negative.");

        var total = blob.Size;
        if (total < 0 || total > maxBytes)
            throw new InvalidOperationException($"Blob size {total} exceeds allowed limit {maxBytes}.");
        if (total == 0)
            return Array.Empty<byte>();

        var result = new byte[(int)total];
        var offset = 0L;
        while (offset < total)
        {
            var want = (int)Math.Min(chunkSize, total - offset);
            var chunk = blob.Read(offset, want);
            if (chunk.Length == 0)
                throw new InvalidOperationException($"Unexpected EOF reading Blob/1 at offset {offset} (expected {total} bytes).");
            if (chunk.Length > want)
                throw new InvalidOperationException($"Blob/1 returned {chunk.Length} bytes for a {want}-byte request.");

            Buffer.BlockCopy(chunk, 0, result, (int)offset, chunk.Length);
            offset += chunk.Length;
        }

        return result;
    }

    public static RbtOsFontFaceInfo? ParseFontLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var parts = line.Trim().Split('|');
        if (parts.Length < 4)
            return null;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var handle) || handle <= 0)
            return null;

        var family = parts[1];
        if (string.IsNullOrWhiteSpace(family))
            return null;

        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var weight) || weight <= 0)
            weight = 400;

        var italic = parts[3] == "1" || parts[3].Equals("true", StringComparison.OrdinalIgnoreCase);
        return new RbtOsFontFaceInfo(handle, family, weight, italic);
    }

    public static IReadOnlyList<RbtOsFontFaceInfo> ParseFontList(string listing)
    {
        if (string.IsNullOrWhiteSpace(listing))
            return Array.Empty<RbtOsFontFaceInfo>();

        var list = new List<RbtOsFontFaceInfo>();
        foreach (var raw in listing.Split('\n'))
        {
            var face = ParseFontLine(raw);
            if (face.HasValue)
                list.Add(face.Value);
        }
        return list;
    }

    public static RbtOsBlobStat ParseBlobStat(string wire)
    {
        if (string.IsNullOrWhiteSpace(wire))
            throw new FormatException("Empty Blob/1 stat response.");

        var parts = wire.Trim().Split('|');
        if (parts.Length < 4)
            throw new FormatException($"Malformed Blob/1 stat response: '{wire}'.");

        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) || size < 0)
            throw new FormatException($"Invalid Blob/1 size in stat response: '{wire}'.");

        var contentType = string.IsNullOrEmpty(parts[2]) ? "application/octet-stream" : parts[2];
        var readOnly = parts[3] == "1" || parts[3].Equals("true", StringComparison.OrdinalIgnoreCase);
        return new RbtOsBlobStat(size, parts[1], contentType, readOnly);
    }
}

/// <summary>
/// In-memory <see cref="IRbtOsBlob"/> adapter used for tests and custom host providers.
/// </summary>
public sealed class InMemoryRbtOsBlob : IRbtOsBlob
{
    private readonly byte[] _data;
    private readonly long _baseOffset;
    private readonly long _length;
    private readonly string _contentType;
    private readonly Action<long, int>? _onRead;
    private readonly Action? _onDispose;
    private bool _disposed;

    public InMemoryRbtOsBlob(
        byte[] data,
        string contentType = "font/ttf",
        Action<long, int>? onRead = null,
        Action? onDispose = null)
        : this(data ?? throw new ArgumentNullException(nameof(data)), 0, data.LongLength, contentType, onRead, onDispose)
    {
    }

    private InMemoryRbtOsBlob(
        byte[] data,
        long baseOffset,
        long length,
        string contentType,
        Action<long, int>? onRead,
        Action? onDispose)
    {
        _data = data;
        _baseOffset = baseOffset;
        _length = length;
        _contentType = contentType;
        _onRead = onRead;
        _onDispose = onDispose;
    }

    public long Size => _disposed ? throw new ObjectDisposedException(nameof(InMemoryRbtOsBlob)) : _length;

    public RbtOsBlobStat Stat()
    {
        EnsureLive();
        return new RbtOsBlobStat(_length, string.Empty, _contentType, ReadOnly: true);
    }

    public string Digest()
    {
        EnsureLive();
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(_data, (int)_baseOffset, (int)_length);
        return "sha256:" + Convert.ToHexStringLower(hash);
    }

    public byte[] Read(long offset, int length)
    {
        EnsureLive();
        if (offset < 0 || length < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset and length must be non-negative.");
        if (offset > _length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Offset {offset} exceeds blob size {_length}.");
        if (length == 0 || offset == _length)
            return Array.Empty<byte>();

        var take = (int)Math.Min(length, _length - offset);
        _onRead?.Invoke(offset, take);
        var outBuf = new byte[take];
        Buffer.BlockCopy(_data, (int)(_baseOffset + offset), outBuf, 0, take);
        return outBuf;
    }

    public IRbtOsBlob Slice(long offset, long length)
    {
        EnsureLive();
        if (offset < 0 || length < 0 || offset > _length || length > _length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "Slice range is out of bounds.");
        return new InMemoryRbtOsBlob(_data, _baseOffset + offset, length, _contentType, _onRead, onDispose: null);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _onDispose?.Invoke();
        }
    }

    private void EnsureLive()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(InMemoryRbtOsBlob));
    }
}

/// <summary>
/// Native ring-3 <see cref="IRbtOsFontProvider"/> talking directly to rbt-os
/// <c>Fonts/1</c> and <c>Blob/1</c> over <c>rbt_caprpc_call</c> in <c>rbt_avalonia_shim</c>.
/// Fails gracefully (<see cref="IsAvailable"/> = <see langword="false"/>) on dev hosts
/// where <c>rbt_avalonia_shim</c> or the <c>Fonts/1</c> capability is not present.
/// </summary>
public sealed class NativeRbtOsFontProvider : IRbtOsFontProvider
{
    private const string ShimLib = "rbt_avalonia_shim";
    private const int MaxBodyBytes = 65536;
    private const int MaxDescribeMembers = 32;

    // CapRpc kinds matching os/cap_rpc.fs and rbt_avalonia_shim.c.
    private const uint KindEmpty = 0;
    private const uint KindWord = 1;
    private const uint KindText = 2;
    private const uint KindBytes = 3;
    private const uint KindObject = 4;
    private const uint KindDescription = 5;
    private const uint KindError = 6;

    // Standard method IDs matching lib/graphics/fonts.fs and services/storage/blob.fs.
    private const int EnvResolveMethod = 3;
    private const int FontsDefaultMethod = 2;
    private const int FontsMatchMethod = 3;
    private const int FontsListMethod = 4;
    private const int FontsOpenMethod = 6;

    private const int BlobSizeMethod = 2;
    private const int BlobStatMethod = 3;
    private const int BlobDigestMethod = 4;
    private const int BlobReadMethod = 5;
    private const int BlobSliceMethod = 6;

    [DllImport(ShimLib, EntryPoint = "rbt_caprpc_call", ExactSpelling = true)]
    private static extern unsafe int NativeCapRpcCall(
        uint handle,
        int methodId,
        uint argKind,
        long argWord,
        byte* argBuf,
        uint argLen,
        out uint outResKind,
        out long outResWord,
        byte* outBuf,
        uint outCap,
        out uint outLen);

    [DllImport(ShimLib, EntryPoint = "rbt_caprpc_read_resp", ExactSpelling = true)]
    private static extern unsafe int NativeCapRpcReadResp(
        uint offset,
        byte* outBuf,
        uint outCap);

    private readonly uint _fontsHandle;
    private readonly int _defaultMethodId;
    private readonly int _matchMethodId;
    private readonly int _listMethodId;
    private readonly int _openMethodId;
    private readonly bool _available;
    private readonly string? _lastError;

    public NativeRbtOsFontProvider()
    {
        try
        {
            var envName = DescribeInterface(0U);
            if (!string.Equals(envName, "Environment/1", StringComparison.Ordinal))
            {
                _lastError = $"Unexpected root CapRpc interface '{envName}' (expected 'Environment/1').";
                return;
            }

            var resolved = Invoke(0U, EnvResolveMethod, KindText, 0L, Encoding.UTF8.GetBytes("fonts"));
            if (resolved.Kind != KindObject || resolved.Word <= 0)
            {
                _lastError = $"Environment/1 failed to resolve 'fonts' capability (kind={resolved.Kind}, word={resolved.Word}).";
                return;
            }

            var fontsHandle = (uint)resolved.Word;
            var iface = DescribeInterface(fontsHandle);
            if (!string.Equals(iface, "Fonts/1", StringComparison.Ordinal))
            {
                _lastError = $"Resolved 'fonts' capability has unexpected interface '{iface}' (expected 'Fonts/1').";
                return;
            }

            var methods = DiscoverMethods(fontsHandle);
            _fontsHandle = fontsHandle;
            _defaultMethodId = methods.TryGetValue("default", out var dm) ? dm : FontsDefaultMethod;
            _matchMethodId = methods.TryGetValue("match", out var mm) ? mm : FontsMatchMethod;
            _listMethodId = methods.TryGetValue("list", out var lm) ? lm : FontsListMethod;
            if (!methods.TryGetValue("open", out var om))
            {
                _lastError = "Fonts/1 service does not expose Blob/1 'open' method.";
                return;
            }

            _openMethodId = om;
            _available = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            _lastError = $"Fonts/1 capability unavailable: {ex.Message}";
        }
    }

    public bool IsAvailable => _available;
    public string? LastError => _lastError;

    public IReadOnlyList<RbtOsFontFaceInfo> ListFaces()
    {
        if (!_available)
            return Array.Empty<RbtOsFontFaceInfo>();

        var reply = Invoke(_fontsHandle, _listMethodId, KindEmpty, 0L, Array.Empty<byte>());
        if (reply.Kind != KindText)
            return Array.Empty<RbtOsFontFaceInfo>();

        return RbtOsBlobReader.ParseFontList(Encoding.UTF8.GetString(reply.Data));
    }

    public RbtOsFontFaceInfo? DefaultFace()
    {
        if (!_available)
            return null;

        var reply = Invoke(_fontsHandle, _defaultMethodId, KindEmpty, 0L, Array.Empty<byte>());
        if (reply.Kind != KindWord || reply.Word <= 0)
            return null;

        var target = (int)reply.Word;
        foreach (var face in ListFaces())
        {
            if (face.Handle == target)
                return face;
        }
        return null;
    }

    public RbtOsFontFaceInfo? MatchFace(string spec)
    {
        if (!_available || string.IsNullOrWhiteSpace(spec))
            return null;

        var reply = Invoke(_fontsHandle, _matchMethodId, KindText, 0L, Encoding.UTF8.GetBytes(spec));
        if (reply.Kind != KindText)
            return null;

        return RbtOsBlobReader.ParseFontLine(Encoding.UTF8.GetString(reply.Data));
    }

    public IRbtOsBlob? OpenFace(int handle)
    {
        if (!_available || handle <= 0)
            return null;

        var reply = Invoke(_fontsHandle, _openMethodId, KindWord, handle, Array.Empty<byte>());
        if (reply.Kind != KindObject || reply.Word <= 0)
            return null;

        var blobHandle = (uint)reply.Word;
        var iface = DescribeInterface(blobHandle);
        if (!string.Equals(iface, "Blob/1", StringComparison.Ordinal))
        {
            DropHandle(blobHandle);
            return null;
        }

        return new NativeRbtOsBlob(blobHandle);
    }

    private static string DescribeInterface(uint handle)
    {
        var reply = Invoke(handle, 0, KindWord, -1L, Array.Empty<byte>());
        if (reply.Kind == KindText)
            return Encoding.UTF8.GetString(reply.Data);
        throw new InvalidOperationException($"CapRpc describe(-1) failed for handle {handle} (kind={reply.Kind}, word={reply.Word}).");
    }

    private static Dictionary<string, int> DiscoverMethods(uint handle)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < MaxDescribeMembers; i++)
        {
            var reply = Invoke(handle, 0, KindWord, i, Array.Empty<byte>());
            if (reply.Kind != KindDescription)
                break;
            var name = Encoding.UTF8.GetString(reply.Data);
            var id = (int)(reply.Word & 0xFFFFL);
            if (!string.IsNullOrEmpty(name))
                map[name] = id;
        }
        return map;
    }

    private static void DropHandle(uint handle)
    {
        try
        {
            _ = Invoke(handle, 1, KindEmpty, 0L, Array.Empty<byte>());
        }
        catch
        {
            // Best-effort remote drop during disposal/error recovery.
        }
    }

    private readonly record struct RpcReply(uint Kind, long Word, byte[] Data);

    private static unsafe RpcReply Invoke(uint handle, int methodId, uint argKind, long argWord, byte[] argBytes)
    {
        if (argBytes.Length > MaxBodyBytes)
            throw new InvalidOperationException($"CapRpc argument exceeds {MaxBodyBytes} bytes.");

        var outBuf = new byte[MaxBodyBytes];
        uint resKind;
        long resWord;
        uint outLen;
        int rc;

        fixed (byte* pArg = argBytes)
        fixed (byte* pOut = outBuf)
        {
            rc = NativeCapRpcCall(
                handle,
                methodId,
                argKind,
                argWord,
                argBytes.Length == 0 ? null : pArg,
                (uint)argBytes.Length,
                out resKind,
                out resWord,
                pOut,
                (uint)outBuf.Length,
                out outLen);
        }

        if (rc != 0)
            throw new InvalidOperationException($"rbt_caprpc_call failed (rc={rc}, handle={handle}, method={methodId}).");

        if (outLen == 0)
            return new RpcReply(resKind, resWord, Array.Empty<byte>());

        var totalLen = (int)outLen;
        var data = new byte[totalLen];
        var copied = Math.Min(totalLen, outBuf.Length);
        Buffer.BlockCopy(outBuf, 0, data, 0, copied);
        if (copied < totalLen)
        {
            fixed (byte* pData = data)
            {
                while (copied < totalLen)
                {
                    var n = NativeCapRpcReadResp((uint)copied, pData + copied, (uint)(totalLen - copied));
                    if (n <= 0)
                        throw new InvalidOperationException($"rbt_caprpc_read_resp failed (rc={n}, offset={copied}, total={totalLen}).");
                    copied += n;
                }
            }
        }
        return new RpcReply(resKind, resWord, data);
    }

    private sealed class NativeRbtOsBlob : IRbtOsBlob
    {
        private readonly uint _handle;
        private readonly int _sizeMethodId;
        private readonly int _statMethodId;
        private readonly int _digestMethodId;
        private readonly int _readMethodId;
        private readonly int _sliceMethodId;
        private long? _cachedSize;
        private bool _disposed;

        public NativeRbtOsBlob(uint handle)
        {
            _handle = handle;
            var methods = DiscoverMethods(handle);
            _sizeMethodId = methods.TryGetValue("size", out var sm) ? sm : BlobSizeMethod;
            _statMethodId = methods.TryGetValue("stat", out var tm) ? tm : BlobStatMethod;
            _digestMethodId = methods.TryGetValue("digest", out var dm) ? dm : BlobDigestMethod;
            _readMethodId = methods.TryGetValue("read", out var rm) ? rm : BlobReadMethod;
            _sliceMethodId = methods.TryGetValue("slice", out var lm) ? lm : BlobSliceMethod;
        }

        public long Size
        {
            get
            {
                EnsureLive();
                if (_cachedSize.HasValue)
                    return _cachedSize.Value;

                var reply = Invoke(_handle, _sizeMethodId, KindEmpty, 0L, Array.Empty<byte>());
                if (reply.Kind != KindWord || reply.Word < 0)
                    throw new InvalidOperationException($"Blob/1 size failed (kind={reply.Kind}, word={reply.Word}).");

                _cachedSize = reply.Word;
                return reply.Word;
            }
        }

        public RbtOsBlobStat Stat()
        {
            EnsureLive();
            var reply = Invoke(_handle, _statMethodId, KindEmpty, 0L, Array.Empty<byte>());
            if (reply.Kind != KindText)
                throw new InvalidOperationException($"Blob/1 stat failed (kind={reply.Kind}, word={reply.Word}).");

            var st = RbtOsBlobReader.ParseBlobStat(Encoding.UTF8.GetString(reply.Data));
            _cachedSize = st.Size;
            return st;
        }

        public string Digest()
        {
            EnsureLive();
            var reply = Invoke(_handle, _digestMethodId, KindEmpty, 0L, Array.Empty<byte>());
            if (reply.Kind != KindText)
                throw new InvalidOperationException($"Blob/1 digest failed (kind={reply.Kind}, word={reply.Word}).");

            return Encoding.UTF8.GetString(reply.Data);
        }

        public byte[] Read(long offset, int length)
        {
            EnsureLive();
            if (offset < 0 || length < 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset and length must be non-negative.");
            if (length > MaxBodyBytes)
                throw new ArgumentOutOfRangeException(nameof(length), $"Chunk length {length} exceeds CapRpc limit {MaxBodyBytes}.");

            var spec = $"{offset.ToString(CultureInfo.InvariantCulture)}:{length.ToString(CultureInfo.InvariantCulture)}";
            var reply = Invoke(_handle, _readMethodId, KindText, 0L, Encoding.UTF8.GetBytes(spec));
            if (reply.Kind != KindBytes)
                throw new InvalidOperationException($"Blob/1 read({spec}) failed (kind={reply.Kind}, word={reply.Word}).");

            return reply.Data;
        }

        public IRbtOsBlob Slice(long offset, long length)
        {
            EnsureLive();
            if (offset < 0 || length < 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "Slice offset and length must be non-negative.");

            var spec = $"{offset.ToString(CultureInfo.InvariantCulture)}:{length.ToString(CultureInfo.InvariantCulture)}";
            var reply = Invoke(_handle, _sliceMethodId, KindText, 0L, Encoding.UTF8.GetBytes(spec));
            if (reply.Kind != KindObject || reply.Word <= 0)
                throw new InvalidOperationException($"Blob/1 slice({spec}) failed (kind={reply.Kind}, word={reply.Word}).");

            return new NativeRbtOsBlob((uint)reply.Word);
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                DropHandle(_handle);
            }
        }

        private void EnsureLive()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(NativeRbtOsBlob));
        }
    }
}
