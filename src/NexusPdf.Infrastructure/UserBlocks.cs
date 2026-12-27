using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace NexusPdf.Infrastructure;

/// <summary>Local-only caches protected by the Windows account. Bounded records
/// avoid loading a document or a complete archive into memory.</summary>
[SupportedOSPlatform("windows")]
public static class UserBlocks
{
    public static void Write(BinaryWriter writer, byte[] bytes)
    {
        var data = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        writer.Write(data.Length);
        writer.Write(data);
    }

    public static byte[] Read(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length is < 1 or > 32 * 1024 * 1024) throw new InvalidDataException();
        var data = reader.ReadBytes(length);
        if (data.Length != length) throw new EndOfStreamException();
        return ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
    }
}
