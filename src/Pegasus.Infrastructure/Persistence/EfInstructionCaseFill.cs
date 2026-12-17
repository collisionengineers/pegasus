using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Fills a Case's empty details from a definitive instruction linked to it,
/// as <see cref="InstructionCaseFill"/> decides, in a transaction of its own
/// under the Case's workflow lock. Everything it decides on is read under
/// that lock, so another writer advancing the Case first only changes what it
/// reads, never the version it writes. The rows are the ones Case creation
/// writes (<see cref="CaseDataSnapshotFactory.InstructionFields"/>); the
/// mileage is offered to the mileage ladder. Its history names the fields it
/// filled, so a Save prepared before the fill keeps them
/// (<see cref="EfVehicleLookupWorkStore.FilledCaseDataSinceAsync"/>).
/// A registration it fills is looked up by the automatic lookup sweep, as a
/// registration staff type is. A second run finds the details held and
/// changes nothing. A failure throws to the caller's retry.
/// </summary>
internal sealed class EfInstructionCaseFill(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    IEnumerable<IPrincipalCaseMatchPolicy> caseMatchPolicies) : IFillCaseFromInstruction
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The stored disposition of an accepted mail route.</summary>
    private const string AcceptedRoute = "accepted";

    public async Task FillAsync(Guid caseId, Guid receiptId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var workflow = await context.CaseWorkflows
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null
            || !Enum.TryParse<CaseLifecycleState>(workflow.State, ignoreCase: false, out var state))
        {
            return;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var hasActiveDeclaredSend = await context.CaseDeclaredReportSends.AnyAsync(
            item => item.UndoneAtUtc == null && item.WorkId == workId, cancellationToken);
        if (!InstructionCaseFill.MayFill(
                state,
                workflow.ArchivedAtUtc is not null,
                workflow.ReportSentEvidenceId is not null || hasActiveDeclaredSend))
        {
            return;
        }

        var receipt = await context.IntakeReceipts.AsNoTracking()
            .Include(item => item.InstructionDraft)
            .Include(item => item.MailRouteDecision)
            .Include(item => item.ManualAssociation)
            .SingleOrDefaultAsync(item => item.Id == receiptId, cancellationToken);
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        // The link as it stands under the lock: an instruction unlinked or
        // moved to another Case since it was filed here fills nothing here.
        if (receipt is null
            || snapshot is null
            || receipt.ManualAssociation is not { IsActive: true } link
            || link.CaseId != caseId
            || snapshot.Work.Case.OriginIntakeReceiptId == receipt.Id
            || !InstructionCaseFill.IsDefinitive(
                EfIntakeReceiptStore.ParseDecision(receipt.Decision),
                receipt.ExtractionPolicyKey,
                receipt.InstructionDraft is not null))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        var fields = snapshot.Fields;
        var principalCode = snapshot.Work.Case.Principal.Code;
        var instructionText = await CaseDataSnapshotFactory.ReadInstructionTextAsync(context, receipt, cancellationToken);
        var claimSource = await CaseDataSnapshotFactory.EstablishClaimSourceAsync(
            context, receipt, principalCode, instructionText, cancellationToken);
        var repairer = await CaseDataSnapshotFactory.EstablishRepairerAsync(
            context, receipt, principalCode, instructionText, cancellationToken);
        var rows = CaseDataSnapshotFactory.InstructionFields(
            workId,
            receipt,
            InstructionCaseFill.RecorderId,
            now,
            claimSource,
            repairer,
            await CaseDataSnapshotFactory.EstablishInspectionContactAddressAsync(context, receipt, cancellationToken));

        var registrationBefore = CaseDataFieldWriter.Registration(snapshot);
        // An instruction for another vehicle or another Principal fills
        // nothing: no detail, no mileage, no version, no History line. The
        // link and the filed files stand.
        if (InstructionCaseFill.IsForAnotherCase(
                receipt.InstructionDraft?.VehicleRegistration
                    ?? rows.FirstOrDefault(row => row.FieldName == CaseDataFieldNames.VehicleRegistration)?.Value,
                registrationBefore,
                EstablishedIntakePrincipal.CodeFor(
                    receipt.InstructionDraft?.SuggestedPrincipalCode,
                    receipt.MailRouteDecision is { Disposition: AcceptedRoute } route ? route.PrincipalCode : null,
                    EfIntakeReceiptStore.DeserializeEvidence(receipt.EvidenceJson)),
                principalCode))
        {
            return;
        }

        var beforeVehicle = EfVehicleLookupWorkStore.ReportVehicleDependencies(fields);
        var filled = new List<string>();
        var filledGroups = new List<string>();
        foreach (var group in rows
                     .Where(row => InstructionCaseFill.IsFilled(row.FieldName))
                     .GroupBy(row => InstructionCaseFill.GroupOf(row.FieldName)))
        {
            // Any detail of the group the Case holds keeps the whole group,
            // whichever of its details this instruction gives.
            var held = fields.Any(field => InstructionCaseFill.GroupOf(field.FieldName) == group.Key
                && !InstructionCaseFill.Fills(
                    field.ValueKind == CaseDataCodes.Fact,
                    field.ValueKind == CaseDataCodes.Confirmed));
            if (held)
            {
                continue;
            }

            foreach (var row in group)
            {
                row.WorkId = workId;
                row.Snapshot = snapshot;
                // Joining the tracked snapshot's list is the insert.
                fields.Add(row);
                filled.Add(row.FieldName);
            }

            filledGroups.Add(group.Key);
        }

        if (!string.Equals(registrationBefore, CaseDataFieldWriter.Registration(snapshot), StringComparison.OrdinalIgnoreCase))
        {
            // A registration filled here is the Case's first: the kept
            // mileage is judged for it as a staff entry's is.
            await WorkMileageRejudge.AfterRegistrationCorrectionAsync(
                context, snapshot, registrationBefore, now, cancellationToken);
        }

        var mileageApplied = await OfferMileageAsync(context, caseId, workId, snapshot, receipt, rows, now, cancellationToken);
        // The ladder may answer a reading by clearing the mileage (conflicting
        // document readings): that is its decision, but nothing was filled.
        var mileageFilled = mileageApplied
            && CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage) is not null;
        if (mileageFilled)
        {
            filled.Add(CaseDataFieldNames.VehicleMileage);
            filled.Add(CaseDataFieldNames.VehicleMileageUnit);
            filledGroups.Add(CaseDataFieldNames.VehicleMileage);
        }

        if (filled.Count == 0)
        {
            // Nothing filled. A mileage the ladder left empty is its own
            // decision, recorded on its ledger: the Case moves on a version
            // so a page read before it catches up, and gains no History line.
            if (mileageApplied)
            {
                CaseMutationGuard.Advance(workflow);
            }

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        if (workId == caseId)
        {
            // The Case's own data answers its instruction and its match keys.
            CaseInstructionCompleteness.CompleteIfPresent(snapshot);
            if (workflow.State == nameof(CaseLifecycleState.NotReady))
            {
                await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, now, cancellationToken);
            }

            CaseMatchIndexProjector.Apply(
                context,
                await context.CaseMatchIndex.SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken),
                CaseMatchIndexProjector.Project(snapshot.Work.Case, fields, caseMatchPolicies, now));
        }

        var mileageCleared = mileageApplied && !mileageFilled;
        var reason = InstructionCaseFill.History(filledGroups);
        var resultJson = JsonSerializer.Serialize(
            new { Facts = filled, ReceiptId = receipt.Id, MileageChange = mileageCleared ? "Cleared" : null },
            JsonOptions);
        var operationKey = $"instruction-fill:{receipt.Id:N}:{caseId:N}";
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            Workflow = workflow,
            EventType = InstructionCaseFill.EventType,
            OperationKey = $"{operationKey}:{beforeVersion}",
            RequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resultJson))),
            ActorKind = ActorKind.Automation.ToString(),
            ActorSubjectId = InstructionCaseFill.RecorderId,
            ActorRolesJson = "[]",
            Reason = reason,
            OccurredAtUtc = now,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson
        });
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = caseId.ToString("D"),
            EventKind = InstructionCaseFill.EventType,
            ActorKind = ActorKind.Automation.ToString(),
            ActorSubjectId = InstructionCaseFill.RecorderId,
            ActorRolesJson = "[]",
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            AfterJson = resultJson,
            PolicyVersion = $"{InstructionCaseFill.PolicyKey}/v{InstructionCaseFill.PolicyVersion}"
        });

        // Any detail but the mileage prints on the report; the mileage and
        // its source are judged as every vehicle change is.
        var mileageFreshness = CaseReportFreshness.ClassifyVehicle(
            beforeVehicle, EfVehicleLookupWorkStore.ReportVehicleDependencies(fields));
        var freshness = filled.Any(field =>
                field is not (CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit))
            ? CaseReportFreshnessDecision.Stale(CaseReportStaleReasons.AssessmentFactsChanged)
            : mileageFreshness;
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context, caseId, workId, freshness.ReasonCode!, now, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// The instruction's mileage, offered to the mileage ladder as a document
    /// reading under the extraction policy that read it; whether it moved the
    /// Case's mileage.
    /// </summary>
    private static async Task<bool> OfferMileageAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        IReadOnlyList<CaseDataFieldEntity> rows,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var mileage = rows.FirstOrDefault(row => row.FieldName == CaseDataFieldNames.VehicleMileage);
        if (mileage is null
            || !long.TryParse(mileage.Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        var unit = rows.FirstOrDefault(row => row.FieldName == CaseDataFieldNames.VehicleMileageUnit)?.Value;
        return await WorkMileageWriter.OfferAsync(context, caseId, workId, snapshot.Fields,
            new WorkMileageOffer(MileageCandidateSource.Document, value,
                WorkMileageWriter.ParseUnit(unit) ?? VehicleMileageUnit.Miles,
                mileage.SourceKind, mileage.SourceIdentity, mileage.SourceLabel,
                mileage.PolicyKey, mileage.PolicyVersion, receipt.ReceivedAtUtc,
                receipt.InstructionDraft?.VehicleRegistration, RecordedAtUtc: now),
            cancellationToken);
    }
}
