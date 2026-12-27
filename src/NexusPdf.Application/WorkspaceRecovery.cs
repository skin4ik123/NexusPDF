using System.Security.Cryptography;
using System.Text.Json;

namespace NexusPdf.Application;

// The journal contains settings, local paths and file digests only. A file is
// considered complete after publication, never when the worker merely starts it.
public sealed class WorkspaceRecovery : IDisposable
{
    public sealed record Checkpoint(string Input, string SourceHash, string Output, string OutputHash);
    public sealed record State(WorkspaceJob Job, Dictionary<string, Checkpoint> Completed);
    private readonly FileStream _guard;
    private readonly string _path;
    private readonly State _state;
    private WorkspaceRecovery(string path, State state, FileStream guard) =>
        (_path, _state, _guard) = (path, state, guard);

    public static State Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var state = JsonSerializer.Deserialize<State>(stream);
        if (state is not { Job: { Files.Length: > 0, Merge: false, Action: "process" }, Completed: not null }
            || !Guid.TryParseExact(state.Job.ResumeId, "N", out _)
            || state.Job.ResumeId != Path.GetFileNameWithoutExtension(path)
            || !Path.IsPathFullyQualified(state.Job.Output ?? "")
            || state.Job.Files.Any(f => !Path.IsPathFullyQualified(f ?? ""))
            || state.Completed.Any(kv => kv.Value is not { SourceHash.Length: 64, OutputHash.Length: 64 }
                || kv.Key != kv.Value.Input || !Path.IsPathFullyQualified(kv.Value.Output ?? "")))
            throw new InvalidDataException();
        return state;
    }

    public static WorkspaceRecovery Open(string root, WorkspaceJob job)
    {
        if (!Guid.TryParseExact(job.ResumeId, "N", out _) || job.Merge || job.Action != "process")
            throw new ArgumentException(nameof(job));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, job.ResumeId + ".json");
        var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 256, FileOptions.DeleteOnClose);
        try
        {
            var expected = job with { TaskFolder = "" };
            var state = new State(expected, new());
            if (File.Exists(path))
            {
                state = Read(path);
                if ((state.Job with { Files = expected.Files }) != expected ||
                    !state.Job.Files.SequenceEqual(job.Files, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("Job settings have changed.");
            }
            var journal = new WorkspaceRecovery(path, state, guard);
            journal.Save();
            return journal;
        }
        catch { guard.Dispose(); throw; }
    }

    public static async Task<string> FingerprintAsync(string path, CancellationToken ct)
    {
        await using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await FingerprintAsync(src, ct).ConfigureAwait(false);
    }

    public static async Task<string> FingerprintAsync(Stream stream, CancellationToken ct) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));

    public async Task<Checkpoint?> MatchAsync(string source, string hash, CancellationToken ct)
    {
        if (!_state.Completed.TryGetValue(source, out var previous) || previous.SourceHash != hash ||
            previous.Input != source || !File.Exists(previous.Output)) return null;
        return await FingerprintAsync(previous.Output, ct).ConfigureAwait(false) == previous.OutputHash ? previous : null;
    }

    public async Task CommitAsync(string input, string sourceHash, string target)
    {
        // A cooperative stop received during publication still records the copy.
        string result = await FingerprintAsync(target, CancellationToken.None).ConfigureAwait(false);
        _state.Completed[input] = new(input, sourceHash, target, result);
        Save();
    }

    private void Save()
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, _state);
                file.Flush(true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Complete() => File.Delete(_path);
    public void Dispose() => _guard.Dispose();
}
