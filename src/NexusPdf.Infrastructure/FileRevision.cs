namespace NexusPdf.Infrastructure;

/// <summary>Optimistic conflict detection for externally replaced PDFs, including a deleted file.</summary>
public readonly record struct FileRevision(bool Exists, long Length, DateTime ModifiedUtc)
{
    public static FileRevision Read(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new(true, info.Length, info.LastWriteTimeUtc) : default;
    }

    public void AssertUnchanged(string path)
    {
        if (Read(path) != this)
            throw new SaveFailedException(SaveFailure.FileChanged, path);
    }
}
