using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;
using Xunit;

namespace Pegasus.Core.Tests.Intake;

public sealed class IntakeMileageReadingsTests
{
    private static readonly IntakeAssetRecord Report = new(
        Guid.NewGuid(), "uploaded mail.eml, attachment 1: Report.pdf", "Report.pdf", "application/pdf",
        IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, 1, "hash-1", "key-1", null, null, null, null);

    private static readonly IntakeAssetRecord SameName = Report with
    {
        Id = Guid.NewGuid(), SourceLabel = "uploaded mail.eml, attachment 2: Report.pdf", ContentHash = "hash-2"
    };

    [Fact]
    public void EachDocumentFigureAndUnitIsOneLine()
    {
        InstructionFieldCandidate[] candidates =
        [
            new("50,921 miles", IntakeEvidenceSource.PdfContent, $"{Report.SourceLabel}, page 1"),
            new("50921 Miles", IntakeEvidenceSource.PdfContent, $"{Report.SourceLabel}, page 2"),
            new("50921 km", IntakeEvidenceSource.PdfContent, $"{Report.SourceLabel}, page 2"),
            new("50921 miles", IntakeEvidenceSource.PdfContent, $"{SameName.SourceLabel}, page 1"),
            new("46,000 Viewed", IntakeEvidenceSource.EmailBody, "message body"),
            new("47,000 miles estimated", IntakeEvidenceSource.EmailBody, "message body"),
            new("48,000 approx", IntakeEvidenceSource.EmailBody, "message body"),
            new("0 miles", IntakeEvidenceSource.EmailBody, "message body"),
            new("12345", IntakeEvidenceSource.StaffCorrection, "staff")
        ];

        var offered = IntakeMileageReadings.Offered(candidates, [Report, SameName]);

        Assert.Equal("0 2 3 4 5", string.Join(' ', offered.Readings.Select(item => item.Position)));
        Assert.Equal(0, offered.LineOf(1)?.Position);
        Assert.Null(offered.LineOf(6));
        Assert.Equal(VehicleMileageUnit.Kilometres, offered.Readings[1].Unit);
        Assert.Equal(SameName.Id, offered.Readings[2].Document?.Id);
        Assert.Equal(MileageCandidateQualifier.Reading, offered.Readings[3].Qualifier);
        Assert.Equal(MileageCandidateQualifier.Estimated, offered.Readings[4].Qualifier);
    }

    [Fact]
    public void TheSuggestionStandsOnTheOnlyReadingOrTheMatchingOne()
    {
        InstructionFieldCandidate first = new("50921 Miles", IntakeEvidenceSource.PdfContent, "a.pdf");
        InstructionFieldCandidate second = new("48,000 km", IntakeEvidenceSource.PdfContent, "b.pdf");

        Assert.Equal(0, IntakeMileageReadings.SuggestedPosition(new("Vehicle mileage", null, [first], false, false)));
        Assert.Equal(1, IntakeMileageReadings.SuggestedPosition(new("Vehicle mileage", "48,000 KM", [first, second], false, false)));
        Assert.Null(IntakeMileageReadings.SuggestedPosition(new("Vehicle mileage", null, [first, second], false, true)));
    }
}
