using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;
using Pegasus.Web.WhatsApp;

namespace Pegasus.Web.Pages.WhatsApp;

/// <summary>
/// The WhatsApp landing page: what waits for staff, and what was received and
/// linked. It only reads; Confirm and Dismiss post to the chat view's handlers
/// (<see cref="IndexModel"/>) and return here. Absent (404) when no WhatsApp
/// reader is configured.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed partial class OverviewModel(
    WhatsAppBridgeSettings whatsAppBridge,
    ReadWhatsAppChats readChats,
    TimeProvider clock,
    ILogger<OverviewModel> logger,
    IWhatsAppBridgeStates? bridgeStates = null) : StaffPageModel
{
    /// <summary>How many suggested links, and how many chats that need a Case, the page lists.</summary>
    public const int WaitingRows = 5;

    [TempData]
    public string? StatusMessage { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public WhatsAppBridgeState? BridgeState { get; private set; }
    public DateTimeOffset NowUtc { get; private set; }

    /// <summary>The Waiting figures and their two lists, or null when they could not be read.</summary>
    public WhatsAppWaiting? Waiting { get; private set; }

    /// <summary>The Activity figures and their two lists, or null when they could not be read.</summary>
    public WhatsAppOverview? Activity { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        NowUtc = clock.GetUtcNow();
        IReadOnlyList<WhatsAppBridgeState> recorded = bridgeStates is null ? [] : await bridgeStates.ListAsync(cancellationToken);
        var readers = WhatsAppBridgeHealthPolicy.ResolveReaders(whatsAppBridge.Directory.ReaderIds, recorded, NowUtc);
        BridgeState = WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(readers)?.State;

        // A failed read is not an empty list: its cards say so and the others still show.
        try
        {
            Waiting = new(
                await readChats.ListSuggestedLinksAsync(actor, Query(WhatsAppChatScope.SuggestedLinks, WaitingRows), cancellationToken),
                await readChats.ListAsync(actor, Query(WhatsAppChatScope.NeedsCase, WaitingRows), cancellationToken),
                (await readChats.ListAsync(actor, Query(WhatsAppChatScope.Unread, 1), cancellationToken)).Total);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogSectionFailed(logger, "waiting", exception);
        }

        try
        {
            Activity = await readChats.OverviewAsync(actor, NowUtc, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogSectionFailed(logger, "activity", exception);
        }

        return Page();
    }

    /// <summary>
    /// What a set of pictures reads on its tile: where its files are, in the
    /// chat view's words, or nothing when a record holds them or the pictures differ.
    /// </summary>
    public static string? PictureState(WhatsAppReceivedPictures set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var states = set.Pictures.Select(StateOf).Distinct().ToList();
        return states.Count == 1 ? states[0] : null;
    }

    /// <summary>The words of a linked row's latest message; a set of pictures without words reads its number.</summary>
    public static string LatestWords(WhatsAppLinkedMessages linked)
    {
        ArgumentNullException.ThrowIfNull(linked);
        var latest = linked.Latest;
        return linked.LatestPictures > 1
            && string.IsNullOrWhiteSpace(latest.Body)
            && string.IsNullOrWhiteSpace(latest.Caption)
                ? OperatorLabels.WhatsApp.AlbumPhotosCount(linked.LatestPictures)
                : IndexModel.MessageSnippet(latest);
    }

    private static WhatsAppChatQuery Query(WhatsAppChatScope scope, int take) => new(scope, null, 0, take);

    private static string? StateOf(WhatsAppMessageRow picture)
    {
        if (!picture.FileKept)
        {
            return OperatorLabels.WhatsApp.UncachedMediaLabel(
                isVideo: false,
                picture.LinkAsksForFile,
                picture.CachedOnOfficePc,
                picture.ChatHasConfirmedContact,
                picture.ChatCollectsFiles);
        }

        if (picture.IntakeRecord is not null)
        {
            return null;
        }

        return picture.Cases.Count > 0 && picture.Cases.All(chip => chip.IsFiledOnCase)
            ? OperatorLabels.WhatsApp.FiledInImages
            : OperatorLabels.WhatsApp.ReadyToFile;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "WhatsApp landing page section {Section} could not be read.")]
    private static partial void LogSectionFailed(ILogger logger, string section, Exception exception);
}

/// <summary>What waits for staff: suggested links, chats that need a Case, and how many chats are unread.</summary>
public sealed record WhatsAppWaiting(WhatsAppSuggestedLinkPage SuggestedLinks, WhatsAppChatPage NeedsCase, int UnreadChats);
