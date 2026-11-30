using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AlibabaCloud.OSS.V2;
using AlibabaCloud.OSS.V2.Models;
using AlibabaCloud.OSS.V2.UnitTests.Fakes;

namespace AlibabaCloud.OSS.V2.UnitTests;

public class UploaderBehaviorTest
{
    private const string Bucket = "bucket";
    private const string Key = "key";

    private static FeatureFlagsType NoCrc =>
        FeatureFlagsType.CorrectClockSkew | FeatureFlagsType.AutoDetectMimeType;

    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        return data;
    }

    private static string NewTempFile(byte[] data)
    {
        var path = Path.Combine(Path.GetTempPath(), "ossup-" + Guid.NewGuid());
        File.WriteAllBytes(path, data);
        return path;
    }

    // --- Single-part uploads ---

    [Fact]
    public async Task TestUploadStreamSinglePart()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake);
        var data = RandomBytes(1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(data), o => o.PartSize = 5 * 1024 * 1024);

        Assert.Equal(200, result.StatusCode);
        Assert.NotNull(result.ETag);
        Assert.Null(result.UploadId);
        Assert.Equal(1, fake.PutObjectCount);
        Assert.Equal(0, fake.InitiateCount);
        Assert.Equal(data, fake.GetStored(Bucket, Key));
    }

    [Fact]
    public async Task TestUploadFileSinglePart()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake);
        var data = RandomBytes(2048);
        var path = NewTempFile(data);
        try
        {
            var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
            var result = await uploader.UploadFileAsync(req, path, o => o.PartSize = 5 * 1024 * 1024);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake.PutObjectCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestUploadEmptyStreamSinglePart()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(Array.Empty<byte>()));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(1, fake.PutObjectCount);
        Assert.Equal(Array.Empty<byte>(), fake.GetStored(Bucket, Key));
    }

    [Fact]
    public async Task TestUploadContentTypeInferredFromKey()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake);

        var req = new PutObjectRequest { Bucket = Bucket, Key = "photo.jpg" };
        await uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(64)));

        Assert.Single(fake.PutObjectRequests);
        Assert.Equal("image/jpeg", fake.PutObjectRequests[0].ContentType);
    }

    [Fact]
    public async Task TestUploadContentTypeNotOverridden()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake);

        var req = new PutObjectRequest { Bucket = Bucket, Key = "photo.jpg", ContentType = "application/octet-stream" };
        await uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(64)));

        Assert.Equal("application/octet-stream", fake.PutObjectRequests[0].ContentType);
    }

    // --- Multipart uploads ---

    [Fact]
    public async Task TestUploadStreamMultiPartSequential()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => { o.PartSize = 100 * 1024; o.ParallelNum = 1; });
        var data = RandomBytes(350 * 1024); // 4 parts (100,100,100,50)

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(data));

        Assert.Equal(200, result.StatusCode);
        Assert.NotNull(result.UploadId);
        Assert.Equal(1, fake.InitiateCount);
        Assert.Equal(4, fake.UploadPartCount);
        Assert.Equal(1, fake.CompleteCount);
        Assert.Equal(0, fake.PutObjectCount);
        Assert.Equal(data, fake.GetStored(Bucket, Key));
    }

    [Fact]
    public async Task TestUploadStreamMultiPartParallel()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => { o.PartSize = 64 * 1024; o.ParallelNum = 4; });
        var data = RandomBytes(500 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(data));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(1, fake.InitiateCount);
        Assert.Equal(1, fake.CompleteCount);
        Assert.Equal(data, fake.GetStored(Bucket, Key));
    }

    [Fact]
    public async Task TestUploadFileMultiPartParallel()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => { o.PartSize = 100 * 1024; o.ParallelNum = 3; });
        var data = RandomBytes(450 * 1024);
        var path = NewTempFile(data);
        try
        {
            var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
            var result = await uploader.UploadFileAsync(req, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake.InitiateCount);
            Assert.Equal(5, fake.UploadPartCount);
            Assert.Equal(1, fake.CompleteCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestUploadMultiPartPropagatesMetadataAndHeaders()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);
        var req = new PutObjectRequest
        {
            Bucket = Bucket,
            Key = Key,
            Metadata = new Dictionary<string, string> { ["foo"] = "bar" }
        };
        req.Headers["x-oss-object-acl"] = "private";

        await uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(250 * 1024)));

        Assert.Single(fake.InitiateRequests);
        Assert.NotNull(fake.InitiateRequests[0].Metadata);
        Assert.Equal("bar", fake.InitiateRequests[0].Metadata!["foo"]);
    }

    // --- CRC64 ---

    [Fact]
    public async Task TestUploadMultiPartCrcMatches()
    {
        var fake = new FakeTransferClient(); // CRC enabled by default
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024)));

        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task TestUploadMultiPartCrcMismatchThrows()
    {
        var fake = new FakeTransferClient { CompleteCrcOverride = "12345" };
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InconsistentException>(() =>
            uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024))));
    }

    [Fact]
    public async Task TestUploadMultiPartCrcDisabledSkipsCheck()
    {
        var fake = new FakeTransferClient(NoCrc) { CompleteCrcOverride = "12345" };
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024)));

        Assert.Equal(200, result.StatusCode);
    }

    // --- Progress ---

    [Fact]
    public async Task TestUploadMultiPartProgress()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => { o.PartSize = 100 * 1024; o.ParallelNum = 1; });
        var data = RandomBytes(350 * 1024);

        long lastTransferred = 0;
        long total = 0;
        var req = new PutObjectRequest
        {
            Bucket = Bucket,
            Key = Key,
            ProgressFn = (increment, transferred, t) =>
            {
                lastTransferred = transferred;
                total = t;
            }
        };
        await uploader.UploadStreamAsync(req, new MemoryStream(data));

        Assert.Equal(data.Length, lastTransferred);
        Assert.Equal(data.Length, total);
    }

    // --- Failure handling ---

    [Fact]
    public async Task TestUploadSinglePartPutFailure()
    {
        var fake = new FakeTransferClient { OnPutObject = _ => new InvalidOperationException("boom") };
        var uploader = new Uploader(fake);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(1024))));
    }

    [Fact]
    public async Task TestUploadInitiateFailure()
    {
        var fake = new FakeTransferClient { OnInitiate = _ => new InvalidOperationException("boom") };
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024))));
        Assert.Equal(0, fake.CompleteCount);
    }

    [Fact]
    public async Task TestUploadPartFailureAborts()
    {
        var fake = new FakeTransferClient { OnUploadPart = _ => new InvalidOperationException("boom") };
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024))));
        Assert.Equal(0, fake.CompleteCount);
        Assert.Equal(1, fake.AbortCount);
    }

    [Fact]
    public async Task TestUploadCompleteFailureAborts()
    {
        var fake = new FakeTransferClient { OnComplete = _ => new InvalidOperationException("boom") };
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024))));
        Assert.Equal(1, fake.AbortCount);
    }

    [Fact]
    public async Task TestUploadPartFailureLeavePartsNoAbort()
    {
        var fake = new FakeTransferClient { OnUploadPart = _ => new InvalidOperationException("boom") };
        var uploader = new Uploader(fake, o => { o.PartSize = 100 * 1024; o.LeavePartsOnError = true; });

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadStreamAsync(req, new MemoryStream(RandomBytes(300 * 1024))));
        Assert.Equal(0, fake.AbortCount);
    }

    // --- Checkpoint resume ---

    [Fact]
    public async Task TestUploadFileCheckpointResume()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024); // 4 parts at 100 KiB (100,100,100,50)
        var path = NewTempFile(data);
        var cpDir = Path.Combine(Path.GetTempPath(), "ossupcp-" + Guid.NewGuid());
        Directory.CreateDirectory(cpDir);
        try
        {
            // First pass: cancel after ~two parts so a checkpoint is left on disk.
            var cts = new CancellationTokenSource();
            long transferred = 0;
            var uploader = new Uploader(fake, o =>
            {
                o.PartSize = 100 * 1024;
                o.ParallelNum = 1;
                o.EnableCheckpoint = true;
                o.CheckpointDir = cpDir;
            });

            var req = new PutObjectRequest
            {
                Bucket = Bucket,
                Key = Key,
                ProgressFn = (increment, current, total) =>
                {
                    if (Interlocked.Add(ref transferred, increment) >= 150 * 1024)
                        cts.Cancel();
                }
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                uploader.UploadFileAsync(req, path, null, cts.Token));

            Assert.NotEmpty(Directory.GetFiles(cpDir, "*.ucp"));

            // Second pass: reuse the same fake (which retains the multipart upload) and resume.
            var req2 = new PutObjectRequest { Bucket = Bucket, Key = Key };
            var result = await uploader.UploadFileAsync(req2, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake.CompleteCount); // only the resumed pass completes
            Assert.True(fake.ListPartsCount >= 1); // resume listed the existing parts
            Assert.Equal(data, fake.GetStored(Bucket, Key));
            Assert.Empty(Directory.GetFiles(cpDir, "*.ucp")); // checkpoint removed on success
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cpDir, true);
        }
    }

    // --- Checkpoint resume: ListParts validation ---

    /// <summary>First pass: cancel after ~two parts so a checkpoint and uploaded parts remain.</summary>
    private static async Task LeaveCheckpointAfterTwoParts(FakeTransferClient fake, string path, string cpDir)
    {
        var cts = new CancellationTokenSource();
        long transferred = 0;
        var uploader = new Uploader(fake, o =>
        {
            o.PartSize = 100 * 1024;
            o.ParallelNum = 1;
            o.EnableCheckpoint = true;
            o.CheckpointDir = cpDir;
        });
        var req = new PutObjectRequest
        {
            Bucket = Bucket,
            Key = Key,
            ProgressFn = (increment, current, total) =>
            {
                if (Interlocked.Add(ref transferred, increment) >= 150 * 1024)
                    cts.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            uploader.UploadFileAsync(req, path, null, cts.Token));
        Assert.NotEmpty(Directory.GetFiles(cpDir, "*.ucp"));
    }

    private static Uploader ResumeUploader(FakeTransferClient fake, string cpDir) =>
        new(fake, o =>
        {
            o.PartSize = 100 * 1024;
            o.ParallelNum = 1;
            o.EnableCheckpoint = true;
            o.CheckpointDir = cpDir;
        });

    [Fact]
    public async Task TestUploadResumeListPartsFailureFallsBackToFreshUpload()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024);
        var path = NewTempFile(data);
        var cpDir = Path.Combine(Path.GetTempPath(), "ossuplp-" + Guid.NewGuid());
        Directory.CreateDirectory(cpDir);
        try
        {
            await LeaveCheckpointAfterTwoParts(fake, path, cpDir);
            Assert.Equal(1, fake.InitiateCount);

            // ListParts fails on resume: the uploader must fall back to a fresh upload.
            fake.OnListParts = _ => new InvalidOperationException("list boom");
            var result = await ResumeUploader(fake, cpDir).UploadFileAsync(
                new PutObjectRequest { Bucket = Bucket, Key = Key }, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(2, fake.InitiateCount); // a new upload was initiated
            Assert.Equal(1, fake.CompleteCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
            Assert.Empty(Directory.GetFiles(cpDir, "*.ucp"));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cpDir, true);
        }
    }

    [Fact]
    public async Task TestUploadResumePartSizeMismatchReuploadsFromStart()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024);
        var path = NewTempFile(data);
        var cpDir = Path.Combine(Path.GetTempPath(), "ossupmm-" + Guid.NewGuid());
        Directory.CreateDirectory(cpDir);
        try
        {
            await LeaveCheckpointAfterTwoParts(fake, path, cpDir);
            var partsBefore = fake.UploadPartCount;

            // The server reports a short part where a full one is expected: the resume walk
            // stops immediately and every part is re-uploaded under the same upload id.
            fake.MutateListPartsResult = (_, r) =>
            {
                if (r.Parts != null && r.Parts.Count > 0)
                    r.Parts[0].Size -= 1;
            };
            var result = await ResumeUploader(fake, cpDir).UploadFileAsync(
                new PutObjectRequest { Bucket = Bucket, Key = Key }, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake.InitiateCount); // no fresh initiate
            Assert.Equal(partsBefore + 4, fake.UploadPartCount); // all four parts re-uploaded
            Assert.Equal(1, fake.CompleteCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cpDir, true);
        }
    }

    [Fact]
    public async Task TestUploadResumeListPartsPagination()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024);
        var path = NewTempFile(data);
        var cpDir = Path.Combine(Path.GetTempPath(), "ossuppg-" + Guid.NewGuid());
        Directory.CreateDirectory(cpDir);
        try
        {
            await LeaveCheckpointAfterTwoParts(fake, path, cpDir);
            var partsBefore = fake.UploadPartCount;

            // One part per page: the resume walk must follow NextPartNumberMarker.
            fake.ListPartsPageSize = 1;
            var result = await ResumeUploader(fake, cpDir).UploadFileAsync(
                new PutObjectRequest { Bucket = Bucket, Key = Key }, path);

            Assert.Equal(200, result.StatusCode);
            Assert.True(fake.ListPartsCount >= 2);
            Assert.Equal(1, fake.InitiateCount);
            Assert.Equal(partsBefore + 2, fake.UploadPartCount); // only the remaining two parts
            Assert.Equal(1, fake.CompleteCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cpDir, true);
        }
    }

    // --- Part-size auto scaling ---

    [Fact]
    public async Task TestUploadPartSizeAutoScaled()
    {
        var fake = new FakeTransferClient();
        // 10000 bytes with a 1-byte part would need 10000 parts (== MaxUploadParts),
        // so ApplySource must grow the part size to 2 bytes → 5000 parts.
        var data = RandomBytes(10000);
        var uploader = new Uploader(fake, o => { o.PartSize = 1; o.ParallelNum = 4; });

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new MemoryStream(data));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(5000, fake.UploadPartCount);
        Assert.True(fake.UploadPartCount <= 10000); // never exceeds MaxUploadParts
        Assert.Equal(data, fake.GetStored(Bucket, Key));
    }

    // --- Non-seekable (unknown length) streams ---

    /// <summary>A forward-only stream that serves at most <c>maxChunk</c> bytes per read.</summary>
    [Fact]
    public async Task TestUploadResumeProgressContinuity()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024); // 4 parts at 100 KiB
        var path = NewTempFile(data);
        var cpDir = Path.Combine(Path.GetTempPath(), "ossuppg-" + Guid.NewGuid());
        Directory.CreateDirectory(cpDir);
        try
        {
            await LeaveCheckpointAfterTwoParts(fake, path, cpDir); // 200 KiB uploaded

            var callbacks = new List<(long Increment, long Current, long Total)>();
            var req = new PutObjectRequest
            {
                Bucket = Bucket,
                Key = Key,
                ProgressFn = (increment, current, total) =>
                {
                    lock (callbacks) callbacks.Add((increment, current, total));
                }
            };
            var result = await ResumeUploader(fake, cpDir).UploadFileAsync(req, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
            lock (callbacks)
            {
                Assert.NotEmpty(callbacks);
                // The resumed pass reports the already-uploaded prefix first,
                // then only the remaining bytes; the total stays the file size.
                Assert.Equal((200L * 1024, 200L * 1024, 350L * 1024), callbacks[0]);
                Assert.Equal(350L * 1024, callbacks[callbacks.Count - 1].Current);
                Assert.Equal(350L * 1024, callbacks.Sum(c => c.Increment));
                Assert.All(callbacks, c => Assert.Equal(350L * 1024, c.Total));
            }
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cpDir, true);
        }
    }

    [Fact]
    public async Task TestUploadResumeZeroCompletedParts()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024);
        var path = NewTempFile(data);
        var cpDir = Path.Combine(Path.GetTempPath(), "ossupzp-" + Guid.NewGuid());
        Directory.CreateDirectory(cpDir);
        try
        {
            // The first part fails: the checkpoint anchors the uploadId with zero parts.
            fake.OnUploadPart = _ => new InvalidOperationException("part boom");
            var uploader = new Uploader(fake, o =>
            {
                o.PartSize = 100 * 1024;
                o.ParallelNum = 1;
                o.EnableCheckpoint = true;
                o.CheckpointDir = cpDir;
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                uploader.UploadFileAsync(new PutObjectRequest { Bucket = Bucket, Key = Key }, path));
            Assert.Equal(1, fake.InitiateCount);
            Assert.Equal(0, fake.AbortCount); // checkpoint mode keeps the upload for resume
            Assert.NotEmpty(Directory.GetFiles(cpDir, "*.ucp"));

            // Resume with zero completed parts: ListParts returns nothing and the
            // whole file is uploaded under the same uploadId.
            fake.OnUploadPart = null;
            var result = await ResumeUploader(fake, cpDir).UploadFileAsync(
                new PutObjectRequest { Bucket = Bucket, Key = Key }, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake.InitiateCount); // no second initiate
            Assert.True(fake.ListPartsCount >= 1);
            Assert.Equal(1, fake.CompleteCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
            Assert.Empty(Directory.GetFiles(cpDir, "*.ucp"));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cpDir, true);
        }
    }

    [Fact]
    public async Task TestUploadCancellationAborts()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024);
        var path = NewTempFile(data);
        try
        {
            var cts = new CancellationTokenSource();
            var uploader = new Uploader(fake, o =>
            {
                o.PartSize = 100 * 1024;
                o.ParallelNum = 1;
            });
            // Cancel while part 2 is in flight and fail that part with OCE, as a real
            // HTTP layer would when it observes the cancelled token. Setting the part
            // error before the semaphore is released guarantees the producer stops
            // dispatching, so the abort cleanup path is exercised deterministically.
            // (Cancelling the token alone races with SemaphoreSlim.Release: the
            // producer may slip through one more iteration and Task.Run(ct) then
            // yields an already-canceled task, which Task.WhenAll rethrows before
            // the abort block runs.)
            fake.OnUploadPart = r =>
            {
                if (r.PartNumber == 2)
                {
                    cts.Cancel();
                    return new OperationCanceledException();
                }
                return null;
            };
            var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                uploader.UploadFileAsync(req, path, null, cts.Token));

            Assert.Equal(1, fake.AbortCount); // parts cleaned up on cancellation
            Assert.Equal(0, fake.CompleteCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestUploadForwardsRequestPayer()
    {
        var fake = new FakeTransferClient();
        var data = RandomBytes(350 * 1024);
        var path = NewTempFile(data);
        try
        {
            var uploader = new Uploader(fake, o =>
            {
                o.PartSize = 100 * 1024;
                o.ParallelNum = 1;
            });
            var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
            req.Headers["x-oss-request-payer"] = "requester";
            var result = await uploader.UploadFileAsync(req, path);

            Assert.Equal(200, result.StatusCode);
            Assert.Equal("requester", fake.InitiateRequests[0].Headers["x-oss-request-payer"]);
            Assert.Equal(4, fake.UploadPartRequests.Count);
            foreach (var up in fake.UploadPartRequests)
                Assert.Equal("requester", up.Headers["x-oss-request-payer"]);
            Assert.Equal("requester", fake.CompleteRequests[0].Headers["x-oss-request-payer"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestUploadInvalidPartSizeAndParallelNormalized()
    {
        // Zero values fall back to the defaults: default+100 bytes must produce
        // exactly two parts at the default part size.
        var fake = new FakeTransferClient();
        var data = RandomBytes((int)Defaults.DefaultUploadPartSize + 100);
        var path = NewTempFile(data);
        try
        {
            var result = await new Uploader(fake).UploadFileAsync(
                new PutObjectRequest { Bucket = Bucket, Key = Key }, path,
                o => { o.PartSize = 0; o.ParallelNum = 0; });

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake.InitiateCount);
            Assert.Equal(2, fake.UploadPartCount);
            Assert.Equal(1, fake.CompleteCount);
            Assert.Equal(data, fake.GetStored(Bucket, Key));
        }
        finally
        {
            File.Delete(path);
        }

        // Negative values also normalize; a small file then goes through PutObject.
        var fake2 = new FakeTransferClient();
        var small = RandomBytes(10);
        var path2 = NewTempFile(small);
        try
        {
            var result = await new Uploader(fake2).UploadFileAsync(
                new PutObjectRequest { Bucket = Bucket, Key = Key }, path2,
                o => { o.PartSize = -1; o.ParallelNum = -3; });

            Assert.Equal(200, result.StatusCode);
            Assert.Equal(1, fake2.PutObjectCount);
            Assert.Equal(0, fake2.InitiateCount);
            Assert.Equal(small, fake2.GetStored(Bucket, Key));
        }
        finally
        {
            File.Delete(path2);
        }
    }

    private sealed class NonSeekableStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _pos;

        public NonSeekableStream(byte[] data, int maxChunk = 7 * 1024)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, _maxChunk), _data.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TestUploadStreamNonSeekableMultiPart()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => { o.PartSize = 100 * 1024; o.ParallelNum = 1; });
        var data = RandomBytes(350 * 1024); // 4 parts (100,100,100,50), served in 7 KiB chunks

        long lastTotal = 0;
        long lastTransferred = 0;
        var req = new PutObjectRequest
        {
            Bucket = Bucket,
            Key = Key,
            ProgressFn = (increment, transferred, total) =>
            {
                lastTransferred = transferred;
                lastTotal = total;
            }
        };
        var result = await uploader.UploadStreamAsync(req, new NonSeekableStream(data));

        Assert.Equal(200, result.StatusCode);
        Assert.NotNull(result.UploadId);
        Assert.Equal(0, fake.PutObjectCount); // unknown length never takes the single-put path
        Assert.Equal(1, fake.InitiateCount);
        Assert.Equal(4, fake.UploadPartCount);
        Assert.Equal(1, fake.CompleteCount);
        Assert.Equal(data, fake.GetStored(Bucket, Key));
        Assert.Equal(data.Length, lastTransferred);
        Assert.Equal(-1, lastTotal); // total size is unknown
    }

    [Fact]
    public async Task TestUploadStreamNonSeekableSmallDataUsesMultipart()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);
        var data = RandomBytes(10);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new NonSeekableStream(data));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(0, fake.PutObjectCount);
        Assert.Equal(1, fake.UploadPartCount); // one short part, then a zero read ends the stream
        Assert.Equal(1, fake.CompleteCount);
        Assert.Equal(data, fake.GetStored(Bucket, Key));
    }

    [Fact]
    public async Task TestUploadStreamNonSeekableEmpty()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => o.PartSize = 100 * 1024);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        var result = await uploader.UploadStreamAsync(req, new NonSeekableStream(Array.Empty<byte>()));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(0, fake.UploadPartCount); // the first read returns 0
        Assert.Equal(1, fake.CompleteCount);
        Assert.Equal(Array.Empty<byte>(), fake.GetStored(Bucket, Key));
    }

    [Fact]
    public async Task TestUploadStreamNonSeekablePartFailureAborts()
    {
        var fake = new FakeTransferClient { OnUploadPart = _ => new InvalidOperationException("boom") };
        var uploader = new Uploader(fake, o => { o.PartSize = 100 * 1024; o.ParallelNum = 1; });

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadStreamAsync(req, new NonSeekableStream(RandomBytes(350 * 1024))));
        Assert.Equal(0, fake.CompleteCount);
        Assert.Equal(1, fake.AbortCount);
    }

    [Fact]
    public async Task TestUploadStreamPartSizeOver2GiBNotSupported()
    {
        var fake = new FakeTransferClient();
        var uploader = new Uploader(fake, o => o.PartSize = (long)int.MaxValue + 1);

        var req = new PutObjectRequest { Bucket = Bucket, Key = Key };
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            uploader.UploadStreamAsync(req, new NonSeekableStream(RandomBytes(1024))));
    }
}
