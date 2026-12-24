using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common;

namespace SharpCompress.IO;

/// <summary>
/// A simple stream wrapper that counts bytes read and written without buffering.
/// </summary>
internal partial class CountingStream : Stream
{
    private readonly Stream _stream;
    private readonly bool _throwAtEnd;
    private long _bytesRead;
    private long _bytesWritten;

    /// <param name="stream">The stream to wrap.</param>
    /// <param name="throwAtEnd">Whether a read at the end of the stream throws.</param>
    public CountingStream(Stream stream, bool throwAtEnd = false)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _throwAtEnd = throwAtEnd;
    }

    internal Stream WrappedStream => _stream;

    /// <summary>
    /// Gets the total number of bytes read from this stream.
    /// </summary>
    public long BytesRead => _bytesRead;

    /// <summary>
    /// Gets the total number of bytes written to this stream.
    /// </summary>
    public long BytesWritten => _bytesWritten;

    public override bool CanRead => _stream.CanRead;

    public override bool CanSeek => _stream.CanSeek;

    public override bool CanWrite => _stream.CanWrite;

    public override long Length => _stream.Length;

    public override long Position
    {
        get => _stream.Position;
        set => _stream.Position = value;
    }

    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    public override async Task FlushAsync(CancellationToken cancellationToken) =>
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);

    public override int ReadByte()
    {
        var value = _stream.ReadByte();
        if (value != -1)
        {
            _bytesRead++;
        }
        else
        {
            CheckEnd(1);
        }

        return value;
    }

    public override long Seek(long offset, SeekOrigin origin) => _stream.Seek(offset, origin);

    public override void SetLength(long value) => _stream.SetLength(value);

    public override void WriteByte(byte value)
    {
        _stream.WriteByte(value);
        _bytesWritten++;
    }

    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    public override async Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    )
    {
        await _stream.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        _bytesWritten += count;
    }

    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    public override async Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    )
    {
        var read = await _stream
            .ReadAsync(buffer, offset, count, cancellationToken)
            .ConfigureAwait(false);
        if (read == 0)
        {
            CheckEnd(count);
        }
        _bytesRead += read;
        return read;
    }

#if !LEGACY_DOTNET
    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        var read = await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            CheckEnd(buffer.Length);
        }
        _bytesRead += read;
        return read;
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        await _stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _bytesWritten += buffer.Length;
    }
#endif

    private void CheckEnd(int count)
    {
        if (_throwAtEnd && count > 0)
        {
            throw new IncompleteArchiveException("Unexpected end of stream.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stream.Dispose();
        }
        base.Dispose(disposing);
    }
}
