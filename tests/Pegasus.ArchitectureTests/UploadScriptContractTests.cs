using System.Text.RegularExpressions;
using Pegasus.Core.Intake;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// Keeps <c>upload.js</c>'s client-side extension filter aligned with the
/// upload picker's <c>accept</c> list and <see cref="IntakeUploadFilePolicy"/>,
/// including case-insensitive matching for upper-case file names.
/// </summary>
public sealed class UploadScriptContractTests
{
    private static readonly string[] ExpectedExtensions =
    [
        ".jpg", ".jpeg", ".png", ".pdf", ".doc", ".docx", ".odt", ".eml", ".msg", ".mp4", ".mov"
    ];

    private static readonly string[] RejectedExtensions =
    [
        ".exe", ".zip", ".txt", ".ods"
    ];

    [Fact]
    public void UploadScriptExtensionFilterMatchesEveryPickerExtensionCaseInsensitively()
    {
        var script = Read("src/Pegasus.Web/wwwroot/js/upload.js");
        var match = Regex.Match(script, @"var accepted = /(.+)/([a-z]*);", RegexOptions.CultureInvariant);

        Assert.True(match.Success, "upload.js has no accepted extension regex.");
        Assert.Contains("i", match.Groups[2].Value, StringComparison.Ordinal);

        var accepted = new Regex(
            match.Groups[1].Value,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        foreach (var extension in ExpectedExtensions)
        {
            Assert.NotNull(IntakeUploadFilePolicy.MediaTypeFor("sample" + extension));
            Assert.Matches(accepted, "sample" + extension);
            Assert.Matches(accepted, "SAMPLE" + extension.ToUpperInvariant());
        }

        foreach (var extension in RejectedExtensions)
        {
            Assert.DoesNotMatch(accepted, "sample" + extension);
            Assert.DoesNotMatch(accepted, "SAMPLE" + extension.ToUpperInvariant());
        }
    }

    [Fact]
    public void UploadPickerAcceptAttributeCoversEveryScriptExtensionAndOdtMediaType()
    {
        var picker = Read("src/Pegasus.Web/Pages/Shared/_UploadPicker.cshtml");
        var accept = Regex.Match(picker, @"accept=""([^""]+)""", RegexOptions.CultureInvariant);

        Assert.True(accept.Success, "_UploadPicker.cshtml has no accept attribute.");
        var tokens = accept.Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var extension in ExpectedExtensions)
        {
            Assert.Contains(extension, tokens, StringComparer.OrdinalIgnoreCase);
        }

        Assert.Contains(IntakeUploadFilePolicy.OdtMediaType, tokens, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void UploadStatusUpdateNeverOverwritesADuplicateNoticeOrAnOmittedLabel()
    {
        var script = Read("src/Pegasus.Web/wwwroot/js/upload.js");
        var review = Read("src/Pegasus.Web/Pages/Shared/_UploadReview.cshtml");

        Assert.Contains("if (!member || !member.id || !member.label) { return; }", script, StringComparison.Ordinal);
        Assert.Contains("cell.hasAttribute('data-upload-file-notice')", script, StringComparison.Ordinal);
        Assert.Contains("data-upload-file-notice", review, StringComparison.Ordinal);
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.Find(), relativePath));
}
