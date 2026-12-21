using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class InspectionAddressChoicesPersistenceTests
{
    [Fact]
    public async Task StoragePersistsAndPrincipalHistoryIsDistinctNewestFirst()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = AutomationMcpTestSupport.WithAutomationMcp(baseFactory);
        var currentId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(factory);
        var priorIds = await CloneCasesAsync(factory, currentId, 4);
        var duplicateOlderId = priorIds[0];
        var duplicateNewerId = priorIds[1];
        var newestId = priorIds[2];
        var imageBasedId = priorIds[3];

        await SaveInspectionAsync(factory, currentId, "99 Current Road", "14 Storage Lane");
        await SaveInspectionAsync(factory, duplicateOlderId, "1 Previous Street");
        await SaveInspectionAsync(factory, duplicateNewerId, "1 previous street");
        await SaveInspectionAsync(factory, newestId, "2 Newer Avenue");
        await SaveInspectionAsync(
            factory,
            imageBasedId,
            Ext18InspectionAddressPolicy.ImageBasedAssessment,
            mode: CaseInspectionMode.ImageBasedAssessment);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            await SetConfirmationTimeAsync(context, duplicateOlderId, new(2031, 5, 1, 9, 0, 0, TimeSpan.Zero));
            await SetConfirmationTimeAsync(context, duplicateNewerId, new(2031, 5, 2, 9, 0, 0, TimeSpan.Zero));
            await SetConfirmationTimeAsync(context, newestId, new(2031, 5, 3, 9, 0, 0, TimeSpan.Zero));
        }

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var services = verificationScope.ServiceProvider;
        var projection = await services.GetRequiredService<ICaseDataQueries>()
            .GetAsync(currentId, CaseWorkSelector.Current, CancellationToken.None);
        var previous = await services.GetRequiredService<IInspectionAddressChoicesQueries>()
            .GetPreviousAddressesAsync(currentId, CancellationToken.None);

        Assert.Equal("14 Storage Lane", projection?.Inspection.StorageLocation?.Confirmed?.Value);
        Assert.Equal(
            CaseDataSourceKind.StaffCorrection,
            projection?.Inspection.StorageLocation?.Confirmed?.Source.Kind);
        Assert.Null(projection?.Inspection.RepairerAddress?.Current?.Value);
        Assert.Equal(["2 Newer Avenue", "1 previous street"], previous);
        Assert.DoesNotContain("99 Current Road", previous);
        Assert.DoesNotContain(Ext18InspectionAddressPolicy.ImageBasedAssessment, previous);
    }

    /// <summary>
    /// A Case offers the active reviewed inspection locations linked to its
    /// Principal, ordered by name alone (docs/product/vehicle-checks-and-valuations.md: reference data "may rank
    /// suggestions but never choose an address").
    /// </summary>
    [Fact]
    public async Task ReviewedLocationsAreThePrincipalsActiveLinkedRowsInNameOrder()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = AutomationMcpTestSupport.WithAutomationMcp(baseFactory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Guid casePrincipalId;
        Guid otherPrincipalId;
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            casePrincipalId = await context.Cases.Where(item => item.Id == caseId)
                .Select(item => item.PrincipalId).SingleAsync();
            otherPrincipalId = await context.Principals.Where(item => item.Id != casePrincipalId)
                .OrderBy(item => item.Code).Select(item => item.Id).FirstAsync();
        }
        var locations = services.GetRequiredService<IInspectionLocationAdministration>();
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        async Task<Guid> SaveLocationAsync(string name, string address, bool active, Guid principalId) =>
            (await locations.SaveAsync(
                new(
                    administrator,
                    name,
                    address,
                    "TE1 1ST",
                    active,
                    "register",
                    $"row-{name}",
                    new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero),
                    [principalId],
                    $"inspection-location:{name}"),
                CancellationToken.None)).Id;
        var charlie = await SaveLocationAsync("Charlie Yard", "3 Test Street, Testtown", true, casePrincipalId);
        var alpha = await SaveLocationAsync("Alpha Body Centre", "1 Test Street, Testtown", true, casePrincipalId);
        await SaveLocationAsync("Bravo Garage", "2 Test Street, Testtown", false, casePrincipalId);
        await SaveLocationAsync("Delta Depot", "4 Test Street, Testtown", true, otherPrincipalId);

        var offered = await services.GetRequiredService<IInspectionAddressChoicesQueries>()
            .GetDirectoryLocationsAsync(caseId, CancellationToken.None);

        Assert.Equal(
            [
                new DirectoryInspectionLocation(alpha, "Alpha Body Centre", "1 Test Street, Testtown"),
                new DirectoryInspectionLocation(charlie, "Charlie Yard", "3 Test Street, Testtown")
            ],
            offered);
        await Assert.ThrowsAsync<ArgumentException>(() => services.GetRequiredService<IInspectionAddressChoicesQueries>()
            .GetDirectoryLocationsAsync(Guid.Empty, CancellationToken.None));
    }

    [Fact]
    public async Task AutomationDetailsUpdatePreservesStorageLocation()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = AutomationMcpTestSupport.WithAutomationMcp(baseFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("http://localhost")
        });
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(factory);
        await SaveInspectionAsync(factory, caseId, "99 Current Road", "14 Storage Lane");
        var version = await AutomationMcpTestSupport.GetWorkflowVersionAsync(factory, caseId);
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, "automation.cases");
        var lease = await AutomationMcpTestSupport.BeginEditAsync(client, token, caseId, version, 41);

        using var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                42,
                "pegasus_case_update_details",
                new
                {
                    caseId,
                    expectedVersion = lease.CaseVersion,
                    editLeaseToken = lease.LeaseToken,
                    operationKey = $"mcp:inspect-at-{Guid.NewGuid():N}",
                    reason = "Updated an unrelated case detail",
                    claimantName = "Updated claimant"
                }));
        _ = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var projection = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("14 Storage Lane", projection?.Inspection.StorageLocation?.Confirmed?.Value);
    }

    [Fact]
    public async Task MergedWhatsAppImageSourcesOfferTheirContactsAddressesNotTheCasesClaimSourceAndNeverChangeASettledAddress()
    {
        const string firstChatJid = "447700900811@s.whatsapp.net";
        const string secondChatJid = "447700900812@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 11, 0, 0, TimeSpan.Zero);
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-inspect-at-image-source-token"));
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(baseFactory);
        await SaveInspectionAsync(baseFactory, caseId, "99 Home Street, Leeds");

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var queries = services.GetRequiredService<IInspectionAddressChoicesQueries>();
        var whatsAppStore = services.GetRequiredService<IWhatsAppStore>();

        Guid mailClaimSourceId;
        Guid hallamClaimsId;
        Guid oakwoodRepairsId;
        string caseReference;
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            caseReference = await context.Cases.Where(item => item.Id == caseId)
                .Select(item => item.Reference)
                .SingleAsync();
            // Case's own Claim Source from mail: holds an address, must never leak into Image Source options.
            mailClaimSourceId = Guid.NewGuid();
            context.Add(new OrganizationEntity
            {
                Id = mailClaimSourceId,
                Role = "claim_source",
                Name = "Mail Insurer Ltd",
                Address = "1 Mail Plaza, London",
                Postcode = "EC1A 1AA",
                Active = true,
                Version = 0
            });
            context.Add(new CaseDataFieldEntity
            {
                WorkId = caseId,
                FieldName = CaseDataFieldNames.ClaimSourceId,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = mailClaimSourceId.ToString("D"),
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "mail-source",
                SourceLabel = "Mail",
                PolicyKey = "test",
                PolicyVersion = 1
            });
            context.Add(new CaseDataFieldEntity
            {
                WorkId = caseId,
                FieldName = CaseDataFieldNames.ClaimSourceVersion,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Integer,
                Value = "0",
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "mail-source",
                SourceLabel = "Mail",
                PolicyKey = "test",
                PolicyVersion = 1
            });
            context.Add(new CaseDataFieldEntity
            {
                WorkId = caseId,
                FieldName = CaseDataFieldNames.ClaimSourceName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = "Mail Insurer Ltd",
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "mail-source",
                SourceLabel = "Mail",
                PolicyKey = "test",
                PolicyVersion = 1
            });

            // A merged manual-upload Image intake and an unmerged (awaiting) WhatsApp Image intake offer nothing.
            var manualReceiptId = Guid.NewGuid();
            AddMinimalReceipt(context, manualReceiptId, "manual_upload", $"manual-merged:{manualReceiptId:N}", at);
            AddImageIntake(context, manualReceiptId, "manual_upload", $"manual-merged:{manualReceiptId:N}", "AB12CDE", "AB12CDE-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase), caseId, caseReference, at);

            var awaitingReceiptId = Guid.NewGuid();
            AddMinimalReceipt(context, awaitingReceiptId, "whatsapp", "wa-awaiting-token", at);
            AddImageIntake(context, awaitingReceiptId, "whatsapp", "wa-awaiting-token", "CD34EFG", "CD34EFG-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction), null, null, at);

            await context.SaveChangesAsync();
        }

        await whatsAppStore.ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 2, 3, 0, 0, 0, null, false, at, 1),
                null,
                [
                    new WhatsAppChatInput(firstChatJid, "Hallam chat", false, null, null, null, null, null, false, at, 0, 0, null, false, false),
                    new WhatsAppChatInput(secondChatJid, "Oakwood chat", false, null, null, null, null, null, false, at, 0, 0, null, false, false)
                ],
                null,
                [
                    WhatsAppPhoto("wa-awaiting-token", firstChatJid, at),
                    WhatsAppPhoto("wa-merged-1", firstChatJid, at.AddMinutes(1)),
                    WhatsAppPhoto("wa-merged-2", secondChatJid, at.AddMinutes(2))
                ],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);

        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = ProviderMessageId WHERE ProviderMessageId IN (N'wa-awaiting-token', N'wa-merged-1', N'wa-merged-2')");
            var firstChat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(row => row.ChatJid == firstChatJid);
            var secondChat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(row => row.ChatJid == secondChatJid);

            hallamClaimsId = Guid.NewGuid();
            var principalOrgId = Guid.NewGuid();
            var noAddressGarageId = Guid.NewGuid();
            oakwoodRepairsId = Guid.NewGuid();
            context.AddRange(
                new OrganizationEntity
                {
                    Id = hallamClaimsId, Role = "claim_source", Name = "Hallam Claims",
                    Address = "42 Yard Way", Postcode = "S1 2AB", Active = true, Version = 0
                },
                new OrganizationEntity
                {
                    Id = principalOrgId, Role = "principal", Name = "Principal Org",
                    Address = "9 Principal Row", Postcode = "LS1 1AA", Active = true, Version = 0
                },
                new OrganizationEntity
                {
                    Id = noAddressGarageId, Role = "repairer", Name = "No Address Garage",
                    Address = null, Postcode = null, Active = true, Version = 0
                },
                new OrganizationEntity
                {
                    Id = oakwoodRepairsId, Role = "repairer", Name = "Oakwood Repairs",
                    Address = "12 Oak Lane", Postcode = "OL1 3QR", Active = true, Version = 0
                });
            context.AddRange(
                new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = firstChat.Id, OrganizationId = hallamClaimsId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "src-addr-1", Version = 1
                },
                new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = firstChat.Id, OrganizationId = principalOrgId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "src-addr-2", Version = 1
                },
                new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = firstChat.Id, OrganizationId = noAddressGarageId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "src-addr-3", Version = 1
                },
                new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = secondChat.Id, OrganizationId = oakwoodRepairsId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "src-addr-4", Version = 1
                });
            await context.SaveChangesAsync();
        }

        // Control: no merged WhatsApp images yet -> empty in exactly 1 SQL statement (mail Claim Source, merged manual upload, awaiting WA excluded).
        counter.Reset();
        Assert.Empty(await queries.GetImageSourceAddressesAsync(caseId, CancellationToken.None));
        Assert.True(
            counter.Count == 1,
            $"GetImageSourceAddressesAsync with no merged WhatsApp images sent {counter.Count} SQL commands; expected 1."
            + Environment.NewLine + counter.Describe());
        await Assert.ThrowsAsync<ArgumentException>(() => queries.GetImageSourceAddressesAsync(Guid.Empty, CancellationToken.None));

        // Warm Case page with WhatsApp configured and 0 merged WhatsApp images: measure its SQL count.
        using var client = IntakeWebDriver.CreateClient(factory);
        _ = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        counter.Reset();
        _ = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var caseCommandsWithoutMerged = counter.Count;
        var caseDescriptionWithoutMerged = counter.Describe();

        // Merge first WhatsApp Image intake (mismatch: Case Claim Source is Mail Insurer Ltd; chat is Hallam Claims).
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var mergedFirstId = Guid.NewGuid();
            AddMinimalReceipt(context, mergedFirstId, "whatsapp", "wa-merged-1", at.AddMinutes(1));
            AddImageIntake(context, mergedFirstId, "whatsapp", "wa-merged-1", "EF56GHJ", "EF56GHJ-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase), caseId, caseReference, at.AddMinutes(1));
            await context.SaveChangesAsync();
        }

        var singleSource = await queries.GetImageSourceAddressesAsync(caseId, CancellationToken.None);
        Assert.Equal(
            [new ImageSourceInspectionAddress(hallamClaimsId, "Hallam Claims", ContactRole.ClaimSource, "42 Yard Way, S1 2AB")],
            singleSource);
        var settledAfterFirstMerge = await services.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("99 Home Street, Leeds", settledAfterFirstMerge?.Inspection.Address.Confirmed?.Value);

        // Merge second WhatsApp Image intake from a Repairer chat -> BOTH sources offered in name order.
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var mergedSecondId = Guid.NewGuid();
            AddMinimalReceipt(context, mergedSecondId, "whatsapp", "wa-merged-2", at.AddMinutes(2));
            AddImageIntake(context, mergedSecondId, "whatsapp", "wa-merged-2", "KL78MNP", "KL78MNP-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase), caseId, caseReference, at.AddMinutes(2));
            await context.SaveChangesAsync();
        }

        counter.Reset();
        var bothSources = await queries.GetImageSourceAddressesAsync(caseId, CancellationToken.None);
        // The chats are read from the Case first and the contacts only when there is one (#2861).
        Assert.True(
            counter.Count == 2,
            $"GetImageSourceAddressesAsync with two merged WhatsApp records sent {counter.Count} SQL commands; expected 2."
            + Environment.NewLine + counter.Describe());
        Assert.Equal(
            [
                new ImageSourceInspectionAddress(hallamClaimsId, "Hallam Claims", ContactRole.ClaimSource, "42 Yard Way, S1 2AB"),
                new ImageSourceInspectionAddress(oakwoodRepairsId, "Oakwood Repairs", ContactRole.Repairer, "12 Oak Lane, OL1 3QR")
            ],
            bothSources);

        // Case page with WhatsApp configured and 2 merged WhatsApp records sends one SQL command more than with 0: the contacts read.
        counter.Reset();
        _ = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.True(
            counter.Count == caseCommandsWithoutMerged + 1,
            $"Case GET with WhatsApp configured went from {caseCommandsWithoutMerged} to {counter.Count} SQL commands after merging two WhatsApp records; expected one more."
            + Environment.NewLine + caseDescriptionWithoutMerged
            + Environment.NewLine + "---" + Environment.NewLine + counter.Describe());

        // Case page in edit mode: Inspect at offers both Image Sources named by contact/role + one-line differing notice.
        var admin = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var version = await AutomationMcpTestSupport.GetWorkflowVersionAsync(baseFactory, caseId);
        var adminLease = await services.GetRequiredService<CaseEditLeases>()
            .ClaimAsync(new(caseId, version, admin, $"src-addr-lease:{caseId:N}"), CancellationToken.None);
        var htmlWithNotice = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var decodedWithNotice = WebUtility.HtmlDecode(htmlWithNotice);
        Assert.Contains(
            "value=\"ImageSourceLocation\" data-address=\"42 Yard Way, S1 2AB\"",
            htmlWithNotice,
            StringComparison.Ordinal);
        Assert.Contains("Image Source · Hallam Claims (Claim Source)", decodedWithNotice, StringComparison.Ordinal);
        Assert.Contains(
            "value=\"ImageSourceLocation\" data-address=\"12 Oak Lane, OL1 3QR\"",
            htmlWithNotice,
            StringComparison.Ordinal);
        Assert.Contains("Image Source · Oakwood Repairs (Repairer)", decodedWithNotice, StringComparison.Ordinal);
        Assert.Contains("data-inspection-image-source-notice", htmlWithNotice, StringComparison.Ordinal);
        var inspectionSection = Regex.Match(
            decodedWithNotice,
            "<section[^>]*id=\"section-inspection\"[^>]*>.*?</section>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(inspectionSection.Success);
        Assert.DoesNotContain("Mail Insurer Ltd", inspectionSection.Value, StringComparison.Ordinal);

        // Once staff save one of the Image Source addresses onto the Case, the differing notice disappears.
        await services.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                version,
                admin,
                $"save-img-src:{caseId:N}",
                "Staff chose merged image source address.",
                adminLease.Token)
            {
                Inspection = new(
                    CaseReportAddressTreatment.PhysicalVehicleLocation,
                    "42 Yard Way, S1 2AB",
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null)
            },
            CancellationToken.None);
        var htmlAfterChoosing = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.DoesNotContain("data-inspection-image-source-notice", htmlAfterChoosing, StringComparison.Ordinal);
        Assert.Contains("Image Source · Hallam Claims (Claim Source)", WebUtility.HtmlDecode(htmlAfterChoosing), StringComparison.Ordinal);
    }

    private static WhatsAppMessageInput WhatsAppPhoto(string id, string chatJid, DateTimeOffset at) =>
        new(
            id, null, chatJid, false, null, "Sender", null, at, "image", null, null, false, null, null, "photo.jpg",
            "image/jpeg", 10, new string('A', 64), true, null, null, null, null, null, null, null, null, null);

    private static void AddMinimalReceipt(
        PegasusDbContext context,
        Guid receiptId,
        string channel,
        string token,
        DateTimeOffset at) =>
        context.Add(new IntakeReceiptEntity
        {
            Id = receiptId,
            SourceFileName = "photo.jpg",
            MediaType = "image/jpeg",
            SourceLength = 1,
            SourceHash = new string('1', 64),
            SourceChannel = channel,
            ExternalReceiptToken = token,
            ReceivedAtUtc = at,
            ProcessedAtUtc = at,
            SourceReaderKey = "image-source-test",
            SourceReaderVersion = "1",
            Version = 0,
            Decision = "image_intake_registered",
            DecisionReason = "Test fixture",
            EvidenceJson = "[]",
            FieldsJson = "[]",
            OcrCandidatesJson = "[]"
        });

    private static void AddImageIntake(
        PegasusDbContext context,
        Guid receiptId,
        string channel,
        string token,
        string registration,
        string reference,
        string lifecycleState,
        Guid? mergedCaseId,
        string? mergedCaseReference,
        DateTimeOffset at) =>
        context.Add(new ImageIntakeEntity
        {
            Id = Guid.NewGuid(),
            OriginReceiptId = receiptId,
            SourceChannel = channel,
            ExternalReceiptToken = token,
            SourceHash = new string('1', 64),
            EvaluationRevisionId = Guid.NewGuid(),
            NormalizedVehicleRegistration = registration,
            ImageIntakeReference = reference,
            CreatedAtUtc = at,
            CreatedByActorKind = "SystemWorker",
            CreatedByActorSubjectId = "image-intake-automation",
            Reason = "Test fixture",
            CreationOperationKey = $"img-src-test:{receiptId:N}",
            RequestFingerprint = new string('2', 64),
            LifecycleState = lifecycleState,
            LifecycleVersion = 1,
            MergedIntoCaseId = mergedCaseId,
            MergedIntoCaseReference = mergedCaseReference
        });

    private static async Task SaveInspectionAsync(
        WebApplicationFactory<Program> factory,
        Guid caseId,
        string address,
        string? storageLocation = null,
        CaseInspectionMode mode = CaseInspectionMode.PhysicalAddress)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var current = await services.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The accepted case was not found.");
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var lease = await services.GetRequiredService<CaseEditLeases>()
            .ClaimAsync(
                new(caseId, current.Version, actor, $"lease-{Guid.NewGuid():N}"),
                CancellationToken.None);
        await services.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                current.Version,
                actor,
                $"save-{Guid.NewGuid():N}",
                "Confirmed inspection choice fixture",
                lease.Token)
            {
                Inspection = new(
                    mode == CaseInspectionMode.ImageBasedAssessment
                        ? CaseReportAddressTreatment.ImageBasedAssessment
                        : CaseReportAddressTreatment.PhysicalVehicleLocation,
                    address,
                    null,
                    storageLocation,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null)
            },
            CancellationToken.None);
    }

    private static async Task<Guid[]> CloneCasesAsync(
        WebApplicationFactory<Program> factory,
        Guid sourceCaseId,
        int count)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var sourceCase = await context.Cases.AsNoTracking()
            .SingleAsync(item => item.Id == sourceCaseId);
        var sourceSnapshot = await context.CaseDataSnapshots.AsNoTracking()
            .SingleAsync(item => item.WorkId == sourceCaseId);
        var ids = new Guid[count];
        for (var index = 0; index < count; index++)
        {
            var caseId = Guid.NewGuid();
            ids[index] = caseId;
            var sequence = sourceCase.Sequence + index + 1;
            var clone = new CaseEntity
            {
                Id = caseId,
                PrincipalId = sourceCase.PrincipalId,
                SequenceLineageId = sourceCase.SequenceLineageId,
                Year = sourceCase.Year,
                Sequence = sequence,
                Reference = $"{sourceCase.Reference}-H{index + 1}",
                Type = sourceCase.Type,
                InitialState = sourceCase.InitialState,
                CustodyState = sourceCase.CustodyState,
                OriginIntakeReceiptId = sourceCase.OriginIntakeReceiptId,
                InstructionComplete = sourceCase.InstructionComplete,
                ImagesComplete = sourceCase.ImagesComplete,
                CreatedAtUtc = sourceCase.CreatedAtUtc.AddMinutes(index + 1),
                ConcurrencyToken = Guid.NewGuid()
            };
            context.Cases.Add(clone);
            context.CaseDataSnapshots.Add(new()
            {
                WorkId = caseId,
                OriginIntakeReceiptId = sourceSnapshot.OriginIntakeReceiptId,
                OriginSourceChannel = sourceSnapshot.OriginSourceChannel,
                OriginExternalReceiptToken = sourceSnapshot.OriginExternalReceiptToken,
                OriginSourceHash = sourceSnapshot.OriginSourceHash,
                OriginReceivedAtUtc = sourceSnapshot.OriginReceivedAtUtc,
                SourceReaderKey = sourceSnapshot.SourceReaderKey,
                SourceReaderVersion = sourceSnapshot.SourceReaderVersion,
                ExtractionPolicyKey = sourceSnapshot.ExtractionPolicyKey,
                ExtractionPolicyVersion = sourceSnapshot.ExtractionPolicyVersion,
                CompletenessPolicyKey = sourceSnapshot.CompletenessPolicyKey,
                CompletenessPolicyVersion = sourceSnapshot.CompletenessPolicyVersion,
                CompletenessPolicySatisfied = sourceSnapshot.CompletenessPolicySatisfied,
                AcceptedAtUtc = sourceSnapshot.AcceptedAtUtc.AddMinutes(index + 1)
            });
            context.CaseWorkflows.Add(new()
            {
                CaseId = caseId,
                Case = clone,
                State = nameof(CaseLifecycleState.NotReady),
                ConcurrencyToken = Guid.NewGuid()
            });
        }
        await context.SaveChangesAsync();
        return ids;
    }

    private static Task<int> SetConfirmationTimeAsync(
        PegasusDbContext context,
        Guid caseId,
        DateTimeOffset confirmedAtUtc) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseDataFields SET ConfirmedAtUtc = {confirmedAtUtc} WHERE WorkId = {caseId} AND FieldName = {"inspection_address"} AND ValueKind = {"confirmed"}");
}
