using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Pegasus.Infrastructure.Email;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfStaffMailUploadProgress(
    IDbContextFactory<PegasusDbContext> contextFactory,
    IDataProtectionProvider dataProtection) : IStaffMailUploadProgress
{
    private const string Purpose = "Pegasus.StaffMail.UploadProgress.v1";

    /// <summary>
    /// The progress as this send last read or saved it. A save goes on from it
    /// without reading the row again, and only while the row is unchanged.
    /// </summary>
    private Held? held;

    public async Task<StaffMailUploadSession?> GetAsync(
        Guid operationId, Guid attachmentVersionId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        held = await ReadHeldAsync(db, operationId, cancellationToken);
        var payload = Read(held?.ProtectedValue);
        var item = payload.Items.SingleOrDefault(value => value.AttachmentVersionId == attachmentVersionId);
        return item is null ? null : new(
            item.UploadUrl is null ? null : new Uri(item.UploadUrl),
            item.ExpiresAtUtc,
            item.NextOffset,
            item.Completed);
    }

    public Task SaveAsync(
        Guid operationId, Guid attachmentVersionId, StaffMailUploadSession session,
        CancellationToken cancellationToken) =>
        MutateAsync(operationId, payload =>
        {
            payload.Items.RemoveAll(value => value.AttachmentVersionId == attachmentVersionId);
            payload.Items.Add(new(
                attachmentVersionId, session.UploadUrl?.AbsoluteUri,
                session.ExpiresAtUtc, session.NextOffset, session.Completed));
        }, session.ExpiresAtUtc, cancellationToken);

    public Task CompleteAsync(
        Guid operationId, Guid attachmentVersionId, CancellationToken cancellationToken) =>
        MutateAsync(operationId, payload =>
        {
            payload.Items.RemoveAll(value => value.AttachmentVersionId == attachmentVersionId);
            payload.Items.Add(new(attachmentVersionId, null, DateTimeOffset.UnixEpoch, 0, true));
        },
            null,
            cancellationToken);

    private async Task MutateAsync(
        Guid operationId, Action<Payload> mutate, DateTimeOffset? expiry,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var current = held is { } known && known.OperationId == operationId
            ? known
            : await ReadHeldAsync(db, operationId, cancellationToken)
                ?? throw new InvalidOperationException("The staff mail operation was not found.");
        var payload = Read(current.ProtectedValue);
        mutate(payload);
        var protectedValue = dataProtection.CreateProtector(Purpose)
            .Protect(JsonSerializer.Serialize(payload));
        var expiresAtUtc = payload.Items
            .Where(value => !value.Completed)
            .Select(value => (DateTimeOffset?)value.ExpiresAtUtc)
            .Max();
        if (expiry is not null && expiresAtUtc < expiry)
        {
            expiresAtUtc = expiry;
        }
        var concurrencyToken = Guid.NewGuid();
        held = null;
        var saved = await db.Set<StaffMailSendOperationEntity>()
            .Where(value => value.Id == operationId && value.ConcurrencyToken == current.ConcurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(value => value.ProtectedUploadSession, protectedValue)
                .SetProperty(value => value.UploadSessionExpiresAtUtc, expiresAtUtc)
                .SetProperty(value => value.ConcurrencyToken, concurrencyToken), cancellationToken);
        if (saved == 0)
        {
            throw new InvalidOperationException("Staff mail upload progress changed concurrently.");
        }
        held = new(operationId, protectedValue, concurrencyToken);
    }

    private static Task<Held?> ReadHeldAsync(
        PegasusDbContext db, Guid operationId, CancellationToken cancellationToken) =>
        db.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .Where(value => value.Id == operationId)
            .Select(value => new Held(value.Id, value.ProtectedUploadSession, value.ConcurrencyToken))
            .SingleOrDefaultAsync(cancellationToken);

    private Payload Read(string? protectedValue)
    {
        if (protectedValue is null)
        {
            return new([]);
        }
        var json = dataProtection.CreateProtector(Purpose).Unprotect(protectedValue);
        return JsonSerializer.Deserialize<Payload>(json)
            ?? throw new InvalidDataException("The protected staff mail upload progress is invalid.");
    }

    private sealed record Held(Guid OperationId, string? ProtectedValue, Guid ConcurrencyToken);
    private sealed record Payload(List<Item> Items);
    private sealed record Item(
        Guid AttachmentVersionId, string? UploadUrl,
        DateTimeOffset ExpiresAtUtc, long NextOffset, bool Completed);
}
