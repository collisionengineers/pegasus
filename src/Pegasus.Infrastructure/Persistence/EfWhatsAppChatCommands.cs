using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What staff change on the WhatsApp directory: whether one chat's files are
/// received, and the chat's category. Each leaves its history entry in the
/// same transaction.
/// </summary>
internal sealed class EfWhatsAppChatCommands(IDbContextFactory<PegasusDbContext> contextFactory)
    : IWhatsAppChatFileIntake, IWhatsAppChatCategory
{
    private const string ChatAggregate = "whatsapp_chat";
    private const string CollectionEvent = "whatsapp_chat_file_collection_set";
    private const string CategoryEvent = "whatsapp_chat_category_set";
    private const string PolicyVersion = "whatsapp-chat-commands/v1";

    public Task<WhatsAppChatFileIntakeResult> SetAsync(
        WhatsAppChatFileIntakeChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => SetOnceAsync(change, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppChatFileIntakeResult> SetOnceAsync(
        WhatsAppChatFileIntakeChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [WhatsAppChats] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {change.ChatId}",
            cancellationToken);
        var chat = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(item => item.Id == change.ChatId)
            .Select(item => new { item.Version, item.AutoIngestImagesOverride })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppLinkException(WhatsAppLinkError.ChatNotFound);

        // The same change sent again settles to the same answer; the same key
        // for a different one is a mistake.
        var replay = await FindReplayAsync(context, change.OperationKey, cancellationToken);
        if (replay is not null)
        {
            var settled = replay.AggregateId == change.ChatId.ToString("D")
                && replay.EventKind == CollectionEvent
                && TryReadCollect(replay.AfterJson, out var recorded)
                && recorded == change.Collect;
            return settled
                ? new(chat.AutoIngestImagesOverride, chat.Version, true)
                : throw new WhatsAppLinkException(WhatsAppLinkError.OperationConflict);
        }

        if (chat.Version != change.ExpectedVersion)
        {
            throw new WhatsAppLinkException(WhatsAppLinkError.StaleVersion);
        }

        var version = chat.Version + 1;
        var changed = await context.Set<WhatsAppChatEntity>()
            .Where(item => item.Id == change.ChatId && item.Version == chat.Version)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.AutoIngestImagesOverride, change.Collect)
                    .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                    .SetProperty(item => item.Version, version),
                cancellationToken);
        if (changed == 0)
        {
            throw new DbUpdateConcurrencyException("The chat changed.");
        }

        EfOrganizationAdministration.AddHistory(
            context,
            ChatAggregate,
            change.ChatId,
            CollectionEvent,
            change.Actor,
            change.OperationKey,
            nowUtc,
            null,
            new CollectionHistory(chat.AutoIngestImagesOverride),
            new CollectionHistory(change.Collect),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(change.Collect, version, false);
    }

    // Explicit, so a call on the class itself keeps naming the one file-collection write.
    Task<WhatsAppChatCategoryResult> IWhatsAppChatCategory.SetAsync(
        WhatsAppChatCategoryChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => SetCategoryOnceAsync(change, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppChatCategoryResult> SetCategoryOnceAsync(
        WhatsAppChatCategoryChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [WhatsAppChats] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {change.ChatId}",
            cancellationToken);
        var chat = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(item => item.Id == change.ChatId)
            .Select(item => new { item.Version, item.AuditSeedCategory })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppLinkException(WhatsAppLinkError.ChatNotFound);

        // The same change sent again settles to the same answer; the same key
        // for a different one is a mistake.
        var replay = await FindReplayAsync(context, change.OperationKey, cancellationToken);
        if (replay is not null)
        {
            var settled = replay.AggregateId == change.ChatId.ToString("D")
                && replay.EventKind == CategoryEvent
                && string.Equals(ReadCategory(replay.AfterJson), change.Category, StringComparison.Ordinal);
            return settled
                ? new(chat.AuditSeedCategory, chat.Version, true)
                : throw new WhatsAppLinkException(WhatsAppLinkError.OperationConflict);
        }

        if (chat.Version != change.ExpectedVersion)
        {
            throw new WhatsAppLinkException(WhatsAppLinkError.StaleVersion);
        }

        // A chat that already has the category is left as it is: no version
        // and no history line for a change that changed nothing.
        if (string.Equals(chat.AuditSeedCategory, change.Category, StringComparison.Ordinal))
        {
            return new(chat.AuditSeedCategory, chat.Version, false);
        }

        var version = chat.Version + 1;
        var changed = await context.Set<WhatsAppChatEntity>()
            .Where(item => item.Id == change.ChatId && item.Version == chat.Version)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.AuditSeedCategory, change.Category)
                    .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                    .SetProperty(item => item.Version, version),
                cancellationToken);
        if (changed == 0)
        {
            throw new DbUpdateConcurrencyException("The chat changed.");
        }

        EfOrganizationAdministration.AddHistory(
            context,
            ChatAggregate,
            change.ChatId,
            CategoryEvent,
            change.Actor,
            change.OperationKey,
            nowUtc,
            null,
            new CategoryHistory(chat.AuditSeedCategory),
            new CategoryHistory(change.Category),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(change.Category, version, false);
    }

    private static string? ReadCategory(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, nameof(CategoryHistory.Category), StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryReadCollect(string? json, out bool? collect)
    {
        collect = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // A cleared setting may be written as null or left out.
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, nameof(CollectionHistory.Collect), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                collect = property.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
                return true;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<ReplayRow?> FindReplayAsync(
        PegasusDbContext context,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var rows = await context.ActionHistory
            .AsNoTracking()
            .Where(item => item.AggregateType == ChatAggregate && item.CorrelationId == operationKey)
            .Select(item => new ReplayRow(item.AggregateId, item.EventKind, item.AfterJson))
            .Take(2)
            .ToListAsync(cancellationToken);
        return rows.Count switch
        {
            0 => null,
            1 => rows[0],
            _ => throw new WhatsAppLinkException(WhatsAppLinkError.OperationConflict)
        };
    }

    private sealed record ReplayRow(string AggregateId, string EventKind, string? AfterJson);

    private sealed record CollectionHistory(bool? Collect);

    private sealed record CategoryHistory(string? Category);
}
