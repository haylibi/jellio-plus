using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>Read-only wrapper that reports the main read position of a Radarr/Sonarr stream to <see cref="PendingProgress"/>.</summary>
internal sealed class PendingTrackingStream : Stream
{
    private readonly Stream _inner;
    private readonly Action<double> _report;
    private long _bytesRead;

    public PendingTrackingStream(Stream inner, Action<double> report)
    {
        _inner = inner;
        _report = report;
    }

    public override bool CanRead => true;

    public override bool CanSeek => _inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => Track(_inner.Read(buffer, offset, count));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Track(await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Track(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Track(int read)
    {
        if (read > 0)
        {
            var before = _bytesRead;
            _bytesRead += read;
            if (_bytesRead >= PlaybackTracker.MainReadThresholdBytes
                && (before < PlaybackTracker.MainReadThresholdBytes || _bytesRead / (1L << 20) != before / (1L << 20))
                && _inner.Length > 0)
            {
                _report((double)_inner.Position / _inner.Length);
            }
        }

        return read;
    }
}
