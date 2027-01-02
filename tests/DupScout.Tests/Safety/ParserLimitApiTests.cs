using System.IO.Compression;
using DupScout.Core.Analysis.Documents;
using DupScout.Core.Search;

namespace DupScout.Tests.Safety;

/// <summary>The parts of the parser limits that have their own entry points.</summary>
public sealed class ParserLimitApiTests : IDisposable
{
    private readonly string _d = Directory.CreateTempSubdirectory("dupscout-limitsapi").FullName;
    public void Dispose() { try { Directory.Delete(_d, true); } catch { } }

    private sealed class Endless : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => count;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void A_member_is_never_read_past_its_declared_size_and_can_be_cancelled_inside()
    {
        var buffer = new byte[4096];
        Assert.False(ArchiveVerifier.ReadMember(new Endless(), 10_000, buffer, _ => { }, TimeSpan.FromMinutes(1), default, out var size));
        Assert.InRange(size, 10_001, 20_000);
        Assert.Null(ArchiveVerifier.ReadMember(new Endless(), long.MaxValue, buffer, _ => { }, TimeSpan.FromMilliseconds(100), default, out _));
        using var cancel = new CancellationTokenSource(100);
        Assert.Throws<OperationCanceledException>(() => ArchiveVerifier.ReadMember(new Endless(), long.MaxValue, buffer, _ => { }, TimeSpan.FromMinutes(1), cancel.Token, out _));
    }

    private string Zip(string name, byte[] data, CompressionLevel level)
    {
        var file = Path.Combine(_d, name);
        using var z = ZipFile.Open(file, ZipArchiveMode.Create);
        using var s = z.CreateEntry("a.bin", level).Open(); s.Write(data);
        return file;
    }

    [Fact]
    public void The_data_digest_agrees_across_formats_and_tells_same_size_and_crc_apart()
    {
        var data = new byte[30_000]; new Random(5).NextBytes(data);
        var zip = Zip("a.zip", data, CompressionLevel.Optimal);
        var gz = Path.Combine(_d, "a.bin.gz");
        using (var g = new GZipStream(File.Create(gz), CompressionLevel.Optimal)) g.Write(data);
        var changed = (byte[])data.Clone();
        foreach (var (x, i) in new byte[] { 0x41, 0x06, 0x71, 0xDB, 0x01 }.Select((x, i) => (x, i))) changed[200 + i] ^= x;
        var forged = Zip("b.zip", changed, CompressionLevel.Optimal);

        var a = ArchiveVerifier.DataDigest(zip, default);
        Assert.True(a.Ok);
        Assert.Equal(a.Digest, ArchiveVerifier.DataDigest(gz, default).Digest);
        var b = ArchiveVerifier.DataDigest(forged, default);
        Assert.True(b.Ok);                             // it matches its own listing, which is the same as the first one's
        Assert.NotEqual(a.Digest, b.Digest);
    }

    [Fact]
    public void Cut_text_is_reported_as_cut()
    {
        var file = Path.Combine(_d, "a.rtf");
        File.WriteAllText(file, @"{\rtf1 " + new string('w', 500) + "}");
        Assert.Equal(100, DocumentText.TryExtract(file, 100, out var cut)!.Length); Assert.True(cut);
        Assert.Equal(500, DocumentText.TryExtract(file, 1000, out cut)!.Length); Assert.False(cut);
    }
}
