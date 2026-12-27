using System.Security.Cryptography;
using System.Text;
using NexusPdf.Setup;
using Xunit;

namespace NexusPdf.UnitTests;

public sealed class PackageIntegrityTests
{
    [Fact]
    public void Msi_is_checked_after_copy_and_a_single_changed_byte_stops_setup()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var source = new byte[262155];
            var expected = Convert.ToHexString(SHA256.HashData(source));
            var path = Path.Combine(dir.FullName, "sample.msi");
            PackageIntegrity.ExtractChecked(new MemoryStream(source), path, expected);
            Assert.Equal(source, File.ReadAllBytes(path));
            File.Delete(path);
            source[131072] ^= 1;
            Assert.Throws<PackageIntegrityException>(() =>
                PackageIntegrity.ExtractChecked(new MemoryStream(source), path, expected));
            File.Delete(path);
            Assert.Throws<PackageIntegrityException>(() =>
                PackageIntegrity.ExtractChecked(new MemoryStream(source), path, null));
            Assert.False(File.Exists(path));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Distinguish_cabinet_errors_from_generic_install_failure_in_utf16_logs()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "MainEngineThread is returning 1603", Encoding.Unicode);
            Assert.False(PackageIntegrity.HasCabinetError(path));
            File.AppendAllText(path, "\r\nMSI (s): Note: 1: 1335 2: cab3.cab", Encoding.Unicode);
            Assert.True(PackageIntegrity.HasCabinetError(path));
        }
        finally { File.Delete(path); }
        Assert.False(PackageIntegrity.HasCabinetError(path));
    }
}
