using System.IO;
using System.Security.Cryptography;

namespace NexusPdf.Setup;

internal sealed class PackageIntegrityException()
    : IOException("The installation package is incomplete or damaged. Download the installer again.");

internal static class PackageIntegrity
{
    // Hash the bytes on disk, including the cabinet streams, before Windows Installer
    // can remove a previous release. This checks for accidental corruption, not identity.
    internal static void ExtractChecked(Stream source, string path, string? expectedHash)
    {
        if (expectedHash is not { Length: 64 }) throw new PackageIntegrityException();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.SequentialScan);
        source.CopyTo(output);
        output.Flush(flushToDisk: true);
        output.Position = 0;
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(output)), expectedHash,
                StringComparison.OrdinalIgnoreCase))
            throw new PackageIntegrityException();
    }

    internal static bool HasCabinetError(string path)
    {
        try
        {
            // MSI logs contain both localized messages and language-neutral diagnostic codes.
            return File.ReadLines(path).Any(line =>
                line.Contains("1: 1335 2:", StringComparison.Ordinal) ||
                line.Contains("Error 1335.", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
