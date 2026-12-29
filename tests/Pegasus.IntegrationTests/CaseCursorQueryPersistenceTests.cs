using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Core.Tasks;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The four B-owned cursor queries against a real SQL Server
/// engine and A's real <see cref="DataProtectionCursorProtector"/> (G9) —
/// keyset pagination that stays disjoint and complete across a page
/// boundary (including when several rows tie on the sort column),
/// terminates with a null <c>NextCursor</c>, enforces the limit bound, and
/// refuses a cursor minted for a different actor, filter set, order, or
/// case, or tampered with in transit. <see cref="SearchCasesByCursor"/>'s
/// own ordering is also proved identical to the numbered
/// <see cref="SearchCases"/> for the same filters.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseCursorQueryPersistenceTests
{
    private static readonly DateTimeOffset BaseUtcNow = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// Composes A's real protector the way <c>DataProtectionCursorTests</c>
    /// does — an ephemeral Data Protection provider, not a codec these tests
    /// own — so a store test proves the same cryptographic scope binding
    /// production wiring gets from <c>Program.cs</c>'s singleton
    /// registration.
    /// </summary>
    private static DataProtectionCursorProtector CreateProtector()
    {
        var services = new ServiceCollection();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        return new DataProtectionCursorProtector(services.BuildServiceProvider()
            .GetRequiredService<IDataProtectionProvider>());
    }

    [Fact]
    public async Task SearchPagesAreDisjointAndCompleteAcrossABoundaryWithEqualSortValuesTiesBrokenById()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "CURS");
        var caseIds = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            caseIds.Add(await SeedCaseAsync(database, principalId, lineageId, $"CURS3100{i}", i + 1, BaseUtcNow));
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var search = new SearchCasesByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());
        var filters = new CaseSearchFilters(Principal: "CURS");

        var (seen, pages) = await DrainAsync(
            cursor => search.ExecuteAsync(new(actor, filters, Limit: 2, Cursor: cursor), CancellationToken.None),
            item => item.CaseId);

        // 5 rows tied on ReceivedAtUtc, limit 2: three pages (2, 2, 1), every
        // case seen exactly once — disjoint and complete, which is the
        // property the tie-break by id exists to guarantee. (SQL Server's
        // own uniqueidentifier ordering does not match .NET's Guid.CompareTo,
        // so the assertion is set equality, not a predicted byte order.)
        Assert.Equal(3, pages);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(caseIds.ToHashSet(), seen.ToHashSet());
    }

    [Fact]
    public async Task LimitOneHundredIsAcceptedAndOneHundredOneIsRefused()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "LIMT");
        await SeedCaseAsync(database, principalId, lineageId, "LIMT31001", 1, BaseUtcNow);

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var search = new SearchCasesByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());
        var filters = new CaseSearchFilters(Principal: "LIMT");

        var accepted = await search.ExecuteAsync(new(actor, filters, Limit: 100), CancellationToken.None);
        Assert.Single(accepted.Items);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => search.ExecuteAsync(
            new(actor, filters, Limit: 101), CancellationToken.None));
    }

    [Fact]
    public async Task ACursorIsRefusedForADifferentActorOrFilterSet()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "FRGN");
        for (var i = 0; i < 3; i++)
        {
            await SeedCaseAsync(database, principalId, lineageId, $"FRGN3100{i}", i + 1, BaseUtcNow);
        }

        var actorA = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var actorB = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var search = new SearchCasesByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());
        var filters = new CaseSearchFilters(Principal: "FRGN");

        var firstPage = await search.ExecuteAsync(new(actorA, filters, Limit: 1), CancellationToken.None);
        Assert.NotNull(firstPage.NextCursor);

        await Assert.ThrowsAsync<CursorRejectedException>(() => search.ExecuteAsync(
            new(actorB, filters, Cursor: firstPage.NextCursor, Limit: 1), CancellationToken.None));

        await Assert.ThrowsAsync<CursorRejectedException>(() => search.ExecuteAsync(
            new(actorA, filters with { Origin = "Email" }, Cursor: firstPage.NextCursor, Limit: 1),
            CancellationToken.None));

        await Assert.ThrowsAsync<CursorRejectedException>(() => search.ExecuteAsync(
            new(actorA, filters, CaseSearchOrder.ReferenceAsc, firstPage.NextCursor, 1), CancellationToken.None));
    }

    [Fact]
    public async Task ATamperedRealTokenIsRefused()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "TMPR");
        await SeedCaseAsync(database, principalId, lineageId, "TMPR31001", 1, BaseUtcNow);
        await SeedCaseAsync(database, principalId, lineageId, "TMPR31002", 2, BaseUtcNow);

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var search = new SearchCasesByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());
        var filters = new CaseSearchFilters(Principal: "TMPR");

        var firstPage = await search.ExecuteAsync(new(actor, filters, Limit: 1), CancellationToken.None);
        var cursor = firstPage.NextCursor;
        Assert.NotNull(cursor);
        var tampered = cursor[..^1] + (cursor[^1] == 'A' ? 'B' : 'A');

        await Assert.ThrowsAsync<CursorRejectedException>(() => search.ExecuteAsync(
            new(actor, filters, Cursor: tampered, Limit: 1), CancellationToken.None));
    }

    [Fact]
    public async Task CursorResultsMatchTheNumberedSearchOrderingForTheSameFilters()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "MTCH");
        var expectedOrder = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            // Distinct ReceivedAtUtc per row, so neither endpoint's tie-break
            // choice can matter — this proves ordering parity, not tie
            // handling (that is the disjoint/complete test above).
            expectedOrder.Add(await SeedCaseAsync(
                database, principalId, lineageId, $"MTCH3100{i}", i + 1, BaseUtcNow.AddMinutes(-i)));
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();
        var numbered = new SearchCases(store);
        var cursorSearch = new SearchCasesByCursor(store, CreateProtector());
        var filters = new CaseSearchFilters(Principal: "MTCH");

        var numberedResult = await numbered.ExecuteAsync(new(actor, filters, 1, 50), CancellationToken.None);

        var (cursorItems, _) = await DrainAsync(
            cursor => cursorSearch.ExecuteAsync(
                new(actor, filters, Limit: 2, Cursor: cursor), CancellationToken.None),
            item => item.CaseId);

        Assert.Equal(expectedOrder, numberedResult.Items.Select(item => item.CaseId).ToList());
        Assert.Equal(numberedResult.Items.Select(item => item.CaseId).ToList(), cursorItems);
    }

    [Fact]
    public async Task DocumentPagesAreDisjointAndCompleteAcrossABoundaryWithEqualSortValuesTiesBrokenById()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "DOCS");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "DOCS31001", 1, BaseUtcNow);
        var occurrenceIds = new List<Guid>();
        await using (var context = await database.CreateContextAsync())
        {
            for (var i = 0; i < 5; i++)
            {
                var documentId = Guid.NewGuid();
                var versionId = Guid.NewGuid();
                var occurrenceId = Guid.NewGuid();
                occurrenceIds.Add(occurrenceId);
                context.AddRange(
                    new CaseDocumentEntity
                    {
                        Id = documentId,
                        CaseId = caseId,
                        Ordinal = i,
                        SourceOccurrenceIdentity = $"cursor-doc:{documentId:N}"
                    },
                    new DocumentVersionEntity
                    {
                        Id = versionId,
                        DocumentId = documentId,
                        Version = 1,
                        FileName = $"doc-{i}.pdf",
                        MediaType = "application/pdf",
                        ContentLength = 1,
                        Sha256 = new string('a', 64),
                        CustodyStatus = DocumentCustodyStatus.Confirmed,
                        CreatedAtUtc = BaseUtcNow,
                        CreatedBy = "Staff:test",
                        IsCurrent = true
                    },
                    new DocumentOccurrenceEntity
                    {
                        Id = occurrenceId,
                        CaseId = caseId,
                        DocumentId = documentId,
                        VersionId = versionId,
                        SemanticRole = DocumentSemanticRole.Image,
                        Source = DocumentSource.StaffUpload,
                        SourceOccurrenceIdentity = $"cursor-doc:{documentId:N}",
                        RecordedAtUtc = BaseUtcNow,
                        OperationKey = $"seed-doc:{documentId:N}"
                    });
            }
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var list = new ListCaseDocumentsByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());

        var (seen, pages) = await DrainAsync(
            cursor => list.ExecuteAsync(new(actor, caseId, cursor, 2), CancellationToken.None),
            item => item.Occurrence.Id);

        // The page unit is the occurrence: one row per occurrence, newest
        // first, id tie-break — 5 occurrences at limit 2 is three pages with
        // every occurrence seen exactly once.
        Assert.Equal(3, pages);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(occurrenceIds.ToHashSet(), seen.ToHashSet());
    }

    /// <summary>
    /// Stream A MCP review: the regression behind the occurrence
    /// page unit — one document carrying more occurrences than the caller's
    /// limit. A document-unit page would return that document once with a
    /// single occurrence and lose the rest; the occurrence-unit page
    /// enumerates every occurrence exactly once, each paired with the exact
    /// version it names, newest first, and terminates.
    /// </summary>
    [Fact]
    public async Task ADocumentWithMoreOccurrencesThanTheLimitEnumeratesEveryOccurrence()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "OCCR");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "OCCR31001", 1, BaseUtcNow);
        var documentId = Guid.NewGuid();
        var expected = new List<(Guid OccurrenceId, Guid VersionId, DateTimeOffset RecordedAtUtc)>();
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = 0,
                SourceOccurrenceIdentity = $"cursor-occ:{documentId:N}"
            });
            for (var i = 0; i < 5; i++)
            {
                var versionId = Guid.NewGuid();
                var occurrenceId = Guid.NewGuid();
                var recordedAtUtc = BaseUtcNow.AddMinutes(-i);
                expected.Add((occurrenceId, versionId, recordedAtUtc));
                context.AddRange(
                    new DocumentVersionEntity
                    {
                        Id = versionId,
                        DocumentId = documentId,
                        Version = i + 1,
                        FileName = $"doc-v{i + 1}.pdf",
                        MediaType = "application/pdf",
                        ContentLength = 1 + i,
                        Sha256 = new string((char)('a' + i), 64),
                        CustodyStatus = DocumentCustodyStatus.Confirmed,
                        CreatedAtUtc = recordedAtUtc,
                        CreatedBy = "Staff:test",
                        IsCurrent = i == 4
                    },
                    new DocumentOccurrenceEntity
                    {
                        Id = occurrenceId,
                        CaseId = caseId,
                        DocumentId = documentId,
                        VersionId = versionId,
                        SemanticRole = DocumentSemanticRole.Image,
                        Source = DocumentSource.StaffUpload,
                        SourceOccurrenceIdentity = $"cursor-occ:{documentId:N}:{i}",
                        RecordedAtUtc = recordedAtUtc,
                        OperationKey = $"seed-occ:{occurrenceId:N}"
                    });
            }
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var list = new ListCaseDocumentsByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());

        // Limit 1 — the exact shape of the reported loss: one document,
        // many occurrences, a page that cannot hold them.
        var (seen, pages) = await DrainAsync(
            cursor => list.ExecuteAsync(new(actor, caseId, cursor, 1), CancellationToken.None),
            item => item.Occurrence.Id);

        Assert.Equal(5, pages);
        Assert.Equal(5, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(expected.Select(row => row.OccurrenceId).ToHashSet(), seen.ToHashSet());

        var items = new List<CaseDocumentPageItem>();
        string? cursor = null;
        do
        {
            var page = await list.ExecuteAsync(new(actor, caseId, cursor, 1), CancellationToken.None);
            items.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        // Newest first, every item is one occurrence of the same document
        // paired with the exact version that occurrence names — a
        // flatten-and-take-first consumer loses nothing.
        Assert.Equal(
            expected.OrderByDescending(row => row.RecordedAtUtc).Select(row => row.OccurrenceId).ToArray(),
            items.Select(item => item.Occurrence.Id).ToArray());
        Assert.All(items, item => Assert.Equal(documentId, item.Occurrence.DocumentId));
        Assert.All(items, item => Assert.Equal(item.Occurrence.VersionId, item.Version.Id));
    }

    /// <summary>
    /// The type-ahead suggestions are a narrow read of their own: for every
    /// term they are the Cases the search finds with Triage Cases, in its
    /// newest-received order, with the same words, in one statement.
    /// </summary>
    [Fact]
    public async Task SuggestionsFindTheSameCasesAsTheSearchInTheSameOrder()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "SUGG");
        var fields = await SeedCaseAsync(database, principalId, lineageId, "SUGG31001", 1, BaseUtcNow.AddDays(1));
        var draftOnly = await SeedCaseAsync(database, principalId, lineageId, "SUGG31002", 2, BaseUtcNow.AddDays(3));
        var emptied = await SeedCaseAsync(database, principalId, lineageId, "SUGG31003", 3, BaseUtcNow.AddDays(2));
        // Two received at one moment: Case/PO decides between them.
        var tied = await SeedCaseAsync(database, principalId, lineageId, "SUGG31004", 4, BaseUtcNow.AddDays(3));
        var triageId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            await CaseWorkFixture.InsertPrimaryWorksAsync(context);
            context.Cases.Add(new CaseEntity
            {
                Id = triageId, PrincipalId = principalId, SequenceLineageId = lineageId,
                Year = 2031, Sequence = 5, Reference = "SUGG31005", Type = CaseTypeCodes.Triage,
                InitialState = null, CustodyState = "pending", CreatedAtUtc = BaseUtcNow.AddDays(4),
                Version = 0, ConcurrencyToken = Guid.NewGuid()
            });
            context.Triage.Add(new TriageEntity
            {
                CaseId = triageId, NormalizedVehicleRegistration = "SG12ABC", State = "open",
                CreatedAtUtc = BaseUtcNow.AddDays(4), CreationOperationKey = "suggestions-triage",
                Version = 0, ConcurrencyToken = Guid.NewGuid()
            });
            var receipts = await context.Cases.AsNoTracking()
                .Where(item => item.OriginIntakeReceiptId != null && item.PrincipalId == principalId)
                .ToDictionaryAsync(item => item.Id, item => item.OriginIntakeReceiptId!.Value);

            var audit = await context.Cases.SingleAsync(item => item.Id == fields);
            audit.Type = "inspection_and_audit";
            audit.AuditReference = "a.SUGG31001";
            (await context.CaseWorkflows.SingleAsync(item => item.CaseId == fields)).HasOpenQuery = true;

            context.Add(new InstructionDraftEntity
            {
                IntakeReceiptId = receipts[draftOnly],
                VehicleRegistration = "SG12ABD",
                ClaimantName = "Jane Draft",
                ClaimNumber = "CLM-DRAFT"
            });
            context.Add(new InstructionDraftEntity
            {
                IntakeReceiptId = receipts[emptied],
                VehicleRegistration = "SG12ABE",
                ClaimantName = "Jane Emptied"
            });
            CaseDataFieldEntity Field(Guid workId, string name, string value, bool confirmed) => new()
            {
                WorkId = workId,
                FieldName = name,
                ValueKind = confirmed ? CaseDataCodes.Confirmed : CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = value,
                SourceKind = confirmed ? CaseDataCodes.StaffCorrection : CaseDataCodes.IntakeEvidence,
                SourceIdentity = $"suggestions-{name}",
                SourceLabel = "suggestions fixture",
                PolicyKey = CaseDataPolicy.EditPolicyKey,
                PolicyVersion = CaseDataPolicy.EditPolicyVersion,
                ConfirmedByActor = confirmed ? "suggestions-staff" : null,
                ConfirmedAtUtc = confirmed ? BaseUtcNow : null
            };
            CaseDataSnapshotEntity Snapshot(Guid workId, params CaseDataFieldEntity[] values) => new()
            {
                WorkId = workId,
                OriginIntakeReceiptId = receipts[workId],
                CompletenessPolicyKey = "suggestions-test",
                CompletenessPolicyVersion = 1,
                AcceptedAtUtc = BaseUtcNow,
                Fields = [.. values]
            };
            context.Add(Snapshot(
                fields,
                Field(fields, CaseDataFieldNames.VehicleRegistration, "SG12 ABF", confirmed: true),
                Field(fields, CaseDataFieldNames.ClaimantName, "Jane Fact", confirmed: false),
                Field(fields, CaseDataFieldNames.ClaimNumber, "CLM-FACT", confirmed: false)));
            context.Add(Snapshot(
                emptied,
                Field(emptied, CaseDataFieldNames.VehicleRegistration, CaseDataFieldValues.ClearedValue, confirmed: true)));
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();
        async Task<IReadOnlyList<CaseSuggestion>> SuggestAsync(string term, int limit)
        {
            var search = await store.SearchAsync(
                new(actor, new CaseSearchFilters(Query: term, IncludeTriage: true), PageSize: limit),
                CancellationToken.None);
            counter.Reset();
            var suggested = await store.SuggestAsync(term, limit, CancellationToken.None);
            Assert.True(counter.Count <= 1, $"The suggestions sent {counter.Count} statements; at most one is allowed.");
            Assert.Equal(
                search.Items.Select(item => new CaseSuggestion(
                    item.CaseId, item.Reference, item.AuditReference, item.CaseType, item.State,
                    item.TriageState, item.HasOpenQuery, item.Registration, item.Claimant)),
                suggested);
            return suggested;
        }

        // Every Case, the Triage Case among them, newest received first.
        var all = await SuggestAsync("SUGG", 8);
        Assert.Equal(
            [triageId, draftOnly, tied, emptied, fields],
            all.Select(item => item.CaseId));
        Assert.Equal(all.Take(2), await SuggestAsync("SUGG", 2));
        Assert.Equal(
            [triageId, draftOnly, fields],
            (await SuggestAsync("sg12", 8)).Select(item => item.CaseId));
        Assert.Equal([fields], (await SuggestAsync("sg12abf", 8)).Select(item => item.CaseId));
        Assert.Equal(
            [draftOnly, emptied, fields],
            (await SuggestAsync("Jane", 8)).Select(item => item.CaseId));
        Assert.Equal([draftOnly], (await SuggestAsync("CLM-DRAFT", 8)).Select(item => item.CaseId));
        Assert.Equal([fields], (await SuggestAsync("CLM-FACT", 8)).Select(item => item.CaseId));
        Assert.Equal([fields], (await SuggestAsync("a.SUGG31001", 8)).Select(item => item.CaseId));
        // Staff emptied the registration, so the instruction's no longer finds it.
        Assert.Empty(await SuggestAsync("SG12ABE", 8));
        Assert.Empty(await SuggestAsync("NOMATCH", 8));
    }

    [Fact]
    public async Task LastUpdateSortMatchesDisplayedDatesAcrossPagesAndDateBranches()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "LUDT");
        var ids = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            ids.Add(await SeedCaseAsync(database, principalId, lineageId, $"LUDT3100{i}", i + 1,
                BaseUtcNow.AddDays(i)));
        }

        var triageId = Guid.NewGuid();
        var triageCreated = BaseUtcNow.AddDays(9);
        await using (var db = await database.CreateContextAsync())
        {
            db.Cases.Add(new CaseEntity
            {
                Id = triageId, PrincipalId = principalId, SequenceLineageId = lineageId,
                Year = 2031, Sequence = 8, Reference = "LUDT31007", Type = CaseTypeCodes.Triage,
                InitialState = null, CustodyState = "pending", CreatedAtUtc = triageCreated,
                Version = 0, ConcurrencyToken = Guid.NewGuid()
            });
            db.Triage.Add(new TriageEntity
            {
                CaseId = triageId, NormalizedVehicleRegistration = "AB12CDE", State = "open",
                CreatedAtUtc = triageCreated, CreationOperationKey = "last-update-triage",
                Version = 0, ConcurrencyToken = Guid.NewGuid()
            });
            var workflows = await db.CaseWorkflows.Where(w => ids.Contains(w.CaseId)).ToArrayAsync();
            for (var i = 0; i < ids.Count; i++)
            {
                var workflow = workflows.Single(w => w.CaseId == ids[i]);
                workflow.StateEnteredAtUtc = i is 0 or 1 ? null : BaseUtcNow.AddDays(i + 10);
            }
            void Add(int index, int day, string? reason, string type = "operator_note") =>
                db.CaseWorkflowEvents.Add(new CaseWorkflowEventEntity
                {
                    Id = Guid.NewGuid(), CaseId = ids[index], EventType = type,
                    OperationKey = $"sort-{index}", RequestHash = new string('0', 64),
                    ActorKind = nameof(ActorKind.Staff), ActorSubjectId = "fixture", ActorRolesJson = "[]",
                    Reason = reason, OccurredAtUtc = BaseUtcNow.AddDays(day),
                    BeforeVersion = 0, AfterVersion = 1
                });
            Add(1, 21, "note without stage");
            Add(2, 22, "new note");
            Add(3, 3, "old note");
            Add(4, 14, "same instant");
            Add(5, 25, null);
            Add(6, 26, null, "case_held");
            await db.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();
        var filters = new CaseSearchFilters(Principal: "LUDT");
        async Task<List<CaseSearchItem>> Read(CaseSearchOrder order, bool includeTriage = false)
        {
            var result = new List<CaseSearchItem>();
            for (var page = 1; page <= 4; page++)
            {
                counter.Reset();
                var part = await store.SearchAsync(new(actor, filters with { IncludeTriage = includeTriage }, page, 2, order), CancellationToken.None);
                Assert.True(counter.Count <= 1, $"The page sent {counter.Count} statements; at most one is allowed.");
                result.AddRange(part.Items);
            }
            return result;
        }
        var asc = await Read(CaseSearchOrder.LastUpdateAsc);
        var desc = await Read(CaseSearchOrder.LastUpdateDesc);
        Assert.Equal(ids.Count, asc.Count);
        Assert.Equal(asc.Select(item => item.CaseId).Reverse(), desc.Select(item => item.CaseId));
        Assert.Equal(asc.Select(item => item.LastUpdateAtUtc).Order(), asc.Select(item => item.LastUpdateAtUtc));
        Assert.Equal(ids.ToHashSet(), asc.Select(item => item.CaseId).ToHashSet());
        var expectedDays = new[] { 0, 21, 22, 13, 14, 15, 26 };
        var withTriage = await Read(CaseSearchOrder.LastUpdateAsc, includeTriage: true);
        var withTriageDesc = await Read(CaseSearchOrder.LastUpdateDesc, includeTriage: true);
        Assert.Equal(ids.Count + 1, withTriage.Count);
        Assert.Equal(withTriage.Select(item => item.CaseId).Reverse(), withTriageDesc.Select(item => item.CaseId));
        var triage = Assert.Single(withTriage, item => item.CaseId == triageId);
        Assert.Equal(triageCreated, triage.LastUpdateAtUtc);
        Assert.Null(triage.LastUpdateEvent);
        Assert.Equal(withTriage.Select(item => item.LastUpdateAtUtc).Order(),
            withTriage.Select(item => item.LastUpdateAtUtc));
        foreach (var item in asc)
        {
            Assert.Equal(BaseUtcNow.AddDays(expectedDays[ids.IndexOf(item.CaseId)]), item.LastUpdateAtUtc);
            var expected = CaseLastUpdateDate.Select(item.LastUpdateEvent?.OccurredAtUtc,
                item.LastUpdateEvent?.EventType, item.LastUpdateEvent?.Reason is not null,
                item.StateEnteredAtUtc, item.CreatedAtUtc);
            Assert.Equal(expected, item.LastUpdateAtUtc);
            var displayed = Pegasus.Web.Presentation.CaseLastUpdateLabels.Select(item.State,
                item.CreatedAtUtc, item.StateEnteredAtUtc, item.LastUpdateEvent);
            Assert.Equal(expected, displayed?.AtUtc);
        }
    }

    [Fact]
    public async Task LastUpdateUsesOneBoundedReadForStageActsAndStaffNotes()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "LAST");
        var first = await SeedCaseAsync(database, principalId, lineageId, "LAST31001", 1, BaseUtcNow);
        var second = await SeedCaseAsync(database, principalId, lineageId, "LAST31002", 2, BaseUtcNow);
        var empty = await SeedCaseAsync(database, principalId, lineageId, "LAST31003", 3, BaseUtcNow);
        var outside = await SeedCaseAsync(database, principalId, lineageId, "LAST31004", 4, BaseUtcNow);
        var reopened = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            reopened.Add(await SeedCaseAsync(database, principalId, lineageId, $"LAST3100{i + 5}", i + 5, BaseUtcNow));
        }
        string[] reopenTypes = ["case_reopened_NotReady", "case_reopened_Review",
            "case_reopened_ReportPreparation", "case_reopened_ReportSent"];
        var repeatedEngineer = await SeedCaseAsync(database, principalId, lineageId, "LAST31009", 9, BaseUtcNow);
        var repeatedUnassigned = await SeedCaseAsync(database, principalId, lineageId, "LAST31010", 10, BaseUtcNow);
        var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var high = Guid.Parse("00000000-0000-0000-0000-000000000002");
        await using (var context = await database.CreateContextAsync())
        {
            var version = 0;
            void Add(Guid id, Guid target, string kind, string type, int minutes, string reason, bool connector = false)
            {
                version++;
                context.CaseWorkflowEvents.Add(new CaseWorkflowEventEntity
                {
                    Id = id, CaseId = target, EventType = type, OperationKey = $"last:{id:N}",
                    RequestHash = new string('0', 64), ActorKind = kind, ActorSubjectId = "fixture",
                    ActorRolesJson = "[]", Reason = reason, OccurredAtUtc = BaseUtcNow.AddMinutes(minutes),
                    BeforeVersion = version - 1, AfterVersion = version, ViaConnector = connector
                });
            }
            Add(Guid.NewGuid(), first, nameof(ActorKind.Staff), "operator_note", 1, "Older action");
            Add(low, first, nameof(ActorKind.Staff), "operator_note", 2, "Earlier tie");
            Add(high, first, nameof(ActorKind.Staff), "operator_note", 2, "Connector note", connector: true);
            Add(Guid.NewGuid(), first, nameof(ActorKind.Staff), CaseReportPresentationEvents.ArtifactDownloaded, 3, "download");
            Add(Guid.NewGuid(), first, nameof(ActorKind.Staff), CaseReportPresentationEvents.DraftPreviewed, 4, "preview");
            Add(Guid.NewGuid(), first, nameof(ActorKind.Staff), CaseReportPresentationEvents.EstimateDocumentPreviewed, 5, "estimate preview");
            Add(Guid.NewGuid(), first, nameof(ActorKind.Staff), CaseEditAuthority.LeaseTakenOverEventType, 6, "take over");
            Add(Guid.NewGuid(), first, nameof(ActorKind.SystemWorker), "operator_note", 7, "system note");
            Add(Guid.NewGuid(), first, nameof(ActorKind.Automation), "operator_note", 8, "ai note");
            Add(Guid.NewGuid(), first, nameof(ActorKind.Principal), "operator_note", 9, "principal note");
            Add(Guid.NewGuid(), first, nameof(ActorKind.Staff), "case_query_logged", 10, "query opened");
            Add(Guid.NewGuid(), first, nameof(ActorKind.SystemWorker), "case_query_resolved", 11, "query resolved");
            // The later operation wins a same-time tie even when its GUID sorts first.
            Add(Guid.Parse("00000000-0000-0000-0000-000000000004"), second, nameof(ActorKind.Staff), "case_hold_released", 1, "released");
            Add(Guid.Parse("00000000-0000-0000-0000-000000000003"), second, nameof(ActorKind.SystemWorker), "garage_estimate_completed_requirements", 1, "Ignored reason");
            Add(Guid.NewGuid(), outside, nameof(ActorKind.Staff), "operator_note", 10, "outside");
            foreach (var (caseId, reason) in new[]
            {
                (repeatedEngineer, "Assigned to Pat"), (repeatedUnassigned, "Set to Unassigned")
            })
            {
                Add(Guid.NewGuid(), caseId, nameof(ActorKind.Staff), "state_ReportPreparation", 1, reason);
                Add(Guid.NewGuid(), caseId, nameof(ActorKind.Staff), "operator_note", 2, "intervening note");
                Add(Guid.NewGuid(), caseId, nameof(ActorKind.Staff), "state_ReportPreparation", 3, reason);
            }
            for (var i = 0; i < reopened.Count; i++)
            {
                Add(Guid.NewGuid(), reopened[i], nameof(ActorKind.Automation), reopenTypes[i], 2, "reopened");
                Add(Guid.NewGuid(), reopened[i], nameof(ActorKind.Staff), "case_workspace_saved", 3, "ignored save");
            }
            await context.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();

        counter.Reset();
        Assert.Empty(await store.GetLastStaffUpdatesAsync([], CancellationToken.None));
        Assert.Equal(0, counter.Count);
        counter.Reset();
        var found = await store.GetLastStaffUpdatesAsync([first, second, empty, first], CancellationToken.None);
        Assert.Equal(1, counter.Count);
        Assert.Equal(2, found.Count);
        Assert.Equal("operator_note", found[first].EventType);
        Assert.Equal("Connector note", found[first].Reason);
        Assert.Equal(BaseUtcNow.AddMinutes(2), found[first].OccurredAtUtc);
        Assert.Equal("garage_estimate_completed_requirements", found[second].EventType);
        Assert.Equal("Ignored reason", found[second].Reason);
        Assert.Equal(BaseUtcNow.AddMinutes(1), found[second].OccurredAtUtc);
        Assert.False(found.ContainsKey(empty));
        Assert.False(found.ContainsKey(outside));

        var fullWindow = Enumerable.Range(0, 97).Select(_ => Guid.NewGuid())
            .Concat([first, second, empty]).ToArray();
        counter.Reset();
        var full = await store.GetLastStaffUpdatesAsync(fullWindow, CancellationToken.None);
        Assert.Equal(1, counter.Count);
        Assert.Equal(2, full.Count);
        Assert.Equal(found[first], full[first]);
        Assert.Equal(found[second], full[second]);
        Assert.False(full.ContainsKey(empty));
        Assert.False(full.ContainsKey(outside));
        var repeats = await store.GetLastStaffUpdatesAsync([repeatedEngineer, repeatedUnassigned], CancellationToken.None);
        Assert.Equal("Assigned to Pat", repeats[repeatedEngineer].Reason);
        Assert.Equal("Set to Unassigned", repeats[repeatedUnassigned].Reason);
        Assert.Equal(BaseUtcNow.AddMinutes(3), repeats[repeatedEngineer].OccurredAtUtc);
        Assert.Equal(BaseUtcNow.AddMinutes(3), repeats[repeatedUnassigned].OccurredAtUtc);
        var reopenResults = await store.GetLastStaffUpdatesAsync(reopened, CancellationToken.None);
        for (var i = 0; i < reopened.Count; i++)
        {
            Assert.Equal(reopenTypes[i], reopenResults[reopened[i]].EventType);
        }
    }

    [Fact]
    public async Task HistoryPagesAreDisjointAndCompleteAcrossABoundaryWithEqualSortValuesTiesBrokenById()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "HIST");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "HIST31001", 1, BaseUtcNow);
        var entryIds = new List<Guid>();
        await using (var context = await database.CreateContextAsync())
        {
            for (var i = 0; i < 5; i++)
            {
                var entryId = Guid.NewGuid();
                entryIds.Add(entryId);
                context.Add(new CaseWorkflowEventEntity
                {
                    Id = entryId,
                    CaseId = caseId,
                    EventType = "cursor_test_event",
                    OperationKey = $"cursor-history:{entryId:N}",
                    RequestHash = new string('0', 64),
                    ActorKind = nameof(ActorKind.Staff),
                    ActorSubjectId = Guid.NewGuid().ToString(),
                    ActorRolesJson = "[]",
                    Reason = "Cursor history fixture.",
                    OccurredAtUtc = BaseUtcNow,
                    BeforeVersion = i,
                    AfterVersion = i + 1
                });
            }
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var list = new ListCaseHistoryByCursor(
            scope.ServiceProvider.GetRequiredService<ICaseQueryStore>(), CreateProtector());

        var (seen, pages) = await DrainAsync(
            cursor => list.ExecuteAsync(new(actor, caseId, cursor, 2), CancellationToken.None),
            item => item.EntryId);

        Assert.Equal(3, pages);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(entryIds.ToHashSet(), seen.ToHashSet());
    }

    /// <summary>
    /// The Notes section's two tabs: the Case notes, and every other entry of the timeline with
    /// a session's saves shown once, each newest first and fifty at a
    /// time with no ceiling, in at most three commands.
    /// </summary>
    [Fact]
    public async Task TheTimelineSplitsNotesFromHistoryAndPagesEachFiftyAtATimeWithNoCeiling()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "TMLN");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "TMLN31001", 1, BaseUtcNow);
        var noteIds = new List<Guid>();
        var eventIds = new List<Guid>();
        Guid earlierSave;
        Guid laterSave;
        int seededHistory;
        await using (var context = await database.CreateContextAsync())
        {
            seededHistory = await context.CaseWorkflowEvents.CountAsync(item => item.CaseId == caseId);

            Guid Add(string eventType, int minute, long before, long after)
            {
                var id = Guid.NewGuid();
                context.Add(new CaseWorkflowEventEntity
                {
                    Id = id,
                    CaseId = caseId,
                    EventType = eventType,
                    OperationKey = $"timeline:{id:N}",
                    RequestHash = new string('0', 64),
                    ActorKind = nameof(ActorKind.Staff),
                    ActorSubjectId = Guid.NewGuid().ToString(),
                    ActorRolesJson = "[]",
                    Reason = "Timeline fixture.",
                    OccurredAtUtc = BaseUtcNow.AddMinutes(minute),
                    BeforeVersion = before,
                    AfterVersion = after
                });
                return id;
            }

            for (var i = 0; i < 205; i++)
            {
                eventIds.Add(Add("case_report_artifact_downloaded", i + 1, 1, 1));
            }
            for (var i = 0; i < 52; i++)
            {
                noteIds.Add(Add("operator_note", 300 + i, 1, 1));
            }
            // Two saves of one edit session: the later one names every field.
            earlierSave = Add("case_workspace_saved", 400, 5000, 5001);
            laterSave = Add("case_workspace_saved", 401, 5000, 5002);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();

        counter.Reset();
        var first = await store.ListTimelineAsync(caseId, 1, 1, CancellationToken.None);
        var commands = counter.Count;

        Assert.True(commands <= 3, $"The Notes section sent {commands} commands; at most 3 are allowed.");
        Assert.Equal(52, first.Notes.Total);
        Assert.Equal(2, first.Notes.PageCount);
        Assert.Equal(CaseTimelinePage.Size, first.Notes.Items.Count);
        Assert.All(first.Notes.Items, entry => Assert.Equal("operator_note", entry.EventType));
        Assert.Equal(noteIds[^1], first.Notes.Items[0].EntryId);
        Assert.Equal(seededHistory + 206, first.History.Total);
        Assert.Equal(CaseTimelinePage.Size, first.History.Items.Count);
        Assert.DoesNotContain(first.History.Items, entry => entry.EventType == "operator_note");
        Assert.Equal(laterSave, first.History.Items[0].EntryId);
        Assert.Equal(
            first.History.Items.OrderByDescending(entry => entry.OccurredAtUtc).Select(entry => entry.EntryId),
            first.History.Items.Select(entry => entry.EntryId));

        var history = new List<Guid>();
        for (var page = 1; page <= first.History.PageCount; page++)
        {
            var read = await store.ListTimelineAsync(caseId, 1, page, CancellationToken.None);
            Assert.Equal(page, read.History.Page);
            history.AddRange(read.History.Items.Select(entry => entry.EntryId));
        }
        Assert.Equal(first.History.Total, history.Count);
        Assert.Equal(history.Count, history.Distinct().Count());
        Assert.Superset(eventIds.ToHashSet(), history.ToHashSet());
        Assert.Contains(laterSave, history);
        Assert.DoesNotContain(earlierSave, history);

        // A page past the end reads the last, and one before the first reads the first.
        var past = await store.ListTimelineAsync(caseId, 99, 0, CancellationToken.None);
        Assert.Equal(2, past.Notes.Page);
        Assert.Equal(2, past.Notes.Items.Count);
        Assert.Equal(noteIds[0], past.Notes.Items[^1].EntryId);
        Assert.Equal(1, past.History.Page);

        var none = await store.ListTimelineAsync(Guid.NewGuid(), 1, 1, CancellationToken.None);
        Assert.Equal(0, none.Notes.Total);
        Assert.Empty(none.History.Items);
    }

    [Fact]
    public async Task EstimatePagesAreCompleteInVersionOrderAndACursorIsRefusedForAnotherCase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "ESTM");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "ESTM31001", 1, BaseUtcNow);
        var otherCaseId = await SeedCaseAsync(database, principalId, lineageId, "ESTM31002", 2, BaseUtcNow);
        await using (var context = await database.CreateContextAsync())
        {
            for (var version = 1; version <= 3; version++)
            {
                context.Add(new CaseRepairSpecificationEntity
                {
                    Id = Guid.NewGuid(),
                    WorkId = caseId,
                    Version = version,
                    State = nameof(RepairSpecificationState.Draft),
                    SourceRoute = nameof(RepairSpecificationSourceRoute.Manual),
                    CreatedBy = "Staff:test",
                    CreationOperationKey = $"cursor-estimate:{Guid.NewGuid():N}",
                    CreatedAtUtc = BaseUtcNow,
                    Name = $"Estimate {version}",
                    VatPercent = 20m
                });
            }
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var list = new ListCaseEstimatesByCursor(
            scope.ServiceProvider.GetRequiredService<IRepairSpecificationStore>(), CreateProtector());

        var firstPage = await list.ExecuteAsync(new(actor, caseId, Limit: 2), CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal([3, 2], firstPage.Items.Select(item => item.Version).ToArray());
        Assert.NotNull(firstPage.NextCursor);

        var secondPage = await list.ExecuteAsync(new(actor, caseId, firstPage.NextCursor, 2), CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal([1], secondPage.Items.Select(item => item.Version).ToArray());
        Assert.Null(secondPage.NextCursor);

        await Assert.ThrowsAsync<CursorRejectedException>(() => list.ExecuteAsync(
            new(actor, otherCaseId, firstPage.NextCursor, 2), CaseWorkSelector.Current, CancellationToken.None));
        await Assert.ThrowsAsync<CursorRejectedException>(() => list.ExecuteAsync(
            new(actor, caseId, firstPage.NextCursor, 2), CaseWorkSelector.Primary, CancellationToken.None));
    }

    /// <summary>
    /// Stream A review: <see cref="ICaseQueryStore.GetHeaderAsync"/>
    /// returns the Case's summary and workflow facts, with the document,
    /// history and open-task lists reduced to counts.
    /// </summary>
    [Fact]
    public async Task GetHeaderReturnsCountsWithoutMaterializingTheFullDetails()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "HEAD");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "HEAD31001", 1, BaseUtcNow);
        await using (var context = await database.CreateContextAsync())
        {
            for (var i = 0; i < 2; i++)
            {
                var documentId = Guid.NewGuid();
                context.Add(new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = i,
                    SourceOccurrenceIdentity = $"header-doc:{documentId:N}"
                });
            }
            for (var i = 0; i < 3; i++)
            {
                var entryId = Guid.NewGuid();
                context.Add(new CaseWorkflowEventEntity
                {
                    Id = entryId,
                    CaseId = caseId,
                    EventType = "header_test_event",
                    OperationKey = $"header-history:{entryId:N}",
                    RequestHash = new string('0', 64),
                    ActorKind = nameof(ActorKind.Staff),
                    ActorSubjectId = Guid.NewGuid().ToString(),
                    ActorRolesJson = "[]",
                    Reason = "Header fixture.",
                    OccurredAtUtc = BaseUtcNow,
                    BeforeVersion = i,
                    AfterVersion = i + 1
                });
            }
            context.AddRange(
                new CaseTaskEntity
                {
                    Id = Guid.NewGuid(),
                    CaseId = caseId,
                    Description = "Open header task",
                    State = nameof(CaseTaskState.Open),
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid(),
                    CreatedAtUtc = BaseUtcNow
                },
                new CaseTaskEntity
                {
                    Id = Guid.NewGuid(),
                    CaseId = caseId,
                    Description = "Completed header task",
                    State = nameof(CaseTaskState.Completed),
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid(),
                    CreatedAtUtc = BaseUtcNow
                });
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var getHeader = new GetCaseHeader(scope.ServiceProvider.GetRequiredService<ICaseQueryStore>());

        var header = await getHeader.ExecuteAsync(new(caseId, actor), CancellationToken.None);

        Assert.NotNull(header);
        Assert.Equal(caseId, header!.Summary.CaseId);
        Assert.Equal(caseId, header.Workflow.CaseId);
        Assert.Null(header.ActiveEditLease);
        Assert.Equal(2, header.DocumentCount);
        Assert.Equal(3, header.HistoryCount);
        Assert.Equal(1, header.OpenTaskCount);
    }

    /// <summary>
    /// The documents-only read a mail attachment list uses returns the same
    /// documents the Files section carries, in the same order, and none for a
    /// Case that does not exist.
    /// </summary>
    [Fact]
    public async Task TheDocumentsOnlyReadMatchesTheFilesSectionsDocuments()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "DOCS");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "DOCS31001", 1, BaseUtcNow);
        await using (var context = await database.CreateContextAsync())
        {
            for (var i = 0; i < 2; i++)
            {
                var documentId = Guid.NewGuid();
                context.Add(new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = i,
                    SourceOccurrenceIdentity = $"documents-only:{documentId:N}"
                });
            }

            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();
        var documents = scope.ServiceProvider.GetRequiredService<ICaseDocumentQueries>();

        var only = await documents.ListAsync(caseId, CancellationToken.None);
        var files = await store.GetFilesSectionAsync(
            caseId, includeDocuments: true, frame: null, CancellationToken.None);

        Assert.Equal(2, only.Count);
        Assert.Equal(files!.Documents.Select(item => item.Id), only.Select(item => item.Id));
        Assert.Empty(await documents.ListAsync(Guid.NewGuid(), CancellationToken.None));
    }

    /// <summary>
    /// A Case header is at most four commands: the workflow with its owners, the
    /// summary row, the three counts as one command, and the Case's works. A
    /// caller that needs only a Case's documents pays less than the Files
    /// section, which reads them with the Case's frame and correspondence.
    /// </summary>
    [Fact]
    public async Task TheCaseHeaderIsAtMostFourCommandsAndTheDocumentsOnlyReadIsFewerThanTheFilesSection()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var (_, lineageId, principalId) = await SeedPrincipalAsync(database, "HCNT");
        var caseId = await SeedCaseAsync(database, principalId, lineageId, "HCNT31001", 1, BaseUtcNow);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var getHeader = new GetCaseHeader(scope.ServiceProvider.GetRequiredService<ICaseQueryStore>());
        var store = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();
        var documents = scope.ServiceProvider.GetRequiredService<ICaseDocumentQueries>();

        counter.Reset();
        Assert.NotNull(await getHeader.ExecuteAsync(new(caseId, actor), CancellationToken.None));
        var headerCommands = counter.Count;

        counter.Reset();
        _ = await store.GetFilesSectionAsync(caseId, includeDocuments: true, frame: null, CancellationToken.None);
        var filesCommands = counter.Count;

        counter.Reset();
        _ = await documents.ListAsync(caseId, CancellationToken.None);
        var documentCommands = counter.Count;

        Assert.True(
            headerCommands <= 4,
            $"The Case header sent {headerCommands} commands; at most 4 are allowed.");
        Assert.True(
            documentCommands < filesCommands,
            $"The documents-only read ({documentCommands}) must cost less than the Files section ({filesCommands}).");
    }

    [Fact]
    public async Task GetHeaderReturnsNullForACaseThatDoesNotExist()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var getHeader = new GetCaseHeader(scope.ServiceProvider.GetRequiredService<ICaseQueryStore>());

        var header = await getHeader.ExecuteAsync(new(Guid.NewGuid(), actor), CancellationToken.None);

        Assert.Null(header);
    }

    /// <summary>
    /// Walks a cursor query to its last page, collecting each row's identity
    /// in page order, and returns how many pages that took. The page guard
    /// stops a cursor that never terminates from hanging the suite.
    /// </summary>
    private static async Task<(IReadOnlyList<Guid> Seen, int Pages)> DrainAsync<T>(
        Func<string?, Task<CursorPage<T>>> readPage,
        Func<T, Guid> identify)
    {
        var seen = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await readPage(cursor);
            seen.AddRange(page.Items.Select(identify));
            pages++;
            Assert.True(pages < 10, "Runaway pagination — the cursor never reached the last page.");
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return (seen, pages);
    }

    private static async Task<(Guid OrganizationId, Guid LineageId, Guid PrincipalId)> SeedPrincipalAsync(
        LocalDbTestDatabase database, string principalCode)
    {
        await using var context = await database.CreateContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        context.AddRange(
            new OrganizationEntity { Role = "principal", Id = organizationId, Name = $"{principalCode} test", Version = 0 },
            new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = BaseUtcNow },
            new PrincipalEntity
            {
                Id = principalId,
                OrganizationId = organizationId,
                SequenceLineageId = lineageId,
                Code = principalCode,
                IsActive = true,
                Version = 0
            });
        await context.SaveChangesAsync();
        return (organizationId, lineageId, principalId);
    }

    private static async Task<Guid> SeedCaseAsync(
        LocalDbTestDatabase database,
        Guid principalId,
        Guid lineageId,
        string reference,
        int sequence,
        DateTimeOffset receivedAtUtc)
    {
        await using var context = await database.CreateContextAsync();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        context.AddRange(
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = $"{reference}.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"cursor:{receiptId:N}",
                ReceivedAtUtc = receivedAtUtc,
                ProcessedAtUtc = receivedAtUtc,
                SourceReaderKey = "cursor-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "Cursor test fixture.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = principalId,
                SequenceLineageId = lineageId,
                Year = 2031,
                Sequence = sequence,
                Reference = reference,
                Type = "audit",
                InitialState = "NotReady",
                CustodyState = "pending",
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = receivedAtUtc,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = "Review",
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return caseId;
    }
}
