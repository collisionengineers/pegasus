using Pegasus.Core.Address;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Core.Tests.Qdos;

public sealed class QdosBoundaryContractTests
{
    /// <summary>
    /// The Principal API's decoded envelope is 30 MiB across files, with a
    /// separate 10 MiB ceiling on each file.
    /// </summary>
    [Fact]
    public void ThePrincipalApiEnvelopeBoundsEveryFileItCarries()
    {
        Assert.Equal(30 * 1024 * 1024, IntakeEnvelopeLimits.MaximumPrincipalApiEnvelopeLength);
        Assert.True(
            IntakeEnvelopeLimits.MaximumPrincipalApiFileLength
                <= IntakeEnvelopeLimits.MaximumPrincipalApiEnvelopeLength,
            "A single Principal API file may never be allowed past the envelope.");

        // One file inside the per-file cap is accepted; a batch past 30 MiB
        // is refused as an envelope failure.
        PrincipalSubmissionPolicy.RequireEnvelope([PrincipalFile(0, 1024)]);

        // Four files, each well inside the per-file bound, still sum past the
        // envelope: the envelope is enforced on the batch as well as on one
        // file.
        var overEnvelope = Enumerable
            .Range(0, 4)
            .Select(ordinal => PrincipalFile(ordinal, 8 * 1024 * 1024))
            .ToArray();
        Assert.All(
            overEnvelope,
            file => Assert.True(
                file.Content.Length <= IntakeEnvelopeLimits.MaximumPrincipalApiFileLength,
                "Each file must be inside the per-file bound, or this proves "
                    + "the per-file check rather than the envelope."));
        Assert.True(
            overEnvelope.Sum(file => (long)file.Content.Length)
                > IntakeEnvelopeLimits.MaximumPrincipalApiEnvelopeLength,
            "The fixture must exceed the envelope for this to prove anything.");
        var refused = Assert.Throws<PrincipalSubmissionException>(
            () => PrincipalSubmissionPolicy.RequireEnvelope(overEnvelope));
        Assert.Equal(PrincipalSubmissionError.EnvelopeExceeded, refused.Error);
    }

    /// <summary>
    /// The Principal API per-file bound at the limit and one byte past it. The
    /// manual channel's 100 MB cap does not reach this channel: a file that
    /// the staff form would accept is refused here (C07 item 5).
    /// </summary>
    [Fact]
    public void ThePrincipalApiPerFileBoundAcceptsItsLimitAndRefusesOneByteMore()
    {
        PrincipalSubmissionPolicy.RequireEnvelope(
            [PrincipalFile(0, IntakeEnvelopeLimits.MaximumPrincipalApiFileLength)]);

        var overTheLimit = Assert.Throws<PrincipalSubmissionException>(
            () => PrincipalSubmissionPolicy.RequireEnvelope(
                [PrincipalFile(0, IntakeEnvelopeLimits.MaximumPrincipalApiFileLength + 1)]));
        Assert.Equal(PrincipalSubmissionError.EnvelopeExceeded, overTheLimit.Error);

        Assert.True(
            IntakeEnvelopeLimits.MaximumContentLength
                > IntakeEnvelopeLimits.MaximumPrincipalApiFileLength,
            "This test only means something while the manual per-file cap is "
                + "the larger of the two.");
    }

    private static PrincipalSubmissionFile PrincipalFile(int ordinal, int length) => new(
        $"files[{ordinal}]",
        $"principal-file:{ordinal}",
        $"provider-{ordinal:00}.pdf",
        "application/pdf",
        new byte[length]);

    [Fact]
    public void InspectionAddressPolicyRejectsTransportMetadataAndRetainsContradictoryContent()
    {
        var transportOnly = Ext18InspectionAddressPolicy.Evaluate(
            new InstructionReviewField[] { Field(
                "Inspection address",
                false,
                new InstructionFieldCandidate[]
                {
                    new InstructionFieldCandidate("A workshop", IntakeEvidenceSource.Sender, "sender"),
                }) },
            QdosInstructionExtractionPolicy.Key,
            QdosInstructionExtractionPolicy.Version);
        var conflicting = Ext18InspectionAddressPolicy.Evaluate(
            [Field(
                "Inspection address",
                true,
                new InstructionFieldCandidate[]
                {
                    new InstructionFieldCandidate("One workshop", IntakeEvidenceSource.EmailBody, "body"),
                    new InstructionFieldCandidate("Two workshop", IntakeEvidenceSource.PdfContent, "attachment"),
                })],
            QdosInstructionExtractionPolicy.Key,
            QdosInstructionExtractionPolicy.Version);

        Assert.Null(transportOnly.Suggestion);
        Assert.Empty(transportOnly.ConflictingEvidence);
        Assert.Null(conflicting.Suggestion);
        Assert.Equal(["One workshop", "Two workshop"], conflicting.ConflictingEvidence.Select(item => item.Value));
    }

    private static InstructionReviewField Field(
        string name,
        bool hasConflict,
        params InstructionFieldCandidate[] candidates)
    {
        var suggestedCandidate = candidates.FirstOrDefault();
        Assert.NotNull(suggestedCandidate);

        return new(name, suggestedCandidate.Value, candidates, false, hasConflict);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
