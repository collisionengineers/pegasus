using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Two production audits failed custody with an unclassified code and
/// nothing retained what threw, so diagnosis meant reading source and writing
/// reproductions. An unclassified failure now names its own exception type.
/// </summary>
public sealed class CustodyFailureCodeTests
{
    [Theory]
    [InlineData(typeof(FileNotFoundException), "source_unavailable")]
    [InlineData(typeof(InvalidDataException), "source_integrity_conflict")]
    [InlineData(typeof(UnauthorizedAccessException), "custody_scope_denied")]
    [InlineData(typeof(OperationCanceledException), "custody_cancelled")]
    [InlineData(typeof(IOException), "custody_dependency_failure")]
    public void AClassifiedFailureKeepsItsExactCode(Type exceptionType, string expected) =>
        Assert.Equal(
            expected,
            EfQueuedCustodyProcessor.GetFailureCode((Exception)Activator.CreateInstance(exceptionType)!));

    /// <summary>
    /// SQL Server ends one of two deadlocked saves, and Entity Framework wraps
    /// its error once or twice. The work was interrupted and can run again, so
    /// it takes a code the image custody retry policy re-arms.
    /// </summary>
    [Fact]
    public void ADeadlockIsATransientCustodyFailure()
    {
        var saved = new DbUpdateException("save", DeadlockOnceCommandInterceptor.Deadlock());
        Exception[] deadlocks =
            [DeadlockOnceCommandInterceptor.Deadlock(), saved, new InvalidOperationException("transient", saved)];

        Assert.All(deadlocks, deadlock =>
        {
            var code = EfQueuedCustodyProcessor.GetFailureCode(deadlock);
            Assert.Equal("custody_cancelled", code);
            Assert.Equal(TimeSpan.FromMinutes(1), ImageCustodyRetryPolicy.NextAttemptDelay(1, code));
            Assert.Equal(
                "Case evidence storage was interrupted before completion.",
                EfQueuedCustodyProcessor.GetFailureReason(deadlock));
        });
    }

    [Fact]
    public void AnUnclassifiedFailureNamesItsOwnType() =>
        Assert.Equal(
            "custody_unexpected_failure:InvalidOperationException",
            EfQueuedCustodyProcessor.GetFailureCode(new InvalidOperationException("anything")));

    [Fact]
    public void TheOperatorSafeReasonIsUnchangedByThatSuffix() =>
        Assert.Equal(
            "Case evidence could not be stored.",
            EfQueuedCustodyProcessor.GetFailureReason(new InvalidOperationException("anything")));

    [Fact]
    public void AClassifiedFailureStillGetsItsOwnReason() =>
        Assert.Equal(
            "Case evidence storage stopped because this processing attempt no longer owns the work.",
            EfQueuedCustodyProcessor.GetFailureReason(new CustodyProcessingLeaseLostException()));

    [Fact]
    public void ALongTypeNameCannotOverflowTheColumn() =>
        Assert.True(
            EfQueuedCustodyProcessor.GetFailureCode(new AVeryLongExceptionTypeNameThatWouldOtherwiseOverflowTheHundredCharacterFailureCodeColumn()).Length <= 100);

    private sealed class AVeryLongExceptionTypeNameThatWouldOtherwiseOverflowTheHundredCharacterFailureCodeColumn : Exception;
}
