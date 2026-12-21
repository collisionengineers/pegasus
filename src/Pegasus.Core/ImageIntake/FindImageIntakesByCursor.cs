using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.ImageIntake;

/// <summary>
/// The Image Intake records an exact Image Intake Reference, a registration or both find (with
/// both, the records either one finds, each once), in every state, newest first, one cursor page
/// at a time: the lookup the Cases page's Search makes
/// (<c>Search/Index.cshtml.cs</c>), which lists Awaiting instruction, Merged and Staff-closed
/// records with their associated Case. The cursor is bound to this actor and this lookup, and a
/// page resumes strictly after its last record on (registered instant, id) descending, so a
/// record added or changed between pages is neither repeated nor skipped. The unfiltered
/// awaiting-instruction queue is <see cref="ListAwaitingImageIntakesByCursor"/>.
/// </summary>
public sealed class FindImageIntakesByCursor(
    IImageIntakeQueries queries,
    ICursorProtector protector)
{
    public const string QueryName = "pegasus_image_intake_find";

    public const string OrderName = "newest-first,id-desc";

    private readonly IImageIntakeQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    private readonly ICursorProtector protector =
        protector ?? throw new ArgumentNullException(nameof(protector));

    /// <summary>
    /// At least one of <paramref name="imageIntakeReference"/> and <paramref name="registration"/>
    /// is given. The reference is read as the record's page reads it (trimmed, upper case); the
    /// registration is normalized as staff-typed input is, spaces and case ignored.
    /// </summary>
    public async Task<CursorPage<ImageIntakeSummary>> ExecuteAsync(
        ActionActor actor,
        string? imageIntakeReference,
        string? registration,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var effectiveLimit = CursorPaging.NormalizeLimit(limit);
        var hasReference = !string.IsNullOrWhiteSpace(imageIntakeReference);
        var hasRegistration = !string.IsNullOrWhiteSpace(registration);
        if (!hasReference && !hasRegistration)
        {
            throw new ArgumentException("Give an Image Intake Reference, a registration or both.");
        }

        var normalizedReference = hasReference ? imageIntakeReference!.Trim().ToUpperInvariant() : null;
        var normalizedRegistration = hasRegistration
            ? ImageIntakeLifecycleRules.NormalizeRegistrationInput(registration)
            : null;
        if (normalizedRegistration is { Length: 0 })
        {
            throw new ArgumentException("The registration must hold letters or digits.", nameof(registration));
        }

        var scope = CursorPaging.CreateScope(QueryName, actor, normalizedReference, normalizedRegistration, OrderName);
        KeysetPosition? after = null;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var (sortKey, id) = protector.Unprotect(cursor, scope);
            after = new(CursorPaging.DecodeUtcTimestamp(sortKey), id);
        }

        var page = await queries.FindPageAsync(
            normalizedReference, normalizedRegistration, after, effectiveLimit, cancellationToken);
        return new(
            page.Items,
            page.Next is { } next
                ? protector.Protect(scope, CursorPaging.EncodeUtcTimestamp(next.SortKey), next.Id)
                : null);
    }
}
