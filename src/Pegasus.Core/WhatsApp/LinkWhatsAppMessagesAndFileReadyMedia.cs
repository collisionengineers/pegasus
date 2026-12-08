using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// Staff link messages to a Case and file each message's ready file onto it
/// in one action: a PDF and a picture are ready, a file the office PC has
/// not sent is not.
/// </summary>
public sealed record WhatsAppLinkAndFileRequest(
    ActionActor Actor,
    Guid CaseId,
    IReadOnlyList<Guid> MessageIds,
    string? Reason,
    string OperationKey,
    long ExpectedCaseVersion,
    string EditLeaseToken);

/// <summary>What became of one message's file in the request.</summary>
public enum WhatsAppReadyFileState
{
    /// <summary>The file was added to the Case by this request.</summary>
    Filed,

    /// <summary>The message's link already carried a Case file, or the add had been made before; nothing was added.</summary>
    AlreadyFiled,

    /// <summary>The message holds no file that can be filed: none is kept, or the message is revoked.</summary>
    NoReadyFile,

    /// <summary>The message does not stand linked to the Case after the link, so nothing was filed.</summary>
    NotOnCase,

    /// <summary>The Case would not take the file; <see cref="WhatsAppReadyFileOutcome.Error"/> says why.</summary>
    Refused,

    /// <summary>Not tried: an earlier filing of the request lost the edit session. The filings before it stand.</summary>
    NotTried
}

/// <summary>One message's file and what became of it.</summary>
public sealed record WhatsAppReadyFileOutcome(
    Guid MessageId,
    WhatsAppReadyFileState State,
    WhatsAppFileTarget? Target,
    Guid? CaseDocumentId,
    WhatsAppCaseLinkError? Error);

/// <summary>Why the request stopped filing before its last ready file.</summary>
public enum WhatsAppFilingStop
{
    /// <summary>Every ready file had its turn.</summary>
    None,

    /// <summary>The edit session ended, or was taken, before a file's turn: the lease or the version was refused.</summary>
    EditSessionEnded
}

/// <summary>The link's counts and, for every message asked for, what became of its file.</summary>
public sealed record WhatsAppLinkAndFileResult(
    int Linked,
    int AlreadyLinked,
    IReadOnlyList<WhatsAppReadyFileOutcome> Files,
    WhatsAppFilingStop Stop);

/// <summary>
/// Links messages to a Case, then files each one's ready file onto it. The
/// link needs no edit session. Each filing is the one <see cref="FileWhatsAppMediaToCase"/>
/// makes, under the Case's edit lease; a member of staff's write ends that
/// lease, so before the next file the Case's version is read again and the
/// lease claimed again, as the holder's next write would claim it. A retry
/// with the same key adds nothing and reports every file as it stands.
/// </summary>
public sealed class LinkWhatsAppMessagesAndFileReadyMedia(
    LinkWhatsAppMessagesToCase linkMessages,
    IWhatsAppCaseActionLinks links,
    FileWhatsAppMediaToCase fileMedia,
    ICaseWorkflowQueries workflows,
    CaseEditLeases leases)
{
    /// <summary>The request's key is a link's key.</summary>
    public const int MaximumOperationKeyLength = LinkWhatsAppMessagesToCase.MaximumOperationKeyLength;

    /// <summary>
    /// Each filing's key is made from the Case and the message together: the
    /// first thirty-two characters of the SHA-256 of their ids, as the stores
    /// hash an operation key, so it fits the sixty characters an action allows
    /// whatever the request's key, is the same on every retry, and differs for
    /// the same message on another Case. A retry, or a later request for the
    /// same message on the same Case, finds the document already made and adds
    /// nothing. The Case is part of it because an image's add writes a Case
    /// history row under a key derived from the add's key, and a Case
    /// history's operation keys are unique across every Case.
    /// </summary>
    public static string FileOperationKey(Guid caseId, Guid messageId)
    {
        var material = $"{caseId:N}:{messageId:N}";
        return $"whatsapp-file:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..32]}";
    }

    public async Task<WhatsAppLinkAndFileResult> ExecuteAsync(
        WhatsAppLinkAndFileRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        var messageIds = (request.MessageIds ?? []).Distinct().ToList();
        if (request.CaseId == Guid.Empty
            || messageIds.Count is 0 or > LinkWhatsAppMessagesToCase.MaximumMessages
            || messageIds.Contains(Guid.Empty)
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > MaximumOperationKeyLength
            || request.ExpectedCaseVersion < 0
            || string.IsNullOrWhiteSpace(request.EditLeaseToken))
        {
            throw new ArgumentException(
                "The action needs a Case, 1 to 100 messages, an operation key of at most 60 characters, the Case's version and its edit lease.");
        }

        var link = await linkMessages.ExecuteAsync(
            new WhatsAppManualCaseLink(request.Actor, request.CaseId, messageIds, request.Reason, request.OperationKey.Trim()),
            cancellationToken);

        // Whether a write ends the writer's lease is the one rule's to say; the writer is the retained holder.
        var leaseEnds = CaseEditAuthority.WriteEndsLease(request.Actor.Kind, keepsLease: false, request.Actor.ViaConnector);
        var files = new List<WhatsAppReadyFileOutcome>(messageIds.Count);
        var stop = WhatsAppFilingStop.None;
        var version = request.ExpectedCaseVersion;
        var token = request.EditLeaseToken;
        var writes = 0;

        foreach (var messageId in messageIds)
        {
            if (stop != WhatsAppFilingStop.None)
            {
                files.Add(new(messageId, WhatsAppReadyFileState.NotTried, null, null, null));
                continue;
            }

            var message = await links.ReadAsync(request.CaseId, messageId, cancellationToken);
            if (message is null)
            {
                files.Add(new(messageId, WhatsAppReadyFileState.NotOnCase, null, null, null));
                continue;
            }

            if (message.PromotedCaseDocumentId is { } earlier)
            {
                files.Add(new(messageId, WhatsAppReadyFileState.AlreadyFiled, null, earlier, null));
                continue;
            }

            if (message.Revoked || message.StagedBlobKey is null || message.MimeType is null)
            {
                files.Add(new(messageId, WhatsAppReadyFileState.NoReadyFile, null, null, null));
                continue;
            }

            var target = InstructionEvidenceImages.IsImage(message.MimeType.Trim())
                ? WhatsAppFileTarget.Image
                : WhatsAppFileTarget.Document;

            // After a write the version has moved and, for a member of staff, the lease has ended.
            if (writes > 0)
            {
                try
                {
                    var current = await workflows.GetAsync(request.CaseId, cancellationToken);
                    if (current is null)
                    {
                        // Nothing can be filed on a Case whose workflow is gone; what was filed stands.
                        stop = WhatsAppFilingStop.EditSessionEnded;
                        files.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null));
                        continue;
                    }

                    version = current.Version;
                    if (leaseEnds)
                    {
                        // A claim is no operation of record: each is new.
                        var lease = await leases.ClaimAsync(
                            new(request.CaseId, version, request.Actor, Guid.NewGuid().ToString("N")),
                            cancellationToken);
                        token = lease.Token;
                    }
                }
                catch (Exception exception) when (IsEditSessionRefusal(exception))
                {
                    stop = WhatsAppFilingStop.EditSessionEnded;
                    files.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null));
                    continue;
                }
            }

            try
            {
                var filing = await fileMedia.ExecuteAsync(
                    new(
                        request.Actor,
                        request.CaseId,
                        messageId,
                        target,
                        FileOperationKey(request.CaseId, messageId),
                        version,
                        token),
                    cancellationToken);
                files.Add(filing.AlreadyFiled
                    ? new(messageId, WhatsAppReadyFileState.AlreadyFiled, target, filing.DocumentOccurrenceId, null)
                    : new(messageId, WhatsAppReadyFileState.Filed, target, filing.DocumentOccurrenceId, null));
                if (!filing.AlreadyFiled)
                {
                    writes++;
                }
            }
            catch (WhatsAppCaseLinkException exception)
            {
                files.Add(new(messageId, WhatsAppReadyFileState.Refused, target, null, exception.Error));
            }
            catch (Exception exception) when (IsEditSessionRefusal(exception))
            {
                stop = WhatsAppFilingStop.EditSessionEnded;
                files.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null));
            }
        }

        return new(link.Linked, link.AlreadyLinked, files, stop);
    }

    private static bool IsEditSessionRefusal(Exception exception) =>
        exception is CaseVersionConflictException
            or CaseEditLeaseExpiredException
            or CaseEditLeaseConflictException
            or EditScopeVersionConflictException;
}
