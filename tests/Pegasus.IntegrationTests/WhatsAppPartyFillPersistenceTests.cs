using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Cases;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A Case's empty Claim Source or Repairer filled from the confirmed contact of
/// the chats its WhatsApp messages stand linked from, against a real database:
/// what is written and recorded, and every case where nothing is.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppPartyFillPersistenceTests
{
    private const string GarageChat = "447700900301@s.whatsapp.net";
    private const string InsurerChat = "447700900302@s.whatsapp.net";
    private const string OtherChat = "447700900303@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnEmptyClaimSourceAndRepairerAreFilledOnceFromTheChatsConfirmedContactsAndRecorded()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 1);
        var garage = await AddContactAsync(database, "Oakwood Repairs", "repairer", address: "12 Oak Lane", postcode: "OL1 3QR");
        var insurer = await AddContactAsync(database, "Hallam Claims", "claim_source", telephone: "01234 567890", email: "claims@hallam.example");
        // A Claim Source is a candidate only while linked to the Case's
        // Principal; the Repairer needs no such link.
        await LinkToCasesPrincipalAsync(database, insurer);
        await ApplyAsync(database, Message("m-garage", GarageChat), Message("m-insurer", InsurerChat));
        await ConfirmChatAsync(database, GarageChat, garage, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, InsurerChat, insurer, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-garage", caseId);
        await LinkAsync(database, "m-insurer", caseId);
        var sweep = SweepOf(database);

        Assert.Equal(new WhatsAppPartyFillSummary(1, 2), await sweep.ExecuteAsync(10, CancellationToken.None));
        Assert.Equal(new WhatsAppPartyFillSummary(1, 0), await sweep.ExecuteAsync(10, CancellationToken.None));

        Assert.Equal(garage.ToString("D"), await FieldAsync(database, caseId, CaseDataFieldNames.RepairerId));
        Assert.Equal("Oakwood Repairs", await FieldAsync(database, caseId, CaseDataFieldNames.RepairerName));
        Assert.Equal("1", await FieldAsync(database, caseId, CaseDataFieldNames.RepairerVersion));
        // As linking a Repairer by hand does: the contact's address comes too,
        // its postcode after it, so Repairer location is an Inspect at option.
        Assert.Equal("12 Oak Lane, OL1 3QR", await FieldAsync(database, caseId, CaseDataFieldNames.RepairerAddress));
        Assert.Equal(
            WhatsAppPartyFillPolicy.PolicyKey,
            await database.ScalarAsync<string>(
                $"SELECT TOP 1 PolicyKey FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'repairer_address'"));
        Assert.Equal(
            0,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'claim_source_address'"));
        Assert.Equal(insurer.ToString("D"), await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceId));
        Assert.Equal("Hallam Claims", await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceName));
        Assert.Equal("01234 567890", await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceContactTelephone));
        Assert.Equal("claims@hallam.example", await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceContactEmailAddress));
        Assert.Equal(
            WhatsAppPartyFillPolicy.PolicyKey,
            await database.ScalarAsync<string>(
                $"SELECT TOP 1 PolicyKey FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'repairer_id'"));
        Assert.Equal(2L, await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = N'whatsapp_party_filled'"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{caseId:D}' AND EventKind = N'whatsapp_party_filled'"));
    }

    [Fact]
    public async Task FillingEmptyPartiesDoesNotReplaceAnAddressAPhoneOrAnEmailStaffCleared()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 46);
        var garage = await AddContactAsync(database, "Garage", "repairer", address: "New address");
        var insurer = await AddContactAsync(database, "Insurer", "claim_source",
            telephone: "0113 496 0001", email: "contact@example.invalid");
        await LinkToCasesPrincipalAsync(database, insurer);
        await AddFieldAsync(database, caseId, CaseDataFieldNames.RepairerAddress, CaseDataCodes.Fact, "Held address");
        await AddFieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceContactTelephone, CaseDataCodes.Fact, "0113 496 0002");
        await AddFieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataCodes.Confirmed, "");
        await ApplyAsync(database, Message("m-garage", GarageChat), Message("m-insurer", InsurerChat));
        await ConfirmChatAsync(database, GarageChat, garage, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, InsurerChat, insurer, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-garage", caseId);
        await LinkAsync(database, "m-insurer", caseId);

        Assert.Equal(2, (await SweepOf(database).ExecuteAsync(10, CancellationToken.None)).Filled);
        Assert.Equal("Held address", await FieldAsync(database, caseId, CaseDataFieldNames.RepairerAddress));
        Assert.Equal("0113 496 0002", await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceContactTelephone));
        Assert.Equal("", await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceContactEmailAddress));
    }

    [Fact]
    public async Task ARepairerWithoutAnAddressIsFilledWithoutOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 41);
        var garage = await AddContactAsync(database, "Oakwood Repairs", "repairer");
        await ApplyAsync(database, Message("m-garage", GarageChat));
        await ConfirmChatAsync(database, GarageChat, garage, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-garage", caseId);

        Assert.Equal(new WhatsAppPartyFillSummary(1, 1), await SweepOf(database).ExecuteAsync(10, CancellationToken.None));

        Assert.Equal(garage.ToString("D"), await FieldAsync(database, caseId, CaseDataFieldNames.RepairerId));
        Assert.Null(await FieldAsync(database, caseId, CaseDataFieldNames.RepairerAddress));
    }

    [Fact]
    public async Task AHeldPartyAStaffClearedBoxAndTwoDifferentContactsAreNeverFilled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var held = await SeedCaseAsync(database, 11);
        var cleared = await SeedCaseAsync(database, 12);
        var ambiguous = await SeedCaseAsync(database, 13);
        await AddFieldAsync(database, held, CaseDataFieldNames.RepairerName, CaseDataCodes.Fact, "Typed Garage");
        await AddFieldAsync(database, cleared, CaseDataFieldNames.RepairerId, CaseDataCodes.Confirmed, string.Empty);
        var garage = await AddContactAsync(database, "Oakwood Repairs", "repairer");
        var otherGarage = await AddContactAsync(database, "Elsewhere Repairs", "repairer");
        await ApplyAsync(database, Message("m-1", GarageChat), Message("m-2", OtherChat));
        await ConfirmChatAsync(database, GarageChat, garage, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, otherGarage, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-1", held);
        await LinkAsync(database, "m-1", cleared);
        await LinkAsync(database, "m-1", ambiguous);
        await LinkAsync(database, "m-2", ambiguous);

        await SweepOf(database).ExecuteAsync(10, CancellationToken.None);

        Assert.Equal("Typed Garage", await FieldAsync(database, held, CaseDataFieldNames.RepairerName));
        Assert.Null(await FieldAsync(database, held, CaseDataFieldNames.RepairerId));
        Assert.Equal(string.Empty, await FieldAsync(database, cleared, CaseDataFieldNames.RepairerId));
        Assert.Null(await FieldAsync(database, cleared, CaseDataFieldNames.RepairerName));
        Assert.Null(await FieldAsync(database, ambiguous, CaseDataFieldNames.RepairerId));
        Assert.Equal(
            0,
            await database.ScalarAsync<int>("SELECT COUNT(*) FROM CaseWorkflowEvents WHERE EventType = N'whatsapp_party_filled'"));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT SUM(Version) FROM CaseWorkflows"));
    }

    /// <summary>
    /// A Claim Source is a candidate only while it is linked to the Case's
    /// Principal: an unlinked one fills nothing, and one linked among several
    /// unlinked contacts is no tie, so the linked one fills.
    /// </summary>
    [Fact]
    public async Task AClaimSourceNotLinkedToTheCasesPrincipalFillsNothingWhileTheLinkedOneAmongSeveralFills()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var unlinkedOnly = await SeedCaseAsync(database, 51);
        var mixed = await SeedCaseAsync(database, 52);
        var stranger = await AddContactAsync(database, "Stranger Claims", "claim_source");
        var partner = await AddContactAsync(database, "Partner Claims", "claim_source");
        await LinkToCasesPrincipalAsync(database, partner);
        await ApplyAsync(database, Message("m-1", InsurerChat), Message("m-2", OtherChat));
        await ConfirmChatAsync(database, InsurerChat, stranger, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, partner, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-1", unlinkedOnly);
        await LinkAsync(database, "m-1", mixed);
        await LinkAsync(database, "m-2", mixed);

        Assert.Equal(new WhatsAppPartyFillSummary(2, 1), await SweepOf(database).ExecuteAsync(10, CancellationToken.None));

        Assert.Null(await FieldAsync(database, unlinkedOnly, CaseDataFieldNames.ClaimSourceId));
        Assert.Equal(partner.ToString("D"), await FieldAsync(database, mixed, CaseDataFieldNames.ClaimSourceId));
        Assert.Equal("Partner Claims", await FieldAsync(database, mixed, CaseDataFieldNames.ClaimSourceName));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM CaseDataFields WHERE FieldName = N'claim_source_id'"));
    }

    /// <summary>
    /// The write rechecks the link under the workflow lock: a Claim Source the
    /// candidates read as linked but whose link is gone by the write fills
    /// nothing, and a Repairer with no link still fills.
    /// </summary>
    [Fact]
    public async Task AClaimSourceWhosePrincipalLinkIsGoneByTheWriteFillsNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 61);
        var insurer = await AddContactAsync(database, "Hallam Claims", "claim_source");
        var store = new EfWhatsAppPartyFillStore(Factory(database));

        // Not linked: the write refuses it even though nothing above filtered it.
        Assert.False(await store.FillAsync(new(caseId, WhatsAppPartyRole.ClaimSource, insurer), At, CancellationToken.None));
        Assert.Null(await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceId));

        // Linked, then the link removed before the write: still nothing.
        await LinkToCasesPrincipalAsync(database, insurer);
        await database.ExecuteAsync($"DELETE ContactPrincipalLinks WHERE OrganizationId = '{insurer:D}'");
        Assert.False(await store.FillAsync(new(caseId, WhatsAppPartyRole.ClaimSource, insurer), At, CancellationToken.None));
        Assert.Null(await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceId));

        // Linked: the same write fills.
        await LinkToCasesPrincipalAsync(database, insurer);
        Assert.True(await store.FillAsync(new(caseId, WhatsAppPartyRole.ClaimSource, insurer), At, CancellationToken.None));
        Assert.Equal(insurer.ToString("D"), await FieldAsync(database, caseId, CaseDataFieldNames.ClaimSourceId));
    }

    /// <summary>
    /// The write holds the Claim Source's link row until it commits: a contact
    /// administrator's delete of the link, made while the fill is writing,
    /// waits for the fill rather than overtaking it.
    /// </summary>
    [Fact]
    public async Task AFillHoldsTheClaimSourcesPrincipalLinkUntilItCommits()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var insurer = await AddContactAsync(database, "Hallam Claims", "claim_source");
        await LinkToCasesPrincipalAsync(database, insurer);
        var principalId = await database.ScalarAsync<Guid>(
            $"SELECT TOP 1 PrincipalId FROM ContactPrincipalLinks WHERE OrganizationId = '{insurer:D}'");

        await using var filling = await database.CreateContextAsync();
        await using var transaction = await filling.Database.BeginTransactionAsync(CancellationToken.None);
        Assert.True(await EfWhatsAppPartyFillStore.HoldsPrincipalLinkAsync(
            filling, insurer, principalId, CancellationToken.None));

        // The administrator's delete waits on the held row: under a short
        // command timeout it does not get through while the fill holds it.
        await using (var administrator = await database.CreateContextAsync())
        {
            administrator.Database.SetCommandTimeout(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<SqlException>(() =>
                administrator.Database.ExecuteSqlAsync($"DELETE FROM ContactPrincipalLinks WHERE OrganizationId = {insurer}"));
        }

        await transaction.CommitAsync(CancellationToken.None);

        // Released, the same delete goes through.
        await database.ExecuteAsync($"DELETE FROM ContactPrincipalLinks WHERE OrganizationId = '{insurer:D}'");
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ContactPrincipalLinks WHERE OrganizationId = '{insurer:D}'"));
    }

    [Fact]
    public async Task ADismissedLinkAnEndedMessageLinkAnInactiveContactAndATerminalCaseFillsNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var dismissedCase = await SeedCaseAsync(database, 21);
        var endedCase = await SeedCaseAsync(database, 22);
        var inactiveCase = await SeedCaseAsync(database, 23);
        var terminalCase = await SeedCaseAsync(database, 24, state: "CreatedInError");
        var dismissed = await AddContactAsync(database, "Dismissed Garage", "repairer");
        var confirmed = await AddContactAsync(database, "Oakwood Repairs", "repairer");
        var inactive = await AddContactAsync(database, "Closed Down Garage", "repairer", active: false);
        await ApplyAsync(database, Message("m-d", GarageChat), Message("m-e", InsurerChat), Message("m-i", OtherChat));
        await ConfirmChatAsync(database, GarageChat, dismissed, WhatsAppLinkStates.Dismissed);
        await ConfirmChatAsync(database, InsurerChat, confirmed, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, inactive, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-d", dismissedCase);
        await LinkAsync(database, "m-e", endedCase, ended: true);
        await LinkAsync(database, "m-i", inactiveCase);
        await LinkAsync(database, "m-e", terminalCase);

        var summary = await SweepOf(database).ExecuteAsync(10, CancellationToken.None);

        Assert.Equal(0, summary.Filled);
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM CaseDataFields WHERE FieldName = N'repairer_id'"));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT SUM(Version) FROM CaseWorkflows"));
    }

    [Fact]
    public async Task AFilledClaimSourceIsTheOneTheAuditLimitIsReadFrom()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 31);
        var insurer = await AddContactAsync(database, "Hallam Claims", "claim_source");
        await LinkToCasesPrincipalAsync(database, insurer);
        await database.ExecuteAsync(
            $"UPDATE Organizations SET AuditReports = N'never' WHERE Id = '{insurer:D}'");
        await ApplyAsync(database, Message("m-insurer", InsurerChat));
        await ConfirmChatAsync(database, InsurerChat, insurer, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, "m-insurer", caseId);

        await SweepOf(database).ExecuteAsync(10, CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var limit = await EfCaseAuditLimit.ReadAsync(context, caseId, CancellationToken.None);
        Assert.NotNull(limit);
        Assert.Equal("Hallam Claims", limit.ClaimSourceName);
        Assert.True(limit.Withholds);
    }

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    private static FillCasePartiesFromWhatsApp SweepOf(LocalDbTestDatabase database) =>
        new(new EfWhatsAppPartyFillStore(Factory(database)), new WhatsAppPartyFillCursor(), new FixedTimeProvider(At));

    private static async Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    Chat(GarageChat, "A garage"),
                    Chat(InsurerChat, "An insurer"),
                    Chat(OtherChat, "Another garage")
                ],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);

    private static WhatsAppChatInput Chat(string jid, string name) =>
        new(jid, name, false, null, null, null, null, null, false, At, 0, 0, null, false, false);

    private static WhatsAppMessageInput Message(string id, string chatJid) =>
        new(
            id, null, chatJid, false, null, null, null, At, "chat", null, null, false, "hello", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static async Task<Guid> AddContactAsync(
        LocalDbTestDatabase database,
        string name,
        string role,
        bool active = true,
        string? telephone = null,
        string? email = null,
        string? address = null,
        string? postcode = null)
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.Add(new OrganizationEntity
        {
            Role = role, Id = id, Name = name, Active = active, Version = 1, Telephone = telephone, Email = email,
            Address = address, Postcode = postcode
        });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task LinkToCasesPrincipalAsync(LocalDbTestDatabase database, Guid organizationId)
    {
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        context.Add(new ContactPrincipalLinkEntity { PrincipalId = principal.Id, OrganizationId = organizationId });
        await context.SaveChangesAsync();
    }

    private static async Task ConfirmChatAsync(
        LocalDbTestDatabase database, string chatJid, Guid organizationId, string state)
    {
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{chatJid}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            OrganizationId = organizationId,
            State = state,
            EvidenceKind = WhatsAppLinkEvidence.Staff,
            CreatedAtUtc = At,
            OperationKey = "chat-" + chatJid + "-" + organizationId.ToString("N"),
            Version = 1
        });
        await context.SaveChangesAsync();
    }

    private static async Task LinkAsync(
        LocalDbTestDatabase database, string providerMessageId, Guid caseId, bool ended = false)
    {
        var messageId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = "staff",
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = "link-" + providerMessageId + "-" + caseId.ToString("N"),
            UnlinkedAtUtc = ended ? At.AddMinutes(1) : null,
            UnlinkedByActor = ended ? "staff" : null,
            UnlinkReason = ended ? "staff" : null
        });
        await context.SaveChangesAsync();
    }

    private static async Task AddFieldAsync(
        LocalDbTestDatabase database, Guid caseId, string fieldName, string valueKind, string value)
    {
        await using var context = await database.CreateContextAsync();
        context.Add(new CaseDataFieldEntity
        {
            WorkId = caseId,
            FieldName = fieldName,
            ValueKind = valueKind,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = CaseDataCodes.StaffCorrection,
            SourceIdentity = "staff",
            SourceLabel = "party fill fixture",
            PolicyKey = "party-fill-fixture",
            PolicyVersion = 1,
            ConfirmedByActor = valueKind == CaseDataCodes.Confirmed ? "staff" : null,
            ConfirmedAtUtc = valueKind == CaseDataCodes.Confirmed ? At : null
        });
        await context.SaveChangesAsync();
    }

    private static async Task<string?> FieldAsync(LocalDbTestDatabase database, Guid caseId, string fieldName)
    {
        await using var context = await database.CreateContextAsync();
        return await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == caseId && item.FieldName == fieldName)
            .Select(item => item.Value)
            .SingleOrDefaultAsync();
    }

    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database, int sequence, string state = "NotReady")
    {
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var id = Guid.NewGuid();
        context.Add(new CaseEntity
        {
            Id = id,
            PrincipalId = principal.Id,
            SequenceLineageId = principal.SequenceLineageId,
            Year = 2031,
            Sequence = sequence,
            Reference = $"QDOS31{sequence:000}",
            Type = "inspection",
            InitialState = "NotReady",
            CustodyState = "confirmed",
            CreatedAtUtc = At,
            ConcurrencyToken = Guid.NewGuid()
        });
        context.AddRange(
            new CaseWorkflowEntity { CaseId = id, State = state, Version = 0, ConcurrencyToken = Guid.NewGuid() },
            new CaseDataSnapshotEntity
            {
                WorkId = id, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false, AcceptedAtUtc = At
            });
        await context.SaveChangesAsync();
        return id;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
