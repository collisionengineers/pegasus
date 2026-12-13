using Pegasus.Core.Cases;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class DefinitiveIntakeCaseTypeTests
{
    [Theory]
    [InlineData("AUDIT REPORT NOTIFICATION", CaseType.Audit)]
    [InlineData("ENGINEER NOTIFICATION", CaseType.InspectionAndAudit)]
    [InlineData("ENGINEER NOTIFICATION (REPORT + AUDIT REPORT)", CaseType.InspectionAndAudit)]
    public void DefinitiveQdosInstructionCarriesItsTypedCaseType(
        string document,
        CaseType expected)
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.DocumentContent, "retained instruction", document)],
            [],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(expected, result.CaseType);
    }

    [Fact]
    public void CompetingInstructionTellsCarryNoCaseType()
    {
        var result = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.EmailBody, "message body", "Triage Only Request"),
                new(IntakeEvidenceSource.DocumentContent, "retained instruction", "ENGINEER NOTIFICATION")
            ],
            [],
            [],
            false));

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.CaseType);
    }

    [Fact]
    public void EveryDefinitiveTypedInstructionCanBecomeACase()
    {
        Assert.True(IntakeDecisionPolicy.CanBecomeCase(IntakeDecision.CaseCreated));
    }
}
