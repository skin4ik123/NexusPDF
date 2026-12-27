using NexusPdf.Imaging;
using NexusPdf.Application;

namespace NexusPdf.UnitTests;

public class RecoveryAndMaskTests
{
    [Fact]
    public async Task ResumeChecksBothFilesSettingsAndWorkerOwnership()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string FileAt(string name) => Path.Combine(root.FullName, name);
            var input = FileAt("original.pdf");
            var second = FileAt("second.pdf");
            var copy = FileAt("copy.pdf");
            var job = new WorkspaceJob([input, second], root.FullName, "scratch1", Compress: true,
                ResumeId: Guid.NewGuid().ToString("N"));
            var path = FileAt(job.ResumeId + ".json");
            File.WriteAllText(input, "source");
            File.WriteAllText(copy, "copy");
            var hash = await WorkspaceRecovery.FingerprintAsync(input, default);
            using (var work = WorkspaceRecovery.Open(root.FullName, job))
            {
                await work.CommitAsync(input, hash, copy);
                Assert.ThrowsAny<IOException>(() => WorkspaceRecovery.Open(root.FullName, job));
            }
            Assert.Throws<InvalidDataException>(() => WorkspaceRecovery.Open(root.FullName, job with { Ocr = true }));
            Assert.Throws<InvalidDataException>(() => WorkspaceRecovery.Open(root.FullName, job with { Files = [second, input] }));
            using (var next = WorkspaceRecovery.Open(root.FullName, job with { TaskFolder = "scratch2" }))
            {
                Assert.Equal(copy, (await next.MatchAsync(input, hash, default))?.Output);
                Assert.Null(await next.MatchAsync(second, hash, default));
                File.WriteAllText(input, "changed");
                Assert.Null(await next.MatchAsync(input, await WorkspaceRecovery.FingerprintAsync(input, default), default));
                File.WriteAllText(copy, "other");
                Assert.Null(await next.MatchAsync(input, hash, default));
                File.Delete(copy);
                Assert.Null(await next.MatchAsync(input, hash, default));
                next.Complete();
                Assert.False(File.Exists(path));
            }
            File.WriteAllText(path, "{}");
            Assert.Throws<InvalidDataException>(() => WorkspaceRecovery.Read(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AsymmetricTrimPreservesThePositionOfEveryInkPixel()
    {
        var raw = new byte[100 * 60 * 4];
        raw[(29 * 100 + 94) * 4 + 3] = 142;
        var result = InkOnPaper.Prepare(raw, 100, 60, false, 0, true, null);
        Assert.Equal(92, result.TrimX);
        Assert.Equal(27, result.TrimY);
        Assert.Equal(142, result.Pixels[((29 - result.TrimY) * result.Width + 94 - result.TrimX) * 4 + 3]);
    }

    [Fact]
    public void RestoreOnlyWherePaintedDoesNotBringPaperBackOrLoseAlpha()
    {
        byte[] source = Enumerable.Repeat((byte)255, 8*8*4).ToArray();
        source[0] = source[4*6] = 239;
        source[3] = 128;
        source[4*60] = 0;
        var orig = source.ToArray();
        var result = InkOnPaper.Prepare(source, 8, 8, true, 20, false, null,
            marks: [new(0,0,1,true), new(4,7,1,false)]);
        Assert.InRange(result.Pixels[3], 1, 16);
        Assert.Equal(0, result.Pixels[7]);
        Assert.Equal(0, result.Pixels[6*4+3]);
        Assert.Equal(0, result.Pixels[60*4+3]);
        Assert.Equal(orig, source);
        Assert.Equal(0, InkOnPaper.Prepare(source, 8, 8, true, 20, true, null,
            marks: [new(0,0,1,true), new(0,0,1,false), new(4,7,1,false)]).Width);
    }
}
