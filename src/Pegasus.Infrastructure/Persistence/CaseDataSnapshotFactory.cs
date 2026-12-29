using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

internal static class CaseDataSnapshotFactory
{
    /// <summary>
    /// The source label of a contact the instruction's text named: it
    /// came from the instruction as a whole, not from one of its lines.
    /// </summary>
    private const string InstructionTextSourceLabel = "instruction text";

    /// <summary>The source label of a date taken from the Instruction date.</summary>
    private const string ReceiptDateSourceLabel = "SystemDefault:Receipt date";

    public static CaseDataSnapshotEntity CreateManual(
        CaseEntity caseEntity,
        CaseCompletenessEvaluation completenessEvaluation,
        DateTimeOffset createdAtUtc)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        ArgumentNullException.ThrowIfNull(completenessEvaluation);
        return new()
        {
            WorkId = caseEntity.Id,
            CompletenessPolicyKey = completenessEvaluation.PolicyKey,
            CompletenessPolicyVersion = completenessEvaluation.PolicyVersion,
            CompletenessPolicySatisfied = completenessEvaluation.SatisfiesPolicy,
            AcceptedAtUtc = createdAtUtc
        };
    }

    /// <summary>
    /// The text a received item's instruction gives, in one statement: the
    /// e-mail's subject, as its reader recorded it, then the message body and
    /// each attachment's text, as the search projection holds them. Null when
    /// the item holds none, as an upload, a Principal API instruction or an
    /// image does not. For an item with scanned pages their OCR output is
    /// read as well, and the words OCR was unsure of are left out: the
    /// text is read for the contacts it names.
    /// </summary>
    public static async Task<string?> ReadInstructionTextAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        var documents = await context.IntakeSearchDocuments.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receipt.Id && item.Text != null)
            .OrderBy(item => item.Ordinal)
            .Select(item => item.Text!)
            .ToListAsync(cancellationToken);
        string?[] parts = [EfIntakeReceiptStore.ReadSubject(receipt.EvidenceJson), .. documents];
        var text = string.Join('\n', parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (documents.Count > 0 && EfIntakeReceiptStore.DeserializeScannedPages(receipt.OcrCandidatesJson).Count > 0)
        {
            foreach (var scan in await EfIntakeOcrOperationStore.ReadKeptResultsAsync(context, receipt.Id, cancellationToken))
            {
                text = IntakeOcrText.WithoutUnsureWords(text, scan);
            }
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// The Claim Source the received item establishes for its Case.
    /// (<see cref="EstablishedIntakeClaimSource"/>). The
    /// active Claim Sources are read only for an item that names one, came
    /// through an intermediary or has instruction text.
    /// </summary>
    /// <param name="casePrincipalCode">The Principal the Case is made for.</param>
    /// <param name="instructionText">The text <see cref="ReadInstructionTextAsync"/> read.</param>
    public static async Task<EstablishedClaimSource?> EstablishClaimSourceAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        string casePrincipalCode,
        string? instructionText,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        // The review fields are read only where the snapshot itself reads
        // them, for an item with an instruction draft.
        InstructionReviewField[] fields = receipt.InstructionDraft is null
            ? []
            : EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        var route = receipt.MailRouteDecision;
        var intermediaryPrincipalCode = route is not null
            && string.Equals(route.Disposition, "accepted", StringComparison.Ordinal)
            && string.Equals(
                route.RouteKind,
                EfIntakeReceiptStore.ToCode(MailRouteKind.Intermediary),
                StringComparison.Ordinal)
                ? route.PrincipalCode
                : null;
        if (!EstablishedIntakeClaimSource.HasEvidence(fields, intermediaryPrincipalCode, instructionText))
        {
            return null;
        }

        var claimSources = await EfContactDirectoryAdministration.ReadActiveByRoleAsync(
            context,
            ContactRole.ClaimSource,
            cancellationToken);
        return EstablishedIntakeClaimSource.For(
            fields,
            intermediaryPrincipalCode,
            route?.EffectiveSenderAddress,
            claimSources,
            casePrincipalCode,
            instructionText);
    }

    /// <summary>
    /// The Repairer the received item establishes for its Case
    /// (<see cref="EstablishedIntakeRepairer"/>). The
    /// active Repairers are read only for an item whose instruction names a
    /// repairer or an introducer, or has instruction text.
    /// </summary>
    /// <param name="casePrincipalCode">The Principal the Case is made for.</param>
    /// <param name="instructionText">The text <see cref="ReadInstructionTextAsync"/> read.</param>
    public static async Task<EstablishedRepairer?> EstablishRepairerAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        string casePrincipalCode,
        string? instructionText,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        // The review fields are read only where the snapshot itself reads
        // them, for an item with an instruction draft.
        InstructionReviewField[] fields = receipt.InstructionDraft is null
            ? []
            : EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        if (!EstablishedIntakeRepairer.HasEvidence(fields, instructionText))
        {
            return null;
        }

        var repairers = await EfContactDirectoryAdministration.ReadActiveByRoleAsync(
            context,
            ContactRole.Repairer,
            cancellationToken);
        return EstablishedIntakeRepairer.For(fields, repairers, casePrincipalCode, instructionText);
    }

    public static CaseDataSnapshotEntity Create(
        CaseEntity caseEntity,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        DateTimeOffset acceptedAtUtc,
        EstablishedClaimSource? claimSource = null,
        EstablishedRepairer? repairer = null,
        string? inspectionContactAddress = null)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.CompletenessEvaluation);

        if (caseEntity.OriginIntakeReceiptId != receipt.Id
            || request.IntakeReceiptId != receipt.Id)
        {
            throw new InvalidDataException(
                "The accepted case origin does not match the intake receipt snapshot.");
        }

        if (request.AcceptedInspectionDeadline != receipt.InstructionDraft?.InspectionDate)
        {
            throw new InvalidOperationException(
                "The accepted inspection deadline must match the reviewed intake evidence.");
        }

        var snapshot = new CaseDataSnapshotEntity
        {
            WorkId = caseEntity.Id,
            OriginIntakeReceiptId = receipt.Id,
            OriginSourceChannel = receipt.SourceChannel,
            OriginExternalReceiptToken = receipt.ExternalReceiptToken,
            OriginSourceHash = receipt.SourceHash,
            OriginReceivedAtUtc = receipt.ReceivedAtUtc,
            SourceReaderKey = receipt.SourceReaderKey,
            SourceReaderVersion = receipt.SourceReaderVersion,
            ExtractionPolicyKey = receipt.ExtractionPolicyKey,
            ExtractionPolicyVersion = receipt.ExtractionPolicyVersion,
            CompletenessPolicyKey = request.CompletenessEvaluation.PolicyKey,
            CompletenessPolicyVersion = request.CompletenessEvaluation.PolicyVersion,
            CompletenessPolicySatisfied = request.CompletenessEvaluation.SatisfiesPolicy,
            AcceptedAtUtc = acceptedAtUtc
        };

        AddPrincipalFact(snapshot, receipt, request, acceptedAtUtc);
        AddInstructionSuggestions(snapshot, receipt, inspectionContactAddress, skipUnclear: false);
        AddPickedMileage(snapshot, receipt, request.Actor.SubjectId, acceptedAtUtc);
        AddInspectionDate(snapshot, receipt, request.CaseType, acceptedAtUtc);
        AddClaimSource(snapshot, receipt, request.Actor.SubjectId, claimSource, acceptedAtUtc);
        AddRepairer(snapshot, receipt, request.Actor.SubjectId, repairer, acceptedAtUtc);
        AddResolvedInspection(
            snapshot,
            receipt,
            request.PrincipalInspectionMode == CaseInspectionMode.ImageBasedAssessment,
            inspectionContactAddress);
        if (request.PrincipalInspectionMode == CaseInspectionMode.ImageBasedAssessment)
        {
            AddPrincipalInspectionMode(
                snapshot,
                request.PrincipalCode,
                request.Actor.SubjectId,
                receipt.Id.ToString("D"),
                acceptedAtUtc);
        }
        AddAcceptedDeadline(snapshot, receipt, request, acceptedAtUtc);
        return snapshot;
    }

    /// <summary>
    /// The details a definitive instruction gives a Case, as Case-data rows
    /// for <paramref name="workId"/>, by the mapping <see cref="Create"/> uses:
    /// its extracted values, its Claim Source and Repairer, and its third
    /// party insurer. A value whose source is unclear is left out rather than
    /// refused, as is anything Case creation alone decides (the Principal,
    /// the Inspection date, the accepted deadline and a staff pick).
    /// <see cref="InstructionCaseFill"/> decides which of them a Case that
    /// already exists takes.
    /// </summary>
    internal static List<CaseDataFieldEntity> InstructionFields(
        Guid workId,
        IntakeReceiptEntity receipt,
        string actorSubjectId,
        DateTimeOffset recordedAtUtc,
        EstablishedClaimSource? claimSource,
        EstablishedRepairer? repairer,
        string? inspectionContactAddress)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var scratch = new CaseDataSnapshotEntity
        {
            WorkId = workId,
            OriginIntakeReceiptId = receipt.Id,
            CompletenessPolicyKey = receipt.ExtractionPolicyKey ?? InstructionCaseFill.PolicyKey,
            CompletenessPolicyVersion = receipt.ExtractionPolicyVersion ?? InstructionCaseFill.PolicyVersion,
            AcceptedAtUtc = recordedAtUtc
        };
        AddInstructionSuggestions(scratch, receipt, inspectionContactAddress, skipUnclear: true);
        AddClaimSource(scratch, receipt, actorSubjectId, claimSource, recordedAtUtc);
        AddRepairer(scratch, receipt, actorSubjectId, repairer, recordedAtUtc);
        return scratch.Fields;
    }

    /// <summary>
    /// The address of the contact a DFD form's Vehicle location names
    /// (<see cref="DfdLocationContactAddress"/>), written as Inspect at writes
    /// a contact's address; null for any other instruction, or where the
    /// location names no single active contact with an address.
    /// </summary>
    internal static async Task<string?> EstablishInspectionContactAddressAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        if (!DfdLocationContactAddress.Applies(receipt.ExtractionPolicyKey) || receipt.InstructionDraft is null)
        {
            return null;
        }

        var location = SuggestedInspectionAddress(receipt, EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson));
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        var contacts = await context.Organizations.AsNoTracking()
            .Where(item => item.Active)
            .Select(item => new { item.Name, item.Address, item.Postcode })
            .ToListAsync(cancellationToken);
        return DfdLocationContactAddress.Resolve(
            location,
            contacts.Select(contact => (contact.Name,
                (string?)EfContactDirectoryAdministration.FullAddress(contact.Address, contact.Postcode))));
    }

    private static string? SuggestedInspectionAddress(
        IntakeReceiptEntity receipt,
        IReadOnlyList<InstructionReviewField> fields) =>
        fields.SingleOrDefault(field => field.ToCaseDataFieldName() == CaseDataFieldNames.InspectionAddress)?.SuggestedValue
            ?? receipt.InstructionDraft?.InspectionAddress;

    internal static string? PrintedRegistrationForMileage(
        IReadOnlyList<InstructionReviewField> fields, string mileageSourceLabel, string? caseRegistrationSourceLabel)
    {
        // A shared source may be the instruction itself. Its registration is
        // not evidence that an attached report named that registration.
        if (string.Equals(mileageSourceLabel, caseRegistrationSourceLabel, StringComparison.Ordinal)) return null;
        var registrations = fields.Where(item => item.ToCaseDataFieldName() == CaseDataFieldNames.VehicleRegistration)
            .SelectMany(item => item.Candidates)
            .Where(candidate => string.Equals($"{candidate.Source}:{candidate.SourceLabel}", mileageSourceLabel, StringComparison.Ordinal))
            .Select(candidate => WorkMileagePolicy.NormalizeRegistration(candidate.Value)!)
            .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        return registrations.Length == 1 ? registrations[0] : null;
    }

    /// <summary>
    /// An image-based Principal's inspection mode, applied to a new Case:
    /// the exact Image Based Assessment address and mode, with the
    /// Principal setting's provenance. A receipt-backed Case names its receipt
    /// as the source; a Case created directly names the actor who created it.
    /// </summary>
    internal static void AddPrincipalInspectionMode(
        CaseDataSnapshotEntity snapshot,
        string principalCode,
        string actorSubjectId,
        string sourceIdentity,
        DateTimeOffset acceptedAtUtc)
    {
        // The Principal setting determines the mode even when the instruction
        // carried a physical location or staff resolved one at intake; those
        // remain as suggestion rows and staff may still override on the case.
        snapshot.Fields.RemoveAll(item =>
            item.FieldName is CaseDataFieldNames.InspectionAddress or CaseDataFieldNames.InspectionMode
            && item.ValueKind == CaseDataCodes.Confirmed);
        var sourceLabel = $"principal setting:{principalCode}";
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.InspectionAddress,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = CaseDataCodes.Text,
            Value = Ext18InspectionAddressPolicy.ImageBasedAssessment,
            SourceKind = CaseDataCodes.PrincipalSetting,
            SourceIdentity = sourceIdentity,
            SourceLabel = sourceLabel,
            PolicyKey = PrincipalInspectionModePolicy.PolicyKey,
            PolicyVersion = PrincipalInspectionModePolicy.PolicyVersion,
            ConfirmedByActor = actorSubjectId,
            ConfirmedAtUtc = acceptedAtUtc
        });
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.InspectionMode,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = CaseDataCodes.InspectionMode,
            Value = PrincipalInspectionModePolicy.ImageBasedAssessmentCode,
            SourceKind = CaseDataCodes.PrincipalSetting,
            SourceIdentity = sourceIdentity,
            SourceLabel = sourceLabel,
            PolicyKey = PrincipalInspectionModePolicy.PolicyKey,
            PolicyVersion = PrincipalInspectionModePolicy.PolicyVersion,
            ConfirmedByActor = actorSubjectId,
            ConfirmedAtUtc = acceptedAtUtc
        });
    }

    private static void AddPrincipalFact(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        DateTimeOffset acceptedAtUtc)
    {
        var route = receipt.MailRouteDecision;
        string value;
        string sourceKind;
        string sourceLabel;
        string policyKey;
        int policyVersion;
        if (route is not null
            && string.Equals(route.Disposition, "accepted", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(route.PrincipalCode))
        {
            RequirePolicy(route.PolicyKey, route.PolicyVersion, "mail-route");
            value = route.PrincipalCode.Trim();
            sourceKind = CaseDataCodes.MailRoute;
            sourceLabel = string.IsNullOrWhiteSpace(route.RouteOwnerCode)
                ? "accepted mail route"
                : route.RouteOwnerCode;
            policyKey = route.PolicyKey!;
            policyVersion = route.PolicyVersion;
        }
        else if (route is null
            && EfIntakeReceiptStore.ParseSourceChannel(receipt.SourceChannel)
                == IntakeSourceChannel.PrincipalApi
            // Only automatic allocation's PrincipalCode is the credential
            // binding's. AttemptAutomaticAsync derives it from
            // EstablishedPrincipalCode(receipt, binding) and acts as
            // ActionActor.SystemWorker (IntakeAllocation.cs:259,283); the staff
            // create path takes whatever an operator keyed, and staff can key a
            // different principal entirely to correct a Principal that posted
            // under the wrong account. Labelling that "authenticated credential
            // binding" would export a provenance to the case export archive that no
            // credential ever supplied — the same falsehood AddExtractedValue
            // avoids forty lines below by mapping a person-keyed value to
            // StaffCorrection. A staff-created case records the Principal the
            // operator themselves allocated, as their own confirmation, below.
            && request.Actor.Kind == ActorKind.SystemWorker
            && !string.IsNullOrWhiteSpace(request.PrincipalCode))
        {
            // The Principal comes from the authenticated credential binding,
            // not from a value declared in the instruction body.
            value = request.PrincipalCode.Trim();
            sourceKind = CaseDataCodes.PrincipalApi;
            sourceLabel = "authenticated credential binding";
            policyKey = PrincipalInstructionPolicy.PolicyKey;
            policyVersion = PrincipalInstructionPolicy.PolicyVersion;
        }
        else
        {
            AddStaffAllocatedPrincipal(
                snapshot,
                request.Actor,
                request.PrincipalCode,
                request.CompletenessEvaluation.PolicyKey,
                request.CompletenessEvaluation.PolicyVersion,
                acceptedAtUtc);
            return;
        }

        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.PrincipalCode,
            ValueKind = CaseDataCodes.Fact,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = sourceKind,
            SourceIdentity = receipt.Id.ToString("D"),
            SourceLabel = sourceLabel,
            PolicyKey = policyKey,
            PolicyVersion = policyVersion
        });
    }

    /// <summary>
    /// The Principal a staff member or the Automation Actor
    /// allocated the case to, where neither an accepted mail route nor a
    /// credential binding supplied one. A manual
    /// upload is the ordinary case: the uniquely selected document profile only
    /// proposes a Principal and the operator decides, so the accepted value is
    /// theirs whether they took the proposal or overrode it to correct a
    /// document that named the wrong party. It is therefore recorded as their
    /// confirmation at acceptance, not as something a document or a credential
    /// stated. A confirmation is a casework decision, so a system-worker caller
    /// without a route or binding records nothing here. Recording nothing left the case with no Principal at all:
    /// the case export wrote an empty Work Provider and the case-match index
    /// projected no row, so images never associated automatically. A Case
    /// created directly records it the same way, naming the actor as its
    /// source because it has no receipt.
    /// </summary>
    internal static void AddStaffAllocatedPrincipal(
        CaseDataSnapshotEntity snapshot,
        ActionActor actor,
        string? principalCode,
        string? policyKey,
        int? policyVersion,
        DateTimeOffset acceptedAtUtc)
    {
        if (actor.Kind is not (ActorKind.Staff or ActorKind.Automation)
            || string.IsNullOrWhiteSpace(principalCode))
        {
            return;
        }

        RequirePolicy(policyKey, policyVersion, "case acceptance");
        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.PrincipalCode,
            CaseDataCodes.Text,
            principalCode.Trim(),
            actor.SubjectId,
            acceptedAtUtc,
            policyKey!,
            policyVersion!.Value,
            CaseDataCodes.CaseAcceptance,
            "staff-accepted principal allocation",
            fallbackSourceIdentity: actor.SubjectId);
    }

    /// <summary>
    /// A reading staff picked from Create Case's Mileage source list is
    /// staff's choice (operator, 7 December 2026: nothing replaces a pick
    /// automatically): the figure and its unit are confirmed by the person who
    /// created the Case, over the reading's own provenance.
    /// </summary>
    private static readonly string[] PickedMileageFields =
        [CaseDataFieldNames.VehicleMileage, CaseDataFieldNames.VehicleMileageUnit];

    private static void AddPickedMileage(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        string actor,
        DateTimeOffset acceptedAtUtc)
    {
        if (receipt.InstructionDraft is null
            || EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson).FirstOrDefault(field =>
                field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleMileage) is not { PickedCandidate: not null })
        {
            return;
        }

        foreach (var fieldName in PickedMileageFields)
        {
            var fact = snapshot.Fields.SingleOrDefault(item => item.FieldName == fieldName
                && item.ValueKind == CaseDataCodes.Fact);
            if (fact is not null)
            {
                UpsertConfirmed(snapshot, fieldName, fact.ValueType, fact.Value, actor, acceptedAtUtc,
                    fact.PolicyKey, fact.PolicyVersion);
            }
        }
    }

    /// <param name="inspectionContactAddress">The address the contact the instruction's location names supplies (<see cref="EstablishInspectionContactAddressAsync"/>).</param>
    /// <param name="skipUnclear">Leave out a value whose source is unclear rather than refuse it, as a fill does.</param>
    private static void AddInstructionSuggestions(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        string? inspectionContactAddress,
        bool skipUnclear)
    {
        var draft = receipt.InstructionDraft;
        if (draft is null)
        {
            return;
        }

        var fields = EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.ClaimantName, CaseDataCodes.Text, draft.ClaimantName);
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Text, draft.ClaimNumber);
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Text, draft.VehicleRegistration);
        var vehicleDescription = fields.SingleOrDefault(
            field => field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleDescription);
        AddExtractedValue(
            snapshot,
            receipt,
            skipUnclear,
            vehicleDescription,
            CaseDataFieldNames.VehicleDescription,
            CaseDataCodes.Text,
            vehicleDescription?.SuggestedValue);
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.VehicleMake, CaseDataCodes.Text, draft.VehicleMake);
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.VehicleModel, CaseDataCodes.Text, draft.VehicleModel);
        AddExtractedValue(
            snapshot,
            receipt,
            skipUnclear,
            fields,
            CaseDataFieldNames.VehicleMileage,
            CaseDataCodes.Integer,
            draft.VehicleMileage?.ToString(CultureInfo.InvariantCulture));
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.AccidentCircumstances, CaseDataCodes.Text, draft.AccidentCircumstances);
        AddExtractedValue(
            snapshot,
            receipt,
            skipUnclear,
            fields,
            CaseDataFieldNames.IncidentDate,
            CaseDataCodes.Date,
            Date(draft.DateOfIncident));
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.ClaimantContactNumber, CaseDataCodes.Text, draft.ClaimantContactNumber);
        AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.ClaimantAddress, CaseDataCodes.Text, draft.ClaimantAddress);
        if (ClaimantVatPolicy.TryParseInstruction(draft.VatStatus, out var claimantVat))
        {
            var vatFields = fields.Where(field => field.ToCaseDataFieldName() == CaseDataFieldNames.VatStatus).ToArray();
            var vatField = vatFields.Length == 1 ? vatFields[0] : vatFields.FirstOrDefault(field =>
                string.Equals(field.SuggestedValue, draft.VatStatus, StringComparison.Ordinal));
            AddExtractedValue(snapshot, receipt, skipUnclear, vatField, CaseDataFieldNames.VatStatus, CaseDataCodes.Text,
                claimantVat ? "true" : "false");
        }
        var mileageField = fields.SingleOrDefault(
            field => field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleMileage);
        // A picked reading's unit is the one it printed, not the draft's.
        var mileagePicked = mileageField?.PickedCandidate is not null;
        if (!mileagePicked)
        {
            AddExtractedValue(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text,
                NormalizeMileageUnit(draft.VehicleMileageUnit));
        }

        var addressField = fields.SingleOrDefault(
            field => field.ToCaseDataFieldName() == CaseDataFieldNames.InspectionAddress);
        var suggestedInspectionAddress = SuggestedInspectionAddress(receipt, fields);
        // A DFD location that names one contact takes that contact's address,
        // still as the form's value; the policy names the contact as its supplier.
        var contactSupplied = !string.IsNullOrWhiteSpace(inspectionContactAddress)
            && !string.IsNullOrWhiteSpace(suggestedInspectionAddress);
        AddExtractedValue(
            snapshot,
            receipt,
            skipUnclear,
            addressField,
            CaseDataFieldNames.InspectionAddress,
            CaseDataCodes.Text,
            contactSupplied ? inspectionContactAddress : suggestedInspectionAddress,
            contactSupplied ? (DfdLocationContactAddress.PolicyKey, DfdLocationContactAddress.PolicyVersion) : null);

        if (!string.IsNullOrWhiteSpace(suggestedInspectionAddress))
        {
            AddExtractedValue(
                snapshot,
                receipt,
                skipUnclear,
                addressField,
                CaseDataFieldNames.InspectionMode,
                CaseDataCodes.InspectionMode,
                string.Equals(
                    suggestedInspectionAddress,
                    Ext18InspectionAddressPolicy.ImageBasedAssessment,
                    StringComparison.Ordinal)
                    ? "image_based_assessment"
                    : "physical_address");
        }

        // The repairer the instruction named. No typed draft member
        // carries it, so the review field itself is the source — the same
        // route the vehicle description takes above. Unambiguous extracted
        // text becomes the Case's working repairer facts; AddRepairer links
        // it to the Contacts directory Repairer of that name.
        AddExtractedRepairerFact(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.RepairerName);
        AddExtractedRepairerFact(snapshot, receipt, skipUnclear, fields, CaseDataFieldNames.RepairerAddress);
        AddThirdPartyInsurer(snapshot, receipt, skipUnclear, fields);

        // A picked reading is read by the report mileage-line rule, so a unit
        // followed by the document's word ("47,000 km estimated") still counts.
        if ((draft.VehicleMileageUnit is null || mileagePicked)
            && mileageField?.SuggestedValue is { } suggestedMileage
            && (mileagePicked
                ? DocumentMileage.ReadPrinted(suggestedMileage)?.Unit
                : DocumentMileage.UnitOf(suggestedMileage)) is { } printedUnit)
        {
            AddExtractedValue(
                snapshot,
                receipt,
                skipUnclear,
                mileageField,
                CaseDataFieldNames.VehicleMileageUnit,
                CaseDataCodes.Text,
                printedUnit);
        }
    }

    private static string? NormalizeMileageUnit(string? value) =>
        CaseOdometer.TryParseUnit(value, out var unit) ? CaseOdometer.Format(unit) : value;

    /// <summary>
    /// The new Case's Inspection date: the date a person typed while creating
    /// it (<see cref="CaseDataPolicy.InspectionDateTypedByAPerson"/>), else the
    /// date the item was received. A standalone Audit
    /// (<see cref="CaseDataPolicy.TakesReceivedInspectionDate"/>) takes the
    /// draft's date here, which its original report's date then replaces where
    /// one is read.
    /// </summary>
    private static void AddInspectionDate(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseType caseType,
        DateTimeOffset acceptedAtUtc)
    {
        var draftDate = receipt.InstructionDraft?.InspectionDate;
        InstructionReviewField[] fields = draftDate is null
            ? []
            : EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        var candidates = fields
            .Where(field => field.ToCaseDataFieldName() == CaseDataFieldNames.InspectionDate)
            .SelectMany(field => field.Candidates)
            .ToArray();
        var typed = CaseDataPolicy.InspectionDateTypedByAPerson(draftDate, candidates);
        if (typed is not null || !CaseDataPolicy.TakesReceivedInspectionDate(caseType))
        {
            // A standalone Audit takes the date the instruction gives, never
            // the day received that stands in where it gives none.
            if (typed is null && CaseDataPolicy.IsDefaultedInspectionDate(draftDate, candidates))
            {
                return;
            }

            AddExtractedValue(snapshot, receipt, skipUnclear: false, fields, CaseDataFieldNames.InspectionDate, CaseDataCodes.Date, Date(draftDate));
            return;
        }

        AddReceivedInspectionDate(
            snapshot,
            CaseDataPolicy.ReceivedDate(receipt.ReceivedAtUtc, acceptedAtUtc),
            receipt.Id.ToString("D"));
    }

    /// <summary>
    /// The Instruction date as a new Case's Inspection date: Pegasus's own value,
    /// which a later edit replaces or clears. A receipt-backed Case names its
    /// receipt as the source; a Case created directly names its creator.
    /// </summary>
    internal static void AddReceivedInspectionDate(
        CaseDataSnapshotEntity snapshot,
        DateOnly receivedDate,
        string sourceIdentity) =>
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.InspectionDate,
            ValueKind = CaseDataCodes.Fact,
            ValueType = CaseDataCodes.Date,
            Value = receivedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            SourceKind = CaseDataCodes.CaseAcceptance,
            SourceIdentity = sourceIdentity,
            SourceLabel = ReceiptDateSourceLabel,
            PolicyKey = CaseDataPolicy.ReceivedInspectionDatePolicyKey,
            PolicyVersion = CaseDataPolicy.ReceivedInspectionDatePolicyVersion
        });

    /// <summary>
    /// The Claim Source the received item established, copied onto the new
    /// Case as a staff choice on the Case is: the directory record's identity,
    /// version, name and contact, as confirmed rows a later edit replaces or
    /// clears. Its provenance is the instruction that named it, the mail
    /// route that proved its sender, or the instruction text that named it.
    /// </summary>
    private static void AddClaimSource(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        string actorSubjectId,
        EstablishedClaimSource? established,
        DateTimeOffset acceptedAtUtc)
    {
        if (established is null)
        {
            return;
        }

        string sourceKind;
        string sourceLabel;
        string? evidencePolicyKey;
        int? evidencePolicyVersion;
        if (established.Origin == IntakeClaimSourceOrigin.Instruction)
        {
            var named = established.Field?.SuggestedValue;
            var candidates = established.Field?.Candidates ?? [];
            var candidate = candidates.FirstOrDefault(item =>
                    string.Equals(item.Value, named, StringComparison.OrdinalIgnoreCase))
                ?? (candidates.Count > 0 ? candidates[0] : null);
            sourceKind = candidate is null ? CaseDataCodes.IntakeEvidence : SourceKindOf(candidate.Source);
            sourceLabel = candidate is null
                ? "instruction claim source"
                : $"{candidate.Source}:{candidate.SourceLabel}";
            evidencePolicyKey = receipt.ExtractionPolicyKey;
            evidencePolicyVersion = receipt.ExtractionPolicyVersion;
        }
        else if (established.Origin == IntakeClaimSourceOrigin.InstructionText)
        {
            sourceKind = CaseDataCodes.IntakeEvidence;
            sourceLabel = InstructionTextSourceLabel;
            evidencePolicyKey = NamedInText.PolicyKey;
            evidencePolicyVersion = NamedInText.PolicyVersion;
        }
        else
        {
            var route = receipt.MailRouteDecision;
            var routeOwner = route?.RouteOwnerCode;
            sourceKind = CaseDataCodes.MailRoute;
            sourceLabel = string.IsNullOrWhiteSpace(routeOwner) ? "accepted mail route" : routeOwner;
            evidencePolicyKey = route?.PolicyKey;
            evidencePolicyVersion = route?.PolicyVersion;
        }
        // A fill is an addition to the Case, never a condition of it: evidence
        // with no policy identity fills nothing rather than refusing the Case.
        if (string.IsNullOrWhiteSpace(evidencePolicyKey) || evidencePolicyVersion is not >= 1)
        {
            return;
        }

        string policyKey = evidencePolicyKey;
        int policyVersion = evidencePolicyVersion.Value;
        var contact = established.ClaimSource;
        void Confirm(string fieldName, string valueType, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            UpsertConfirmed(
                snapshot,
                fieldName,
                valueType,
                value,
                actorSubjectId,
                acceptedAtUtc,
                policyKey,
                policyVersion,
                sourceKind,
                sourceLabel,
                inheritUnderlying: false);
        }

        Confirm(CaseDataFieldNames.ClaimSourceId, CaseDataCodes.Text, contact.OrganizationId.ToString("D"));
        Confirm(
            CaseDataFieldNames.ClaimSourceVersion,
            CaseDataCodes.Integer,
            contact.Version.ToString(CultureInfo.InvariantCulture));
        Confirm(CaseDataFieldNames.ClaimSourceName, CaseDataCodes.Text, contact.Name);
        Confirm(CaseDataFieldNames.ClaimSourceContactTelephone, CaseDataCodes.Text, contact.Telephone);
        Confirm(CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataCodes.Text, contact.Email);
    }

    /// <summary>
    /// The Repairer the instruction established, linked on the new Case as a
    /// staff choice on the Case is: the directory record's identity, version
    /// and name, as confirmed rows a later edit replaces or clears. The
    /// address stays the one the instruction gave. Its provenance is the
    /// instruction line that named it, its repairer or its introducer, or the
    /// instruction text that named it.
    /// </summary>
    private static void AddRepairer(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        string actorSubjectId,
        EstablishedRepairer? established,
        DateTimeOffset acceptedAtUtc)
    {
        if (established is null)
        {
            return;
        }

        string? evidencePolicyKey;
        int? evidencePolicyVersion;
        string sourceKind;
        string sourceLabel;
        if (established.Field is { } field)
        {
            var named = field.SuggestedValue;
            var candidates = field.Candidates;
            var candidate = candidates.FirstOrDefault(item =>
                    string.Equals(item.Value, named, StringComparison.OrdinalIgnoreCase))
                ?? (candidates.Count > 0 ? candidates[0] : null);
            sourceLabel = candidate is null
                ? "instruction repairer"
                : $"{candidate.Source}:{candidate.SourceLabel}";
            sourceKind = candidate is null ? CaseDataCodes.IntakeEvidence : SourceKindOf(candidate.Source);
            evidencePolicyKey = receipt.ExtractionPolicyKey;
            evidencePolicyVersion = receipt.ExtractionPolicyVersion;
        }
        else
        {
            sourceKind = CaseDataCodes.IntakeEvidence;
            sourceLabel = InstructionTextSourceLabel;
            evidencePolicyKey = NamedInText.PolicyKey;
            evidencePolicyVersion = NamedInText.PolicyVersion;
        }
        // A fill is an addition to the Case, never a condition of it: evidence
        // with no policy identity fills nothing rather than refusing the Case.
        if (string.IsNullOrWhiteSpace(evidencePolicyKey) || evidencePolicyVersion is not >= 1)
        {
            return;
        }

        string policyKey = evidencePolicyKey;
        int policyVersion = evidencePolicyVersion.Value;
        var contact = established.Repairer;
        void Confirm(string fieldName, string valueType, string value) =>
            UpsertConfirmed(
                snapshot,
                fieldName,
                valueType,
                value,
                actorSubjectId,
                acceptedAtUtc,
                policyKey,
                policyVersion,
                sourceKind,
                sourceLabel,
                inheritUnderlying: false);

        Confirm(CaseDataFieldNames.RepairerId, CaseDataCodes.Text, contact.OrganizationId.ToString("D"));
        Confirm(
            CaseDataFieldNames.RepairerVersion,
            CaseDataCodes.Integer,
            contact.Version.ToString(CultureInfo.InvariantCulture));
        Confirm(CaseDataFieldNames.RepairerName, CaseDataCodes.Text, contact.Name);
    }

    /// <summary>
    /// The third party insurer the instruction named, kept only where it is a
    /// recognised name: the field is never free text.
    /// </summary>
    private static void AddThirdPartyInsurer(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        bool skipUnclear,
        IReadOnlyList<InstructionReviewField> fields)
    {
        var field = fields.SingleOrDefault(
            item => item.ToCaseDataFieldName() == CaseDataFieldNames.ThirdPartyInsurer);
        if (field?.SuggestedValue is { } insurer && ThirdPartyInsurers.Recognised.Contains(insurer))
        {
            AddExtractedValue(snapshot, receipt, skipUnclear, field, CaseDataFieldNames.ThirdPartyInsurer, CaseDataCodes.Text, insurer);
        }
    }

    private static void AddExtractedRepairerFact(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        bool skipUnclear,
        IReadOnlyList<InstructionReviewField> fields,
        string fieldName)
    {
        var field = fields.SingleOrDefault(item => item.ToCaseDataFieldName() == fieldName);
        AddExtractedValue(snapshot, receipt, skipUnclear, field, fieldName, CaseDataCodes.Text, field?.SuggestedValue);
    }

    /// <param name="inspectionContactAddress">The address of the contact the instruction's location names (<see cref="EstablishInspectionContactAddressAsync"/>): accepting the suggestion accepts it; a corrected or supplied address stays the settler's own.</param>
    private static void AddResolvedInspection(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        bool principalIsImageBased,
        string? inspectionContactAddress)
    {
        if (receipt.InstructionDraft is null)
        {
            return;
        }

        // The same rule the create screen applies, asked of Core rather than
        // composed again here. An Image Based Assessment Principal needs nothing
        // settled first, and anything this adds for one is replaced by the
        // Principal's own recorded mode below.
        var resolution = InspectionAddressResolutionStore.CreateSnapshot(receipt);
        if (!InspectionAddressResolutionPolicy.SatisfiesCaseCreation(
                resolution.State,
                principalIsImageBased)
            || string.IsNullOrWhiteSpace(resolution.ResolvedValue)
            || resolution.ResolvedByKind is not { } settlerKind
            || string.IsNullOrWhiteSpace(resolution.ResolvedBy)
            || resolution.ResolvedAtUtc is not { } resolvedAtUtc)
        {
            return;
        }

        var actor = resolution.ResolvedBy;
        var resolvedValue = resolution.State == InspectionAddressResolutionState.Accepted
            && inspectionContactAddress is not null
                ? inspectionContactAddress
                : resolution.ResolvedValue;
        // Where the value came from, in the terms the case record keeps: an
        // accepted suggestion is the extraction the acceptance confirmed, and
        // both a correction and a supplied address are keyed values, as any
        // Case-data edit is. The label names who keyed it: a member of staff
        // or the Automation actor, never staff for the Actor.
        var sourceKind = resolution.State == InspectionAddressResolutionState.Accepted
            ? CaseDataCodes.CaseAcceptance
            : CaseDataCodes.StaffCorrection;
        // A corrected or supplied address is the settler's own: Create case's
        // draft writes the same value back to its review field as a keyed
        // candidate ("keyed by staff"), and inheriting that row's provenance
        // would name staff for the Automation actor.
        var inheritUnderlying = resolution.State == InspectionAddressResolutionState.Accepted;
        var settledBy = InspectionAddressResolutionPolicy.SettlerWord(settlerKind);
        var addressLabel = resolution.State switch
        {
            InspectionAddressResolutionState.Corrected => $"{settledBy}-corrected inspection address",
            InspectionAddressResolutionState.Supplied => $"{settledBy}-supplied inspection address",
            _ => "accepted inspection address"
        };
        var modeLabel = resolution.State switch
        {
            InspectionAddressResolutionState.Corrected => $"{settledBy}-corrected inspection mode",
            InspectionAddressResolutionState.Supplied => $"{settledBy}-supplied inspection mode",
            _ => "accepted inspection mode"
        };
        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.InspectionAddress,
            CaseDataCodes.Text,
            resolvedValue,
            actor,
            resolvedAtUtc,
            Ext18InspectionAddressPolicy.PolicyKey,
            Ext18InspectionAddressPolicy.PolicyVersion,
            sourceKind,
            addressLabel,
            inheritUnderlying);
        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.InspectionMode,
            CaseDataCodes.InspectionMode,
            string.Equals(
                resolvedValue,
                Ext18InspectionAddressPolicy.ImageBasedAssessment,
                StringComparison.Ordinal)
                ? "image_based_assessment"
                : "physical_address",
            actor,
            resolvedAtUtc,
            Ext18InspectionAddressPolicy.PolicyKey,
            Ext18InspectionAddressPolicy.PolicyVersion,
            sourceKind,
            modeLabel,
            inheritUnderlying);
    }

    private static void AddAcceptedDeadline(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        DateTimeOffset acceptedAtUtc)
    {
        if (request.AcceptedInspectionDeadline is not { } deadline)
        {
            return;
        }

        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.InspectionDeadline,
            CaseDataCodes.Date,
            deadline.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            request.Actor.SubjectId,
            acceptedAtUtc,
            receipt.ExtractionPolicyKey ?? request.CompletenessEvaluation.PolicyKey,
            receipt.ExtractionPolicyVersion ?? request.CompletenessEvaluation.PolicyVersion);
    }

    private static void AddExtractedValue(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        bool skipUnclear,
        IReadOnlyList<InstructionReviewField> fields,
        string fieldName,
        string valueType,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var sources = fields.Where(field => field.ToCaseDataFieldName() == fieldName).ToArray();
        // The typed draft already chose mobile or home telephone. Attribute
        // that exact choice, never repeat its priority rule. Equal values in
        // multiple review fields are the same printed fact, so retain the
        // first matching source; distinct values still fail closed.
        var field = sources.Length == 1
            ? sources[0]
            : sources.FirstOrDefault(item => string.Equals(item.SuggestedValue, value, StringComparison.Ordinal));
        AddExtractedValue(snapshot, receipt, skipUnclear, field, fieldName, valueType, value);
    }

    /// <param name="skipUnclear">Leave the value out where its source is unclear, rather than refuse it.</param>
    /// <param name="policy">The policy the value is recorded under in place of the extraction policy, where another rule supplied it.</param>
    private static void AddExtractedValue(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        bool skipUnclear,
        InstructionReviewField? field,
        string fieldName,
        string valueType,
        string? value,
        (string Key, int Version)? policy = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (skipUnclear && !HasClearSource(receipt, field))
        {
            return;
        }

        // An item no instruction profile was selected for has no extraction
        // policy: nothing was extracted from it, and every value on its draft
        // is one a person keyed on Create case. Such a value is recorded under
        // the acceptance policy, as the Principal a person allocated and the
        // accepted deadline are. Requiring an extraction policy here refused
        // every Case from such an item. A value that claims to be extracted
        // still needs the policy that extracted it.
        var hasExtractionPolicy = !string.IsNullOrWhiteSpace(receipt.ExtractionPolicyKey)
            && receipt.ExtractionPolicyVersion is >= 1;
        if (hasExtractionPolicy || field is null)
        {
            RequirePolicy(receipt.ExtractionPolicyKey, receipt.ExtractionPolicyVersion, "instruction extraction");
        }
        if (field is null || field.HasConflict || field.Candidates.Count == 0)
        {
            throw new InvalidDataException(
                $"The accepted intake field '{fieldName}' has no unambiguous source provenance.");
        }

        // A reading staff picked is named by its place, never found again by
        // value (two documents may print the same figure). A place that no
        // longer names the picked reading means the item changed after the
        // pick: the acceptance is refused as for any changed item.
        var candidate = field.PickedCandidate is { } picked
            ? picked >= 0 && picked < field.Candidates.Count
                && string.Equals(field.Candidates[picked].Value, field.SuggestedValue, StringComparison.OrdinalIgnoreCase)
                    ? field.Candidates[picked]
                    : throw new IntakeVersionConflictException()
            : field.Candidates.Count == 1
            ? field.Candidates[0]
            : field.Candidates.FirstOrDefault(item =>
                string.Equals(item.Value, field.SuggestedValue, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(
                    $"The accepted intake field '{fieldName}' has ambiguous source provenance.");
        if (!hasExtractionPolicy && candidate.Source != IntakeEvidenceSource.StaffCorrection)
        {
            RequirePolicy(receipt.ExtractionPolicyKey, receipt.ExtractionPolicyVersion, "instruction extraction");
        }
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = fieldName,
            // Operator direction 2026-08-20: an unambiguous,
            // singly-provenanced extracted value is auto-added as the working
            // value (Fact), not parked as a suggestion awaiting confirmation.
            // Conflicted or ambiguous candidates never reach this method.
            ValueKind = CaseDataCodes.Fact,
            ValueType = valueType,
            Value = value,
            // A value a person keyed is not intake evidence, whatever else is
            // on the field. Recording it as evidence would have the case claim
            // the document said something it never said, and the confirmed row
            // inherits this kind, so the mislabelling would carry through.
            SourceKind = SourceKindOf(candidate.Source),
            SourceIdentity = receipt.Id.ToString("D"),
            SourceLabel = $"{candidate.Source}:{candidate.SourceLabel}",
            PolicyKey = policy?.Key ?? (hasExtractionPolicy ? receipt.ExtractionPolicyKey! : snapshot.CompletenessPolicyKey),
            PolicyVersion = policy?.Version ?? (hasExtractionPolicy ? receipt.ExtractionPolicyVersion!.Value : snapshot.CompletenessPolicyVersion)
        });
    }

    /// <summary>
    /// Whether <c>AddExtractedValue</c> can name the value's one source: an extraction policy read it, and its
    /// review field is unconflicted, with a single candidate, a candidate
    /// equal to its value, or a pick that still names its value.
    /// </summary>
    internal static bool HasClearSource(IntakeReceiptEntity receipt, InstructionReviewField? field) =>
        !string.IsNullOrWhiteSpace(receipt.ExtractionPolicyKey)
        && receipt.ExtractionPolicyVersion is >= 1
        && field is { HasConflict: false, Candidates.Count: > 0 }
        && (field.PickedCandidate is { } picked
            ? picked >= 0 && picked < field.Candidates.Count
                && string.Equals(field.Candidates[picked].Value, field.SuggestedValue, StringComparison.OrdinalIgnoreCase)
            : field.Candidates.Count == 1
                || field.Candidates.Any(item =>
                    string.Equals(item.Value, field.SuggestedValue, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The readings a new Case keeps from its intake's Mileage source list
    /// (<see cref="IntakeMileageReadings.Offered"/>): every line offered but
    /// the one the accepted figure stands on unpicked. A picked line is kept
    /// and marked, so the staff choice can name it. Each reading carries the
    /// registration its own source prints, by the rule the accepted figure's
    /// registration follows (<see cref="PrintedRegistrationForMileage"/>):
    /// QDOS instructions only, null for a source naming none or several, or
    /// for the source the Case's registration came from.
    /// </summary>
    internal static List<CreationMileageReading> CreationMileageReadings(
        IntakeReceiptEntity receipt,
        List<IntakeAssetRecord> assets,
        int? pickedPosition,
        string? caseRegistrationSourceLabel)
    {
        var fields = EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        var field = fields
            .FirstOrDefault(item => string.Equals(item.Name, "Vehicle mileage", StringComparison.Ordinal));
        if (field is null)
        {
            return [];
        }

        var offered = IntakeMileageReadings.Offered(field.Candidates, assets);
        var picked = pickedPosition is { } position ? offered.LineOf(position)?.Position : null;
        var standing = picked is null && IntakeMileageReadings.SuggestedPosition(field) is { } suggested
            && receipt.InstructionDraft?.VehicleMileage is { } figure
            && offered.LineOf(suggested) is { } line && line.Value == figure
                ? line.Position
                : (int?)null;
        var printsRegistrations = receipt.ExtractionPolicyKey == QdosInstructionExtractionPolicy.Key;
        return offered.Readings
            .Where(reading => reading.Position != standing)
            .Select(reading =>
            {
                var kind = SourceKindOf(reading.Candidate.Source);
                var label = $"{reading.Candidate.Source}:{reading.Candidate.SourceLabel}";
                return new CreationMileageReading(
                    kind,
                    label,
                    reading.Value,
                    reading.Unit,
                    reading.Qualifier,
                    reading.Position == picked,
                    printsRegistrations && kind == CaseDataCodes.IntakeEvidence
                        ? PrintedRegistrationForMileage(fields, label, caseRegistrationSourceLabel)
                        : null);
            })
            .ToList();
    }

    private static string SourceKindOf(IntakeEvidenceSource source) => source switch
    {
        IntakeEvidenceSource.StaffCorrection => CaseDataCodes.StaffCorrection,
        // The Principal API is a provenance in its own
        // right. A value the instructing Principal stated is neither
        // something a document said nor something a person here keyed.
        IntakeEvidenceSource.PrincipalDeclaration => CaseDataCodes.PrincipalApi,
        _ => CaseDataCodes.IntakeEvidence
    };

    private static void UpsertConfirmed(
        CaseDataSnapshotEntity snapshot,
        string fieldName,
        string valueType,
        string value,
        string actor,
        DateTimeOffset confirmedAtUtc,
        string fallbackPolicyKey,
        int fallbackPolicyVersion,
        string fallbackSourceKind = CaseDataCodes.CaseAcceptance,
        string fallbackSourceLabel = "accepted case review",
        bool inheritUnderlying = true,
        string? fallbackSourceIdentity = null)
    {
        var underlying = inheritUnderlying
            ? snapshot.Fields.SingleOrDefault(
                item => item.FieldName == fieldName
                    && item.ValueKind is CaseDataCodes.Fact or CaseDataCodes.Suggestion
                    && string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase))
            : null;
        snapshot.Fields.RemoveAll(
            item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Confirmed);
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = fieldName,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = valueType,
            Value = value,
            SourceKind = underlying?.SourceKind ?? fallbackSourceKind,
            SourceIdentity = underlying?.SourceIdentity
                ?? snapshot.OriginIntakeReceiptId?.ToString("D")
                ?? fallbackSourceIdentity
                ?? throw new InvalidOperationException("Receipt-backed case data requires its intake receipt identity."),
            SourceLabel = underlying?.SourceLabel ?? fallbackSourceLabel,
            PolicyKey = underlying?.PolicyKey ?? fallbackPolicyKey,
            PolicyVersion = underlying?.PolicyVersion ?? fallbackPolicyVersion,
            ConfirmedByActor = actor,
            ConfirmedAtUtc = confirmedAtUtc
        });
    }

    private static string? Date(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static void RequirePolicy(string? key, int? version, string source)
    {
        if (string.IsNullOrWhiteSpace(key) || version is null or < 1)
        {
            throw new InvalidDataException(
                $"The {source} policy identity is incomplete.");
        }
    }
}
