using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common;
using SharpCompress.Crypto;
using SharpCompress.IO;
using SharpCompress.Providers;

namespace SharpCompress.Compressors.LZMA;

// TODO:
// - Write as well as read
// - Multi-volume support
// - Use of the data size / member size values at the end of the stream

/// <summary>
/// Stream supporting the LZIP format, as documented at http://www.nongnu.org/lzip/manual/lzip_manual.html
/// </summary>
public sealed partial class LZipStream : Stream, IFinishable
{
    private Stream _stream;
    private readonly CountingStream? _countingWritableSubStream;
    private CountingStream? _countingReadableSubStream;
    private readonly uint[]? _crc32Table;
    private readonly bool _skipTrailerValidation;
    private bool _disposed;
    private bool _finished;
    private bool _endReached;
    private bool _memberEndFailed;
    private uint _seed = Crc32Stream.DEFAULT_SEED;
    private ulong _readCount;

    private long _writeCount;
    private readonly Stream? _originalStream;
    private readonly bool _leaveOpen;

    private LZipStream(Stream stream, CompressionMode mode, bool leaveOpen = false)
    {
        Mode = mode;
        _originalStream = stream;
        _leaveOpen = leaveOpen;

        if (mode == CompressionMode.Decompress)
        {
            _skipTrailerValidation = stream is SharpCompressStream;
            var dSize = ValidateAndReadSize(stream);
            if (dSize == 0)
            {
                throw new InvalidFormatException("Not an LZip stream");
            }
            _crc32Table = Crc32Stream.InitializeTable(Crc32Stream.DEFAULT_POLYNOMIAL);
            _countingReadableSubStream = CreateMemberInput();
            _stream = LzmaStream.Create(
                GetProperties(dSize),
                _countingReadableSubStream,
                leaveOpen: leaveOpen
            );
        }
        else
        {
            //default
            var dSize = 104 * 1024;
            _countingWritableSubStream = new CountingStream(
                SharpCompressStream.CreateNonDisposing(stream)
            );
            _stream = new Crc32Stream(
                LzmaStream.Create(
                    new LzmaEncoderProperties(true, dSize),
                    false,
                    null,
                    _countingWritableSubStream
                )
            );
        }
    }

    public void Finish()
    {
        if (!_finished)
        {
            if (Mode == CompressionMode.Compress)
            {
                var crc32Stream = (Crc32Stream)_stream;
                crc32Stream.WrappedStream.Dispose();
                crc32Stream.Dispose();
                var compressedCount = _countingWritableSubStream.NotNull().BytesWritten;

                Span<byte> intBuf = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(intBuf, crc32Stream.Crc);
                _countingWritableSubStream?.Write(intBuf.Slice(0, 4));

                BinaryPrimitives.WriteInt64LittleEndian(intBuf, _writeCount);
                _countingWritableSubStream?.Write(intBuf);

                //total with headers
                BinaryPrimitives.WriteUInt64LittleEndian(
                    intBuf,
                    (ulong)compressedCount + (ulong)(6 + 20)
                );
                _countingWritableSubStream?.Write(intBuf);
            }
            _finished = true;
        }
    }

    #region Stream methods

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            base.Dispose(disposing);
            return;
        }
        _disposed = true;
        if (disposing)
        {
            Finish();
            _stream.Dispose();
            if (!_leaveOpen)
            {
                _originalStream?.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    public CompressionMode Mode { get; }

    public override bool CanRead => Mode == CompressionMode.Decompress;

    public override bool CanSeek => false;

    public override bool CanWrite => Mode == CompressionMode.Compress;

    public override void Flush() => _stream.Flush();

    // TODO: Both Length and Position are sometimes feasible, but would require
    // reading the output length when we initialize.
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read;
        do
        {
            read = _stream.Read(buffer, offset, count);
        } while (read == 0 && count > 0 && MoveToNextMember());
        UpdateChecksum(buffer.AsSpan(offset, read));
        return read;
    }

    public override int ReadByte()
    {
        int value;
        do
        {
            value = _stream.ReadByte();
        } while (value == -1 && MoveToNextMember());

        if (value != -1)
        {
            Span<byte> buffer = stackalloc byte[1];
            buffer[0] = (byte)value;
            UpdateChecksum(buffer);
        }

        return value;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

#if !LEGACY_DOTNET

    public override int Read(Span<byte> buffer)
    {
        int read;
        do
        {
            read = _stream.Read(buffer);
        } while (read == 0 && !buffer.IsEmpty && MoveToNextMember());
        UpdateChecksum(buffer[..read]);
        return read;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _stream.Write(buffer);

        _writeCount += buffer.Length;
    }
#endif

    public override void Write(byte[] buffer, int offset, int count)
    {
        _stream.Write(buffer, offset, count);
        _writeCount += count;
    }

    public override void WriteByte(byte value)
    {
        _stream.WriteByte(value);
        ++_writeCount;
    }

    // Async methods moved to LZipStream.Async.cs

    #endregion

    /// <summary>
    /// Determines if the given stream is positioned at the start of a v1 LZip
    /// file, as indicated by the ASCII characters "LZIP" and a version byte
    /// of 1, followed by at least one byte.
    /// </summary>
    /// <param name="stream">The stream to read from. Must not be null.</param>
    /// <returns><c>true</c> if the given stream is an LZip file, <c>false</c> otherwise.</returns>
    public static bool IsLZipFile(Stream stream) => ValidateAndReadSize(stream) != 0;

    /// <summary>
    /// Reads the 6-byte header of the stream, and returns 0 if either the header
    /// couldn't be read or it isn't a validate LZIP header, or the dictionary
    /// size if it *is* a valid LZIP file.
    /// </summary>
    public static int ValidateAndReadSize(Stream stream)
    {
        // Read the header
        Span<byte> header = stackalloc byte[6];
        if (!stream.ReadFully(header))
        {
            return 0;
        }

        if (
            header[0] != 'L'
            || header[1] != 'Z'
            || header[2] != 'I'
            || header[3] != 'P'
            || header[4] != 1 /* version 1 */
        )
        {
            return 0;
        }
        return DecodeDictionarySize(header[5]);
    }

    private static int DecodeDictionarySize(byte encoded)
    {
        var basePower = encoded & 0x1F;
        if (basePower < 12 || basePower > 29)
        {
            return 0;
        }
        var size = (1 << basePower) - ((encoded >> 5) * (1 << (basePower - 4)));
        return size >= 4096 ? size : 0;
    }

    // Async methods moved to LZipStream.Async.cs

    private const int HeaderSize = 6;
    private const int TrailerSize = 20;

    private static readonly byte[] headerBytes =
    [
        (byte)'L',
        (byte)'Z',
        (byte)'I',
        (byte)'P',
        1,
        113,
    ];

    public static void WriteHeaderSize(Stream stream) =>
        // hard coding the dictionary size encoding
        stream.Write(headerBytes, 0, 6);

    /// <summary>
    /// Creates a byte array to communicate the parameters and dictionary size to LzmaStream.
    /// </summary>
    private static byte[] GetProperties(int dictionarySize) =>
        [
            // Parameters as per http://www.nongnu.org/lzip/manual/lzip_manual.html#Stream-format
            // but encoded as a single byte in the format LzmaStream expects.
            // literal_context_bits = 3
            // literal_pos_state_bits = 0
            // pos_state_bits = 2
            93,
            // Dictionary size as 4-byte little-endian value
            (byte)(dictionarySize & 0xff),
            (byte)((dictionarySize >> 8) & 0xff),
            (byte)((dictionarySize >> 16) & 0xff),
            (byte)((dictionarySize >> 24) & 0xff),
        ];

    private static bool IsProbeWrapper(Stream stream) =>
        stream is SharpCompressStream { IsPassthrough: true } sharpCompressStream
        && sharpCompressStream.BaseStream() is SharpCompressStream { IsPassthrough: false };

    private void UpdateChecksum(ReadOnlySpan<byte> buffer)
    {
        _seed = Crc32Stream.CalculateCrc(_crc32Table.NotNull(), _seed, buffer);
        _readCount += (ulong)buffer.Length;
    }

    // The LZMA data of a member ends with a marker and a trailer always follows it,
    // so the decoder never reaches the end of the input in a complete member.
    private CountingStream CreateMemberInput() =>
        new(SharpCompressStream.CreateNonDisposing(_originalStream.NotNull()), throwAtEnd: true);

    /// <summary>
    /// Reads the trailer of the current member and starts the next one, if there is one.
    /// </summary>
    private bool MoveToNextMember()
    {
        if (!BeginMemberEnd())
        {
            return false;
        }

        var buffer = new byte[TrailerSize];
        var input = _countingReadableSubStream.NotNull();
        var compressedSize = input.BytesRead;
        input.ReadFully(buffer);
        ValidateTrailer(buffer, compressedSize);

        var stream = _originalStream.NotNull();
        var headerLength = 0;
        int read;
        do
        {
            read = stream.Read(buffer, headerLength, HeaderSize - headerLength);
            headerLength += read;
        } while (read > 0 && headerLength < HeaderSize);

        var hasNextMember = TryReadNextHeader(buffer.AsSpan(0, headerLength), out var dSize);
        if (hasNextMember)
        {
            _stream.Dispose();
            _countingReadableSubStream = CreateMemberInput();
            _stream = LzmaStream.Create(
                GetProperties(dSize),
                _countingReadableSubStream,
                leaveOpen: _leaveOpen
            );
        }
        CompleteMemberEnd(hasNextMember, headerLength);
        return hasNextMember;
    }

    private bool BeginMemberEnd()
    {
        if (_endReached || Mode != CompressionMode.Decompress)
        {
            return false;
        }
        if (_memberEndFailed)
        {
            throw new InvalidOperationException(
                "The LZip stream cannot resume after a failed read."
            );
        }

        // Stays set when reading the trailer or the next header throws.
        _memberEndFailed = true;
        return true;
    }

    private void CompleteMemberEnd(bool hasNextMember, int headerLength)
    {
        if (hasNextMember)
        {
            _seed = Crc32Stream.DEFAULT_SEED;
            _readCount = 0;
        }
        else
        {
            _endReached = true;
            var stream = _originalStream.NotNull();
            if (headerLength > 0 && stream.CanSeek)
            {
                // Leave the stream right after the last member.
                stream.Position -= headerLength;
            }
        }
        _memberEndFailed = false;
    }

    /// <summary>
    /// Checks the bytes after a member. Like lzip, ignores trailing data unless it looks like
    /// a truncated or corrupt member header.
    /// </summary>
    private static bool TryReadNextHeader(ReadOnlySpan<byte> header, out int dictionarySize)
    {
        dictionarySize = 0;
        var magicLength = Math.Min(header.Length, 4);
        var matches = 0;
        for (var i = 0; i < magicLength; i++)
        {
            if (header[i] == headerBytes[i])
            {
                matches++;
            }
        }

        if (header.Length < HeaderSize)
        {
            if (matches > 0 && matches == magicLength)
            {
                throw new IncompleteArchiveException("Unexpected end of LZip member header.");
            }
            return false;
        }
        if (matches < 2)
        {
            return false;
        }

        dictionarySize = matches == 4 && header[4] == 1 ? DecodeDictionarySize(header[5]) : 0;
        if (dictionarySize == 0)
        {
            throw new InvalidFormatException("Corrupt LZip member header.");
        }
        return true;
    }

    private void ValidateTrailer(ReadOnlySpan<byte> trailer, long compressedSize)
    {
        if (_skipTrailerValidation)
        {
            return;
        }

        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        var expectedDataSize = BinaryPrimitives.ReadUInt64LittleEndian(trailer[4..]);
        var expectedMemberSize = BinaryPrimitives.ReadUInt64LittleEndian(trailer[12..]);

        var actualCrc = ~_seed;
        if (actualCrc != expectedCrc)
        {
            throw new InvalidFormatException(
                $"LZip CRC mismatch. Expected 0x{expectedCrc:X8}, actual 0x{actualCrc:X8}."
            );
        }

        if (_readCount != expectedDataSize)
        {
            throw new InvalidFormatException(
                $"LZip data size mismatch. Expected {expectedDataSize}, actual {_readCount}."
            );
        }

        var actualMemberSize = (ulong)compressedSize + HeaderSize + TrailerSize;
        if (actualMemberSize != expectedMemberSize)
        {
            throw new InvalidFormatException(
                $"LZip member size mismatch. Expected {expectedMemberSize}, actual {actualMemberSize}."
            );
        }
    }
}
