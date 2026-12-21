using System.ComponentModel;
using System.Globalization;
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
    [property: Description("The standing photo link. pegasus_photo_link_list with tab standing takes it as standingLinkId.")] Guid StandingLinkId,
    [property: Description("Contact for a Principal, Claim Source or Repairer contact's link; Website for the one website link.")] string Kind,
    [property: Description("The contact the link belongs to; null for the website link.")] string? Contact,
    [property: Description("The link's slug: its address ends /s/{slug}.")] string Slug,
    [property: Description("The link's address, to copy.")] string Address,
    [property: Description("The link's QR code as SVG markup, drawn from its address.")] string QrSvg,
    [property: Description("Whether the link starts photo links now: it is neither paused nor retired, and its contact is active.")] bool StartsCaptures,
    [property: Description("Whether an Administrator paused the link.")] bool Paused,
    [property: Description("Whether the contact it belongs to is active.")] bool ContactActive,
    [property: Description("Guided or Quick: the mode a photo link it starts opens in.")] string ForwardedMode,
    [property: Description("Whether a photo link it starts takes photos with the live camera only.")] bool LiveCameraOnly,
    [property: Description("How many days a photo link it starts lasts.")] int LinkLifetimeDays,
    [property: Description("Whether a photo link it starts sends full-size originals in the background.")] bool OriginalsInBackground,
    [property: Description("How many photo links it has started.")] int Submissions,
    DateTimeOffset CreatedAtUtc);

internal sealed record StandingPhotoLinkListToolResult(
    IReadOnlyList<StandingPhotoLinkToolItem> Items,
    [property: Description("How many standing links are listed, the website link last.")] int TotalCount,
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
    [property: Description("Whether this deployment offers Send by e-mail for the Case: a staff send is composed and a mailbox can send.")] bool CanEmail,
    [property: Description("Whether this deployment offers Send by text.")] bool CanText,
    [property: Description("email: the standard subject. Null when text alone is asked or no e-mail can be sent.")] string? Subject,
    [property: Description("email: the Photo link template with the customer's name, the registration, the Principal and the expiry filled, and {photo link} kept until the link exists. Null when text alone is asked or no e-mail can be sent.")] string? EmailBody,
    [property: Description("text: the Photo link (text) template with the same values filled, and {photo link} kept until the link exists. Null when e-mail alone is asked or no text can be sent.")] string? TextBody,
    [property: Description("What stands in for the link until it exists.")] string LinkPlaceholder,
    [property: Description("The expiry the message shows: a new link's from the lifetime asked or the default; a sent link's own.")] DateTimeOffset ExpiresAtUtc,
    [property: Description("email: the Outgoing approved mailboxes staff may send from for the Case, its default sender first. Empty when none can send or text alone is asked.")] IReadOnlyList<PhotoLinkSenderToolItem> Senders,
    string CorrelationId);

/// <summary>
/// The photo link reads a caller needs before it acts: the directory of standing photo links,
/// with the address and QR code any member of staff may copy, and the standard Photo link e-mail
/// and text as Send a photo link and Resend show them before anything is sent. Neither issues or
/// sends anything.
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
    private const string CustomerNameDescription = "send: the customer's name the greeting uses; omit for the Case's claimant.";
    private const string DaysDescription = "send: the link's lifetime in days, one Administration offers; omit for the default.";

    [McpServerTool(
        Name = "pegasus_standing_photo_link_list",
        Title = "List standing photo links",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the standing photo links: the lasting link of a Principal, Claim Source or Repairer contact, or the one website link for private customers, each with the address to copy and its QR code. A standing photo link only starts photo links and never takes a photo itself. Anyone may copy a link or show and download its QR code. How many photo links each has started is listed with it, and one that has started none is listed too. pegasus_photo_link_list with tab standing lists the photo links one started.")]
    public async Task<StandingPhotoLinkListToolResult> ListAsync(
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_standing_photo_link_list",
            "standing_photo_links",
            async context =>
            {
                // Past the gate the origin is set: the surface is composed only with one.
                _ = PhotoCaptureMcpTools.Composed(options, configuration, staffMailSend, getCaseHeader, senders, renderTemplate);
                var settings = options!.Value;
                var listed = await queries.ListStandingLinksAsync(cancellationToken);
                return new StandingPhotoLinkListToolResult(
                    [.. listed.Select(listing => Map(listing, settings))],
                    listed.Count,
                    context.TraceIdentifier);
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
        [Description(CustomerNameDescription)] string? customerName = null,
        [Description(DaysDescription)] int? days = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_photo_link_preview",
            PhotoCaptureMcpTools.Resource(caseId ?? captureId, "invalid"),
            async context =>
            {
                var mail = PhotoCaptureMcpTools.Composed(options, configuration, staffMailSend, getCaseHeader, senders, renderTemplate);
                var verb = (caseId is null) == (captureId is null)
                    ? throw new McpException("Give caseId for a new link, or captureId for a link sent from a Case.")
                    : caseId is not null ? "send" : "resend";
                var asked = string.IsNullOrWhiteSpace(channel) ? null : channel.Trim().ToLowerInvariant();
                if (asked is not (null or "email" or "text"))
                {
                    throw new McpException("channel must be email or text.");
                }

                string? registration;
                string? customer;
                string? principal;
                DateTimeOffset expires;
                Guid sendFor;
                if (verb == "send")
                {
                    var id = AutomationMcpErrors.RequireId(caseId!.Value, "case identifier");
                    var facts = await caseReader.GetAsync(id, cancellationToken)
                        ?? throw new McpException("The case was not found.");
                    if (facts.IsArchived || facts.IsClosed)
                    {
                        throw new McpException(IssuePhotoLink.CaseCannotTakeALink);
                    }

                    // The lifetime a new link would be given, as Send a photo link's form offers it.
                    var settings = await workflowConfiguration.GetCurrentAsync(cancellationToken);
                    var lifetime = days ?? settings.PhotoLinkDefaultLifetimeDays;
                    if (!settings.PhotoLinkLifetimesOffered.Contains(lifetime))
                    {
                        throw new McpException(
                            "days must be one of: "
                            + string.Join(", ", settings.PhotoLinkLifetimesOffered.Select(offered => offered.ToString(CultureInfo.InvariantCulture)))
                            + ".");
                    }

                    sendFor = id;
                    registration = facts.NormalizedRegistration;
                    customer = customerName;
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
                    var capture = (await queries.GetRowAsync(id, cancellationToken)
                        ?? throw new McpException("The photo link was not found.")).Capture;
                    if (capture.CaseId is not { } linkCase)
                    {
                        throw new McpException("resend takes a link sent from a Case.");
                    }

                    var facts = await caseReader.GetAsync(linkCase, cancellationToken);
                    sendFor = linkCase;
                    registration = capture.NormalizedRegistration;
                    customer = capture.CustomerName;
                    principal = facts?.PrincipalName;
                    expires = capture.ExpiresAtUtc;
                }

                // As the pages decide which channels they offer.
                var senderChoices = mail.Available ? await mail.SendersAsync(sendFor, cancellationToken) : CaseMailSenderOptions.None;
                var canEmail = senderChoices.Mailboxes.Count > 0;
                var canText = sendText.Available;
                var email = asked is null or "email";
                var text = asked is null or "text";

                // The standard wording, drawn with the link kept in place until it exists.
                var values = PhotoLinkMail.Values(registration, customer, principal, Labels.PhotoLinkPlaceholder, expires);
                return new PhotoLinkPreviewToolResult(
                    verb,
                    verb == "send" ? caseId : null,
                    verb == "resend" ? captureId : null,
                    asked ?? "both",
                    canEmail,
                    canText,
                    email && canEmail ? PhotoLinkMail.Subject(registration) : null,
                    email && canEmail ? await mail.RenderAsync(context.Actor, values, cancellationToken) : null,
                    text && canText ? await mail.RenderTextAsync(context.Actor, values, cancellationToken) : null,
                    Labels.PhotoLinkPlaceholder,
                    expires,
                    email && canEmail
                        ? [.. senderChoices.Mailboxes.Select(mailbox => new PhotoLinkSenderToolItem(
                            mailbox.Id, mailbox.Address, senderChoices.Default?.Mailbox.Id == mailbox.Id))]
                        : [],
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    /// <summary>One standing link as the directory shows it, with the address and QR code its page draws.</summary>
    private static StandingPhotoLinkToolItem Map(StandingPhotoLinkListing listing, PhotoCaptureOptions settings)
    {
        var link = listing.Link;
        var address = PhotoLinkMail.StandingUrl(settings, link.Slug);
        return new(
            link.Id,
            link.Kind.ToString(),
            link.OrganizationName,
            link.Slug,
            address,
            PhotoLinkQr.Svg(address),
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
