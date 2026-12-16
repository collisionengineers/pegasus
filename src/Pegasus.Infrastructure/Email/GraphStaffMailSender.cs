using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using MimeKit;
using MimeKit.Text;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Email;

internal sealed class GraphStaffMailSender(
    GraphMailClient client,
    HttpClient httpClient,
    IStaffMailUploadProgress uploadProgress) : IStaffMailTransport
{
    private const int SmallAttachmentLimit = 3 * 1024 * 1024;
    private const int UploadChunkSize = 10 * 320 * 1024;

    public async Task ValidateEncodedSizeAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        StaffMailSendCommand command,
        IReadOnlyList<StaffMailAttachmentContent> attachments, CancellationToken cancellationToken)
    {
        var message = BuildMimeMessage(operation, command);
        if (attachments.Count > 0)
        {
            var multipart = new Multipart("mixed") { message.Body! };
            multipart.ContentType.Boundary = $"pegasus-{operation.Id:N}";
            foreach (var attachment in attachments)
            {
                if (!attachment.Content.CanSeek)
                    throw new InvalidOperationException("Staff mail attachment streams must be seekable for exact size validation.");
                attachment.Content.Position = 0;
                multipart.Add(new MimePart(ContentType.Parse(attachment.Attachment.MediaType))
                {
                    Content = new MimeContent(attachment.Content),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    FileName = attachment.Attachment.FileName
                });
            }
            message.Body = multipart;
        }
        await using var counter = new CountingWriteStream(mailbox.EncodedMessageSizeLimit);
        try
        {
            await message.WriteToAsync(counter, cancellationToken);
        }
        finally
        {
            foreach (var attachment in attachments)
                attachment.Content.Position = 0;
        }
    }

    public async Task<StaffMailDraftLookupResult> FindDraftAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (operation.DraftImmutableId is { Length: > 0 } recordedDraftId)
            return await ReadRecordedDraftAsync(mailbox, operation, recordedDraftId, cancellationToken);
        if (operation.AttemptRequestedAtUtc is not { } requestedAtUtc)
            throw new InvalidDataException("The draft creation attempt time is unavailable.");
        var cursor = ParseCursor(operation.ReconciliationContinuation, requestedAtUtc);
        System.Uri? uri = cursor.NextLink is null
            ? BuildMailboxUri(mailbox,
                "mailFolders/drafts/messages?$filter="
                + Uri.EscapeDataString($"createdDateTime ge {cursor.WindowStartUtc:O} and createdDateTime le {cursor.WindowEndUtc:O}")
                + "&$select=id,isDraft,internetMessageHeaders,createdDateTime&$top=50")
            : ValidateContinuation(mailbox, cursor.NextLink);
        var matchedId = cursor.MatchedImmutableId;
        for (var page = 0; uri is not null && page < 10; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            using var response = await client.SendStaffAsync(request, cancellationToken);
            await RequireSuccessAsync(response, cancellationToken);
            using var document = JsonDocument.Parse(await ReadBoundedAsync(
                response.Content, 2 * 1024 * 1024, cancellationToken));
            foreach (var value in document.RootElement.GetProperty("value").EnumerateArray())
            {
                // A draft carries the markers and is positively a draft: the
                // recorded-ID read asks for the same.
                if (value.TryGetProperty("isDraft", out var isDraft) && isDraft.ValueKind == JsonValueKind.True
                    && value.TryGetProperty("internetMessageHeaders", out var headers)
                    && HasHeader(headers, StaffMailCorrelationHeaders.OperationId, operation.Id.ToString("D"))
                    && HasHeader(headers, StaffMailCorrelationHeaders.MailboxId, mailbox.Id.ToString("D"))
                    && HasHeader(headers, StaffMailCorrelationHeaders.MailboxGeneration, operation.MailboxGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    && HasHeader(headers, StaffMailCorrelationHeaders.PayloadSha256, operation.PayloadHash))
                {
                    var candidateId = value.GetProperty("id").GetString()
                        ?? throw new InvalidDataException("Microsoft Graph returned a draft without an identifier.");
                    if (matchedId is not null && !string.Equals(matchedId, candidateId, StringComparison.Ordinal))
                        throw new InvalidDataException("Draft reconciliation found multiple matching drafts.");
                    matchedId = candidateId;
                }
            }
            uri = document.RootElement.TryGetProperty("@odata.nextLink", out var next)
                ? ValidateContinuation(mailbox, next.GetString()
                    ?? throw new InvalidDataException("Microsoft Graph returned an invalid draft continuation."))
                : null;
        }
        if (uri is not null)
        {
            return new(null, JsonSerializer.Serialize(new DraftCursor(
                uri.AbsoluteUri, matchedId, cursor.WindowStartUtc, cursor.WindowEndUtc)), false);
        }
        return new(matchedId is null ? null : new(matchedId), null, true);
    }

    public async Task<StaffMailDraftResult> CreateDraftAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        StaffMailSendCommand command,
        CancellationToken cancellationToken,
        StaffMailMayRetry? mayRetry = null)
    {
        // A reply from another mailbox than the one holding the original (a
        // staff forward answered from the mailbox that forwarded it) has no
        // copy to reply in there, so it is a new message.
        var path = command.ComposeMode switch
        {
            StaffMailComposeMode.New => "messages",
            _ when !RepliesInThread(command) => "messages",
            StaffMailComposeMode.Reply => $"messages/{Escape(command.OriginalMessage!.ImmutableMessageId)}/createReply",
            StaffMailComposeMode.ReplyAll => $"messages/{Escape(command.OriginalMessage!.ImmutableMessageId)}/createReplyAll",
            StaffMailComposeMode.Forward => $"messages/{Escape(command.OriginalMessage!.ImmutableMessageId)}/createForward",
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        var message = BuildMimeMessage(operation, command);
        await using var mime = new MemoryStream();
        await message.WriteToAsync(mime, cancellationToken);
        var payload = Convert.ToBase64String(mime.GetBuffer(), 0, (int)mime.Length);
        ExceptionDispatchInfo? previous = null;
        for (var attempts = 1; ; attempts++)
        {
            ExceptionDispatchInfo failure;
            try
            {
                // The request is made again from the same buffered bytes, after
                // the engine is asked again, once the token is in hand, whether
                // the send is still allowed.
                using var request = new HttpRequestMessage(HttpMethod.Post, BuildMailboxUri(mailbox, path))
                {
                    Content = new StringContent(payload, System.Text.Encoding.ASCII, "text/plain")
                };
                request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
                using var response = await client.SendStaffAsync(
                    request, cancellationToken, RecheckBeforeRepeat(attempts, mayRetry));
                await RequireSuccessAsync(response, cancellationToken);
                using var document = JsonDocument.Parse(await ReadBoundedAsync(
                    response.Content, 64 * 1024, cancellationToken));
                return new(document.RootElement.GetProperty("id").GetString()
                    ?? throw new InvalidDataException("Microsoft Graph returned a draft without an identifier."));
            }
            catch (RetryNotAllowedException) when (previous is not null)
            {
                previous.Throw();
                throw;
            }
            catch (Exception exception) when (mayRetry is not null
                && Classify(exception, cancellationToken) != StepFault.None)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            previous = failure;
            // A request Microsoft refused was not carried out and is made
            // again. Any other fault may have created the draft: it is
            // looked for by the operation's markers, and used only when
            // exactly one draft is there; if none is found the step stops, because
            // a late creation could still land beside a second request.
            var fault = Classify(failure.SourceException, cancellationToken);
            if (!await mayRetry!(attempts, RetryAfterOf(failure.SourceException), cancellationToken))
            {
                failure.Throw();
            }
            if (fault == StepFault.Ambiguous)
            {
                StaffMailDraftLookupResult? lookup = null;
                try
                {
                    lookup = await FindDraftAsync(mailbox, operation, cancellationToken);
                }
                catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
                {
                    // The lookup proves nothing: the step stops with its own fault.
                }
                if (lookup is { Complete: true, Draft: { } found })
                {
                    return found;
                }
                failure.Throw();
            }
        }
    }

    /// <summary>Thrown from the check before a repeated request is made: the send is no longer allowed.</summary>
    private sealed class RetryNotAllowedException : Exception;

    private static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    /// <summary>
    /// For a repeated request, the check made once the token is in hand and
    /// just before it goes out; the first attempt follows the engine's own
    /// check and has none.
    /// </summary>
    private static Func<CancellationToken, Task>? RecheckBeforeRepeat(int attempts, StaffMailMayRetry? mayRetry) =>
        attempts > 1 && mayRetry is not null
            ? async token =>
            {
                if (!await mayRetry(0, null, token))
                {
                    throw new RetryNotAllowedException();
                }
            }
            : null;

    private enum StepFault { None, Refused, Ambiguous }

    /// <summary>
    /// What a failed preparation request tells: refused with 429 (not carried
    /// out), or ambiguous (a 408 or 5xx answer, a timeout, a dropped
    /// connection: it may or may not have been). Every other fault, the caller
    /// leaving included, is neither and is never repeated.
    /// </summary>
    private static StepFault Classify(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        StaffMailThrottledException => StepFault.Refused,
        OperationCanceledException when cancellationToken.IsCancellationRequested => StepFault.None,
        HttpRequestException http when http.StatusCode is null or HttpStatusCode.RequestTimeout
            || (int)http.StatusCode >= (int)HttpStatusCode.InternalServerError => StepFault.Ambiguous,
        TimeoutException or TaskCanceledException or IOException => StepFault.Ambiguous,
        _ => StepFault.None
    };

    private static TimeSpan? RetryAfterOf(Exception exception) => exception switch
    {
        StaffMailThrottledException throttled => throttled.RetryAfter,
        GraphServiceFaultException fault => fault.RetryAfter,
        _ => null
    };

    private static MimeMessage BuildMimeMessage(
        StaffMailOperation operation, StaffMailSendCommand command)
    {
        var message = new MimeMessage
        {
            Subject = command.Subject,
            Date = operation.PreparedAtUtc,
            MessageId = StaffMailCorrelationHeaders.MessageId(operation.Id)
        };
        foreach (var recipient in command.To)
        {
            message.To.Add(new MailboxAddress(recipient.DisplayName ?? string.Empty, recipient.Address));
        }
        foreach (var recipient in command.Cc)
        {
            message.Cc.Add(new MailboxAddress(recipient.DisplayName ?? string.Empty, recipient.Address));
        }
        if (operation.Id != Guid.Empty)
        {
            message.Headers.Add(StaffMailCorrelationHeaders.OperationId, operation.Id.ToString("D"));
            message.Headers.Add(StaffMailCorrelationHeaders.MailboxId, command.ApprovedMailboxId.ToString("D"));
            message.Headers.Add(StaffMailCorrelationHeaders.MailboxGeneration,
                command.ExpectedMailboxGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture));
            message.Headers.Add(StaffMailCorrelationHeaders.PayloadSha256, operation.PayloadHash);
        }
        if (RepliesInThread(command) && command.OriginalMessage?.InternetMessageId is { Length: > 0 } replyTo)
        {
            message.InReplyTo = replyTo;
            message.References.Add(replyTo);
        }
        message.Body = new TextPart(TextFormat.Plain) { Text = command.Body };
        return message;
    }

    private static bool RepliesInThread(StaffMailSendCommand command) =>
        command.OriginalMessage is { } original && original.ApprovedMailboxId == command.ApprovedMailboxId;

    private static bool HasHeader(JsonElement headers, string name, string expected) =>
        headers.EnumerateArray().Any(header =>
            string.Equals(header.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(header.GetProperty("value").GetString(), expected, StringComparison.Ordinal));

    private static DraftCursor ParseCursor(string? serialized, DateTimeOffset requestedAtUtc)
    {
        var expectedStart = requestedAtUtc.AddMinutes(-5);
        var expectedEnd = requestedAtUtc.AddHours(1);
        if (serialized is null)
            return new(null, null, expectedStart, expectedEnd);
        if (serialized.Length > 16 * 1024)
            throw new InvalidDataException("The draft reconciliation continuation is invalid.");
        try
        {
            var cursor = JsonSerializer.Deserialize<DraftCursor>(serialized)
                ?? throw new InvalidDataException("The draft reconciliation continuation is invalid.");
            if (cursor.WindowStartUtc != expectedStart || cursor.WindowEndUtc != expectedEnd
                || string.IsNullOrWhiteSpace(cursor.NextLink)
                || cursor.MatchedImmutableId is { Length: 0 })
                throw new InvalidDataException("The draft reconciliation continuation is invalid.");
            return cursor;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The draft reconciliation continuation is invalid.", exception);
        }
    }

    private Uri ValidateContinuation(ApprovedStaffSendMailbox mailbox, string continuation)
    {
        if (!Uri.TryCreate(continuation, UriKind.Absolute, out var candidate))
            throw new InvalidDataException("The draft reconciliation continuation is invalid.");
        var expected = BuildMailboxUri(mailbox, "mailFolders/drafts/messages");
        if (!string.Equals(candidate.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
            || candidate.Port != expected.Port
            || !string.Equals(candidate.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal))
            throw new InvalidDataException("The draft reconciliation continuation is outside the approved mailbox.");
        return candidate;
    }

    private async Task<StaffMailDraftLookupResult> ReadRecordedDraftAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        string recordedDraftId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            BuildMailboxUri(mailbox, $"messages/{Escape(recordedDraftId)}?$select=id,isDraft,internetMessageHeaders"));
        request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
        using var response = await client.SendStaffAsync(request, cancellationToken);
        await RequireSuccessAsync(response, cancellationToken);
        using var document = JsonDocument.Parse(await ReadBoundedAsync(
            response.Content, 256 * 1024, cancellationToken));
        var root = document.RootElement;
        if (!string.Equals(root.GetProperty("id").GetString(), recordedDraftId, StringComparison.Ordinal)
            || !root.TryGetProperty("isDraft", out var isDraft) || !isDraft.GetBoolean()
            || !root.TryGetProperty("internetMessageHeaders", out var headers)
            || !HasHeader(headers, StaffMailCorrelationHeaders.OperationId, operation.Id.ToString("D"))
            || !HasHeader(headers, StaffMailCorrelationHeaders.MailboxId, mailbox.Id.ToString("D"))
            || !HasHeader(headers, StaffMailCorrelationHeaders.MailboxGeneration,
                operation.MailboxGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture))
            || !HasHeader(headers, StaffMailCorrelationHeaders.PayloadSha256, operation.PayloadHash))
            throw new InvalidDataException("The recorded Graph draft does not match the frozen staff mail operation.");
        return new(new(recordedDraftId), null, true);
    }

    private sealed record DraftCursor(
        string? NextLink, string? MatchedImmutableId,
        DateTimeOffset WindowStartUtc, DateTimeOffset WindowEndUtc);

    public async Task AttachAsync(
        ApprovedStaffSendMailbox mailbox, Guid operationId, string immutableDraftId,
        StaffMailAttachment attachment, Stream content, CancellationToken cancellationToken,
        StaffMailMayRetry? mayRetry = null)
    {
        var attachmentIdentity = attachment.VersionId
            ?? attachment.IntakeAssetId
            ?? throw new ArgumentException("The attachment identity is incomplete.", nameof(attachment));
        var recorded = await uploadProgress.GetAsync(operationId, attachmentIdentity, cancellationToken);
        if (recorded?.Completed == true)
        {
            return;
        }
        if (recorded is not null && recorded.UploadUrl is null)
        {
            if (await HasExactAttachmentAsync(mailbox, immutableDraftId, attachment, cancellationToken))
            {
                await uploadProgress.CompleteAsync(operationId, attachmentIdentity, cancellationToken);
                return;
            }
            throw new InvalidOperationException(
                "A pending attachment write is not yet visible for read-only reconciliation.");
        }
        if (recorded is not null
            && await HasExactAttachmentAsync(mailbox, immutableDraftId, attachment, cancellationToken))
        {
            await uploadProgress.CompleteAsync(operationId, attachmentIdentity, cancellationToken);
            return;
        }
        if (attachment.ContentLength <= SmallAttachmentLimit)
        {
            if (recorded is null)
            {
                await uploadProgress.SaveAsync(operationId, attachmentIdentity,
                    new(null, DateTimeOffset.MaxValue, 0), cancellationToken);
            }
            using var memory = new MemoryStream((int)Math.Clamp(attachment.ContentLength, 0, SmallAttachmentLimit));
            await content.CopyToAsync(memory, cancellationToken);
            var contentBytes = Convert.ToBase64String(memory.GetBuffer(), 0, (int)memory.Length);
            // The bytes are kept, so a request refused with 429 is made again
            // from the same buffer; a lost reply is settled by finding the
            // attachment on the draft by name, type, length and hash.
            await RepeatPreparationAsync(async beforeSend =>
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Post, BuildMailboxUri(mailbox, $"messages/{Escape(immutableDraftId)}/attachments"))
                {
                    Content = JsonContent.Create(new Dictionary<string, object?>
                    {
                        ["@odata.type"] = "#microsoft.graph.fileAttachment",
                        ["name"] = attachment.FileName,
                        ["contentType"] = attachment.MediaType,
                        ["contentBytes"] = contentBytes
                    })
                };
                using var response = await client.SendStaffAsync(request, cancellationToken, beforeSend);
                await RequireSuccessAsync(response, cancellationToken);
            }, () => HasExactAttachmentAsync(mailbox, immutableDraftId, attachment, cancellationToken),
                mayRetry, cancellationToken);
            await uploadProgress.CompleteAsync(operationId, attachmentIdentity, cancellationToken);
            return;
        }

        var progress = recorded;
        var uploadUrl = progress?.UploadUrl;
        var newSession = false;
        if (uploadUrl is null || progress!.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            newSession = true;
            // A session makes no attachment until its bytes arrive, so a lost
            // reply to this request is repeated as a refused one is.
            using var document = await RepeatPreparationAsync(async beforeSend =>
            {
                using var create = new HttpRequestMessage(
                    HttpMethod.Post,
                    BuildMailboxUri(mailbox, $"messages/{Escape(immutableDraftId)}/attachments/createUploadSession"))
                {
                    Content = JsonContent.Create(new
                    {
                        AttachmentItem = new
                        {
                            attachmentType = "file",
                            name = attachment.FileName,
                            size = attachment.ContentLength,
                            contentType = attachment.MediaType
                        }
                    })
                };
                using var created = await client.SendStaffAsync(create, cancellationToken, beforeSend);
                await RequireSuccessAsync(created, cancellationToken);
                return JsonDocument.Parse(await ReadBoundedAsync(
                    created.Content, 64 * 1024, cancellationToken));
            }, mayRetry, cancellationToken);
            uploadUrl = new Uri(document.RootElement.GetProperty("uploadUrl").GetString()
                ?? throw new InvalidDataException("Microsoft Graph returned no attachment upload URL."));
            // Graph answers a message attachment upload session with a
            // pre-authenticated URL on outlook.office.com, or on
            // outlook.office365.com as this tenant receives it (#1940).
            if (uploadUrl.Scheme != System.Uri.UriSchemeHttps
                || !(uploadUrl.Host.Equals("graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
                    || uploadUrl.Host.Equals("outlook.office.com", StringComparison.OrdinalIgnoreCase)
                    || uploadUrl.Host.Equals("outlook.office365.com", StringComparison.OrdinalIgnoreCase)
                    || uploadUrl.Host.EndsWith(".outlook.com", StringComparison.OrdinalIgnoreCase)))
            {
                throw new UnauthorizedAccessException("Microsoft Graph returned an untrusted attachment upload URL.");
            }
            var expiry = document.RootElement.GetProperty("expirationDateTime").GetDateTimeOffset();
            progress = new(uploadUrl, expiry, 0);
            await uploadProgress.SaveAsync(operationId, attachmentIdentity, progress, cancellationToken);
        }
        var activeProgress = progress
            ?? throw new InvalidDataException("The attachment upload progress was not recorded.");
        // A session saved by an earlier run is asked where it stands even at
        // zero: the first chunk may have landed before the process stopped.
        if (activeProgress.UploadUrl is not null && !newSession)
        {
            activeProgress = await ReconcileUploadOffsetAsync(
                operationId, attachmentIdentity, activeProgress, attachment.ContentLength,
                cancellationToken);
        }
        if (content.CanSeek)
        {
            content.Position = activeProgress.NextOffset;
        }
        else if (activeProgress.NextOffset != 0)
        {
            throw new InvalidOperationException("The attachment stream cannot resume at the recorded upload offset.");
        }
        var offset = activeProgress.NextOffset;
        var buffer = ArrayPool<byte>.Shared.Rent(UploadChunkSize);
        try
        {
            while (offset < attachment.ContentLength)
            {
                var wanted = (int)Math.Min(UploadChunkSize, attachment.ContentLength - offset);
                var count = await content.ReadAtLeastAsync(
                    buffer.AsMemory(0, wanted), wanted, false, cancellationToken);
                var resumeAt = await PutChunkAsync(
                    operationId, attachmentIdentity, mailbox, immutableDraftId, attachment, activeProgress,
                    uploadUrl!, buffer, offset, count, content, mayRetry, cancellationToken);
                if (resumeAt is null)
                {
                    // The attachment is on the draft: the last chunk landed
                    // and its reply was lost.
                    break;
                }
                offset = resumeAt.Value;
                await uploadProgress.SaveAsync(
                    operationId, attachmentIdentity, activeProgress with { NextOffset = offset }, cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        await uploadProgress.CompleteAsync(operationId, attachmentIdentity, cancellationToken);
    }

    /// <summary>
    /// Puts one chunk and returns the offset the upload goes on from, or null
    /// when the attachment is found complete on the draft. A chunk refused with
    /// 429 is put again from the same buffer. When its reply is lost the live
    /// session says where it stands (even at zero): the chunk is put again
    /// when it did not land, and the upload goes on past it when it did. A
    /// reply lost on the last chunk, after which the session no longer
    /// answers, is settled by finding the attachment on the draft. Where none
    /// of that can be proved the step stops with the fault the write had, and
    /// the engine is asked again just before a chunk is put again.
    /// </summary>
    private async Task<long?> PutChunkAsync(
        Guid operationId, Guid attachmentIdentity, ApprovedStaffSendMailbox mailbox, string immutableDraftId,
        StaffMailAttachment attachment, StaffMailUploadSession session, Uri uploadUrl,
        byte[] buffer, long offset, int count, Stream content, StaffMailMayRetry? mayRetry,
        CancellationToken cancellationToken)
    {
        for (var attempts = 1; ; attempts++)
        {
            ExceptionDispatchInfo failure;
            try
            {
                using var chunk = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
                {
                    Content = new ByteArrayContent(buffer, 0, count)
                };
                chunk.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                    offset, offset + count - 1, attachment.ContentLength);
                using var response = await httpClient.SendAsync(chunk, cancellationToken);
                await RequireSuccessAsync(response, cancellationToken);
                return offset + count;
            }
            catch (Exception exception) when (mayRetry is not null
                && Classify(exception, cancellationToken) != StepFault.None)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            var fault = Classify(failure.SourceException, cancellationToken);
            if (!await mayRetry!(attempts, RetryAfterOf(failure.SourceException), cancellationToken))
            {
                failure.Throw();
            }
            if (fault == StepFault.Refused)
            {
                continue;
            }
            long next;
            try
            {
                next = (await ReconcileUploadOffsetAsync(
                    operationId, attachmentIdentity, session, attachment.ContentLength, cancellationToken)).NextOffset;
            }
            catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
            {
                // A finished session is gone: on the last chunk the attachment
                // is on the draft, or the step stops with the write's own fault.
                if (offset + count == attachment.ContentLength && await TryHasExactAttachmentAsync(
                        mailbox, immutableDraftId, attachment, cancellationToken))
                {
                    return null;
                }
                failure.Throw();
                throw;
            }
            if (next == offset + count)
            {
                return next;
            }
            if (next != offset && (!content.CanSeek || next < offset || next > offset + count))
            {
                failure.Throw();
            }
            // The write is repeated after the session was read: the engine is
            // asked again, with no further wait, that it is still allowed.
            if (!await mayRetry!(0, null, cancellationToken))
            {
                failure.Throw();
            }
            if (next == offset)
            {
                continue;
            }
            // The session holds part of the chunk: read on from where it stands.
            content.Position = next;
            return next;
        }
    }

    /// <summary>
    /// Whether the attachment is on the draft. A lookup that cannot be made, or
    /// finds matching metadata with other content, proves nothing and is not
    /// the fault to report: the caller keeps the write's own.
    /// </summary>
    private async Task<bool> TryHasExactAttachmentAsync(
        ApprovedStaffSendMailbox mailbox, string immutableDraftId,
        StaffMailAttachment expected, CancellationToken cancellationToken)
    {
        try
        {
            return await HasExactAttachmentAsync(mailbox, immutableDraftId, expected, cancellationToken);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
        {
            return false;
        }
    }

    /// <summary>
    /// Makes a preparation request and repeats it while the engine allows. A
    /// refusal with 429 was not carried out and is made again; a lost reply is
    /// settled by <paramref name="proved"/>: when the request is found to have
    /// taken effect the step is done. Where that cannot be proved, or the proof
    /// cannot be made, the step stops with the fault the request had.
    /// </summary>
    private static async Task RepeatPreparationAsync(
        Func<Func<CancellationToken, Task>?, Task> step, Func<Task<bool>> proved, StaffMailMayRetry? mayRetry,
        CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? previous = null;
        for (var attempts = 1; ; attempts++)
        {
            ExceptionDispatchInfo failure;
            try
            {
                await step(RecheckBeforeRepeat(attempts, mayRetry));
                return;
            }
            catch (RetryNotAllowedException) when (previous is not null)
            {
                previous.Throw();
                throw;
            }
            catch (Exception exception) when (mayRetry is not null
                && Classify(exception, cancellationToken) != StepFault.None)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            previous = failure;
            var fault = Classify(failure.SourceException, cancellationToken);
            if (!await mayRetry!(attempts, RetryAfterOf(failure.SourceException), cancellationToken))
            {
                failure.Throw();
            }
            if (fault == StepFault.Ambiguous)
            {
                bool found;
                try
                {
                    found = await proved();
                }
                catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
                {
                    // The proof cannot be made: the request's own fault is the one reported.
                    failure.Throw();
                    throw;
                }
                if (found)
                {
                    return;
                }
                // Not found is not proof that the request will never land.
                failure.Throw();
            }
        }
    }

    /// <summary>The same, for a request that has no effect on the draft until it succeeds again: a lost reply is repeated too.</summary>
    private static async Task<T> RepeatPreparationAsync<T>(
        Func<Func<CancellationToken, Task>?, Task<T>> step, StaffMailMayRetry? mayRetry,
        CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? previous = null;
        for (var attempts = 1; ; attempts++)
        {
            ExceptionDispatchInfo failure;
            try
            {
                return await step(RecheckBeforeRepeat(attempts, mayRetry));
            }
            catch (RetryNotAllowedException) when (previous is not null)
            {
                previous.Throw();
                throw;
            }
            catch (Exception exception) when (mayRetry is not null
                && Classify(exception, cancellationToken) != StepFault.None)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            previous = failure;
            if (!await mayRetry!(attempts, RetryAfterOf(failure.SourceException), cancellationToken))
            {
                failure.Throw();
            }
        }
    }

    private async Task<StaffMailUploadSession> ReconcileUploadOffsetAsync(
        Guid operationId, Guid attachmentVersionId, StaffMailUploadSession progress,
        long contentLength, CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, progress.UploadUrl), cancellationToken);
        await RequireSuccessAsync(response, cancellationToken);
        using var document = JsonDocument.Parse(await ReadBoundedAsync(
            response.Content, 64 * 1024, cancellationToken));
        var ranges = document.RootElement.GetProperty("nextExpectedRanges");
        var first = ranges.EnumerateArray().Select(value => value.GetString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? throw new InvalidDataException("Microsoft Graph returned no next attachment range.");
        var separator = first.IndexOf('-');
        if (separator <= 0 || !long.TryParse(first.AsSpan(0, separator), out var next)
            || next < 0 || next > contentLength)
        {
            throw new InvalidDataException("Microsoft Graph returned an invalid next attachment range.");
        }
        var reconciled = progress with { NextOffset = next };
        await uploadProgress.SaveAsync(
            operationId, attachmentVersionId, reconciled, cancellationToken);
        return reconciled;
    }

    private async Task<bool> HasExactAttachmentAsync(
        ApprovedStaffSendMailbox mailbox, string immutableDraftId,
        StaffMailAttachment expected, CancellationToken cancellationToken)
    {
        // Metadata first: the listing never carries content, so a draft holding
        // large attachments stays within the page limit.
        System.Uri? uri = BuildMailboxUri(mailbox,
            $"messages/{Escape(immutableDraftId)}/attachments?$select=id,name,size,contentType&$top=25");
        for (var page = 0; uri is not null && page < 10; page++)
        {
            using var response = await client.SendStaffAsync(new(HttpMethod.Get, uri), cancellationToken);
            await RequireSuccessAsync(response, cancellationToken);
            using var document = JsonDocument.Parse(await ReadBoundedAsync(
                response.Content, 1024 * 1024, cancellationToken));
            foreach (var value in document.RootElement.GetProperty("value").EnumerateArray())
            {
                if (!string.Equals(value.GetProperty("name").GetString(), expected.FileName,
                        StringComparison.Ordinal)
                    || value.GetProperty("size").GetInt64() != expected.ContentLength
                    || !string.Equals(value.GetProperty("contentType").GetString(), expected.MediaType,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var attachmentId = value.GetProperty("id").GetString()
                    ?? throw new InvalidDataException("Microsoft Graph returned an attachment without an identifier.");
                var bytes = await ReadAttachmentContentAsync(
                    mailbox, immutableDraftId, attachmentId, expected, cancellationToken);
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                if (string.Equals(hash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                throw new InvalidDataException(
                    "An attachment with matching metadata has different content.");
            }
            uri = document.RootElement.TryGetProperty("@odata.nextLink", out var next)
                ? new System.Uri(next.GetString()
                    ?? throw new InvalidDataException("Microsoft Graph returned an invalid attachment continuation."))
                : null;
        }
        if (uri is not null)
        {
            throw new InvalidDataException("Attachment reconciliation exceeded its bounded page limit.");
        }
        return false;
    }

    private async Task<byte[]> ReadAttachmentContentAsync(
        ApprovedStaffSendMailbox mailbox, string immutableDraftId, string attachmentId,
        StaffMailAttachment expected, CancellationToken cancellationToken)
    {
        using var response = await client.SendStaffAsync(new(HttpMethod.Get, BuildMailboxUri(mailbox,
            $"messages/{Escape(immutableDraftId)}/attachments/{Escape(attachmentId)}?$select=contentBytes")),
            cancellationToken);
        await RequireSuccessAsync(response, cancellationToken);
        using var document = JsonDocument.Parse(await ReadBoundedAsync(
            response.Content, checked(expected.ContentLength * 2 + 1024 * 1024), cancellationToken));
        if (!document.RootElement.TryGetProperty("contentBytes", out var encoded)
            || encoded.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException(
                "An attachment with matching metadata cannot be verified without its content.");
        }
        return Convert.FromBase64String(encoded.GetString()!);
    }

    public async Task<StaffMailSubmitResult> SendDraftAsync(
        ApprovedStaffSendMailbox mailbox, string immutableDraftId, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSend = null)
    {
        using var response = await client.SendStaffAsync(
            new(HttpMethod.Post, BuildMailboxUri(mailbox, $"messages/{Escape(immutableDraftId)}/send")),
            cancellationToken, beforeSend);
        if (response.StatusCode != HttpStatusCode.Accepted)
        {
            throw new HttpRequestException("Microsoft Graph did not accept the draft send.");
        }
        return new(DateTimeOffset.UtcNow);
    }

    private System.Uri BuildMailboxUri(ApprovedStaffSendMailbox mailbox, string path) =>
        client.CreateStaffUri(mailbox.GraphMailboxId, path);

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static async Task RequireSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        if ((int)response.StatusCode is >= 400 and < 500
            && response.StatusCode is not HttpStatusCode.RequestTimeout
            and not HttpStatusCode.TooManyRequests)
        {
            throw new StaffMailTransportRejectedException(
                $"graph_rejected_{(int)response.StatusCode}");
        }
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new StaffMailThrottledException(GraphMailClient.RetryAfterOf(response));
        }
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new GraphServiceFaultException(
            $"Microsoft Graph staff-mail request failed with status {(int)response.StatusCode}{GraphFailureDetail.Describe(response, body)}.",
            response.StatusCode,
            GraphMailClient.RetryAfterOf(response));
    }

    private static async Task<byte[]> ReadBoundedAsync(
        HttpContent content, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            total = checked(total + read);
            if (total > maximumBytes)
                throw new InvalidDataException("Microsoft Graph returned an oversized staff-mail response.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return destination.ToArray();
    }
}

internal sealed class CountingWriteStream(long limit) : Stream
{
    private long count;
    public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
    public override long Length => count; public override long Position { get => count; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Write(byte[] buffer, int offset, int count) => Add(count);
    public override void Write(ReadOnlySpan<byte> buffer) => Add(buffer.Length);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Add(buffer.Length); return ValueTask.CompletedTask; }
    private void Add(int value)
    {
        count = checked(count + value);
        if (count > limit) throw new InvalidDataException("The encoded message exceeds the approved mailbox message-size limit.");
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed record StaffMailUploadSession(
    Uri? UploadUrl, DateTimeOffset ExpiresAtUtc, long NextOffset, bool Completed = false);

internal interface IStaffMailUploadProgress
{
    Task<StaffMailUploadSession?> GetAsync(Guid operationId, Guid attachmentVersionId,
        CancellationToken cancellationToken);
    Task SaveAsync(Guid operationId, Guid attachmentVersionId, StaffMailUploadSession session,
        CancellationToken cancellationToken);
    Task CompleteAsync(Guid operationId, Guid attachmentVersionId, CancellationToken cancellationToken);
}
