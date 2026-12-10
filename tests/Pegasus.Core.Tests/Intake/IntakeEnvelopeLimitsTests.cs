using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The intake size bounds are separate facts and must not converge, and the
/// four channel limits are exact values rather than arithmetic anyone may
/// re-derive: the manual per-file and batch figures are decimal megabytes
/// (operator, 26 September 2026); the rest are C07 item 5's.
/// </summary>
public sealed class IntakeEnvelopeLimitsTests
{
    /// <summary>
    /// The byte length of the QDOS instruction forwarded to the instructions
    /// mailbox on 2026-08-05, which was refused as <c>message_too_large</c>,
    /// quarantined, and never read.
    /// </summary>
    private const long RefusedQdosForwardLength = 17_496_501;

    /// <summary>
    /// The one-file upload bound in force on 2026-08-05, when the mailbox
    /// envelope was still bounded by it. C07 item 5 raised the per-file cap,
    /// so the incident is recorded against the bound that actually refused it
    /// rather than against a constant that has since moved.
    /// </summary>
    private const long OneFileBoundAtTheRefusal = 10L * 1024 * 1024;

    [Fact]
    public void AReceivedInstructionIsNotBoundedByTheOneFileUploadLimit()
    {
        Assert.True(
            IntakeEnvelopeLimits.MaximumMailboxContentLength
                > IntakeEnvelopeLimits.MaximumContentLength,
            "A mailbox message carries a covering message plus every document "
                + "and photograph of the job, so it cannot share the bound that "
                + "exists for one uploaded file.");
    }

    [Fact]
    public void TheMailboxBoundAdmitsTheInstructionThatWasRefused()
    {
        Assert.True(
            RefusedQdosForwardLength > OneFileBoundAtTheRefusal,
            "The refused instruction must still be larger than the bound in "
                + "force at the refusal, or this test no longer describes the "
                + "incident.");
        Assert.True(
            RefusedQdosForwardLength <= IntakeEnvelopeLimits.MaximumMailboxContentLength,
            "The instruction refused on 2026-08-05 must now be admitted for "
                + "reading and decided on its content.");
    }

    [Fact]
    public void ChannelFileCountsAndByteLimitsArePinned()
    {
        Assert.Equal(100_000_000, IntakeEnvelopeLimits.MaximumContentLength);
        Assert.Equal(200_000_000L + 65_536L, IntakeEnvelopeLimits.MaximumBatchContentLength);
        Assert.Equal(75, IntakeEnvelopeLimits.MaximumManualUploadFileCount);
        Assert.Equal(20, IntakeEnvelopeLimits.MaximumPrincipalApiFileCount);
        Assert.Equal(20, IntakeEnvelopeLimits.MaximumWhatsAppBurstFileCount);
        Assert.Equal(31_457_280, IntakeEnvelopeLimits.MaximumPrincipalApiEnvelopeLength);
    }

    [Fact]
    public void TheMailboxBoundIs150MiBBecauseThatIsTheLargestMessageExchangeOnlineCarries()
    {
        Assert.Equal(150L * 1024 * 1024, IntakeEnvelopeLimits.MaximumMailboxContentLength);
    }

    [Fact]
    public void TheBatchBudgetIsPinnedRatherThanDerivedFromTheFileCount()
    {
        Assert.Equal(65_536L, IntakeEnvelopeLimits.MultipartOverhead);
        Assert.Equal(
            200_000_000L + IntakeEnvelopeLimits.MultipartOverhead,
            IntakeEnvelopeLimits.MaximumBatchContentLength);
        Assert.True(
            IntakeEnvelopeLimits.MaximumBatchContentLength
                < IntakeEnvelopeLimits.MaximumManualUploadFileCount
                    * (long)IntakeEnvelopeLimits.MaximumContentLength,
            "The multipart body budget is a pinned figure, not the file count "
                + "times the per-file cap: deriving it would grant one request "
                + "far more body than the Web instance can hold.");
    }

    [Fact]
    public void APrincipalApiFileIsNeverAllowedPastTheEnvelopeThatCarriesIt()
    {
        Assert.Equal(10 * 1024 * 1024, IntakeEnvelopeLimits.MaximumPrincipalApiFileLength);
        Assert.True(
            IntakeEnvelopeLimits.MaximumPrincipalApiFileLength
                <= IntakeEnvelopeLimits.MaximumPrincipalApiEnvelopeLength,
            "The Principal API's per-file bound cannot exceed its decoded envelope.");
        Assert.True(
            IntakeEnvelopeLimits.MaximumPrincipalApiFileLength
                < IntakeEnvelopeLimits.MaximumContentLength,
            "The Principal API must not inherit the manual channel's per-file "
                + "cap; its files arrive inline in one bounded request body.");
    }
}
