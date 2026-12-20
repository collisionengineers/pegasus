using ModelContextProtocol;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Web.Mcp;

/// <summary>
/// One Vehicle images record or Unidentified item, as its record tools name
/// it: <see cref="OriginReceiptId"/> is the receipt a Vehicle images record
/// was registered from, null for an Unidentified item.
/// </summary>
internal sealed record ResolvedIntakeRecord(
    IntakeRecordKind Kind,
    IntakeRecord Record,
    Guid Id,
    string Reference,
    string State,
    bool IsOpen,
    Guid? OriginReceiptId);

/// <summary>
/// The one lookup of a Vehicle images record or an Unidentified item for the
/// record tools: the record's identity, its state as its getter spells it, and
/// whether it is still open, which is when its page offers Add note and the
/// photograph preparation. An unknown record, or a record of the other kind,
/// is refused by name before anything else is read.
/// </summary>
internal static class AutomationIntakeRecords
{
    public const string RecordKindDescription = "ImageIntake (id from pegasus_image_intake_get) or Unidentified (item.id from pegasus_unidentified_get).";

    public const string RecordIdDescription = "The record's identifier.";

    public static async Task<ResolvedIntakeRecord> ResolveAsync(
        IntakeRecordKind recordKind,
        Guid recordId,
        IImageIntakeQueries imageIntakes,
        IUnidentifiedStore unidentified,
        CancellationToken cancellationToken)
    {
        var id = AutomationMcpErrors.RequireId(recordId, "record identifier");
        if (recordKind == IntakeRecordKind.ImageIntake)
        {
            var detail = await imageIntakes.GetAsync(id, cancellationToken)
                ?? throw new McpException("The Image Intake record was not found.");
            return new ResolvedIntakeRecord(
                IntakeRecordKind.ImageIntake,
                IntakeRecord.VehicleImages(id),
                id,
                detail.Record.ImageIntakeReference,
                detail.State.ToString(),
                detail.State == ImageInitiatedCaseState.AwaitingInstruction,
                detail.Record.Origin.ReceiptId);
        }

        var item = await unidentified.GetAsync(id, cancellationToken)
            ?? throw new McpException("The Unidentified item was not found.");
        return new ResolvedIntakeRecord(
            IntakeRecordKind.Unidentified,
            IntakeRecord.Unidentified(id),
            id,
            item.Reference,
            item.State.ToString(),
            item.State == UnidentifiedState.Open,
            OriginReceiptId: null);
    }
}
