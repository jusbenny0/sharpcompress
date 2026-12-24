using System.Security.Cryptography;
using SharpCompress.Compressors;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Readers;

var bad = 0;
foreach (var f in Directory.GetFiles(args[0], "*.lz").OrderBy(x => x))
{
    var expected = File.ReadAllText(f + ".sha").Split(' ')[0];
    foreach (var seek in new[] { true, false })
    foreach (var mode in new[] { "sync", "async", "byte" })
    {
        using var fs = File.OpenRead(f);
        Stream s = seek ? fs : new NoSeek(fs);
        string result;
        try
        {
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var z = mode == "async"
                ? await LZipStream.CreateAsync(s, CompressionMode.Decompress, true)
                : LZipStream.Create(s, CompressionMode.Decompress, true);
            var b = new byte[7001];
            while (true)
            {
                int r;
                if (mode == "byte") { var v = z.ReadByte(); r = v < 0 ? 0 : 1; b[0] = (byte)v; }
                else r = mode == "async" ? await z.ReadAsync(b, 0, b.Length) : z.Read(b, 0, b.Length);
                if (r == 0) break;
                h.AppendData(b, 0, r);
            }
            result = Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant() == expected ? "OK" : "DIFFERENT";
        }
        catch (Exception e) { result = e.GetType().Name; }
        if (result != "OK") bad++;
        Console.WriteLine($"{Path.GetFileName(f)} seek={seek} {mode}: {result}");
    }
    if (!f.Contains(".tar.")) continue;
    foreach (var seek in new[] { true, false })
    foreach (var asy in new[] { false, true })
    {
        using var fs = File.OpenRead(f);
        Stream s = seek ? fs : new NoSeek(fs);
        var n = 0; string result;
        try
        {
            if (asy)
            {
                await using var r = await ReaderFactory.OpenAsyncReader(s);
                while (await r.MoveToNextEntryAsync()) { if (r.Entry.IsDirectory) continue; await r.WriteEntryToAsync(new MemoryStream()); n++; }
            }
            else
            {
                using var r = ReaderFactory.OpenReader(s);
                while (r.MoveToNextEntry()) { if (r.Entry.IsDirectory) continue; r.WriteEntryTo(new MemoryStream()); n++; }
            }
            result = n == int.Parse(args[1]) ? "OK" : "WRONG COUNT";
        }
        catch (Exception e) { result = e.GetType().Name; }
        if (result != "OK") bad++;
        Console.WriteLine($"  tar {Path.GetFileName(f)} seek={seek} async={asy}: files={n} {result}");
    }
}
Console.WriteLine("BAD=" + bad);
return bad == 0 ? 0 : 1;

class NoSeek(Stream s) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] b, int o, int c) => s.Read(b, o, c);
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
