using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Infrastructure.Glass;

/// <summary>
/// The Case facts a Glass's launch is made of: the vehicle it is about, how far
/// it has run, in the whole miles the provider asks for, and the Case's current
/// work they were read from, so the launch asks which work it is on only once.
/// </summary>
public sealed record GlassRepairEstimateCaseFacts(string Registration, long MileageMiles, Guid WorkId);

/// <summary>
/// Proves the Engineer holds the Case's edit authority and hands back the
/// vehicle facts the launch needs, in one read.
///
/// <para>
/// A Glass's launch is not a Case mutation — it writes nothing to the Case —
/// but it acts on the operator's behalf against an external account and its
/// result is imported straight onto the Case, so it stands on exactly the
/// authority a Case write stands on: the presented version and the live edit
/// lease. Asking that question here rather than inventing a second, weaker
/// check is the point of this port.
/// </para>
/// </summary>
public interface IGlassRepairEstimateCaseAuthority
{
    Task<GlassRepairEstimateCaseFacts> RequireEditAuthorityAsync(
        ActionActor actor,
        Guid caseId,
        long expectedCaseVersion,
        string editLeaseToken,
        CancellationToken cancellationToken);

    /// <summary>
    /// Refuses a session made on an Audit that has since been undone: its
    /// estimate belongs to that Audit, and would otherwise land on the first
    /// report or on an Audit created after it.
    /// </summary>
    Task RequireStandingWorkAsync(
        Guid caseId, DateTimeOffset sessionCreatedAtUtc, CancellationToken cancellationToken);

    /// <summary>
    /// The Glass's estimate a repair spec belongs to: a live spec of the work
    /// (the one <see cref="GlassRepairEstimateCaseFacts.WorkId"/> names) that a
    /// Glass's return recorded its vehicle on. Any other spec, or one of another
    /// work, answers null and starts a new estimate.
    /// </summary>
    Task<GlassEstimateLink?> FindEstimateAsync(
        Guid workId, Guid specificationId, CancellationToken cancellationToken);

    /// <summary>
    /// What the Case knows that can start the vehicle picker: its vehicle type,
    /// Year, make, model, fuel, body type and transmission as recorded on the
    /// current work, the first-use date of the vehicle lookup for this registration,
    /// and the vehicle last chosen for the Case. A read of the Case only; the
    /// session's own edit authority was proved when it was launched.
    /// </summary>
    Task<GlassVehicleFacts> ReadVehicleFactsAsync(
        Guid caseId, string registration, CancellationToken cancellationToken);

    /// <summary>
    /// The live spec of the Case's current work that belongs to the estimate
    /// on this stock vehicle, which a return for that vehicle updates; null
    /// when none does and the return makes one.
    /// </summary>
    Task<Guid?> FindSpecificationAsync(
        Guid caseId, string vehicleId, CancellationToken cancellationToken);

    /// <summary>
    /// A live spec of the work with its lines, for a build to plan from; null
    /// when the id is not one of the work's specs.
    /// </summary>
    Task<RepairSpecificationVersion?> FindBuildSourceAsync(
        Guid workId, Guid specificationId, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the Case's workflow row and vehicle fields and puts the presented
/// version and lease through <c>CaseMutationGuard</c> — the same persistence-side
/// adapter every Case write uses, so the refusals a Glass's launch gets are the
/// refusals a save would get, in the same exception types.
/// </summary>
public sealed class EfGlassRepairEstimateCaseAuthority(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IGlassRepairEstimateCaseAuthority
{
    /// <summary>The only fields a launch reads: the vehicle, its reading and the reading's unit.</summary>
    private static readonly string[] LaunchFieldNames =
    [
        CaseDataFieldNames.VehicleRegistration,
        CaseDataFieldNames.VehicleMileage,
        CaseDataFieldNames.VehicleMileageUnit,
    ];

    public async Task<GlassRepairEstimateCaseFacts> RequireEditAuthorityAsync(
        ActionActor actor,
        Guid caseId,
        long expectedCaseVersion,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{caseId}' was not found.");
        CaseMutationGuard.Require(
            workflow, actor, expectedCaseVersion, editLeaseToken, timeProvider.GetUtcNow());

        // The estimate is made for the current work, from its vehicle facts.
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var fields = await context.Set<CaseDataFieldEntity>()
            .AsNoTracking()
            .Where(item => item.WorkId == workId && LaunchFieldNames.Contains(item.FieldName))
            .ToArrayAsync(cancellationToken);
        return new(RequireRegistration(fields), RequireMileageMiles(fields), workId);
    }

    public async Task RequireStandingWorkAsync(
        Guid caseId, DateTimeOffset sessionCreatedAtUtc, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // A session records its Case and when it was made, not its work: one
        // made while an Audit stood was made for that Audit.
        if (await context.CaseWorks.AsNoTracking().AnyAsync(
                work => work.CaseId == caseId && work.UndoneAtUtc != null
                    && work.CreatedAtUtc <= sessionCreatedAtUtc && work.UndoneAtUtc > sessionCreatedAtUtc,
                cancellationToken))
        {
            throw new GlassRepairEstimateRefusalException(GlassRepairEstimateSessionPolicy.ResumeRefused);
        }
    }

    /// <summary>The Case's vehicle fields that start the picker.</summary>
    private static readonly string[] PickerFieldNames =
    [
        CaseDataFieldNames.VehicleYear,
        CaseDataFieldNames.VehicleMake,
        CaseDataFieldNames.VehicleModel,
    ];

    /// <summary>The assessment's vehicle answers that start the picker.</summary>
    private static readonly string[] PickerAssessmentPaths =
    [
        AssessmentVocabulary.VehicleType,
        AssessmentVocabulary.VehicleFuel,
        AssessmentVocabulary.VehicleBody,
        AssessmentVocabulary.VehicleTransmission,
    ];

    public async Task<GlassVehicleFacts> ReadVehicleFactsAsync(
        Guid caseId, string registration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var fields = await context.Set<CaseDataFieldEntity>()
            .AsNoTracking()
            .Where(item => item.WorkId == workId && PickerFieldNames.Contains(item.FieldName))
            .ToArrayAsync(cancellationToken);
        var answers = await context.CaseAssessmentFields
            .AsNoTracking()
            .Where(item => item.WorkId == workId && PickerAssessmentPaths.Contains(item.FieldPath))
            .Select(item => new { item.FieldPath, item.Value })
            .ToArrayAsync(cancellationToken);
        string? Answer(string path) => answers.FirstOrDefault(item => item.FieldPath == path)?.Value;

        // The lookup is recorded under the registration as the vehicle lookup
        // reads it from the Case.
        var lookupRegistration = EfVehicleWorkflowStore.CurrentRegistration(
            [(CaseDataCodes.Fact, registration)]);
        var lookup = lookupRegistration is null
            ? null
            : (await WorkMileageHistory.FindAsync(context, caseId, lookupRegistration, cancellationToken)).Successful;
        var kept = await context.Set<GlassVehicleChoiceEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);

        return new GlassVehicleFacts(
            registration,
            Answer(AssessmentVocabulary.VehicleType),
            CaseDataFieldValues.Current(fields, CaseDataFieldNames.VehicleYear),
            CaseDataFieldValues.Current(fields, CaseDataFieldNames.VehicleMake),
            CaseDataFieldValues.Current(fields, CaseDataFieldNames.VehicleModel),
            Answer(AssessmentVocabulary.VehicleFuel),
            Answer(AssessmentVocabulary.VehicleBody),
            Answer(AssessmentVocabulary.VehicleTransmission),
            lookup is null ? null : EfVehicleLookupWorkStore.FirstRegisteredOn(lookup),
            kept is null ? null : GlassVehicleChoiceJson.Read(kept.Registration, kept.ChoiceJson));
    }

    public async Task<GlassEstimateLink?> FindEstimateAsync(
        Guid workId, Guid specificationId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var specification = await LiveSpecifications(context, workId)
            .SingleOrDefaultAsync(item => item.Id == specificationId, cancellationToken);
        return specification is
        {
            GlassVehicleId: { } vehicleId,
            GlassEstimateId: { } estimateId,
            GlassNatCode: { } natCode,
            GlassPlaceholder: { } placeholder,
            GlassRegistration: { } registration,
            GlassMileageMiles: { } mileageMiles,
        }
            ? new GlassEstimateLink(vehicleId, estimateId, natCode, placeholder, registration, mileageMiles)
            : null;
    }

    public async Task<Guid?> FindSpecificationAsync(
        Guid caseId, string vehicleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vehicleId);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        // One live spec of a work stands on a vehicle: a copy drops it, and a
        // return for the vehicle updates the spec that holds it.
        return await LiveSpecifications(context, workId)
            .Where(item => item.GlassVehicleId == vehicleId)
            .OrderByDescending(item => item.IsCurrent)
            .ThenByDescending(item => item.Version)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<RepairSpecificationVersion?> FindBuildSourceAsync(
        Guid workId, Guid specificationId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var specification = await LiveSpecifications(context, workId)
            .Include(item => item.Work)
            .Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Id == specificationId, cancellationToken);
        return specification is null ? null : EfRepairSpecificationStore.Map(specification);
    }

    private static IQueryable<CaseRepairSpecificationEntity> LiveSpecifications(
        PegasusDbContext context, Guid workId) =>
        context.CaseRepairSpecifications.AsNoTracking().Where(item => item.WorkId == workId);

    private static string RequireRegistration(IReadOnlyList<CaseDataFieldEntity> fields) =>
        CaseDataFieldValues.Current(fields, CaseDataFieldNames.VehicleRegistration) is { Length: > 0 } registration
            ? registration
            : throw new GlassRepairEstimateRefusalException(
                "The case records no vehicle registration, so no Glass's estimate can be started for it.");

    /// <summary>
    /// The reading in whole miles, converted through Core's one owner of
    /// odometer units. A case that records no unit records a reading in miles —
    /// that is what the estate's odometer field means — but a unit that is
    /// stated and unreadable is ambiguous, and an ambiguous mileage would start
    /// the estimate against the wrong vehicle condition.
    /// </summary>
    private static long RequireMileageMiles(IReadOnlyList<CaseDataFieldEntity> fields)
    {
        if (CaseDataFieldValues.Current(fields, CaseDataFieldNames.VehicleMileage) is not { Length: > 0 } stated
            || !long.TryParse(stated, NumberStyles.None, CultureInfo.InvariantCulture, out var mileage))
        {
            throw new GlassRepairEstimateRefusalException(
                "The case records no vehicle mileage, so no Glass's estimate can be started for it.");
        }

        var statedUnit = CaseDataFieldValues.Current(fields, CaseDataFieldNames.VehicleMileageUnit);
        return CaseOdometer.TryWholeMiles(mileage, statedUnit, out var miles)
            ? miles
            : throw new GlassRepairEstimateRefusalException(
                "The case records an unrecognized mileage unit, so no Glass's estimate can be started for it.");
    }
}
