using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Lifecycle;

/// <summary>
/// The terminal-state vocabulary used to be written out three times — in
/// <see cref="CaseLifecycleRules.IsTerminal"/>, in the case export store and
/// in the vehicle-work sweep — so a state added to one was silently
/// non-terminal for the others. These guard the single owner and the one
/// derived view of it.
/// </summary>
public sealed class TerminalCaseStateTests
{
    [Fact]
    public void CancellingOnUnlinkIsATerminalState() =>
        Assert.True(CaseLifecycleRules.IsTerminal(CaseLifecycleState.SourceEmailUnlinked));

    [Fact]
    public void TerminalStateNamesAreExactlyTheStatesIsTerminalAccepts()
    {
        var expected = Enum.GetValues<CaseLifecycleState>()
            .Where(CaseLifecycleRules.IsTerminal)
            .Select(state => state.ToString())
            .ToArray();

        Assert.Equal(expected, CaseLifecycleRules.TerminalStateNames());
    }

    [Fact]
    public void EveryTerminalStateNameFitsThePersistedColumn() =>
        Assert.All(CaseLifecycleRules.TerminalStateNames(), name => Assert.True(name.Length <= 40));

    [Fact]
    public void CancellingOnUnlinkIsRefusedByTheGenericClose()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            CaseLifecycleRules.ValidateClose(CloseWith(CaseClosureOutcome.SourceEmailUnlinked)));

        Assert.Equal(
            "Cancelling on unlink requires unlinking the e-mail that created the case.",
            exception.Message);
    }

    [Fact]
    public void AnOrdinaryClosureOutcomeStillPassesValidation() =>
        CaseLifecycleRules.ValidateClose(CloseWith(CaseClosureOutcome.PrincipalCancelled));

    /// <summary>A closure needs a reason (operator, 15 October 2026).</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void TheCloseEnvelopeRefusesAMissingReason(string reason) =>
        Assert.Throws<ArgumentException>(() =>
            CaseLifecycleRules.ValidateClose(CloseWith(CaseClosureOutcome.PrincipalCancelled) with { Reason = reason }));

    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    [InlineData(CaseLifecycleState.Held)]
    public void TheGenericCloseIsAllowedBeforeTheReportIsSent(CaseLifecycleState state) =>
        CaseLifecycleRules.RequireClosureIsAllowed(
            CaseQueryRulesTests.Workflow(state, hasOpenQuery: false),
            CloseWith(CaseClosureOutcome.PrincipalCancelled));

    [Fact]
    public void TheGenericCloseIsRefusedOnceTheReportIsSent()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            CaseLifecycleRules.RequireClosureIsAllowed(
                CaseQueryRulesTests.Workflow(CaseLifecycleState.ReportSent, hasOpenQuery: false),
                CloseWith(CaseClosureOutcome.PrincipalCancelled)));

        Assert.Equal("A case can be closed only before its report is sent.", exception.Message);
    }

    [Fact]
    public void AReopenWithNoDestinationIsRefused()
    {
        var request = new ReopenCaseRequest(
            Guid.NewGuid(),
            3,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
            "reopen:terminal-state-tests",
            "The Principal reinstated the instruction.",
            new string('t', 64),
            null);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            CaseLifecycleRules.ValidateReopen(request));

        Assert.Contains("The reopen destination is invalid.", exception.Message, StringComparison.Ordinal);
    }

    private static CloseCaseRequest CloseWith(CaseClosureOutcome outcome) => new(
        Guid.NewGuid(),
        3,
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
        "close:terminal-state-tests",
        "The Principal withdrew the instruction.",
        new string('t', 64),
        outcome);
}
