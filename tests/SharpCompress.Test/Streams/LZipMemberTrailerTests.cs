using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using SharpCompress.Common;
using SharpCompress.Compressors;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Test.Mocks;
using Xunit;

namespace SharpCompress.Test.Streams;

public class LZipMemberTrailerTests
{
    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var lzip = LZipStream.Create(output, CompressionMode.Compress, leaveOpen: true))
        {
            lzip.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LZip_Reads_First_Member_With_Trailing_Bytes(bool useAsync)
    {
        var payload = Encoding.UTF8.GetBytes(new string('A', 512));
        var member = Compress(payload);
        var trailing = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        using var input = new MemoryStream();
        input.Write(member, 0, member.Length);
        input.Write(trailing, 0, trailing.Length);
        input.Position = 0;

        byte[] actual;
        if (useAsync)
        {
            var token = TestContext.Current.CancellationToken;
            await using var lzip = await LZipStream.CreateAsync(
                input,
                CompressionMode.Decompress,
                leaveOpen: true,
                token
            );
            using var output = new MemoryStream();
            await lzip.CopyToAsync(output, token);
            actual = output.ToArray();
        }
        else
        {
            using var lzip = LZipStream.Create(input, CompressionMode.Decompress, leaveOpen: true);
            using var output = new MemoryStream();
            lzip.CopyTo(output);
            actual = output.ToArray();
        }

        Assert.Equal(payload, actual);
        Assert.Equal(member.Length, input.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LZip_Reads_Concatenated_Members_Sequentially_Seekable(bool useAsync)
    {
        var firstPayload = Encoding.UTF8.GetBytes(new string('A', 600));
        var secondPayload = Encoding.UTF8.GetBytes(new string('B', 25));
        var firstMember = Compress(firstPayload);
        var secondMember = Compress(secondPayload);

        using var input = new MemoryStream();
        input.Write(firstMember, 0, firstMember.Length);
        input.Write(secondMember, 0, secondMember.Length);
        input.Position = 0;

        byte[] firstActual;
        byte[] secondActual;
        if (useAsync)
        {
            var token = TestContext.Current.CancellationToken;
            await using (
                var first = await LZipStream.CreateAsync(
                    input,
                    CompressionMode.Decompress,
                    leaveOpen: true,
                    token
                )
            )
            {
                using var output = new MemoryStream();
                await first.CopyToAsync(output, token);
                firstActual = output.ToArray();
            }

            await using (
                var second = await LZipStream.CreateAsync(
                    input,
                    CompressionMode.Decompress,
                    leaveOpen: true,
                    token
                )
            )
            {
                using var output = new MemoryStream();
                await second.CopyToAsync(output, token);
                secondActual = output.ToArray();
            }
        }
        else
        {
            using (
                var first = LZipStream.Create(input, CompressionMode.Decompress, leaveOpen: true)
            )
            {
                using var output = new MemoryStream();
                first.CopyTo(output);
                firstActual = output.ToArray();
            }

            using (
                var second = LZipStream.Create(input, CompressionMode.Decompress, leaveOpen: true)
            )
            {
                using var output = new MemoryStream();
                second.CopyTo(output);
                secondActual = output.ToArray();
            }
        }

        Assert.Equal(firstPayload, firstActual);
        Assert.Equal(secondPayload, secondActual);
        Assert.Equal(input.Length, input.Position);
    }

    [Fact]
    public void LZip_Reads_Empty_Member_With_Trailing_Bytes()
    {
        var member = Compress(Array.Empty<byte>());
        using var input = new MemoryStream();
        input.Write(member, 0, member.Length);
        input.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, 0, 4);
        input.Position = 0;

        using var lzip = LZipStream.Create(input, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        lzip.CopyTo(output);

        Assert.Empty(output.ToArray());
        Assert.Equal(member.Length, input.Position);
    }

    [Fact]
    public void LZip_Reads_First_Member_Concatenated_NonSeekable()
    {
        var firstPayload = Encoding.UTF8.GetBytes(new string('C', 500));
        var secondPayload = Encoding.UTF8.GetBytes(new string('D', 20));
        var firstMember = Compress(firstPayload);
        var secondMember = Compress(secondPayload);

        using var raw = new MemoryStream();
        raw.Write(firstMember, 0, firstMember.Length);
        raw.Write(secondMember, 0, secondMember.Length);
        raw.Position = 0;
        using var input = new ForwardOnlyStream(raw);

        using var lzip = LZipStream.Create(input, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        lzip.CopyTo(output);

        Assert.Equal(firstPayload, output.ToArray());
    }

    [Fact]
    public void LZip_Throws_On_Truncated_Stream_Shorter_Than_Trailer()
    {
        byte[] truncated = [0x4C, 0x5A, 0x49, 0x50, 1, 113, 0, 1, 2, 3];
        using var input = new MemoryStream(truncated);

        Assert.ThrowsAny<SharpCompressException>(() =>
        {
            using var lzip = LZipStream.Create(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            lzip.CopyTo(output);
        });
    }

    [Fact]
    public void LZip_Throws_On_Truncated_Trailer()
    {
        var member = Compress(Encoding.UTF8.GetBytes("hello lzip world"));
        var truncated = member[..^5];
        using var input = new MemoryStream(truncated);

        Assert.Throws<IncompleteArchiveException>(() =>
        {
            using var lzip = LZipStream.Create(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            lzip.CopyTo(output);
        });
    }

    [Fact]
    public void LZip_Throws_On_Corrupted_First_Member_Crc_When_Concatenated()
    {
        var firstMember = Compress(Encoding.UTF8.GetBytes("first member payload"));
        var secondMember = Compress(Encoding.UTF8.GetBytes("second member payload"));
        firstMember[^20] ^= 1;

        using var input = new MemoryStream();
        input.Write(firstMember, 0, firstMember.Length);
        input.Write(secondMember, 0, secondMember.Length);
        input.Position = 0;

        using var lzip = LZipStream.Create(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        Assert.Throws<InvalidFormatException>(() => lzip.CopyTo(output));
    }
}
