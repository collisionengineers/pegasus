using ModelContextProtocol;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Web.Mcp;

/// <summary>
/// One Vehicle images record or Unidentified item, as its record tools name
/// it. <see cref="IsOpen"/> is Core's own rule for the state a record may
/// change in, the state in which its page offers Add note.
/// <see cref="OffersPreparation"/> is Core's rule for crop and tag: a Vehicle
/// images record while it awaits its Case; an Unidentified item while it is
/// open and no Vehicle images record has taken its photographs.
/// <see cref="OriginReceiptId"/> is the receipt a Vehicle images record was
/// registered from; <see cref="Unidentified"/>, for an Unidentified item, is
/// the context its page reads, so a tool adds no second read of it.
/// </summary>
internal sealed record ResolvedIntakeRecord(
    IntakeRecordKind Kind,
    IntakeRecord Record,
    Guid Id,
    string Reference,
    string State,
    bool IsOpen,
    Guid? OriginReceiptId,
    UnidentifiedItemContext? Unidentified,
    bool OffersPreparation);

/// <summary>
/// The one lookup of a Vehicle images record or an Unidentified item for the
/// record tools: the record is named by one of its two kinds and refused
/// otherwise before anything is read; its identity, state and openness come
/// from the same reads and rules its page uses.
/// </summary>
internal static class AutomationIntakeRecords
{
    public const string RecordKindDescription = "ImageIntake (id from pegasus_image_intake_get) or Unidentified (item.id from pegasus_unidentified_get).";

    public const string RecordIdDescription = "The record's identifier.";

    public const string RecordKindRefusal = "recordKind must be ImageIntake or Unidentified.";

    /// <summary>
    /// The record's kind by its name alone: a number, a compound or any other
    /// spelling is refused, so no value can fall through to a real record.
    /// </summary>
    public static IntakeRecordKind ParseKind(string? recordKind) =>
        string.Equals(recordKind?.Trim(), nameof(IntakeRecordKind.ImageIntake), StringComparison.OrdinalIgnoreCase)
            ? IntakeRecordKind.ImageIntake
            : string.Equals(recordKind?.Trim(), nameof(IntakeRecordKind.Unidentified), StringComparison.OrdinalIgnoreCase)
                ? IntakeRecordKind.Unidentified
                : throw new McpException(RecordKindRefusal);

    public static async Task<ResolvedIntakeRecord> ResolveAsync(
        IntakeRecordKind recordKind,
        Guid recordId,
        IImageIntakeQueries imageIntakes,
        GetUnidentifiedItemContext unidentifiedContexts,
        ActionActor actor,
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
                ImageIntakeLifecycleRules.IsAwaitingInstruction(detail.State),
                detail.Record.Origin.ReceiptId,
                Unidentified: null,
                OffersPreparation: ImageIntakeLifecycleRules.IsAwaitingInstruction(detail.State));
        }

        // The item is read once, with what its page reads beside it.
        var context = await unidentifiedContexts.ExecuteAsync(actor, id, cancellationToken)
            ?? throw new McpException("The Unidentified item was not found.");
        var item = context.Item;
        return new ResolvedIntakeRecord(
            IntakeRecordKind.Unidentified,
            IntakeRecord.Unidentified(id),
            id,
            item.Reference,
            item.State.ToString(),
            UnidentifiedValidation.IsOpen(item.State),
            OriginReceiptId: null,
            context,
            OffersPreparation: context.OffersPreparation);
    }
}
