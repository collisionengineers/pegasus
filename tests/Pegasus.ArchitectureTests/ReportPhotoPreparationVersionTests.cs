using System.Security.Cryptography;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// A report's kept print picture is named by, among other things, the
/// preparation's own version, which is raised by hand when a change to the
/// preparation changes what a picture comes out as. These pin the
/// preparation file's bytes, so no change to it lands without someone
/// deciding whether that version must be raised.
/// </summary>
public sealed class ReportPhotoPreparationVersionTests
{
    /// <summary>
    /// The SHA-256, lower-case hex, of the preparation file as
    /// <see cref="Normalized"/> gives it.
    /// </summary>
    private const string PinnedSha256 = "af422790ed23c12bb6d5bdf1cf4e66f247afecdeb0312162f7db19a0bf155c6f";

    [Fact]
    public void ThePhotoPreparationIsTheOneItsVersionWasLastSetFor()
    {
        var bytes = File.ReadAllBytes(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Infrastructure", "Reports", "ReportPhotoPreparation.cs"));

        var actual = Convert.ToHexStringLower(SHA256.HashData(Normalized(bytes)));

        if (!string.Equals(PinnedSha256, actual, StringComparison.Ordinal))
        {
            Assert.Fail(
                "src/Pegasus.Infrastructure/Reports/ReportPhotoPreparation.cs has changed. If the change alters "
                + "what a report picture comes out as (its pixels or its JPEG bytes), raise PrintPictureVersion "
                + "in that file, so no report prints a picture kept before the change. Then set PinnedSha256 in "
                + $"this test to {actual}.");
        }
    }

    /// <summary>
    /// The file's bytes as the checkout's line endings cannot change them: a
    /// leading UTF-8 byte-order mark left out and every CRLF read as LF.
    /// </summary>
    private static byte[] Normalized(byte[] bytes)
    {
        ReadOnlySpan<byte> byteOrderMark = [0xEF, 0xBB, 0xBF];
        var content = bytes.AsSpan();
        if (content.StartsWith(byteOrderMark))
        {
            content = content[byteOrderMark.Length..];
        }
        var normalized = new List<byte>(content.Length);
        for (var index = 0; index < content.Length; index++)
        {
            if (content[index] == (byte)'\r' && index + 1 < content.Length && content[index + 1] == (byte)'\n')
            {
                continue;
            }
            normalized.Add(content[index]);
        }
        return [.. normalized];
    }
}
