using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Jellio.Arr;

/// <summary>
/// Seekable stream over a file that is still downloading: reads only return bytes whose pieces
/// are complete and wait for missing pieces, so the player never sees unwritten (zeroed) data.
/// </summary>
internal sealed class GrowingFileStream : Stream
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan StallBeforeNudge = TimeSpan.FromSeconds(20);

    private readonly ArrStreamManager _manager;
    private readonly ActiveDownload _download;
    private FileStream? _file;
    private long _position;

    public GrowingFileStream(ArrStreamManager manager, ActiveDownload download)
    {
        _manager = manager;
        _download = download;
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _download.Size;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, _download.Size);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _download.Size + offset,
        };
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= _download.Size || buffer.Length == 0)
        {
            return 0;
        }

        var started = DateTime.UtcNow;
        var deadline = started + MaxWait;
        var nudgeAt = started + StallBeforeNudge;
        long available;
        while ((available = await _manager.GetAvailableBytesAsync(_download, _position, cancellationToken).ConfigureAwait(false)) <= 0 || !File.Exists(_download.Path))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new IOException($"Timed out waiting for {_download.Title} to download past {_position}");
            }

            if (DateTime.UtcNow > nudgeAt)
            {
                nudgeAt = DateTime.UtcNow + StallBeforeNudge;
                await _manager.NudgeAsync(_download, _position, cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        _file ??= new FileStream(_download.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous);
        _file.Position = _position;
        var toRead = (int)Math.Min(buffer.Length, available);
        var read = await _file.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file?.Dispose();
        }

        base.Dispose(disposing);
    }
}
