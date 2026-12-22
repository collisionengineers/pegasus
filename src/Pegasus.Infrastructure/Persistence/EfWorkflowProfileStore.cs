using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfWorkflowProfileStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IWorkflowProfileStore
{
    private const string AggregateType = "workflow_profile";
    private const string EventKind = "workflow_configuration_updated";

    public async Task<IReadOnlyList<WorkflowProfileUse>> ListAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.WorkflowProfiles.AsNoTracking()
            .Select(profile => new
            {
                Profile = profile,
                Principals = context.Principals.Count(principal => principal.WorkflowProfileId == profile.Id)
            })
            .ToArrayAsync(cancellationToken);
        return
        [
            .. rows
                .OrderByDescending(row => row.Profile.Id == WorkflowProfile.DefaultId)
                .ThenBy(row => row.Profile.Name, StringComparer.OrdinalIgnoreCase)
                .Select(row => new WorkflowProfileUse(Map(row.Profile), row.Principals))
        ];
    }

    public async Task<WorkflowProfile> SaveAsync(
        SaveWorkflowProfileRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await LockAsync(context, cancellationToken);
        if (await FindOperationAsync(context, request.OperationKey, cancellationToken) is { } history)
        {
            var replayed = Replay(request, history);
            await transaction.CommitAsync(cancellationToken);
            return replayed;
        }

        var entity = await context.WorkflowProfiles
            .SingleOrDefaultAsync(item => item.Id == request.ProfileId, cancellationToken);
        if (entity is null && request.ExpectedVersion != 0)
        {
            throw new WorkflowProfileException(WorkflowProfileError.NotFound);
        }

        if (entity is not null && entity.Version != request.ExpectedVersion)
        {
            throw new WorkflowProfileException(WorkflowProfileError.VersionConflict);
        }

        // A removed profile's identity is never used again: its history and the
        // Cases it decided name it by identity and version.
        if (entity is null && await HasHistoryAsync(context, request.ProfileId, cancellationToken))
        {
            throw new WorkflowProfileException(WorkflowProfileError.VersionConflict);
        }

        // The database compares, so this agrees with the unique index.
        if (await context.WorkflowProfiles.AnyAsync(
            item => item.Id != request.ProfileId && item.Name == request.Name, cancellationToken))
        {
            throw new WorkflowProfileException(WorkflowProfileError.DuplicateName);
        }

        var before = entity is null ? null : Map(entity);
        if (entity is null)
        {
            entity = new() { Id = request.ProfileId, Name = request.Name };
            context.WorkflowProfiles.Add(entity);
        }

        entity.Name = request.Name;
        entity.RequireClaimantName = request.Requires.ClaimantName;
        entity.RequireClaimNumber = request.Requires.ClaimNumber;
        entity.RequireVehicleRegistration = request.Requires.VehicleRegistration;
        entity.RequireVehicleMake = request.Requires.VehicleMake;
        entity.RequireVehicleModel = request.Requires.VehicleModel;
        entity.RequireVehicleMileage = request.Requires.VehicleMileage;
        entity.RequireIncidentDate = request.Requires.IncidentDate;
        entity.RequireInspectionAddress = request.Requires.InspectionAddress;
        entity.RequireImages = request.Requires.Images;
        entity.CreateAuditPrompt = CreateAuditPrompts.ToCode(request.Prompt);
        entity.StandaloneAuditPrompt = CreateAuditPrompts.ToCode(request.StandaloneAuditPrompt);
        entity.Version = checked(entity.Version + 1);
        var after = Map(entity);
        Record(context, request.Actor, request.OperationKey, before, after);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return after;
    }

    public async Task RemoveAsync(RemoveWorkflowProfileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await LockAsync(context, cancellationToken);
        if (await FindOperationAsync(context, request.OperationKey, cancellationToken) is { } history)
        {
            RequireSameRemoval(request, history);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var entity = await context.WorkflowProfiles
                .SingleOrDefaultAsync(item => item.Id == request.ProfileId, cancellationToken)
            ?? throw new WorkflowProfileException(WorkflowProfileError.NotFound);
        if (entity.Version != request.ExpectedVersion)
        {
            throw new WorkflowProfileException(WorkflowProfileError.VersionConflict);
        }

        if (await context.Principals.AnyAsync(
            principal => principal.WorkflowProfileId == request.ProfileId, cancellationToken))
        {
            throw new WorkflowProfileException(WorkflowProfileError.InUse);
        }

        Record(context, request.Actor, request.OperationKey, Map(entity), after: null);
        context.WorkflowProfiles.Remove(entity);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 547 })
        {
            // A Principal was given the profile after the check above.
            throw new WorkflowProfileException(WorkflowProfileError.InUse);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    internal static WorkflowProfile Map(WorkflowProfileEntity entity) => new(
        entity.Id,
        entity.Name,
        new()
        {
            ClaimantName = entity.RequireClaimantName,
            ClaimNumber = entity.RequireClaimNumber,
            VehicleRegistration = entity.RequireVehicleRegistration,
            VehicleMake = entity.RequireVehicleMake,
            VehicleModel = entity.RequireVehicleModel,
            VehicleMileage = entity.RequireVehicleMileage,
            IncidentDate = entity.RequireIncidentDate,
            InspectionAddress = entity.RequireInspectionAddress,
            Images = entity.RequireImages
        },
        entity.Version,
        CreateAuditPrompts.Parse(entity.CreateAuditPrompt),
        CreateAuditPrompts.Parse(entity.StandaloneAuditPrompt));

    /// <summary>
    /// One change to the profiles at a time: the Default, which is always
    /// there, is the lock. A second save of one name, or a repeat of one
    /// operation, waits here and then reads what the first one did.
    /// </summary>
    private static Task<int> LockAsync(PegasusDbContext context, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [WorkflowProfiles] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {WorkflowProfile.DefaultId}",
            cancellationToken);

    private static Task<ActionHistoryEntity?> FindOperationAsync(
        PegasusDbContext context, string operationKey, CancellationToken cancellationToken) =>
        context.ActionHistory.AsNoTracking().SingleOrDefaultAsync(
            item => item.AggregateType == AggregateType && item.CorrelationId == operationKey,
            cancellationToken);

    private static Task<bool> HasHistoryAsync(
        PegasusDbContext context, Guid profileId, CancellationToken cancellationToken)
    {
        var aggregateId = profileId.ToString("D");
        return context.ActionHistory.AnyAsync(
            item => item.AggregateType == AggregateType && item.AggregateId == aggregateId, cancellationToken);
    }

    /// <param name="after">The profile as saved, or null when it was removed.</param>
    private void Record(
        PegasusDbContext context,
        ActionActor actor,
        string operationKey,
        WorkflowProfile? before,
        WorkflowProfile? after)
    {
        var profile = after ?? before
            ?? throw new ArgumentException("A change names the profile before it, after it or both.", nameof(after));
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = profile.Id.ToString("D"),
            EventKind = EventKind,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                actor.Roles.OrderBy(role => role).Select(role => role.ToString())),
            OccurredAtUtc = timeProvider.GetUtcNow(),
            Outcome = "succeeded",
            CorrelationId = operationKey,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before),
            AfterJson = after is null ? null : JsonSerializer.Serialize(after),
            PolicyVersion = $"{WorkflowProfile.PolicyKeyOf(profile.Id)}/v{profile.Version}"
        });
    }

    private static WorkflowProfile Replay(SaveWorkflowProfileRequest request, ActionHistoryEntity history)
    {
        var asked = new WorkflowProfile(
            request.ProfileId, request.Name, request.Requires, request.ExpectedVersion,
            request.Prompt, request.StandaloneAuditPrompt);
        return IsFrom(history, request.Actor, request.ProfileId)
            && history.AfterJson is { } afterJson
            && JsonSerializer.Deserialize<WorkflowProfile>(afterJson) is { } saved
            && saved with { Version = saved.Version - 1 } == asked
                ? saved
                : throw new WorkflowProfileException(WorkflowProfileError.OperationConflict);
    }

    private static void RequireSameRemoval(RemoveWorkflowProfileRequest request, ActionHistoryEntity history)
    {
        if (!IsFrom(history, request.Actor, request.ProfileId)
            || history.AfterJson is not null
            || history.BeforeJson is not { } removed
            || JsonSerializer.Deserialize<WorkflowProfile>(removed)?.Version != request.ExpectedVersion)
        {
            throw new WorkflowProfileException(WorkflowProfileError.OperationConflict);
        }
    }

    private static bool IsFrom(ActionHistoryEntity history, ActionActor actor, Guid profileId) =>
        history.AggregateId == profileId.ToString("D")
        && history.ActorKind == actor.Kind.ToString()
        && history.ActorSubjectId == actor.SubjectId;
}
