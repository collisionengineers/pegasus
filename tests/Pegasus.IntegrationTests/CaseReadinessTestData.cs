using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>The stored answers and filed documents a Case's readiness is decided from, written directly.</summary>
internal static class CaseReadinessTestData
{
    public static void Set(CaseDataSnapshotEntity snapshot, string fieldName, string valueKind, string value)
    {
        if (snapshot.Fields.SingleOrDefault(
            field => field.FieldName == fieldName && field.ValueKind == valueKind) is { } row)
        {
            row.Value = value;
            return;
        }

        var confirmed = valueKind == CaseDataCodes.Confirmed;
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            FieldName = fieldName,
            ValueKind = valueKind,
            ValueType = fieldName == CaseDataFieldNames.IncidentDate ? CaseDataCodes.Date : CaseDataCodes.Text,
            Value = value,
            SourceKind = confirmed ? CaseDataCodes.StaffCorrection : CaseDataCodes.IntakeEvidence,
            SourceIdentity = "readiness-facts",
            SourceLabel = "Readiness facts",
            PolicyKey = "readiness-facts",
            PolicyVersion = 1,
            ConfirmedByActor = confirmed ? "readiness-facts" : null,
            ConfirmedAtUtc = confirmed ? snapshot.AcceptedAtUtc : null
        });
    }

    public static async Task FileAsync(
        PegasusDbContext context,
        Guid caseId,
        DocumentSemanticRole role,
        DocumentCustodyStatus custody,
        DateTimeOffset filedAtUtc)
    {
        var ordinal = 100 + await context.Set<DocumentOccurrenceEntity>()
            .CountAsync(occurrence => occurrence.CaseId == caseId);
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var identity = documentId.ToString("N");
        context.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId, CaseId = caseId, Ordinal = ordinal, SourceOccurrenceIdentity = identity
            },
            new DocumentVersionEntity
            {
                Id = versionId, DocumentId = documentId, Version = 1, FileName = "filed.pdf",
                MediaType = "application/pdf", ContentLength = 3, Sha256 = new string('b', 64),
                CustodyStatus = custody, CreatedAtUtc = filedAtUtc, CreatedBy = "readiness-facts", IsCurrent = true
            },
            new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(), CaseId = caseId, DocumentId = documentId, VersionId = versionId,
                Ordinal = ordinal, SemanticRole = role, Source = DocumentSource.StaffUpload,
                SourceOccurrenceIdentity = identity, RecordedAtUtc = filedAtUtc, OperationKey = identity
            });
        await context.SaveChangesAsync();
    }
}
