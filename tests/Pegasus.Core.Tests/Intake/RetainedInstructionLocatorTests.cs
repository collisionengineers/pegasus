using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>Where a recorded value was read, as the store writes it and reads it back.</summary>
public sealed class RetainedInstructionLocatorTests
{
    [Theory]
    [InlineData("instruction.pdf, page 4", 4)]
    [InlineData("uploaded instruction.pdf", null)]
    [InlineData("instruction.pdf, page x", null)]
    [InlineData("message body, page ", null)]
    public void ThePageIsReadFromTheFragmentLabelOrLeftUnknown(string label, int? expected) =>
        Assert.Equal(expected, RetainedInstructionLocator.PageFrom(label));

    [Fact]
    public void TheLocatorRoundTripsThroughItsOwnEnvelope()
    {
        var json = RetainedInstructionLocator.LocatorJson("instruction.pdf, page 2", 2);

        var (pageLabel, pageNumber, pageLocator) = RetainedInstructionLocator.ReadLocator(json);
        Assert.Equal("instruction.pdf, page 2", pageLabel);
        Assert.Equal(2, pageNumber);
        Assert.Equal(IntakeSourceLocator.ForPage(2), pageLocator);

        var (bodyLabel, bodyPage, bodyLocator) = RetainedInstructionLocator.ReadLocator(
            RetainedInstructionLocator.LocatorJson("message body", null));
        Assert.Equal("message body", bodyLabel);
        Assert.Null(bodyPage);
        Assert.Null(bodyLocator);

        // A structured locator survives the round trip whole: the cell, the form
        // field, the region and the message part are the provenance, and a store
        // that dropped any of them would leave a candidate unlocatable.
        var cell = IntakeSourceLocator.ForCell(2, 3, 4, page: 5, occurrence: 1);
        var (cellLabel, cellPage, cellLocator) = RetainedInstructionLocator.ReadLocator(
            RetainedInstructionLocator.LocatorJson("instruction.docx, table 2 row 3 column 4", null, cell));
        Assert.Equal("instruction.docx, table 2 row 3 column 4", cellLabel);
        Assert.Equal(5, cellPage);
        Assert.Equal(cell, cellLocator);
        Assert.Equal("T2R3C4", cellLocator!.Cell);

        var formField = IntakeSourceLocator.ForFormField("ClaimNumber", page: 1, region: "10.00,20.00,30.00,40.00");
        var (_, _, formLocator) = RetainedInstructionLocator.ReadLocator(
            RetainedInstructionLocator.LocatorJson("instruction.pdf, form field ClaimNumber", null, formField));
        Assert.Equal(formField, formLocator);

        var quoted = IntakeSourceLocator.ForMessagePart(IntakeMessagePart.QuotedHistory, "chars 120-400");
        var (_, _, quotedLocator) = RetainedInstructionLocator.ReadLocator(
            RetainedInstructionLocator.LocatorJson("message, quoted history", null, quoted));
        Assert.Equal(quoted, quotedLocator);

        var quotedJson = RetainedInstructionLocator.LocatorJson(
            "message, quoted history",
            null,
            quoted);
        Assert.Contains("\"Kind\":\"MessagePart\"", quotedJson, StringComparison.Ordinal);
        Assert.Contains("\"MessagePart\":\"QuotedHistory\"", quotedJson, StringComparison.Ordinal);

        var (_, _, legacyNumericLocator) = RetainedInstructionLocator.ReadLocator(
            "{\"Version\":2,\"SourceLabel\":\"legacy\",\"Page\":null,\"Kind\":5,"
            + "\"MessagePart\":3,\"Occurrence\":0}");
        Assert.Equal(quoted with { Region = null }, legacyNumericLocator);
        Assert.Throws<InvalidDataException>(() => RetainedInstructionLocator.ReadLocator(
            "{\"Version\":4,\"SourceLabel\":\"future\",\"Page\":null}"));
    }
}
