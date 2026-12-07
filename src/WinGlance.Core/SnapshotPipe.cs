using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace WinGlance.Core;

/// <summary>Little-endian four-byte length followed by a versioned UTF-8 JSON payload.</summary>
public sealed class SnapshotPipeWriter : IDisposable
{
    public const int MaximumFrameBytes = 16 * 1024 * 1024;
    private readonly FrameBuffer _buffer = new();
    private readonly byte[] _header = new byte[4];
    public ReadOnlyMemory<byte> Encode(MonitorSnapshot snapshot)
    {
        _buffer.Clear();
        using var json = new Utf8JsonWriter(_buffer);
        JsonSerializer.Serialize(json, SnapshotWire.From(snapshot), SnapshotJsonContext.Default.SnapshotWire);
        json.Flush();
        return _buffer.Written;
    }
    public async ValueTask WriteEncodedAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (payload.Length is <= 0 or > MaximumFrameBytes) throw new InvalidDataException("Invalid collector frame length.");
        BinaryPrimitives.WriteInt32LittleEndian(_header, payload.Length);
        await stream.WriteAsync(_header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
    public ValueTask WriteAsync(Stream stream, MonitorSnapshot snapshot, CancellationToken cancellationToken = default) =>
        WriteEncodedAsync(stream, Encode(snapshot), cancellationToken);
    public void Dispose() => _buffer.Dispose();

    private sealed class FrameBuffer : IBufferWriter<byte>, IDisposable
    {
        private byte[] _bytes = ArrayPool<byte>.Shared.Rent(65536);
        private int _written;
        public ReadOnlyMemory<byte> Written => _bytes.AsMemory(0, _written);
        public void Clear() => _written = 0;
        public void Advance(int count)
        {
            if (count < 0 || count > Math.Min(_bytes.Length, MaximumFrameBytes) - _written) throw new InvalidDataException("Collector frame exceeds 16 MiB.");
            _written += count;
        }
        public Memory<byte> GetMemory(int sizeHint = 0) { Ensure(sizeHint); return _bytes.AsMemory(_written, Math.Min(_bytes.Length, MaximumFrameBytes) - _written); }
        public Span<byte> GetSpan(int sizeHint = 0) { Ensure(sizeHint); return _bytes.AsSpan(_written, Math.Min(_bytes.Length, MaximumFrameBytes) - _written); }
        private void Ensure(int sizeHint)
        {
            int required = Math.Max(1, sizeHint);
            if (required > MaximumFrameBytes - _written) throw new InvalidDataException("Collector frame exceeds 16 MiB.");
            if (required <= _bytes.Length - _written) return;
            var next = ArrayPool<byte>.Shared.Rent(Math.Min(MaximumFrameBytes, Math.Max(_written + required, _bytes.Length * 2)));
            _bytes.AsSpan(0, _written).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_bytes); _bytes = next;
        }
        public void Dispose() { if (_bytes.Length == 0) return; ArrayPool<byte>.Shared.Return(_bytes); _bytes = []; }
    }
}

public sealed class SnapshotPipeReader : IDisposable
{
    private byte[] _payload = [];
    private readonly byte[] _header = new byte[4];
    public int LastPayloadBytes { get; private set; }
    public async ValueTask<MonitorSnapshot?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        int first = await stream.ReadAsync(_header.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        if (first == 0) return null;
        await stream.ReadExactlyAsync(_header.AsMemory(first), cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(_header);
        if (length is <= 0 or > SnapshotPipeWriter.MaximumFrameBytes) throw new InvalidDataException("Invalid collector frame length (limit 16 MiB).");
        if (_payload.Length < length)
        {
            if (_payload.Length > 0) ArrayPool<byte>.Shared.Return(_payload);
            _payload = ArrayPool<byte>.Shared.Rent(length);
        }
        await stream.ReadExactlyAsync(_payload.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        LastPayloadBytes = length;
        var frame = JsonSerializer.Deserialize(_payload.AsSpan(0, length), SnapshotJsonContext.Default.SnapshotWire)
            ?? throw new InvalidDataException("Empty collector frame.");
        return frame.ToSnapshot();
    }
    public void Dispose() { if (_payload.Length == 0) return; ArrayPool<byte>.Shared.Return(_payload); _payload = []; }
}
