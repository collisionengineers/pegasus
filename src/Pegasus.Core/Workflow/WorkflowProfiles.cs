using Pegasus.Core.Identity;

namespace Pegasus.Core.Workflow;

/// <summary>When to offer Create audit beside Send on a Case's first report.</summary>
public enum CreateAuditPrompt
{
    Never,
    Always,
    OnTotalLoss
}

public static class CreateAuditPrompts
{
    public const string Never = "never";
    public const string Always = "always";
    public const string OnTotalLoss = "on_total_loss";

    public static IReadOnlyList<string> Codes { get; } = [Always, OnTotalLoss, Never];

    public static string ToCode(CreateAuditPrompt prompt) => prompt switch
    {
        CreateAuditPrompt.Never => Never,
        CreateAuditPrompt.Always => Always,
        CreateAuditPrompt.OnTotalLoss => OnTotalLoss,
        _ => throw new ArgumentOutOfRangeException(nameof(prompt))
    };

    public static CreateAuditPrompt Parse(string code) => code switch
    {
        Never => CreateAuditPrompt.Never,
        Always => CreateAuditPrompt.Always,
        OnTotalLoss => CreateAuditPrompt.OnTotalLoss,
        _ => throw new InvalidDataException($"Unknown Create audit prompt '{code}'.")
    };
}

/// <summary>
/// The Case requirements before Review and the two Create audit prompts: one
/// for Inspections, one for standalone Audits of another firm's report.
/// Every Principal uses one profile, and one profile may serve several.
/// </summary>
public sealed record WorkflowProfile(
    Guid Id,
    string Name,
    WorkflowProfileRequirements Requires,
    int Version,
    CreateAuditPrompt Prompt = CreateAuditPrompt.Never,
    CreateAuditPrompt StandaloneAuditPrompt = CreateAuditPrompt.Never)
{
    public const int MaximumNameLength = 100;

    /// <summary>The profile every new Principal starts on. Its name is fixed and it is never removed.</summary>
    public static Guid DefaultId { get; } = Guid.Parse("3b8f0f52-6a0d-4c1e-9d57-2f4c6f1b7a10");

    public const string DefaultName = "Default";

    /// <summary>
    /// The policy a Case's readiness is recorded under: the profile, beside
    /// the version of it that was read.
    /// </summary>
    public static string PolicyKeyOf(Guid profileId) => $"workflow-profile:{profileId:D}";
}

/// <summary>
/// The nine switches of a profile, in the order their items are asked for.
/// All are on unless a save says otherwise.
/// </summary>
public sealed record WorkflowProfileRequirements
{
    public bool ClaimantName { get; init; } = true;
    public bool ClaimNumber { get; init; } = true;
    public bool VehicleRegistration { get; init; } = true;
    public bool VehicleMake { get; init; } = true;
    public bool VehicleModel { get; init; } = true;
    public bool VehicleMileage { get; init; } = true;
    public bool IncidentDate { get; init; } = true;
    public bool InspectionAddress { get; init; } = true;
    public bool Images { get; init; } = true;
}

/// <summary>
/// Creates or updates one profile. <see cref="ExpectedVersion"/> 0 creates the
/// profile the caller has already minted an identity for, which is what makes
/// a repeated create idempotent; any other value updates the profile at
/// exactly that version. Each save states the nine switches and both prompts.
/// </summary>
public sealed record SaveWorkflowProfileRequest(
    Guid ProfileId,
    string Name,
    WorkflowProfileRequirements Requires,
    int ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    CreateAuditPrompt Prompt = CreateAuditPrompt.Never,
    CreateAuditPrompt StandaloneAuditPrompt = CreateAuditPrompt.Never);

/// <summary>Removes one profile that no Principal uses.</summary>
public sealed record RemoveWorkflowProfileRequest(
    Guid ProfileId,
    int ExpectedVersion,
    ActionActor Actor,
    string OperationKey);

public enum WorkflowProfileError
{
    NotFound,
    NameMissing,
    NameTooLong,
    DuplicateName,
    VersionConflict,
    OperationConflict,

    /// <summary>The Default profile keeps its name and is never removed.</summary>
    DefaultIsFixed,

    /// <summary>A Principal uses the profile, so it cannot be removed.</summary>
    InUse
}

public sealed class WorkflowProfileException(WorkflowProfileError error)
    : InvalidOperationException("The workflow profile request could not be completed.")
{
    public WorkflowProfileError Error { get; } = error;
}

/// <summary>A profile and how many Principals use it.</summary>
public sealed record WorkflowProfileUse(WorkflowProfile Profile, int Principals);

public interface IWorkflowProfileStore
{
    /// <summary>Every profile, the Default first and the rest by name.</summary>
    Task<IReadOnlyList<WorkflowProfileUse>> ListAsync(CancellationToken cancellationToken);

    Task<WorkflowProfile> SaveAsync(SaveWorkflowProfileRequest request, CancellationToken cancellationToken);

    Task RemoveAsync(RemoveWorkflowProfileRequest request, CancellationToken cancellationToken);
}

public sealed class ListWorkflowProfiles(IWorkflowProfileStore store)
{
    private readonly IWorkflowProfileStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<IReadOnlyList<WorkflowProfileUse>> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.ManageWorkflowConfiguration);
        return _store.ListAsync(cancellationToken);
    }
}

public sealed class SaveWorkflowProfile(IWorkflowProfileStore store)
{
    private readonly IWorkflowProfileStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<WorkflowProfile> ExecuteAsync(
        SaveWorkflowProfileRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Requires);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageWorkflowConfiguration);
        if (request.ProfileId == Guid.Empty || request.ExpectedVersion < 0)
        {
            throw new ArgumentException(
                "A workflow profile identity and expected version are required.",
                nameof(request));
        }

        if (!Enum.IsDefined(request.Prompt) || !Enum.IsDefined(request.StandaloneAuditPrompt))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new WorkflowProfileException(WorkflowProfileError.NameMissing);
        }

        if (name.Length > WorkflowProfile.MaximumNameLength)
        {
            throw new WorkflowProfileException(WorkflowProfileError.NameTooLong);
        }

        if (request.ProfileId == WorkflowProfile.DefaultId
            && !string.Equals(name, WorkflowProfile.DefaultName, StringComparison.Ordinal))
        {
            throw new WorkflowProfileException(WorkflowProfileError.DefaultIsFixed);
        }

        return _store.SaveAsync(
            request with { Name = name, OperationKey = WorkflowProfileOperation.RequireKey(request.OperationKey) },
            cancellationToken);
    }
}

public sealed class RemoveWorkflowProfile(IWorkflowProfileStore store)
{
    private readonly IWorkflowProfileStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task ExecuteAsync(RemoveWorkflowProfileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageWorkflowConfiguration);
        if (request.ProfileId == Guid.Empty || request.ExpectedVersion < 1)
        {
            throw new ArgumentException(
                "A workflow profile identity and the version it was read at are required.",
                nameof(request));
        }

        if (request.ProfileId == WorkflowProfile.DefaultId)
        {
            throw new WorkflowProfileException(WorkflowProfileError.DefaultIsFixed);
        }

        return _store.RemoveAsync(
            request with { OperationKey = WorkflowProfileOperation.RequireKey(request.OperationKey) },
            cancellationToken);
    }
}

internal static class WorkflowProfileOperation
{
    private const int MaximumKeyLength = 100;

    public static string RequireKey(string operationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        var normalized = operationKey.Trim();
        return normalized.Length <= MaximumKeyLength
            ? normalized
            : throw new ArgumentException(
                $"The operation key cannot exceed {MaximumKeyLength} characters.", nameof(operationKey));
    }
}
