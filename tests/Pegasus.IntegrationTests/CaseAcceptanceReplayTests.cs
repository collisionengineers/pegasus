using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed partial class CaseAcceptanceReplayTests
{
    private const string PrincipalCode = QdosPrincipal.Code;
    private static readonly DateTimeOffset RecordedAtUtc =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor AcceptingActor = ActionActor.Staff(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        [StaffRole.Administrator]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkingReceiptQueuesOnlyItsPhotosOnceWhenReaderEnabled(bool enabled)
    {
        using var original = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DashboardReaderGate>();
            services.AddSingleton(new DashboardReaderGate(enabled));
        }));
        var origin = await CreateReadyReceiptAsync(factory.Services, PrincipalCode);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var accepted = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>().ExecuteAsync(
            new(origin.Id, origin.Version, AcceptingActor, "dashboard:accept", CaseType.Inspection,
                PrincipalCode, new(true, true)), CancellationToken.None);
        var incoming = await CreateReadyReceiptAsync(factory.Services, PrincipalCode);
        var oldPhoto = Guid.NewGuid();
        var firstPhoto = Guid.NewGuid();
        var secondPhoto = Guid.NewGuid();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            foreach (var (id, receipt) in new[] { (oldPhoto, origin.Id), (firstPhoto, incoming.Id), (secondPhoto, incoming.Id) })
                db.IntakeAssets.Add(new IntakeAssetEntity
                {
                    Id = id, IntakeReceiptId = receipt, SourceLabel = "photo.jpg", FileName = "photo.jpg",
                    MediaType = "image/jpeg", Kind = "attachment", Disposition = "attachment", ContentLength = 1,
                    ContentHash = new string('A', 64), StorageKey = id.ToString("N")
                });
            await db.SaveChangesAsync();
        }
        var caseId = accepted.Identity.CaseId;
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, 0, AcceptingActor, "dashboard:lease"), CancellationToken.None);
        var request = new LinkIntakeRequest(incoming.Id, caseId, incoming.Version, lease.Version, lease.Token,
            AcceptingActor, "dashboard:link", "Link the received item.");
        var linker = scope.ServiceProvider.GetRequiredService<ILinkIntake>();
        await linker.ExecuteAsync(request, CancellationToken.None);
        await linker.ExecuteAsync(request, CancellationToken.None);
        await using var verify = await dbFactory.CreateDbContextAsync();
        var keys = await verify.ExternalWorkItems.Where(item => item.Kind == ExternalWorkKinds.DashboardPhoto)
            .Select(item => item.OperationKey).ToListAsync();
        Assert.Equal(enabled ? 2 : 0, keys.Count);
        if (enabled)
        {
            Assert.Contains(keys, key => key.Contains(firstPhoto.ToString("N"), StringComparison.Ordinal));
            Assert.Contains(keys, key => key.Contains(secondPhoto.ToString("N"), StringComparison.Ordinal));
            Assert.DoesNotContain(keys, key => key.Contains(oldPhoto.ToString("N"), StringComparison.Ordinal));
        }
    }


    [Fact]
    public async Task ExactReplayReturnsOriginalAcceptanceAndEveryChangedCommandConflicts()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await CreateReadyReceiptAsync(factory.Services, PrincipalCode);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var reviewedVersion = await ReadReceiptVersionAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var acceptIntake = scope.ServiceProvider.GetRequiredService<IAcceptIntake>();
        var request = new AcceptIntakeRequest(
            receipt.Id,
            reviewedVersion,
            AcceptingActor,
            "acceptance:exact-replay",
            CaseType.Inspection,
            PrincipalCode,
            new(true, true));

        var first = await acceptIntake.ExecuteAsync(request, CancellationToken.None);
        await SetCaseCustodyStateAsync(factory.Services, "confirmed");
        var replay = await acceptIntake.ExecuteAsync(request, CancellationToken.None);

        Assert.False(first.IsDuplicate);
        Assert.True(replay.IsDuplicate);
        Assert.Equal(first.Identity, replay.Identity);
        Assert.Equal(first.InitialState, replay.InitialState);
        Assert.Equal(first.CustodyState, replay.CustodyState);
        Assert.Equal(first.CustodyWorkId, replay.CustodyWorkId);

        var persisted = await ReadAcceptancePersistenceAsync(factory.Services);
        Assert.Equal(reviewedVersion, persisted.ExpectedIntakeVersion);
        Assert.Matches("^[0-9a-f]{64}$", persisted.CommandFingerprint);
        Assert.Contains(PrincipalCode, persisted.CommandMaterialJson, StringComparison.Ordinal);
        Assert.Contains(request.Actor.SubjectId, persisted.CommandMaterialJson, StringComparison.Ordinal);
        Assert.Contains(nameof(StaffRole.Administrator), persisted.CommandMaterialJson, StringComparison.Ordinal);
        Assert.Equal(nameof(ActorKind.Staff), persisted.ActorKind);
        Assert.Equal(AcceptingActor.SubjectId, persisted.ActorSubjectId);
        Assert.Equal("[\"Administrator\"]", persisted.ActorRolesJson);
        Assert.Equal("Case created from received item.", persisted.Reason);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => acceptIntake.ExecuteAsync(request with { CaseType = (CaseType)2 }, CancellationToken.None));

        AcceptIntakeRequest[] changedRequests =
        [
            request with { OperationKey = "acceptance:different-key" },
            request with { CaseType = CaseType.Audit },
            request with
            {
                Completeness = request.Completeness with { ImagesComplete = false }
            },
            request with { AcceptedInspectionDeadline = new DateOnly(2031, 5, 20) },
            request with { Actor = ActionActor.Staff(
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                [StaffRole.Administrator]) },
            request with { Actor = ActionActor.Staff(
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                [StaffRole.User]) },
            request with { ExpectedVersion = reviewedVersion + 1 }
        ];

        foreach (var changedRequest in changedRequests)
        {
            var conflict = await Assert.ThrowsAsync<CaseAcceptanceOperationConflictException>(
                () => acceptIntake.ExecuteAsync(changedRequest, CancellationToken.None));
            Assert.Equal(receipt.Id, conflict.IntakeReceiptId);
            Assert.Equal(changedRequest.OperationKey, conflict.OperationKey);
        }

        Assert.Equal(1, await CountRowsAsync(factory.Services, "Cases"));
        Assert.Equal(1, await CountRowsAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(1, await CountRowsAsync(factory.Services, "CaseSequences"));
        Assert.Equal(1, await CountRowsAsync(factory.Services, "IntakeManualAssociations"));
        Assert.Equal(1, await CountRowsAsync(factory.Services, "IntakeMutationHistory"));
    }

    [Fact]
    public async Task ReceiptChangedAfterReviewCannotBeAccepted()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await CreateReadyReceiptAsync(factory.Services, PrincipalCode);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var reviewedVersion = await ReadReceiptVersionAsync(factory.Services);
        await AdvanceReceiptVersionAsync(factory.Services, receipt.Id);
        await using var scope = factory.Services.CreateAsyncScope();
        var acceptIntake = scope.ServiceProvider.GetRequiredService<IAcceptIntake>();

        await Assert.ThrowsAsync<IntakeVersionConflictException>(() => acceptIntake.ExecuteAsync(
            new(
                receipt.Id,
                reviewedVersion,
                AcceptingActor,
                "acceptance:stale-review",
                CaseType.Inspection,
                PrincipalCode,
                new(true, true)),
            CancellationToken.None));

        Assert.Equal(0, await CountRowsAsync(factory.Services, "Cases"));
        Assert.Equal(0, await CountRowsAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(0, await CountRowsAsync(factory.Services, "CaseSequences"));
    }

    [Fact]
    public async Task AcceptanceDoesNotRequireAUserCreationReason()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await CreateReadyReceiptAsync(factory.Services, PrincipalCode);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var reviewedVersion = await ReadReceiptVersionAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var acceptIntake = scope.ServiceProvider.GetRequiredService<IAcceptIntake>();

        var outcome = await acceptIntake.ExecuteAsync(
            new(
                receipt.Id,
                reviewedVersion,
                AcceptingActor,
                "acceptance:no-user-reason",
                CaseType.Inspection,
                PrincipalCode,
                new(true, true)),
            CancellationToken.None);
        Assert.False(outcome.IsDuplicate);
        Assert.Equal(1, await CountRowsAsync(factory.Services, "Cases"));
    }


    [Fact]
    public async Task UnlinkingTheAcceptedOriginCancelsTheCaseAndKeepsItsLineage()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await CreateReadyReceiptAsync(factory.Services, PrincipalCode);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var reviewedVersion = await ReadReceiptVersionAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var accepted = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>()
            .ExecuteAsync(
                new(
                    receipt.Id,
                    reviewedVersion,
                    AcceptingActor,
                    "acceptance:association-lifecycle",
                    CaseType.Inspection,
                    PrincipalCode,
                    new(true, true)),
                CancellationToken.None);
        var caseId = accepted.Identity.CaseId;
        await SeedOpenTaskAsync(factory.Services, caseId);
        var leases = scope.ServiceProvider.GetRequiredService<CaseEditLeases>();
        var reverse = scope.ServiceProvider.GetRequiredService<IReverseIntakeLink>();
        var link = scope.ServiceProvider.GetRequiredService<ILinkIntake>();
        var getIntake = scope.ServiceProvider.GetRequiredService<IGetIntake>();

        var beforeUnlink = Assert.IsType<IntakeReceipt>(await getIntake.ExecuteAsync(
            new(receipt.Id, AcceptingActor),
            CancellationToken.None));
        Assert.True(beforeUnlink.UnlinkCancelsCase);

        var unlinkLease = await leases.ClaimAsync(
            new(caseId, 0, AcceptingActor, "lease:association-unlink"),
            CancellationToken.None);
        var unlinkRequest = new ReverseIntakeLinkRequest(
            receipt.Id,
            caseId,
            reviewedVersion + 1,
            unlinkLease.Version,
            unlinkLease.Token,
            AcceptingActor,
            "association:unlink-accepted-origin",
            "The email that created this case was unlinked.");
        await reverse.ExecuteAsync(unlinkRequest, CancellationToken.None);
        var unlinked = Assert.IsType<IntakeReceipt>(await getIntake.ExecuteAsync(
            new(receipt.Id, AcceptingActor),
            CancellationToken.None));

        // The source email is gone, so the case it created is
        // cancelled — but its lineage is not. Both origins stay on the record.
        Assert.Equal(
            CaseLifecycleState.SourceEmailUnlinked,
            await ReadCaseStateAsync(factory.Services, caseId));
        Assert.Null(unlinked.CurrentCaseId);
        Assert.Equal(caseId, unlinked.AcceptedCaseId);
        Assert.False(unlinked.UnlinkCancelsCase);
        Assert.Equal(1, await CountRowsAsync(factory.Services, "CaseIntakeLinks"));
        var retainedTask = Assert.Single(
            await scope.ServiceProvider.GetRequiredService<ICaseTaskQueries>()
                .ListAsync(caseId, CancellationToken.None));
        Assert.Equal(CaseTaskState.Open, retainedTask.State);

        // The unlink is idempotent under replay, and a changed replay conflicts.
        await reverse.ExecuteAsync(unlinkRequest, CancellationToken.None);
        var unlinkReplay = Assert.IsType<IntakeReceipt>(await getIntake.ExecuteAsync(
            new(receipt.Id, AcceptingActor),
            CancellationToken.None));
        Assert.Equal(unlinked.Version, unlinkReplay.Version);
        Assert.Equal(unlinked.CurrentCaseId, unlinkReplay.CurrentCaseId);
        Assert.Equal(unlinked.AcceptedCaseId, unlinkReplay.AcceptedCaseId);
        await Assert.ThrowsAsync<IntakeOperationConflictException>(() =>
            reverse.ExecuteAsync(
                unlinkRequest with { Reason = "A conflicting replay reason." },
                CancellationToken.None));

        // Staff "Link to Case" reaches a Case in any lifecycle state (operator,
        // 24 September 2026): the relink is accepted, and it is only a link —
        // it does not reopen the cancelled Case.
        var relinkLease = await leases.ClaimAsync(
            new(caseId, unlinkLease.Version + 1, AcceptingActor, "lease:association-relink"),
            CancellationToken.None);
        await link.ExecuteAsync(
            new LinkIntakeRequest(
                receipt.Id,
                caseId,
                unlinked.Version,
                relinkLease.Version,
                relinkLease.Token,
                AcceptingActor,
                "association:relink-accepted-origin",
                "The current association was re-verified against retained evidence."),
            CancellationToken.None);
        var relinked = Assert.IsType<IntakeReceipt>(await getIntake.ExecuteAsync(
            new(receipt.Id, AcceptingActor),
            CancellationToken.None));
        Assert.Equal(caseId, relinked.CurrentCaseId);
        Assert.Equal(
            CaseLifecycleState.SourceEmailUnlinked,
            await ReadCaseStateAsync(factory.Services, caseId));
    }


    // ReviewPostUsesVersionRenderedInAcceptanceFormInsteadOfReloadedVersion
    // moved with the form it guarded. Acceptance no longer has a caller on the
    // received-item screen, so the guard now lives at
    // CaseCreateWebTests.CreatePostUsesTheVersionRenderedInTheFormInsteadOfAReloadedVersion,
    // pointed at the create screen.

    private static async Task<IntakeReceipt> CreateReadyReceiptAsync(
        IServiceProvider services,
        string principalCode)
    {
        var token = Guid.NewGuid().ToString("N");
        var sourceHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        return await store.StoreAsync(
            new(
                "acceptance-review.eml",
                "message/rfc822",
                1,
                sourceHash,
                new(IntakeSourceChannel.ManualUpload, token),
                RecordedAtUtc,
                RecordedAtUtc,
                "Acceptance replay test",
                // The staff acceptance form is the INT-26 manual path now: a
                // definitive instruction has its case before this page opens,
                // so what is left for a person to accept is material that
                // needs sorting.
                IntakeDecision.NeedsSorting,
                "Needs staff sorting",
                [],
                [
                    SourceField("Claimant name", "Replay claimant"),
                    SourceField("Claim number", "REPLAY-001"),
                    SourceField("Vehicle registration", "AB12CDE"),
                    SourceField("Inspection address", "Image Based Assessment")
                ],
                new(
                    principalCode,
                    "Replay claimant",
                    "REPLAY-001",
                    "AB12CDE",
                    null,
                    null,
                    null,
                    null,
                    null,
                    "Image Based Assessment"),
                [],
                null,
                null,
                "acceptance_test_reader",
                "1",
                "acceptance_test_policy",
                1),
            CancellationToken.None);
    }

    private static InstructionReviewField SourceField(string name, string value) =>
        new(
            name,
            value,
            [new(value, IntakeEvidenceSource.PdfContent, "retained acceptance test evidence")],
            IsDefaulted: false,
            HasConflict: false);

    private static async Task SeedPrincipalAsync(IServiceProvider services, string principalCode)
    {
        if (principalCode == QdosPrincipal.Code)
        {
            _ = await SeededPrincipals.QdosAsync(services);
            return;
        }

        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {"Replay provider"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {RecordedAtUtc})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO Principals
                (Id, OrganizationId, Code, SequenceLineageId, PredecessorId, SuccessorId, IsActive, Version)
            VALUES
                ({principalId}, {organizationId}, {principalCode}, {lineageId}, NULL, NULL, {true}, {0L})
            """);
    }

    private static async Task<long> ReadReceiptVersionAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT Version FROM IntakeReceipts";
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task AdvanceReceiptVersionAsync(IServiceProvider services, Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var updated = await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE IntakeReceipts SET Version = Version + 1 WHERE Id = {receiptId}");
        Assert.Equal(1, updated);
    }

    private static async Task SetCaseCustodyStateAsync(
        IServiceProvider services,
        string custodyState)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var updated = await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Cases SET CustodyState = {custodyState}");
        Assert.Equal(1, updated);
    }

    private static async Task SeedOpenTaskAsync(IServiceProvider services, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var inserted = await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseTasks (Id, CaseId, Description, State, Version, ConcurrencyToken, CreatedAtUtc) VALUES ({Guid.NewGuid()}, {caseId}, {"Retained open task"}, {"Open"}, {0L}, {Guid.NewGuid()}, {RecordedAtUtc})");
        Assert.Equal(1, inserted);
    }

    private static async Task<AcceptancePersistence> ReadAcceptancePersistenceAsync(
        IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText =
                """
                SELECT ExpectedIntakeVersion, AcceptanceCommandFingerprint,
                    AcceptanceCommandMaterialJson, ActorKind, ActorSubjectId,
                    ActorRolesJson, Reason
                FROM CaseIntakeLinks
                """;
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var result = new AcceptancePersistence(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6));
            Assert.False(await reader.ReadAsync());
            return result;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task<CaseLifecycleState> ReadCaseStateAsync(
        IServiceProvider services,
        Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        var state = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.State)
            .SingleAsync();
        return Enum.Parse<CaseLifecycleState>(state);
    }

    private static async Task<int> CountRowsAsync(IServiceProvider services, string tableName)
    {
        var allowed = tableName switch
        {
            "Cases" or "CaseIntakeLinks" or "CaseSequences"
                or "IntakeManualAssociations" or "IntakeMutationHistory" => tableName,
            _ => throw new ArgumentOutOfRangeException(nameof(tableName))
        };
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM [{allowed}]";
            return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private sealed record AcceptancePersistence(
        long ExpectedIntakeVersion,
        string CommandFingerprint,
        string CommandMaterialJson,
        string ActorKind,
        string ActorSubjectId,
        string ActorRolesJson,
        string Reason);
}
