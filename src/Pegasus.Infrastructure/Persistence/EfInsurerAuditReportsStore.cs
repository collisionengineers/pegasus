using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfInsurerAuditReportsStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IInsurerAuditReportsStore
{
    private const string AggregateType = "third_party_insurer";

    public async Task<IReadOnlyList<InsurerAuditReports>> ListAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.ThirdPartyInsurers.AsNoTracking()
            .OrderBy(item => item.Name)
            .ToArrayAsync(cancellationToken);
        return [.. rows.Select(Map)];
    }

    public async Task<InsurerAuditReports> SaveAsync(
        SaveInsurerAuditReportsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // One save at a time across every insurer, because an operation key is
        // looked up across them all. A second save, or a repeat of this one,
        // waits here and reads what the first did.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ThirdPartyInsurers] WITH (UPDLOCK, HOLDLOCK)", cancellationToken);
        var history = await context.ActionHistory.AsNoTracking().SingleOrDefaultAsync(
            item => item.AggregateType == AggregateType && item.CorrelationId == request.OperationKey,
            cancellationToken);
        if (history is not null)
        {
            var asked = new InsurerAuditReports(request.Insurer, request.Setting, request.ExpectedVersion + 1);
            return history.ActorKind == request.Actor.Kind.ToString()
                && history.ActorSubjectId == request.Actor.SubjectId
                && history.AfterJson is { } saved
                && JsonSerializer.Deserialize<InsurerAuditReports>(saved) == asked
                    ? asked
                    : throw new WorkflowConfigurationOperationConflictException();
        }

        var entity = await context.ThirdPartyInsurers
            .SingleAsync(item => item.Name == request.Insurer, cancellationToken);
        if (entity.Version != request.ExpectedVersion)
        {
            throw new WorkflowConfigurationVersionConflictException();
        }

        var before = Map(entity);
        if (before.Setting == request.Setting)
        {
            return before;
        }

        entity.AuditReports = ClaimSourceAuditReportsPolicy.ToCode(request.Setting);
        entity.Version = checked(entity.Version + 1);
        var after = Map(entity);
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = entity.Name,
            EventKind = "workflow_configuration_updated",
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                request.Actor.Roles.OrderBy(role => role).Select(role => role.ToString())),
            OccurredAtUtc = timeProvider.GetUtcNow(),
            Outcome = "succeeded",
            CorrelationId = request.OperationKey,
            BeforeJson = JsonSerializer.Serialize(before),
            AfterJson = JsonSerializer.Serialize(after),
            PolicyVersion = $"third-party-insurer:{entity.Name}/v{after.Version}"
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return after;
    }

    private static InsurerAuditReports Map(ThirdPartyInsurerEntity entity) =>
        new(entity.Name, ClaimSourceAuditReportsPolicy.Parse(entity.AuditReports), entity.Version);
}
