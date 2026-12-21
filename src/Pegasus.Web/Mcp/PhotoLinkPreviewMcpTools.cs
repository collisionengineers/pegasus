using System.ComponentModel;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Operations;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;
using PhotoCaptureOptions = Pegasus.Web.PhotoCapture.PhotoCaptureOptions;
using PhotoLinkMail = Pegasus.Web.Pages.PhotoCapture.PhotoLinkMail;
using Labels = Pegasus.Web.Presentation.OperatorLabels.PhotoCapture;

namespace Pegasus.Web.Mcp;

internal sealed record StandingPhotoLinkToolItem(
    [property: Description("The standing photo link. pegasus_photo_link_list with tab standing takes it as standingLinkId, and this tool's standingLinkId draws its QR code.")] Guid StandingLinkId,
    [property: Description("Contact for a Principal, Claim Source or Repairer contact's link; Website for the one website link.")] string Kind,
    [property: Description("The contact the link belongs to; null for the website link.")] string? Contact,
    [property: Description("The link's slug: its address ends /s/{slug}.")] string Slug,
    [property: Description("The link's address, to copy.")] string Address,
    [property: Description("The link's QR code as SVG markup, drawn from its address; given for the one link asked for by standingLinkId, null in the directory.")] string? QrSvg,
    [property: Description("Whether the link starts photo links now: it is neither paused nor retired, and its contact, when present, is active.")] bool StartsCaptures,
    [property: Description("Whether an Administrator paused the link.")] bool Paused,
    [property: Description("Whether the contact it belongs to is active; true for the website link, which has no contact.")] bool ContactActive,
    [property: Description("Guided or Quick: the mode of the capture a contact's staff start with Send customer a link, carried by their own phone.")] string ForwardedMode,
    [property: Description("Whether the vehicle photos of a capture it starts are taken with the live camera only.")] bool LiveCameraOnly,
    [property: Description("How many days a photo link it starts lasts.")] int LinkLifetimeDays,
    [property: Description("Whether a photo link it starts sends full-size originals in the background.")] bool OriginalsInBackground,
    [property: Description("How many photo links it has started.")] int Submissions,
    DateTimeOffset CreatedAtUtc);

internal sealed record StandingPhotoLinkListToolResult(
    IReadOnlyList<StandingPhotoLinkToolItem> Items,
    [property: Description("How many standing links are listed, the website link last; one when standingLinkId names a link, none when it names none.")] int TotalCount,
    string CorrelationId);

internal sealed record PhotoLinkSenderToolItem(
    [property: Description("The Outgoing approved mailbox's identifier.")] Guid MailboxId,
    [property: Description("The mailbox's address, as pegasus_photo_link_send's fromMailbox takes it.")] string Address,
    [property: Description("Whether it is the Case's default sender.")] bool IsDefault);

internal sealed record PhotoLinkPreviewToolResult(
    [property: Description("send: the standard wording for a new link for a Case. resend: for a link sent from a Case.")] string Action,
    Guid? CaseId,
    Guid? CaptureId,
    [property: Description("email, text or both, as asked.")] string Channel,
    [property: Description("send: whether this deployment offers Send by e-mail for the Case, a staff send being composed and a mailbox able to send. resend: also needs the link to hold an e-mail address.")] bool CanEmail,
    [property: Description("Whether this deployment offers Send by text.")] bool CanText,
    [property: Description("email: the standard subject. Null when text alone is asked or no e-mail can be sent.")] string? Subject,
    [property: Description("email: the Photo link template with the customer's name, the registration, the Principal and the expiry filled, and {photo link} kept until the link exists. Null when text alone is asked or no e-mail can be sent.")] string? EmailBody,
    [property: Description("text: the Photo link (text) template with the same values filled, and {photo link} kept until the link exists. Null when e-mail alone is asked or no text can be sent.")] string? TextBody,
    [property: Description("What stands in for the link until it exists.")] string LinkPlaceholder,
    [property: Description("The expiry the message shows: a new link's from the lifetime asked or the default; a sent link's own.")] DateTimeOffset ExpiresAtUtc,
    [property: Description("send: the lifetimes in days Administration offers a new link, so one is chosen from them. Null for resend.")] IReadOnlyList<int>? OfferedDays,
    [property: Description("send: the lifetime a new link is given when none is asked for. Null for resend.")] int? DefaultDays,
    [property: Description("email: the Outgoing approved mailboxes staff may send from for the Case, its default sender first. Empty when none can send or text alone is asked.")] IReadOnlyList<PhotoLinkSenderToolItem> Senders,
    string CorrelationId);

/// <summary>
/// The photo link reads a caller needs before it acts: the directory of standing photo links,
/// with the address any member of staff may copy and the QR code of one link asked for, and the
/// standard Photo link e-mail and text as Send a photo link and Resend show them before anything
/// is sent. Neither issues or sends anything.
/// </summary>
[McpServerToolType]
internal sealed class PhotoLinkPreviewMcpTools(
    IPhotoCaptureQueries queries,
    IPhotoCaptureCaseReader caseReader,
    SendPhotoLinkText sendText,
    IStaffMailSend staffMailSend,
    IGetCaseHeader getCaseHeader,
    ResolveCaseMailSender senders,
    RenderEmailTemplate renderTemplate,
    ICaseWorkflowConfiguration workflowConfiguration,
    IConfiguration configuration,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor,
    IOptions<PhotoCaptureOptions>? options = null)
{
    private const string NotOffered = "resend is not offered on this link; pegasus_photo_link_get lists the acts it offers.";

    [McpServerTool(
        Name = "pegasus_standing_photo_link_list",
        Title = "List standing photo links",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the standing photo links: the lasting link of a Principal, Claim Source or Repairer contact, or the one website link for private customers, each with the address to copy. A standing photo link only starts photo links and never takes a photo itself. Anyone may copy a link or show and download its QR code: ask for one link by standingLinkId to draw it. How many photo links each has started is listed with it, and one that has started none is listed too. pegasus_photo_link_list with tab standing lists the photo links one started.")]
    public async Task<StandingPhotoLinkListToolResult> ListAsync(
        [Description("One standing photo link, to include its QR code; omit for the directory.")] Guid? standingLinkId = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_standing_photo_link_list",
            PhotoCaptureMcpTools.Resource(standingLinkId, "standing_photo_links"),
            async context =>
            {
                // Past the gate the origin is set: the surface is composed only with one.
                _ = PhotoCaptureMcpTools.Composed(options, configuration, staffMailSend, getCaseHeader, senders, renderTemplate);
                var settings = options!.Value;
                var listed = await queries.ListStandingLinksAsync(cancellationToken);
                // Only an omitted id lists the directory: an id that names no link lists none.
                var items = listed
                    .Where(listing => standingLinkId is null || listing.Link.Id == standingLinkId)
                    .Select(listing => Map(listing, settings, withQr: standingLinkId is not null))
                    .ToArray();
                return new StandingPhotoLinkListToolResult(items, items.Length, context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_photo_link_preview",
        Title = "Preview a photo link message",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Shows the standard Photo link e-mail and text for a photo link before anything is sent: send for a new link for a Case, resend for a link sent from a Case. The message is shown with the name, registration, Principal and expiry filled; {photo link} stays until the link exists. Subject: \"Photos of {registration} for Collision Engineers\", or \"Photos for Collision Engineers\" with no registration. The text is the Photo link (text) template, with the e-mail's placeholders. With no number configured nothing offers Send by text. Nothing is issued or sent; pegasus_photo_link_send takes the wording as its subject and message.")]
    public async Task<PhotoLinkPreviewToolResult> PreviewAsync(
        [Description("send: the Case a new link would be sent for.")] Guid? caseId = null,
        [Description("resend: the photo link sent from a Case, from pegasus_photo_link_list.")] Guid? captureId = null,
        [Description("email, text or both (the default).")] string? channel = null,
        [Description("send: the customer's name the greeting uses; omit for the Case's claimant.")] string? customerName = null,
        [Description("send: the link's lifetime in days, one of offeredDays; omit for defaultDays.")] int? days = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_photo_link_preview",
            PhotoCaptureMcpTools.Resource(caseId ?? captureId, "invalid"),
            async context =>
            {
                var mail = PhotoCaptureMcpTools.Composed(options, configuration, staffMailSend, getCaseHeader, senders, renderTemplate);
                if ((caseId is null) == (captureId is null))
                {
                    throw new McpException("Give caseId for a new link, or captureId for a link sent from a Case.");
                }

                var asked = string.IsNullOrWhiteSpace(channel) ? null : channel.Trim().ToLowerInvariant();
                if (asked is not (null or "email" or "text" or "both"))
                {
                    throw new McpException("channel must be email, text or both.");
                }

                var email = asked is null or "email" or "both";
                var text = asked is null or "text" or "both";
                var actor = context.Actor;

                string? registration;
                string? customer;
                string? principal;
                DateTimeOffset expires;
                Guid sendFor;
                string? addressOnLink = null;
                CaseWorkflowConfiguration? newLinkSettings = null;
                if (caseId is { } askedCase)
                {
                    var id = AutomationMcpErrors.RequireId(askedCase, "case identifier");
                    var facts = await caseReader.GetAsync(id, cancellationToken)
                        ?? throw new McpException("The case was not found.");
                    if (facts.IsArchived || facts.IsClosed)
                    {
                        throw new McpException(IssuePhotoLink.CaseCannotTakeALink);
                    }

                    // The name and the lifetime a new link would be given, as Send a photo link's form holds them.
                    newLinkSettings = await workflowConfiguration.GetCurrentAsync(cancellationToken);
                    var lifetime = PhotoCaptureMcpTools.Lifetime(newLinkSettings, days);
                    sendFor = id;
                    registration = facts.NormalizedRegistration;
                    customer = PhotoCaptureText.Name(customerName) ?? facts.ClaimantName;
                    principal = facts.PrincipalName;
                    expires = timeProvider.GetUtcNow().AddDays(lifetime);
                }
                else
                {
                    if (customerName is not null || days is not null)
                    {
                        throw new McpException("customerName and days apply to send; resend shows the link's own.");
                    }

                    var id = AutomationMcpErrors.RequireId(captureId!.Value, "capture identifier");
                    var row = await queries.GetRowAsync(id, cancellationToken)
                        ?? throw new McpException("The photo link was not found.");
                    // Only a link Resend is offered on has a composer: one sent from a Case and still live.
                    var capture = row.Capture;
                    if (capture.CaseId is not { } linkCase || !PhotoLinkOffers.For(row, timeProvider.GetUtcNow()).Resend)
                    {
                        throw new McpException(NotOffered);
                    }

                    sendFor = linkCase;
                    addressOnLink = capture.Email;
                    registration = capture.NormalizedRegistration;
                    customer = capture.CustomerName;
                    principal = (await caseReader.GetAsync(linkCase, cancellationToken))?.PrincipalName;
                    expires = capture.ExpiresAtUtc;
                }

                // As the pages decide which channels they offer.
                var senderChoices = mail.Available ? await mail.SendersAsync(sendFor, cancellationToken) : CaseMailSenderOptions.None;
                // Send offers e-mail with a sending mailbox; Resend also needs the link to hold an address.
                var canEmail = senderChoices.Mailboxes.Count > 0
                    && (caseId is not null || !string.IsNullOrWhiteSpace(addressOnLink));
                var canText = sendText.Available;

                // The standard wording, drawn with the link kept in place until it exists.
                var values = PhotoLinkMail.Values(registration, customer, principal, Labels.PhotoLinkPlaceholder, expires);
                return new PhotoLinkPreviewToolResult(
                    caseId is not null ? "send" : "resend",
                    caseId,
                    captureId,
                    asked ?? "both",
                    canEmail,
                    canText,
                    email && canEmail ? PhotoLinkMail.Subject(registration) : null,
                    email && canEmail ? await mail.RenderAsync(actor, values, cancellationToken) : null,
                    text && canText ? await mail.RenderTextAsync(actor, values, cancellationToken) : null,
                    Labels.PhotoLinkPlaceholder,
                    expires,
                    newLinkSettings?.PhotoLinkLifetimesOffered,
                    newLinkSettings?.PhotoLinkDefaultLifetimeDays,
                    email && canEmail ? DefaultFirst(senderChoices) : [],
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    private static IReadOnlyList<PhotoLinkSenderToolItem> DefaultFirst(CaseMailSenderOptions choices) =>
        [.. choices.Mailboxes
            .OrderByDescending(mailbox => choices.Default?.Mailbox.Id == mailbox.Id)
            .Select(mailbox => new PhotoLinkSenderToolItem(mailbox.Id, mailbox.Address, choices.Default?.Mailbox.Id == mailbox.Id))];

    /// <summary>One standing link as the directory shows it, with its address and, asked for, the QR code its page draws.</summary>
    private static StandingPhotoLinkToolItem Map(StandingPhotoLinkListing listing, PhotoCaptureOptions settings, bool withQr)
    {
        var link = listing.Link;
        var address = PhotoLinkMail.StandingUrl(settings, link.Slug);
        return new(
            link.Id,
            link.Kind.ToString(),
            link.OrganizationName,
            link.Slug,
            address,
            withQr ? PhotoLinkQr.Svg(address) : null,
            link.StartsCaptures,
            link.PausedAtUtc is not null,
            link.ContactActive,
            link.ForwardedMode.ToString(),
            link.LiveCameraOnly,
            link.LinkLifetimeDays,
            link.OriginalsInBackground,
            listing.Submissions,
            link.CreatedAtUtc);
    }
}
