using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NexusPdf.Infrastructure;

public sealed record VersionEntry(string Path, string Name, DateTime CreatedUtc, long Bytes, bool Automatic);

/// <summary>Snapshots belong to the current Windows account. An entry becomes
/// visible only after the complete encrypted file has been flushed and renamed.</summary>
[SupportedOSPlatform("windows")]
public static class LocalVersions
{
    private const int Block = 1024 * 1024;
    public const long MaxBytes = 256L * Block;
    private static string Store => System.IO.Path.Combine(AppPaths.RecoveryDir, "Versions");
    private sealed record Header(string Name, long Bytes, DateTime Utc, bool Auto, string Hash);

    private static Header ReadHeader(BinaryReader reader)
    {
        var h = JsonSerializer.Deserialize<Header>(UserBlocks.Read(reader)) ?? throw new InvalidDataException();
        if (h.Bytes is <= 0 or > MaxBytes || string.IsNullOrWhiteSpace(h.Name) ||
            h.Name != System.IO.Path.GetFileName(h.Name)) throw new InvalidDataException();
        return h;
    }

    public static IReadOnlyList<VersionEntry> List()
    {
        if (!Directory.Exists(Store)) return [];
        var result = new List<VersionEntry>();
        foreach (var file in Directory.EnumerateFiles(Store, "*.nxv"))
        {
            try
            {
                using var reader = new BinaryReader(File.OpenRead(file));
                var h = ReadHeader(reader);
                result.Add(new(file, h.Name, h.Utc, h.Bytes, h.Auto));
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or InvalidDataException)
            { /* A damaged version must not hide other documents. */ }
        }
        return result.OrderByDescending(x => x.CreatedUtc).ToArray();
    }

    public static void Save(string source, string document, Guid session, bool automatic)
    {
        Directory.CreateDirectory(Store);
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document.ToUpperInvariant())));
        var file = System.IO.Path.Combine(Store, $"{id}-{session:N}-{(automatic ? "auto" : "manual")}-{Guid.NewGuid():N}.nxv");
        var tmp = file + ".tmp";
        try
        {
            using var pdf = File.OpenRead(source);
            if (pdf.Length is <= 0 or > MaxBytes) throw new InvalidDataException("256 MB");
            var header = new Header(System.IO.Path.GetFileName(document), pdf.Length, DateTime.UtcNow, automatic,
                Convert.ToHexString(SHA256.HashData(pdf)));
            pdf.Position = 0;
            using (var writer = new BinaryWriter(new FileStream(tmp, FileMode.CreateNew, FileAccess.Write)))
            {
                UserBlocks.Write(writer, JsonSerializer.SerializeToUtf8Bytes(header));
                byte[] buffer = new byte[Block];
                while (pdf.Position < pdf.Length)
                {
                    int length = (int)Math.Min(pdf.Length - pdf.Position, Block);
                    pdf.ReadExactly(buffer.AsSpan(0, length));
                    UserBlocks.Write(writer, length == Block ? buffer : buffer[..length]);
                }
                writer.Flush();
                ((FileStream)writer.BaseStream).Flush(true);
            }
            File.Move(tmp, file);
            Prune();
        }
        finally { File.Delete(tmp); }
    }

    public static void Restore(VersionEntry entry, string output)
    {
        var tmp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var reader = new BinaryReader(File.OpenRead(entry.Path));
            var header = ReadHeader(reader);
            using (var pdf = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                while (pdf.Position < header.Bytes) pdf.Write(UserBlocks.Read(reader));
                pdf.Flush(true);
                pdf.Position = 0;
                if (pdf.Length != header.Bytes || Convert.ToHexString(SHA256.HashData(pdf)) != header.Hash)
                    throw new InvalidDataException();
            }
            File.Move(tmp, output);
        }
        finally { File.Delete(tmp); }
    }

    public static void Discard(Guid session)
    {
        if (!Directory.Exists(Store)) return;
        foreach (var path in Directory.EnumerateFiles(Store, $"*-{session:N}-auto-*.nxv")) File.Delete(path);
    }

    public static void Prune()
    {
        if (!Directory.Exists(Store)) return;
        var counts = new Dictionary<string, int>();
        long total = 0;
        foreach (var f in new DirectoryInfo(Store).EnumerateFiles("*.nxv").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            var id = f.Name.Split('-')[0];
            counts.TryGetValue(id, out int n);
            if (n >= 5 || f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14) || total + f.Length > 1024L * Block)
            {
                try { f.Delete(); } catch (IOException) { }
            }
            else { total += f.Length; counts[id] = n + 1; }
        }
    }
}
