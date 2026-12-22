using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class WorkflowProfilePersistenceTests
{
    private static readonly ActionActor Administrator =
        ActionActor.Staff(Guid.Parse("6a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b"), [StaffRole.Administrator]);

    [Fact]
    public async Task OnlyQdosAndPchStartOnProfilesThatPrompt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var context = await database.CreateContextAsync();

        var profiles = await Store(database).ListAsync(default);
        Assert.Equal(
            new WorkflowProfile(WorkflowProfile.DefaultId, WorkflowProfile.DefaultName, new(), 1), profiles[0].Profile);
        Assert.Equal(await context.Principals.CountAsync() - 2, profiles[0].Principals);
        Assert.Equal(3, profiles.Count);
        foreach (var (name, prompt, standaloneAudit) in new[]
        {
            ("QDOS", CreateAuditPrompt.Always, CreateAuditPrompt.Never),
            ("PCH", CreateAuditPrompt.OnTotalLoss, CreateAuditPrompt.OnTotalLoss)
        })
        {
            var use = profiles.Single(item => item.Profile.Name == name);
            Assert.Equal(1, use.Principals);
            Assert.Equal(new WorkflowProfileRequirements(), use.Profile.Requires);
            Assert.Equal(prompt, use.Profile.Prompt);
            Assert.Equal(standaloneAudit, use.Profile.StandaloneAuditPrompt);
            Assert.Equal(use.Profile.Id, (await context.Principals.SingleAsync(item => item.Code == name)).WorkflowProfileId);
        }
    }

    [Fact]
    public async Task AProfileIsSavedOnceUpdatedAtItsVersionAndListedAfterTheDefault()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = Store(database);
        var create = Save(Guid.NewGuid(), "Court work", version: 0, "create") with
        {
            Requires = new() { VehicleMileage = false, Images = false },
            Prompt = CreateAuditPrompt.Always,
            StandaloneAuditPrompt = CreateAuditPrompt.OnTotalLoss
        };

        var created = await store.SaveAsync(create, default);
        Assert.Equal(
            new WorkflowProfile(
                create.ProfileId, "Court work", create.Requires, 1, CreateAuditPrompt.Always, CreateAuditPrompt.OnTotalLoss),
            created);
        Assert.Equal(created, await store.SaveAsync(create, default));

        var updated = await store.SaveAsync(
            create with
            {
                Name = "Audits", Requires = new(), ExpectedVersion = 1, OperationKey = "update",
                Prompt = CreateAuditPrompt.OnTotalLoss, StandaloneAuditPrompt = CreateAuditPrompt.Always
            }, default);
        Assert.Equal(CreateAuditPrompt.OnTotalLoss, updated.Prompt);
        Assert.Equal(CreateAuditPrompt.Always, updated.StandaloneAuditPrompt);
        Assert.Equal(2, updated.Version);
        // The first answer is still the first operation's after a later change.
        Assert.Equal(created, await store.SaveAsync(create, default));

        Assert.Equal(
            [WorkflowProfile.DefaultName, "Audits", "PCH", "QDOS"],
            (await store.ListAsync(default)).Select(item => item.Profile.Name));
        Assert.Equal(new WorkflowProfileRequirements(), (await store.ListAsync(default))[1].Profile.Requires);
    }

    [Fact]
    public async Task ASaveIsRefusedOnAStaleVersionATakenNameOrAReusedOperation()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = Store(database);
        var create = Save(Guid.NewGuid(), "Court work", version: 0, "create");
        await store.SaveAsync(create, default);

        await RefusedAsync(WorkflowProfileError.VersionConflict, create with { OperationKey = "again" });
        await RefusedAsync(
            WorkflowProfileError.VersionConflict, create with { ExpectedVersion = 2, OperationKey = "stale" });
        await RefusedAsync(WorkflowProfileError.NotFound, Save(Guid.NewGuid(), "Gone", version: 1, "gone"));
        await RefusedAsync(WorkflowProfileError.DuplicateName, Save(Guid.NewGuid(), "COURT work", version: 0, "twin"));
        await RefusedAsync(WorkflowProfileError.DuplicateName, Save(Guid.NewGuid(), "default", version: 0, "second"));
        await RefusedAsync(WorkflowProfileError.OperationConflict, create with { Prompt = CreateAuditPrompt.Always });
        await RefusedAsync(
            WorkflowProfileError.OperationConflict, create with { StandaloneAuditPrompt = CreateAuditPrompt.Always });
        await RefusedAsync(WorkflowProfileError.OperationConflict, create with { Name = "Other" });
        await RefusedAsync(WorkflowProfileError.OperationConflict, create with { ExpectedVersion = int.MaxValue });
        Assert.Equal(1, (await store.SaveAsync(create, default)).Version);
        Assert.Equal(4, (await store.ListAsync(default)).Count);

        async Task RefusedAsync(WorkflowProfileError error, SaveWorkflowProfileRequest request) =>
            Assert.Equal(
                error,
                (await Assert.ThrowsAsync<WorkflowProfileException>(() => store.SaveAsync(request, default))).Error);
    }

    [Fact]
    public async Task AProfileIsRemovedOnlyOnceNoPrincipalUsesIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = Store(database);
        var create = Save(Guid.NewGuid(), "Court work", version: 0, "create");
        await store.SaveAsync(create, default);
        var remove = new RemoveWorkflowProfileRequest(create.ProfileId, 1, Administrator, "remove");
        await UseAsync(create.ProfileId);
        Assert.Equal(1, (await store.ListAsync(default))[1].Principals);

        await RefusedAsync(WorkflowProfileError.InUse, remove);
        await UseAsync(WorkflowProfile.DefaultId);
        await RefusedAsync(WorkflowProfileError.VersionConflict, remove with { ExpectedVersion = 2 });

        await store.RemoveAsync(remove, default);
        Assert.Equal(3, (await store.ListAsync(default)).Count);
        // A repeat of the removal has nothing left to do; a new one has nothing to find.
        await store.RemoveAsync(remove, default);
        await RefusedAsync(WorkflowProfileError.NotFound, remove with { OperationKey = "remove-again" });
        await RefusedAsync(WorkflowProfileError.OperationConflict, remove with { ExpectedVersion = 2 });

        // Its identity is never a second profile's; its name can be.
        var reused = await Assert.ThrowsAsync<WorkflowProfileException>(() =>
            store.SaveAsync(create with { OperationKey = "create-again" }, default));
        Assert.Equal(WorkflowProfileError.VersionConflict, reused.Error);
        await store.SaveAsync(Save(Guid.NewGuid(), "Court work", version: 0, "replacement"), default);
        await store.RemoveAsync(remove, default);
        Assert.Equal(
            [WorkflowProfile.DefaultName, "Court work", "PCH", "QDOS"],
            (await store.ListAsync(default)).Select(item => item.Profile.Name));

        async Task UseAsync(Guid profileId)
        {
            await using var context = await database.CreateContextAsync();
            var qdos = await SeededPrincipals.QdosAsync(context);
            await context.Principals.Where(item => item.Id == qdos.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.WorkflowProfileId, profileId));
        }

        async Task RefusedAsync(WorkflowProfileError error, RemoveWorkflowProfileRequest request) =>
            Assert.Equal(
                error,
                (await Assert.ThrowsAsync<WorkflowProfileException>(() => store.RemoveAsync(request, default))).Error);
    }

    private static SaveWorkflowProfileRequest Save(Guid id, string name, int version, string operationKey) =>
        new(id, name, new(), version, Administrator, operationKey);

    private static EfWorkflowProfileStore Store(LocalDbTestDatabase database) =>
        new(
            new PooledDbContextFactory<PegasusDbContext>(new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(database.ConnectionString).Options),
            TimeProvider.System);
}
