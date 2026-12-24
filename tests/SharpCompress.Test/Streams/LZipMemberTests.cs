using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SharpCompress.Common;
using SharpCompress.Compressors;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Test.Mocks;
using Xunit;

namespace SharpCompress.Test.Streams;

public class LZipMemberTests : TestBase
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LZip_Reads_All_Members(bool seekable, bool useAsync)
    {
        var parts = new[] { CreateData(5000), [], CreateData(300), CreateData(70000) };
        using var input = new MemoryStream(Concat(parts.Select(Compress).ToArray()));

        var actual = await Decompress(input, seekable, useAsync);

        Assert.Equal(Concat(parts), actual);
        Assert.Equal(input.Length, input.Position);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LZip_Ignores_Trailing_Data(bool seekable, bool useAsync)
    {
        var parts = new[] { CreateData(5000), CreateData(300) };
        var members = Concat(parts.Select(Compress).ToArray());
        foreach (var trailing in new[] { new byte[1], new byte[512], CreateData(5) })
        {
            using var input = new MemoryStream(Concat(members, trailing));

            var actual = await Decompress(input, seekable, useAsync);

            Assert.Equal(Concat(parts), actual);
            if (seekable)
            {
                Assert.Equal(members.Length, input.Position);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LZip_ReadByte_Reads_All_Members(bool seekable)
    {
        var parts = new[] { CreateData(5000), [], CreateData(300) };
        using var input = new MemoryStream(Concat(parts.Select(Compress).ToArray()));

        Assert.Equal(Concat(parts), ReadBytes(input, seekable, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void LZip_ReadByte_Reads_To_End(int readFirst)
    {
        var archive = File.ReadAllBytes(Path.Combine(TEST_ARCHIVES_PATH, "Tar.tar.lz"));
        using var expected = new MemoryStream();
        using (var lzip = LZipStream.Create(new MemoryStream(archive), CompressionMode.Decompress))
        {
            lzip.CopyTo(expected);
        }

        using var input = new MemoryStream(archive);
        Assert.Equal(expected.ToArray(), ReadBytes(input, true, readFirst));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LZip_Throws_On_Truncated_Input(bool seekable, bool useAsync)
    {
        var first = Compress(CreateData(300));
        var members = Concat(first, Compress(CreateData(200)));
        for (var length = 6; length < members.Length; length++)
        {
            if (length == first.Length)
            {
                // The input ends after a complete member. Skip its cut off next header too.
                length += 5;
                continue;
            }
            using var input = new MemoryStream(members, 0, length);

            await Assert.ThrowsAsync<IncompleteArchiveException>(() =>
                Decompress(input, seekable, useAsync)
            );
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task LZip_Throws_On_Corrupt_Header_Of_Next_Member(int offset, bool useAsync)
    {
        var second = Compress(CreateData(200));
        second[offset] = 0xff;
        using var input = new MemoryStream(Concat(Compress(CreateData(300)), second));

        await Assert.ThrowsAsync<InvalidFormatException>(() => Decompress(input, true, useAsync));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task LZip_Throws_On_Truncated_Header_Of_Next_Member(int length)
    {
        var members = Concat(
            Compress(CreateData(300)),
            Compress(CreateData(200)).Take(length).ToArray()
        );
        foreach (var useAsync in new[] { false, true })
        {
            using var input = new MemoryStream(members);

            await Assert.ThrowsAsync<InvalidFormatException>(() =>
                Decompress(input, true, useAsync)
            );
        }
    }

    // Offsets from the end of a member: CRC, data size and member size.
    [Theory]
    [InlineData(20, false, false)]
    [InlineData(20, true, true)]
    [InlineData(16, false, true)]
    [InlineData(16, true, false)]
    [InlineData(8, false, false)]
    [InlineData(8, true, true)]
    public async Task LZip_Validates_Trailer_Of_Each_Member(
        int offset,
        bool seekable,
        bool useAsync
    )
    {
        foreach (var corruptMember in new[] { 0, 1 })
        {
            var members = new[] { Compress(CreateData(300)), Compress(CreateData(200)) };
            members[corruptMember][members[corruptMember].Length - offset] ^= 1;
            using var input = new MemoryStream(Concat(members));

            await Assert.ThrowsAsync<InvalidFormatException>(() =>
                Decompress(input, seekable, useAsync)
            );
        }
    }

    private static byte[] ReadBytes(Stream input, bool seekable, int readFirst)
    {
        using var lzip = LZipStream.Create(
            seekable ? input : new ForwardOnlyStream(input),
            CompressionMode.Decompress
        );
        using var output = new MemoryStream();
        for (var i = 0; i < readFirst; i++)
        {
            var buffer = new byte[1];
            Assert.Equal(1, lzip.Read(buffer, 0, 1));
            output.WriteByte(buffer[0]);
        }
        int value;
        while ((value = lzip.ReadByte()) != -1)
        {
            output.WriteByte((byte)value);
        }
        Assert.Equal(-1, lzip.ReadByte());
        Assert.Equal(0, lzip.Read(new byte[1], 0, 1));
        return output.ToArray();
    }

    private static async Task<byte[]> Decompress(Stream input, bool seekable, bool useAsync)
    {
        var source = seekable ? input : new ForwardOnlyStream(input);
        using var output = new MemoryStream();
        if (useAsync)
        {
            var token = TestContext.Current.CancellationToken;
            await using var lzip = await LZipStream.CreateAsync(
                source,
                CompressionMode.Decompress,
                leaveOpen: true,
                token
            );
            await lzip.CopyToAsync(output, 4096, token);
        }
        else
        {
            using var lzip = LZipStream.Create(source, CompressionMode.Decompress, leaveOpen: true);
            lzip.CopyTo(output);
        }
        return output.ToArray();
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var lzip = LZipStream.Create(output, CompressionMode.Compress, leaveOpen: true))
        {
            lzip.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(x => x).ToArray();

    private static byte[] CreateData(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }
}
