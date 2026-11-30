using System;
using System.IO;
using System.Threading.Tasks;
using AlibabaCloud.OSS.V2.Credentials;
using AlibabaCloud.OSS.V2.Internal;
using AlibabaCloud.OSS.V2.Models;

namespace AlibabaCloud.OSS.V2.UnitTests;

public class DownloaderTest
{
    private static Client NewClient() => new(new Configuration
    {
        Region = "cn-hangzhou",
        CredentialsProvider = new AnonymousCredentialsProvider(),
    });

    [Fact]
    public void TestOptionsDefaults()
    {
        var client = NewClient();
        var downloader = new Downloader(client);
        Assert.NotNull(downloader);

        var opt = new DownloaderOptions();
        Assert.Equal(Defaults.DefaultDownloadPartSize, opt.PartSize);
        Assert.Equal(Defaults.DefaultDownloadParallel, opt.ParallelNum);
        Assert.False(opt.EnableCheckpoint);
        Assert.False(opt.VerifyData);
        Assert.True(opt.UseTempFile);
    }

    [Fact]
    public void TestOptionsOverride()
    {
        var client = NewClient();
        var downloader = new Downloader(client, o =>
        {
            o.PartSize = 8 * 1024 * 1024;
            o.ParallelNum = 5;
            o.EnableCheckpoint = true;
            o.CheckpointDir = "/tmp/cp";
            o.VerifyData = true;
            o.UseTempFile = false;
        });
        Assert.NotNull(downloader);
    }

    [Fact]
    public void TestCtorNullClient()
    {
        Assert.Throws<ArgumentNullException>(() => new Downloader((Client)null!));
    }

    [Fact]
    public async Task TestDownloadFileNullRequest()
    {
        var downloader = new Downloader(NewClient());
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            downloader.DownloadFileAsync(null!, "any.txt"));
    }

    [Fact]
    public async Task TestDownloadFileEmptyBucket()
    {
        var downloader = new Downloader(NewClient());
        var req = new GetObjectRequest { Bucket = "", Key = "key" };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadFileAsync(req, "any.txt"));
    }

    [Fact]
    public async Task TestDownloadFileEmptyKey()
    {
        var downloader = new Downloader(NewClient());
        var req = new GetObjectRequest { Bucket = "bucket", Key = "" };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadFileAsync(req, "any.txt"));
    }

    [Fact]
    public async Task TestDownloadFileEmptyPath()
    {
        var downloader = new Downloader(NewClient());
        var req = new GetObjectRequest { Bucket = "bucket", Key = "key" };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadFileAsync(req, ""));
    }

    [Fact]
    public void TestParseRangeValid()
    {
        var r = RangeUtils.ParseRange("bytes=100-199");
        Assert.NotNull(r);
        Assert.Equal(100, r!.Value.Start);
        Assert.Equal(100, r.Value.Count);

        var open = RangeUtils.ParseRange("bytes=100-");
        Assert.NotNull(open);
        Assert.Equal(100, open!.Value.Start);
        Assert.Equal(0, open.Value.Count);
    }

    [Fact]
    public void TestParseRangeInvalid()
    {
        Assert.Null(RangeUtils.ParseRange(null));
        Assert.Null(RangeUtils.ParseRange(""));
        Assert.Null(RangeUtils.ParseRange("100-199"));
        Assert.Null(RangeUtils.ParseRange("bytes=1-2,3-4"));
        Assert.Null(RangeUtils.ParseRange("bytes=abc"));
    }

    [Fact]
    public void TestHttpRangeFormat()
    {
        Assert.Null(new HttpRange(0, 0).Format());
        Assert.Equal("bytes=100-199", new HttpRange(100, 100).Format());
        Assert.Equal("bytes=100-", new HttpRange(100, 0).Format());
    }

    [Fact]
    public void TestSectionWriterWriteAt()
    {
        var path = Path.Combine(Path.GetTempPath(), "osssw-" + Guid.NewGuid());
        try
        {
            using (var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
            {
                var writer = new SectionWriter(fs);
                writer.WriteAt(new byte[] { 3, 4 }, 0, 2, 2);
                writer.WriteAt(new byte[] { 1, 2 }, 0, 2, 0);
            }

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TestDownloadCheckpointRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdcp-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "out.bin");
        try
        {
            // Offset > 0 requires the destination file to exist and be large enough.
            File.WriteAllBytes(filePath, new byte[Defaults.DefaultDownloadPartSize]);

            var cp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp.Offset = Defaults.DefaultDownloadPartSize;
            cp.Crc64 = 42UL;
            cp.Dump();
            Assert.True(File.Exists(cp.CpFilePath));

            var cp2 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp2.Load();
            Assert.True(cp2.Loaded);
            Assert.Equal(Defaults.DefaultDownloadPartSize, cp2.Offset);
            Assert.Equal(42UL, cp2.Crc64);

            cp2.Remove();
            Assert.False(File.Exists(cp.CpFilePath));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointInvalidWhenFileTooSmall()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdcp-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "out.bin");
        try
        {
            var cp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp.Offset = Defaults.DefaultDownloadPartSize;
            cp.Dump();

            // File does not exist yet.
            var cp2 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp2.Load();
            Assert.False(cp2.Loaded);

            // File exists but is smaller than the downloaded length.
            File.WriteAllBytes(filePath, new byte[Defaults.DefaultDownloadPartSize - 1]);
            var cp3 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp3.Load();
            Assert.False(cp3.Loaded);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointInvalidWhenEtagChanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdcp-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var cp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag-1\"", Defaults.DefaultDownloadPartSize);
            cp.Offset = Defaults.DefaultDownloadPartSize;
            cp.Dump();

            var cp2 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag-2\"", Defaults.DefaultDownloadPartSize);
            cp2.Load();
            Assert.False(cp2.Loaded);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointCorruptRemoved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdcp-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var cp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp.Offset = Defaults.DefaultDownloadPartSize;
            cp.Dump();

            var text = File.ReadAllText(cp.CpFilePath);
            File.WriteAllText(cp.CpFilePath, text.Replace("MD5=", "MD5=deadbeef"));

            var cp2 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp2.Load();
            Assert.False(cp2.Loaded);
            Assert.False(File.Exists(cp.CpFilePath));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointVerifyDataMismatchInvalidates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdvd-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "out.bin");
        const long partSize = 1024;
        try
        {
            var data = new byte[partSize];
            for (var i = 0; i < data.Length; i++) data[i] = (byte)(i % 251);
            File.WriteAllBytes(filePath, data);
            Crc64.InitECMA();
            var crc = Crc64.Compute(data, 0, data.Length);

            DownloadCheckpoint NewCp(bool verifyData) => DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, verifyData,
                4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);

            var cp = NewCp(true);
            cp.Offset = partSize;
            cp.Crc64 = crc;
            cp.Dump();

            // Matching data: the checkpoint verifies and loads.
            var ok = NewCp(true);
            ok.Load();
            Assert.True(ok.Loaded);
            Assert.Equal(partSize, ok.Offset);

            // Corrupt one already-downloaded byte: VerifyData must invalidate the checkpoint.
            data[0] ^= 0xFF;
            File.WriteAllBytes(filePath, data);
            var bad = NewCp(true);
            bad.Load();
            Assert.False(bad.Loaded);
            Assert.False(File.Exists(cp.CpFilePath)); // invalid checkpoint removed

            // With VerifyData off, the same corrupt data is not detected and the checkpoint loads.
            cp = NewCp(false);
            cp.Offset = partSize;
            cp.Crc64 = crc;
            cp.Dump();
            var unchecked_ = NewCp(false);
            unchecked_.Load();
            Assert.True(unchecked_.Loaded);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointOffsetValidation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdov-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "out.bin");
        const long partSize = 1024;
        try
        {
            File.WriteAllBytes(filePath, new byte[4096]);

            bool Loads(string range, long offset, ulong crc)
            {
                var cp = DownloadCheckpoint.Create(
                    "bucket", "key", null, range, filePath, dir, false,
                    4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);
                cp.Offset = offset;
                cp.Crc64 = crc;
                cp.Dump();
                var cp2 = DownloadCheckpoint.Create(
                    "bucket", "key", null, range, filePath, dir, false,
                    4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);
                cp2.Load();
                cp2.Remove();
                return cp2.Loaded;
            }

            Assert.False(Loads(null, -partSize, 0));      // negative offset
            Assert.False(Loads(null, 0, 42));             // zero offset with a non-zero CRC
            Assert.False(Loads(null, partSize + 512, 0)); // offset not aligned to PartSize
            Assert.True(Loads(null, partSize, 42));       // aligned offset with CRC loads

            // Range download: the offset must not precede the range start.
            Assert.False(Loads("bytes=2048-4095", partSize, 0));
            Assert.True(Loads("bytes=2048-4095", 2048, 0));

            // Suffix range "bytes=-2048" over a 4096-byte object starts at 2048.
            Assert.False(Loads("bytes=-2048", partSize, 0));
            Assert.True(Loads("bytes=-2048", 2048, 0));

            // Malformed range invalidates the checkpoint.
            Assert.False(Loads("bytes=abc", partSize, 0));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointFieldMismatchInvalidates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdfm-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "out.bin");
        const long partSize = 1024;
        try
        {
            File.WriteAllBytes(filePath, new byte[4096]);

            // Fields that do not participate in the checkpoint file name: a mismatched
            // expectation must invalidate an otherwise well-formed checkpoint.
            bool LoadsSamePath(long objectSize, string lastModified, long ps)
            {
                var cp = DownloadCheckpoint.Create(
                    "bucket", "key", null, null, filePath, dir, false,
                    4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);
                cp.Offset = partSize;
                cp.Dump();
                var cp2 = DownloadCheckpoint.Create(
                    "bucket", "key", null, null, filePath, dir, false,
                    objectSize, lastModified, "\"etag\"", ps);
                cp2.Load();
                cp2.Remove();
                return cp2.Loaded;
            }

            Assert.False(LoadsSamePath(4096, "2026-02-02T00:00:00Z", partSize)); // last modified changed
            Assert.False(LoadsSamePath(8192, "2026-01-01T00:00:00Z", partSize)); // object size changed
            Assert.False(LoadsSamePath(4096, "2026-01-01T00:00:00Z", partSize * 2)); // part size changed
            Assert.True(LoadsSamePath(4096, "2026-01-01T00:00:00Z", partSize)); // control

            // VersionId and FilePath participate in the file name. Place a well-formed
            // checkpoint under the variant's path: the stored fields must still be compared
            // and rejected (the MD5 stays intact, so only the field check can fail).
            var baseCp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, filePath, dir, false,
                4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);
            baseCp.Offset = partSize;
            baseCp.Dump();

            var vidCp = DownloadCheckpoint.Create(
                "bucket", "key", "vid-2", null, filePath, dir, false,
                4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);
            File.Copy(baseCp.CpFilePath, vidCp.CpFilePath);
            vidCp.Load();
            Assert.False(vidCp.Loaded);

            var otherPath = Path.Combine(dir, "other.bin");
            File.WriteAllBytes(otherPath, new byte[4096]);
            var pathCp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, otherPath, dir, false,
                4096, "2026-01-01T00:00:00Z", "\"etag\"", partSize);
            File.Copy(baseCp.CpFilePath, pathCp.CpFilePath);
            pathCp.Load();
            Assert.False(pathCp.Loaded);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TestDownloadCheckpointInvalidDirThrows()
    {
        // ResolveDir falls back to the parent of a non-existing dir; when that parent
        // does not exist either, Load must surface an invalid-dir error.
        var missing = Path.Combine(Path.GetTempPath(), "ossdcp-missing-" + Guid.NewGuid(), "sub");
        var cp = DownloadCheckpoint.Create(
            "bucket", "key", null, null, "/data/out.bin", missing, false,
            123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
        var ex = Assert.Throws<IOException>(() => cp.Load());
        Assert.Contains("Invalid checkpoint dir", ex.Message);
    }

    [Fact]
    public void TestDownloadCheckpointMagicCorruptRemoved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ossdmg-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var cp = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp.Dump();

            // Wrong magic: the file must be rejected and removed.
            var text = File.ReadAllText(cp.CpFilePath);
            File.WriteAllText(cp.CpFilePath, text.Replace("Magic=" + Defaults.CheckpointMagic, "Magic=WrongMagic"));
            var cp2 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp2.Load();
            Assert.False(cp2.Loaded);
            Assert.False(File.Exists(cp.CpFilePath));

            // Malformed text (no Magic/MD5 header lines) is rejected as well.
            File.WriteAllText(cp.CpFilePath, "garbage");
            var cp3 = DownloadCheckpoint.Create(
                "bucket", "key", null, null, "/data/out.bin", dir, false,
                123456, "2026-01-01T00:00:00Z", "\"etag\"", Defaults.DefaultDownloadPartSize);
            cp3.Load();
            Assert.False(cp3.Loaded);
            Assert.False(File.Exists(cp.CpFilePath));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
