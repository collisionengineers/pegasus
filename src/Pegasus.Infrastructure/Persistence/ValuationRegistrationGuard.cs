using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Compares an answer with the accepted registration while its caller holds the workflow lock.</summary>
internal static class ValuationRegistrationGuard
{
    public static async Task<bool> AnswerMatchesAsync(
        PegasusDbContext context, Guid caseId, Guid workId, Guid answerId, CancellationToken cancellationToken)
    {
        var registration = await AnswerRegistrationAsync(context, caseId, answerId, cancellationToken);
        return registration is not null && await MatchesAsync(context, workId, registration, cancellationToken);
    }

    // A Case save ignores an unknown answer id, as it did before; a known
    // answer still has to belong to the vehicle, even if its figures or month
    // no longer qualify it as the card's priced-at link.
    public static async Task<bool> KnownAnswerMatchesAsync(
        PegasusDbContext context, Guid caseId, Guid workId, Guid answerId, CancellationToken cancellationToken)
    {
        var registration = await AnswerRegistrationAsync(context, caseId, answerId, cancellationToken);
        return registration is null || await MatchesAsync(context, workId, registration, cancellationToken);
    }

    private static Task<string?> AnswerRegistrationAsync(
        PegasusDbContext context, Guid caseId, Guid answerId, CancellationToken cancellationToken) =>
        context.Set<GuideValuationFetchEntity>().AsNoTracking()
            .Where(answer => answer.Id == answerId && answer.CaseId == caseId
                && answer.State == GuideValuationFetchModelConfiguration.Answered)
            .Select(answer => (string?)answer.Registration)
            .SingleOrDefaultAsync(cancellationToken);

    public static async Task<bool> MatchesAsync(
        PegasusDbContext context, Guid workId, string registration, CancellationToken cancellationToken)
    {
        await context.CaseDataFields
            .Where(field => field.WorkId == workId && field.FieldName == CaseDataFieldNames.VehicleRegistration)
            .LoadAsync(cancellationToken);
        // A Case save may already have changed the registration in this
        // transaction; its tracked additions and edits must win over SQL's
        // not-yet-saved rows.
        var fields = context.CaseDataFields.Local.Where(field =>
            field.WorkId == workId && field.FieldName == CaseDataFieldNames.VehicleRegistration);
        var current = EfVehicleWorkflowStore.CurrentRegistration(fields.Select(field => (field.ValueKind, field.Value)));
        try
        {
            var normalized = new string(registration.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
            return string.Equals(current, new VehicleLookupRequest(normalized).Registration, StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
