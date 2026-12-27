using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPdf.Application;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Cli;

/// <summary>One independent index shard per PDF. Queries touch no PDF content.
/// Regeneration replaces only changed shards. Page numbers stay one-based.</summary>
internal static class ArchiveIndex
{
    private sealed record Header(long Size, long Modified, string Ocr, int Pages);
    private sealed record Page(int Number, string Text);

    private static string Key(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));

    private static void WritePages(BinaryWriter writer, List<Page> pages)
    {
        if (pages.Count == 0) return;
        using var buffer = new MemoryStream();
        using (var pack = new GZipStream(buffer, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(pack, pages);
        UserBlocks.Write(writer, buffer.ToArray());
        pages.Clear();
    }

    private static Header ReadHeader(BinaryReader reader) =>
        JsonSerializer.Deserialize<Header>(UserBlocks.Read(reader)) ?? throw new InvalidDataException();

    internal static async Task RunAsync(IPdfRenderEngine engine, WorkspaceJob job, Func<OcrService> ocr,
        Action<WorkspaceEvent> send, CancellationToken ct)
    {
        var root = Path.GetFullPath(job.Files.Single());
        var folder = Path.Combine(AppPaths.Root, "Archive", Key(Path.TrimEndingDirectorySeparator(root)));
        bool search = job.Action == "search";
        if (job.Action == "forget")
        {
            if (Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "*.nxi")) File.Delete(file);
            send(new("Cleared", root));
            return;
        }
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        if (search && !Directory.Exists(folder)) { send(new("NoIndex", root)); return; }
        Directory.CreateDirectory(folder);
        var query = ArchiveText.Normalize(job.Query);
        if (search && query.Length == 0) throw new ArgumentException(nameof(job.Query));
        int total = 0, updated = 0, hits = 0, stale = 0;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden,
            MatchCasing = MatchCasing.CaseInsensitive };
        foreach (var file in Directory.EnumerateFiles(root, "*.pdf", options))
        {
            ct.ThrowIfCancellationRequested();
            if (file.StartsWith(AppPaths.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            string path = Path.Combine(folder, Key(file) + ".nxi");
            known.Add(path);
            total++;
            if (total == 1 || total % 20 == 0) send(new("Progress", file, total));
            try
            {
                var info = new FileInfo(file);
                string ocrId = job.Ocr ? job.Engine + "/" + job.Language : "";
                if (File.Exists(path))
                {
                    try
                    {
                        using var reader = new BinaryReader(File.OpenRead(path));
                        var header = ReadHeader(reader);
                        if (header.Size == info.Length && header.Modified == info.LastWriteTimeUtc.Ticks &&
                            (search || ocrId == header.Ocr))
                        {
                            if (!search) continue;
                            while (reader.BaseStream.Position < reader.BaseStream.Length)
                            {
                                ct.ThrowIfCancellationRequested();
                                using var pack = new GZipStream(new MemoryStream(UserBlocks.Read(reader)), CompressionMode.Decompress);
                                var pages = JsonSerializer.Deserialize<List<Page>>(pack) ?? throw new InvalidDataException();
                                foreach (var p in pages)
                                {
                                    if (ArchiveText.Excerpt(p.Text, query) is not { } excerpt) continue;
                                    send(new("Hit", file, p.Number, excerpt));
                                    if (++hits == 500) { send(new("Limit", root, hits)); return; }
                                }
                            }
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or EndOfStreamException)
                    { /* Rebuild on update. A search never mutates a shard. */ }
                }
                if (search) { stale++; continue; }
                long bytes = info.Length, modified = info.LastWriteTimeUtc.Ticks;
                await using var document = await OpenedDocument.OpenAsync(engine, file, null, ct);
                var handle = document.PrimaryHandle;
                if ((await handle.GetMetadataAsync(ct)).IsEncrypted) { send(new("Protected", file)); continue; }
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var writer = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write)))
                    {
                        UserBlocks.Write(writer, JsonSerializer.SerializeToUtf8Bytes(
                            new Header(bytes, modified, ocrId, handle.Info.PageCount)));
                        var pages = new List<Page>();
                        int chars = 0;
                        for (int i = 0; i < handle.Info.PageCount; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            string text = await handle.GetPageTextAsync(i, ct);
                            if (job.Ocr && string.IsNullOrWhiteSpace(text))
                            {
                                var words = await ocr().RecognizePageWordsAsync(document, i, ct);
                                text = string.Join(" ", words.Select(w => w.Text));
                            }
                            if (text.Length > 2_000_000) throw new InvalidDataException("Page text exceeds index limit");
                            pages.Add(new(i + 1, ArchiveText.Normalize(text)));
                            chars += text.Length;
                            if (chars >= 256_000 || pages.Count >= 64) { WritePages(writer, pages); chars = 0; }
                        }
                        WritePages(writer, pages);
                        writer.Flush();
                        ((FileStream)writer.BaseStream).Flush(true);
                    }
                    info.Refresh();
                    if (bytes != info.Length || modified != info.LastWriteTimeUtc.Ticks) throw new IOException(file);
                    ct.ThrowIfCancellationRequested();
                    File.Move(temp, path, true);
                    updated++;
                }
                finally { File.Delete(temp); }
            }
            catch (PdfPasswordRequiredException) { send(new("Protected", file)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { send(new("Error", file, Detail: ex.Message)); }
        }
        if (!search)
            foreach (var cached in Directory.EnumerateFiles(folder, "*.nxi"))
                if (!known.Contains(cached)) File.Delete(cached);
        if (stale > 0) send(new("Stale", root, stale));
        send(new(search ? "Hits" : "Indexed", root, search ? hits : updated, Size: total));
    }
}
