using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The party fill's reads and its write. A Case's empty Claim Source or
/// Repairer is filled as system work under the Case's workflow lock, the way a
/// photo link fills the Case's empty fields: the Case version advances once,
/// whoever is editing keeps their session, and the history names the values
/// written so a Save prepared before the fill keeps them
/// (<see cref="EfVehicleLookupWorkStore.FilledCaseDataSinceAsync"/>). A closed
/// or archived Case, a Triage Case and an inactive contact fill nothing. A
/// Claim Source fills only while linked to the Case's Principal, at the
/// candidate read and again at the write; a Repairer needs no such link.
/// </summary>
internal sealed class EfWhatsAppPartyFillStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppPartyFillStore
{
    public const string EventType = "whatsapp_party_filled";

    /// <summary>
    /// Whether the contact is linked to the Principal, read under an update
    /// lock held until the caller's transaction ends: a delete of the link
    /// made while the fill runs waits for the fill to commit.
    /// </summary>
    internal static Task<bool> HoldsPrincipalLinkAsync(
        PegasusDbContext context,
        Guid organizationId,
        Guid principalId,
        CancellationToken cancellationToken) =>
        context.Set<ContactPrincipalLinkEntity>()
            .FromSqlInterpolated(
                $@"SELECT * FROM [ContactPrincipalLinks] WITH (UPDLOCK, HOLDLOCK)
                   WHERE [OrganizationId] = {organizationId} AND [PrincipalId] = {principalId}")
            .AsNoTracking()
            .AnyAsync(cancellationToken);

    private const string ClaimSourceRole = "claim_source";
    private const string RepairerRole = "repairer";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<Guid>> ListCasesAsync(
        Guid? afterCaseId,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var terminal = CaseLifecycleRules.TerminalStateNames();
        var hasAfter = afterCaseId is not null;
        var afterId = afterCaseId ?? Guid.Empty;
        return await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                where link.UnlinkedAtUtc == null && (!hasAfter || link.CaseId.CompareTo(afterId) > 0)
                join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
                join contact in context.Set<WhatsAppChatContactLinkEntity>() on message.ChatId equals contact.ChatId
                join organization in context.Organizations on contact.OrganizationId equals organization.Id
                join workflow in context.CaseWorkflows on link.CaseId equals workflow.CaseId
                where contact.State == WhatsAppLinkStates.Confirmed
                    && organization.Active
                    && (organization.Role == ClaimSourceRole || organization.Role == RepairerRole)
                    && workflow.ArchivedAtUtc == null
                    && !terminal.Contains(workflow.State)
                select link.CaseId)
            .Distinct()
            .OrderBy(caseId => caseId)
            .Take(maximum)
            .ToListAsync(cancellationToken);
    }

    public async Task<WhatsAppPartyEvidence?> ReadEvidenceAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => new { item.State, item.ArchivedAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (workflow is null
            || workflow.ArchivedAtUtc is not null
            || !Enum.TryParse<CaseLifecycleState>(workflow.State, ignoreCase: false, out var state)
            || CaseLifecycleRules.IsTerminal(state))
        {
            return null;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var held = await context.CaseDataFields.AsNoTracking()
            .Where(field => field.WorkId == workId
                && field.ValueKind != CaseDataCodes.Suggestion
                && (field.FieldName == CaseDataFieldNames.ClaimSourceId
                    || field.FieldName == CaseDataFieldNames.ClaimSourceName
                    || field.FieldName == CaseDataFieldNames.RepairerId
                    || field.FieldName == CaseDataFieldNames.RepairerName))
            .Select(field => field.FieldName)
            .ToListAsync(cancellationToken);
        var claimSourceHeld = held.Contains(CaseDataFieldNames.ClaimSourceId)
            || held.Contains(CaseDataFieldNames.ClaimSourceName);
        var repairerHeld = held.Contains(CaseDataFieldNames.RepairerId)
            || held.Contains(CaseDataFieldNames.RepairerName);
        if (claimSourceHeld && repairerHeld)
        {
            return new(caseId, [], []);
        }

        // A Claim Source counts only while it is linked to the Case's
        // Principal (operator, 7 December 2026); a Repairer need not be, as
        // the instruction route does not require it. Applied before the
        // count, so one linked and one unlinked contact is no tie.
        var principalId = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.PrincipalId)
            .SingleAsync(cancellationToken);

        var contacts = await EligiblePartiesAsync(context, caseId, principalId, null, cancellationToken);
        // A different standing photo link counts towards a tie. Only a chat
        // can supply a WhatsApp fact. The photo link writes its own at merge.
        List<Guid> ChatCandidates(string role)
        {
            var firms = contacts.Where(item => item.Contact.Role == role).ToArray();
            return firms.Any(item => item.CaptureId is null)
                ? firms.Select(item => item.Contact.Id).Distinct().ToList()
                : [];
        }
        return new(caseId, claimSourceHeld ? [] : ChatCandidates(ClaimSourceRole),
            repairerHeld ? [] : ChatCandidates(RepairerRole));
    }

    private sealed record PartySource(OrganizationEntity Contact, Guid? CaptureId, bool FromCurrentRecord);

    private static async Task<PartySource[]> EligiblePartiesAsync(
        PegasusDbContext context, Guid caseId, Guid principalId, Guid? mergingId, CancellationToken cancellationToken)
    {
        var chats =
            from link in context.Set<WhatsAppMessageCaseLinkEntity>()
            where link.CaseId == caseId && link.UnlinkedAtUtc == null
            join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
            join contact in context.Set<WhatsAppChatContactLinkEntity>() on message.ChatId equals contact.ChatId
            where contact.State == WhatsAppLinkStates.Confirmed
            select new { contact.OrganizationId, CaptureId = (Guid?)null, FromCurrentRecord = false };
        var staff = PhotoCaptureCodes.ToCode(PhotoCaptureOrigin.StandingStaff);
        var forwarded = PhotoCaptureCodes.ToCode(PhotoCaptureOrigin.StandingForwarded);
        var records = context.ImageIntakes.Where(record => record.MergedIntoCaseId == caseId);
        if (mergingId is { } id)
        {
            // The current fold has not been saved yet. Seek its key separately
            // from the records already folded onto this Case.
            records = records.Concat(context.ImageIntakes.Where(record => record.Id == id));
        }
        var links =
            from record in records
            join member in context.IntakeSubmissionGroupMembers on record.SubmissionGroupId equals (Guid?)member.GroupId
            join item in context.PhotoCaptureItems on (Guid?)member.StagedReceiptId equals item.StagedReceiptId
            join capture in context.PhotoCaptures on item.CaptureId equals capture.Id
            where capture.OrganizationId != null && (capture.Origin == staff || capture.Origin == forwarded)
            select new
            {
                OrganizationId = capture.OrganizationId!.Value, CaptureId = (Guid?)capture.Id,
                FromCurrentRecord = record.Id == mergingId
            };

        return await (
            from source in chats.Concat(links).Distinct()
            join organization in context.Organizations.AsNoTracking() on source.OrganizationId equals organization.Id
            where organization.Active && (organization.Role == RepairerRole
                || (organization.Role == ClaimSourceRole
                    && context.Set<ContactPrincipalLinkEntity>().Any(principalLink =>
                        principalLink.OrganizationId == organization.Id && principalLink.PrincipalId == principalId)))
            select new PartySource(organization, source.CaptureId, source.FromCurrentRecord))
            .ToArrayAsync(cancellationToken);
    }

    internal static async Task<List<string>> FillFromStandingLinkAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid recordId,
        Guid workId,
        List<CaseDataFieldEntity> fields,
        CancellationToken cancellationToken)
    {
        var contacts = await EligiblePartiesAsync(context, workflow.CaseId, workflow.Case.PrincipalId, recordId, cancellationToken);
        var evidence = new WhatsAppPartyEvidence(workflow.CaseId,
            contacts.Where(item => item.Contact.Role == ClaimSourceRole).Select(item => item.Contact.Id).ToArray(),
            contacts.Where(item => item.Contact.Role == RepairerRole).Select(item => item.Contact.Id).ToArray());
        var written = new List<string>();
        foreach (var fill in WhatsAppPartyFillPolicy.Decide(evidence))
        {
            var source = contacts.FirstOrDefault(item => item.FromCurrentRecord && item.Contact.Id == fill.OrganizationId);
            if (source?.CaptureId is not { } captureId)
            {
                continue;
            }
            if (fill.Role == WhatsAppPartyRole.ClaimSource
                && !await HoldsPrincipalLinkAsync(context, fill.OrganizationId, workflow.Case.PrincipalId, cancellationToken))
            {
                continue;
            }
            written.AddRange(AddPartyFacts(context, workId, fields, fill.Role, source.Contact, captureId));
        }
        return written;
    }

    public Task<bool> FillAsync(
        WhatsAppPartyFill fill,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fill);
        return StoreConcurrencyRetry.ExecuteAsync(
            token => FillOnceAsync(fill, nowUtc, token),
            cancellationToken);
    }

    private async Task<bool> FillOnceAsync(
        WhatsAppPartyFill fill,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, fill.CaseId, cancellationToken);
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == fill.CaseId, cancellationToken);
        if (workflow is null
            || workflow.ArchivedAtUtc is not null
            || !Enum.TryParse<CaseLifecycleState>(workflow.State, ignoreCase: false, out var state)
            || CaseLifecycleRules.IsTerminal(state))
        {
            return false;
        }

        var role = fill.Role == WhatsAppPartyRole.ClaimSource ? ClaimSourceRole : RepairerRole;
        var organization = await context.Organizations.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == fill.OrganizationId && item.Active && item.Role == role,
                cancellationToken);
        if (organization is null)
        {
            return false;
        }

        // A Claim Source linked to the Case's Principal when the candidates were
        // read may have lost the link since. The write holds that exact link
        // row until it commits, so a contact administrator's delete of the
        // link waits for the fill that read it, and a link already gone writes
        // nothing. A Repairer needs no link.
        if (fill.Role == WhatsAppPartyRole.ClaimSource
            && !await HoldsPrincipalLinkAsync(context, organization.Id, workflow.Case.PrincipalId, cancellationToken))
        {
            return false;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, fill.CaseId, cancellationToken);
        var fields = await context.CaseDataFields
            .Where(item => item.WorkId == workId)
            .ToListAsync(cancellationToken);
        var written = AddPartyFacts(context, workId, fields, fill.Role, organization, null);
        if (written.Count == 0)
        {
            return false;
        }

        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        var resultJson = JsonSerializer.Serialize(
            new { Facts = written, Role = role, OrganizationId = organization.Id },
            JsonOptions);
        var actorKind = ActorKind.Automation.ToString();
        const string reason = "A WhatsApp chat's contact filled the Case's empty party.";
        var operationKey = $"whatsapp-party-fill:{fill.CaseId:N}:{role}";
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = fill.CaseId,
            Workflow = workflow,
            EventType = EventType,
            OperationKey = $"{operationKey}:{beforeVersion}",
            RequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resultJson))),
            ActorKind = actorKind,
            ActorSubjectId = WhatsAppPartyFillPolicy.RecorderId,
            ActorRolesJson = "[]",
            Reason = reason,
            OccurredAtUtc = nowUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson
        });
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = fill.CaseId.ToString("D"),
            EventKind = EventType,
            ActorKind = actorKind,
            ActorSubjectId = WhatsAppPartyFillPolicy.RecorderId,
            ActorRolesJson = "[]",
            OccurredAtUtc = nowUtc,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = null,
            AfterJson = resultJson,
            PolicyVersion = $"{WhatsAppPartyFillPolicy.PolicyKey}/v{WhatsAppPartyFillPolicy.PolicyVersion}"
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static List<string> AddPartyFacts(
        PegasusDbContext context,
        Guid workId,
        List<CaseDataFieldEntity> fields,
        WhatsAppPartyRole role,
        OrganizationEntity organization,
        Guid? captureId)
    {
        var (idName, nameName) = role == WhatsAppPartyRole.ClaimSource
            ? (CaseDataFieldNames.ClaimSourceId, CaseDataFieldNames.ClaimSourceName)
            : (CaseDataFieldNames.RepairerId, CaseDataFieldNames.RepairerName);
        // The party is empty only where nothing is held for it and staff did not
        // empty it: a fact, a confirmed value and a cleared box all count.
        if (fields.Exists(item => item.ValueKind != CaseDataCodes.Suggestion
            && (item.FieldName == idName || item.FieldName == nameName)))
        {
            return [];
        }

        var written = new List<string>();
        void Put(string fieldName, string valueType, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            // Even when the party itself is empty a contact detail may
            // already be a fact, a confirmation or a deliberate staff clear.
            if (fields.Exists(item => item.FieldName == fieldName && item.ValueKind != CaseDataCodes.Suggestion))
            {
                return;
            }

            var fact = new CaseDataFieldEntity
            {
                WorkId = workId,
                FieldName = fieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = valueType,
                Value = value.Trim(),
                SourceKind = captureId.HasValue ? CaseDataCodes.PhotoLink : CaseDataCodes.IntakeEvidence,
                SourceIdentity = (captureId ?? organization.Id).ToString("D"),
                SourceLabel = captureId.HasValue ? PhotoCaptureCaseFields.StandingSourceLabel : WhatsAppPartyFillPolicy.SourceLabel,
                PolicyKey = captureId.HasValue ? PhotoCaptureCaseFields.PolicyKey : WhatsAppPartyFillPolicy.PolicyKey,
                PolicyVersion = captureId.HasValue ? PhotoCaptureCaseFields.PolicyVersion : WhatsAppPartyFillPolicy.PolicyVersion
            };
            context.CaseDataFields.Add(fact);
            fields.Add(fact);
            written.Add(fieldName);
        }

        var version = organization.Version.ToString(CultureInfo.InvariantCulture);
        if (role == WhatsAppPartyRole.ClaimSource)
        {
            Put(CaseDataFieldNames.ClaimSourceId, CaseDataCodes.Text, organization.Id.ToString("D"));
            Put(CaseDataFieldNames.ClaimSourceVersion, CaseDataCodes.Integer, version);
            Put(CaseDataFieldNames.ClaimSourceName, CaseDataCodes.Text, organization.Name);
            Put(CaseDataFieldNames.ClaimSourceContactTelephone, CaseDataCodes.Text, organization.Telephone);
            Put(CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataCodes.Text, organization.Email);
        }
        else
        {
            Put(CaseDataFieldNames.RepairerId, CaseDataCodes.Text, organization.Id.ToString("D"));
            Put(CaseDataFieldNames.RepairerVersion, CaseDataCodes.Integer, version);
            Put(CaseDataFieldNames.RepairerName, CaseDataCodes.Text, organization.Name);
            // As linking a Repairer by hand does: the contact's address comes
            // too, so Repairer location is one of the Case's Inspect at options.
            Put(
                CaseDataFieldNames.RepairerAddress,
                CaseDataCodes.Text,
                EfContactDirectoryAdministration.FullAddress(organization.Address, organization.Postcode));
        }

        return written;
    }
}
