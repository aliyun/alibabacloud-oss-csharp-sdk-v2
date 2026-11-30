using System;
using System.IO;
using System.Text;
using AlibabaCloud.OSS.V2.Internal;

namespace AlibabaCloud.OSS.V2.UnitTests.Internal;

public class SectionReadStreamTest
{
    private static MemoryStream Inner() =>
        new(Encoding.ASCII.GetBytes("0123456789"), writable: false);

    private static string ReadAll(Stream s)
    {
        var buffer = new byte[64];
        var sb = new StringBuilder();
        int n;
        while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            sb.Append(Encoding.ASCII.GetString(buffer, 0, n));
        return sb.ToString();
    }

    [Fact]
    public void Read_ReturnsOnlySectionBytes()
    {
        using var section = new SectionReadStream(Inner(), 3, 4);
        Assert.Equal("3456", ReadAll(section));
        Assert.Equal(4, section.Length);
        Assert.True(section.CanRead);
        Assert.True(section.CanSeek);
        Assert.False(section.CanWrite);
    }

    [Fact]
    public void Read_ClampsAtSectionEnd()
    {
        using var section = new SectionReadStream(Inner(), 8, 4); // only 2 bytes remain in the inner stream
        var buffer = new byte[16];
        Assert.Equal(2, section.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, section.Read(buffer, 0, buffer.Length));
    }

    [Fact]
    public void Seek_OriginsAndClamping()
    {
        using var section = new SectionReadStream(Inner(), 2, 5); // "23456"

        Assert.Equal(3, section.Seek(3, SeekOrigin.Begin));
        Assert.Equal(4, section.Seek(1, SeekOrigin.Current));
        Assert.Equal(5, section.Seek(0, SeekOrigin.End));
        Assert.Equal(3, section.Seek(-2, SeekOrigin.End));

        // Out-of-range targets clamp into [0, length].
        Assert.Equal(0, section.Seek(-10, SeekOrigin.Begin));
        Assert.Equal(0, section.Seek(-100, SeekOrigin.Current));
        Assert.Equal(5, section.Seek(100, SeekOrigin.Begin));
        Assert.Equal(5, section.Seek(100, SeekOrigin.End));
    }

    [Fact]
    public void Position_GetAndSet()
    {
        using var section = new SectionReadStream(Inner(), 2, 5);
        Assert.Equal(0, section.Position);
        section.Position = 3;
        Assert.Equal(3, section.Position);
        var buffer = new byte[8];
        Assert.Equal(2, section.Read(buffer, 0, buffer.Length)); // "56"
        Assert.Equal("56", Encoding.ASCII.GetString(buffer, 0, 2));
        Assert.Equal(5, section.Position);
    }

    [Fact]
    public void Seek_RewindToZero_RereadsSection()
    {
        // The transport rewinds to 0 when retrying a part upload.
        using var section = new SectionReadStream(Inner(), 3, 4);
        Assert.Equal("3456", ReadAll(section));
        section.Seek(0, SeekOrigin.Begin);
        Assert.Equal("3456", ReadAll(section));
    }

    [Fact]
    public void TwoSections_ShareInner_InterleavedReads()
    {
        // Each Read re-seeks the inner stream, so sections over one stream interleave safely.
        using var inner = Inner();
        using var a = new SectionReadStream(inner, 0, 3, ownsInner: false);
        using var b = new SectionReadStream(inner, 7, 3, ownsInner: false);

        var buf = new byte[1];
        a.Read(buf, 0, 1);
        Assert.Equal("0", Encoding.ASCII.GetString(buf));
        b.Read(buf, 0, 1);
        Assert.Equal("7", Encoding.ASCII.GetString(buf));
        a.Read(buf, 0, 1);
        Assert.Equal("1", Encoding.ASCII.GetString(buf));
        b.Read(buf, 0, 1);
        Assert.Equal("8", Encoding.ASCII.GetString(buf));
    }

    [Fact]
    public void Dispose_OwnsInner_DisposesInner()
    {
        var inner = Inner();
        var section = new SectionReadStream(inner, 0, 5);
        section.Dispose();
        Assert.Throws<ObjectDisposedException>(() => inner.Read(new byte[1], 0, 1));
    }

    [Fact]
    public void Dispose_NotOwnsInner_KeepsInnerUsable()
    {
        using var inner = Inner();
        var section = new SectionReadStream(inner, 0, 5, ownsInner: false);
        section.Dispose();
        inner.Seek(0, SeekOrigin.Begin);
        Assert.Equal("0123456789", ReadAll(inner));
    }

    [Fact]
    public void WriteAndSetLength_NotSupported()
    {
        using var section = new SectionReadStream(Inner(), 0, 5);
        Assert.Throws<NotSupportedException>(() => section.Write(new byte[1], 0, 1));
        Assert.Throws<NotSupportedException>(() => section.SetLength(10));
    }

    [Fact]
    public void Ctor_NullInner_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new SectionReadStream(null!, 0, 5));
    }
}