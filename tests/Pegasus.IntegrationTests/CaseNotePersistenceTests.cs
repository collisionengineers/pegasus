using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Case notes shipped with the Core command covered by a recording fake, so
/// nothing ever asserted where the note actually landed. It landed in
/// `CaseHistory`; the Notes tab reads `CaseWorkflowEvents`
/// (`EfCaseQueryStore`). The note persisted, the page said "The note was
/// added.", and the timeline stayed empty. These facts pin the write to the
/// table the read uses.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseNotePersistenceTests
{
    private static readonly DateTimeOffset FixedUtcNow =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static async Task<Guid> SeedStaffAsync(LocalDbTestDatabase database, string name, bool enabled)
    {
        await using var scope = database.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var role = await context.Roles.SingleAsync(item => item.Name == StaffRoleNames.User);
        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            IsEnabled = enabled,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        context.Users.Add(user);
        context.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = user.Id, RoleId = role.Id });
        await context.SaveChangesAsync();
        return user.Id;
    }

    [Fact]
    public async Task AnOperatorNoteLandsOnTheTimelineTheNotesTabReads()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICaseNoteStore>();
            await store.AddAsync(
                new(caseId, actor, "operation-one", "The claimant called about the inspection."),
                FixedUtcNow,
                CancellationToken.None);
        }

        await using var context = await database.CreateContextAsync();
        var written = await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == AddCaseNote.EventType)
            .ToArrayAsync();

        var note = Assert.Single(written);
        Assert.Equal("The claimant called about the inspection.", note.Reason);
        Assert.Equal(actor.SubjectId, note.ActorSubjectId);
        Assert.Equal(nameof(ActorKind.Staff), note.ActorKind);
        Assert.Equal(FixedUtcNow, note.OccurredAtUtc);

        // A note records itself and changes nothing about the case.
        Assert.Equal(note.BeforeVersion, note.AfterVersion);
        Assert.Equal(1, await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Version)
            .SingleAsync());

        // And it is not written anywhere the timeline cannot see.
        Assert.Empty(await context.CaseHistory
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .ToArrayAsync());
    }

    [Fact]
    public async Task MergedNotesKeepTheirAuthorTimeAndIdentityAndPageWithCaseNotesWithoutCopies()
    {
        var (factory, services, detail) = await ImageIntakePersistenceTests.RegisteredRecordAsync("note-merge");
        using var host = factory;
        using var client = IntakeWebDriver.CreateClient(factory);
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var token = CancellationToken.None;
        var record = IntakeRecord.VehicleImages(detail.Record.Id);
        var notes = services.GetRequiredService<IIntakeRecordTimelineStore>();
        var caseNotes = services.GetRequiredService<ICaseQueryStore>();
        var instruction = await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(actor, "case-for-note", "QDOS", CaseType.Inspection,
                new(VehicleRegistration: "XY34ZZZ", ClaimantName: "Note Claimant", ClaimNumber: "NOTE-31")), token);
        var caseId = instruction.CaseId;
        await notes.AddAsync(new(record, actor, "on-images", "Photographs supplied by the garage."), FixedUtcNow, token);
        var first = Assert.Single((await notes.ListNotesAsync(record, 1, token)).Items);
        var sourceItem = await services.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(detail.Record.Origin.ReceiptId), token);
        Assert.NotNull(sourceItem);
        var origin = IntakeRecord.Unidentified(sourceItem.Id);
        var previousWriter = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await notes.AddAsync(new(origin, previousWriter, "on-images", "The garage supplied the claim number."),
            FixedUtcNow.AddSeconds(-10), token);
        var original = Assert.Single((await notes.ListNotesAsync(origin, 1, token)).Items);
        var through = await notes.ListNotesAsync(record, 1, token);
        Assert.Equal([first.EntryId, original.EntryId], through.Items.Select(item => item.EntryId));
        Assert.Equal(sourceItem.Reference, through.Items[1].UnidentifiedReference);
        await services.GetRequiredService<ICaseNoteStore>().AddAsync(
            new(caseId, actor, "on-case", "The claimant called."), FixedUtcNow.AddMinutes(1), token);
        var before = await caseNotes.ListTimelineAsync(caseId, 1, 1, token);
        Assert.Equal("The claimant called.", Assert.Single(before.Notes.Items).Reason);

        // The Case note and inherited note push two rows onto the next page.
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        context.IntakeRecordNotes.AddRange(Enumerable.Range(1, CaseTimelinePage.Size - 1).Select(index =>
            new IntakeRecordNoteEntity
            {
                Id = Guid.NewGuid(), ImageIntakeId = detail.Record.Id, Note = $"Earlier {index}",
                ActorKind = first.ActorKind, ActorSubjectId = first.Actor, ActorRolesJson = "[]",
                OccurredAtUtc = first.OccurredAtUtc.AddMinutes(-index),
                OperationKey = $"earlier-{index}", RequestHash = new string('0', 64)
            }));
        await context.SaveChangesAsync(token);
        var lease = await ImageIntakePersistenceTests.ClaimLeaseAsync(services, caseId, actor, "link-notes");
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(detail.Record.Origin.ReceiptId, token);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(receipt!.Id, caseId, receipt.Version, lease.Version, lease.Token, actor, "link",
                "Staff confirmed the photographs belong with this instruction."), token);

        var after = await caseNotes.ListTimelineAsync(caseId, 1, 1, token);
        Assert.Equal(CaseTimelinePage.Size + 2, after.Notes.Total);
        Assert.Equal(CaseTimelinePage.Size, after.Notes.Items.Count);
        Assert.Null(after.Notes.Items[0].ImageIntakeId);
        var merged = after.Notes.Items[1];
        Assert.Equal(detail.Record.Id, merged.ImageIntakeId);
        Assert.Equal(detail.Record.ImageIntakeReference, merged.ImageIntakeReference);
        Assert.Equal(first.EntryId, merged.EntryId);
        Assert.Equal(first.Actor, merged.Actor);
        Assert.Equal(first.OccurredAtUtc, merged.OccurredAtUtc);
        Assert.Equal(first.Reason, merged.Reason);
        var inherited = after.Notes.Items[2];
        Assert.Equal(original.EntryId, inherited.EntryId);
        Assert.Equal(previousWriter.SubjectId, inherited.Actor);
        Assert.Equal(original.OccurredAtUtc, inherited.OccurredAtUtc);
        Assert.Equal(original.Reason, inherited.Reason);
        Assert.Equal(sourceItem.Id, inherited.UnidentifiedItemId);
        Assert.Equal(sourceItem.Reference, inherited.UnidentifiedReference);
        var second = await caseNotes.ListTimelineAsync(caseId, 2, 1, token);
        Assert.Equal(2, second.Notes.Items.Count);
        Assert.Equal($"Earlier {CaseTimelinePage.Size - 1}", second.Notes.Items[^1].Reason);
        Assert.Equal(CaseTimelinePage.Size + 1, await context.IntakeRecordNotes.CountAsync(token));

        var list = await services.GetRequiredService<ICaseListQueries>().GetAsync(
            new(null, null, false, CaseListFacts.Activity, new HashSet<string>(), new HashSet<string>()), token);
        Assert.Equal(after.Notes.Total, Assert.Single(list, row => row.CaseId == caseId).Activity.Notes);
        Assert.Equal(1, await context.CaseWorkflowEvents.CountAsync(
            row => row.CaseId == caseId && row.EventType == AddCaseNote.EventType, token));

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=notes");
        Assert.Contains($"/VehicleImages/{detail.Record.Id:D}#record-notes", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-pin-note=\"{first.EntryId:D}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-pin-note=\"{original.EntryId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains($"/Unidentified/{sourceItem.Id:D}#record-notes", html, StringComparison.Ordinal);
        var source = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{detail.Record.Id:D}");
        Assert.Contains("Photographs supplied by the garage.", source, StringComparison.Ordinal);
        Assert.Contains($"/Unidentified/{sourceItem.Id:D}#record-notes", source, StringComparison.Ordinal);
        Assert.Contains("The garage supplied the claim number.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-note-form", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit record", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResubmittingTheSameNoteFormLeavesOneEntry()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICaseNoteStore>();
            var request = new AddCaseNoteRequest(caseId, actor, "operation-one", "Chased the engineer.");
            await store.AddAsync(request, FixedUtcNow, CancellationToken.None);
            await store.AddAsync(request, FixedUtcNow.AddMinutes(5), CancellationToken.None);
        }

        await using var context = await database.CreateContextAsync();
        Assert.Single(await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == AddCaseNote.EventType)
            .ToArrayAsync());
    }

    [Fact]
    public async Task DifferentNotesAtTheSameWorkflowVersionBothRemainOnTheTimeline()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICaseNoteStore>();
            await store.AddAsync(new(caseId, actor, "operation-one", "First note."), FixedUtcNow, CancellationToken.None);
            await store.AddAsync(new(caseId, actor, "operation-two", "Second note."), FixedUtcNow.AddMinutes(1), CancellationToken.None);
        }

        await using var context = await database.CreateContextAsync();
        Assert.Equal(2, await context.CaseWorkflowEvents
            .AsNoTracking()
            .CountAsync(item => item.CaseId == caseId && item.EventType == AddCaseNote.EventType));
    }

    [Fact]
    public async Task ConcurrentResubmissionWithTheSameOperationKeyLeavesOneEntry()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = new AddCaseNoteRequest(
            caseId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            "concurrent-operation",
            "The repairer confirmed collection.");

        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<ICaseNoteStore>();
        var second = secondScope.ServiceProvider.GetRequiredService<ICaseNoteStore>();
        await Task.WhenAll(
            first.AddAsync(request, FixedUtcNow, CancellationToken.None),
            second.AddAsync(request, FixedUtcNow, CancellationToken.None));

        await using var context = await database.CreateContextAsync();
        Assert.Single(await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && item.OperationKey == request.OperationKey)
            .ToArrayAsync());
    }

    [Fact]
    public async Task ReusingAnOperationKeyForDifferentNoteContentIsRefused()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseNoteStore>();
        await store.AddAsync(new(caseId, actor, "reused-operation", "Original note."), FixedUtcNow, CancellationToken.None);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync(
            new(caseId, actor, "reused-operation", "Changed note."), FixedUtcNow, CancellationToken.None));

        Assert.Contains("operation key", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheStoreRejectsAnOversizedNoteWithoutTruncatingIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseNoteStore>();

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(
            new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "oversized-operation",
                new string('n', AddCaseNote.MaximumLength + 1)),
            FixedUtcNow,
            CancellationToken.None));

        Assert.Contains(AddCaseNote.MaximumLength.ToString(System.Globalization.CultureInfo.InvariantCulture), failure.Message, StringComparison.Ordinal);
        await using var context = await database.CreateContextAsync();
        Assert.Empty(await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && item.OperationKey == "oversized-operation")
            .ToArrayAsync());
    }

    [Fact]
    public async Task AnAlertIsOwedToEachPersonUntilAcknowledgedAndCancelledForEveryone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var raiser = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var reader = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var readerId = Guid.Parse(reader.SubjectId);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var raise = new RaiseCaseAlertRequest(caseId, raiser, "raise", "Hold the figures.");

        await services.GetRequiredService<RaiseCaseAlert>().ExecuteAsync(raise, CancellationToken.None);
        await services.GetRequiredService<RaiseCaseAlert>().ExecuteAsync(raise, CancellationToken.None);
        var alert = Assert.Single(await AlertsAsync());
        Assert.Equal("Hold the figures.", alert.Text);
        // Raising acknowledges nothing: the raiser is owed it as anyone is.
        Assert.Empty(alert.AcknowledgedBy);

        var acknowledge = services.GetRequiredService<AcknowledgeCaseAlert>();
        await acknowledge.ExecuteAsync(new(caseId, alert.AlertId, raiser, "ack-raiser"), CancellationToken.None);
        Assert.Equal(CaseActivityActor.Of(raiser), Assert.Single(Assert.Single(await AlertsAsync()).AcknowledgedBy));
        await acknowledge.ExecuteAsync(new(caseId, alert.AlertId, reader, "ack-one"), CancellationToken.None);
        await acknowledge.ExecuteAsync(new(caseId, alert.AlertId, reader, "ack-two"), CancellationToken.None);
        Assert.Contains(CaseActivityActor.Staff(readerId), Assert.Single(await AlertsAsync()).AcknowledgedBy);

        await services.GetRequiredService<CancelCaseAlert>().ExecuteAsync(
            new(caseId, alert.AlertId, reader, "cancel"), CancellationToken.None);
        Assert.Empty(await AlertsAsync());
        var listed = Assert.Single((await services.GetRequiredService<ICaseAlertStore>()
            .ListAsync(caseId, CancellationToken.None)).Alerts);
        Assert.Equal(CaseActivityActor.Staff(readerId), listed.Cancellation?.CancelledBy);

        await using var context = await database.CreateContextAsync();
        var events = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .ToArrayAsync();
        Assert.Single(events, item => item.EventType == RaiseCaseAlert.EventType);
        // One History row each for the raiser's and the reader's; a second press records none.
        Assert.Equal(2, events.Count(item => item.EventType == AcknowledgeCaseAlert.EventType));
        Assert.Single(events, item => item.EventType == CancelCaseAlert.EventType);
        Assert.Equal(1, await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Version)
            .SingleAsync());

        async Task<IReadOnlyList<CaseAlert>> AlertsAsync() =>
            (await ReadForPageAsync(database, caseId)).Alerts;
    }

    /// <summary>
    /// The Automation Actor takes alert, pin and urgency acts as a member of staff does, under its
    /// own identity (operator, 21 December 2026: "Allow the Automation Actor"; "Itself alone,
    /// migration approved (Recommended)"). Its acknowledgement is its own, by kind and subject:
    /// every member of staff is still owed the alert, the count stays of enabled staff, and a
    /// client whose id is shaped like a staff id is neither that person nor counted as one.
    /// </summary>
    [Fact]
    public async Task TheAutomationActorsAcknowledgementIsItsOwnAndStaffAreStillOwedTheAlert()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var first = await SeedStaffAsync(database, "alert.first", enabled: true);
        var second = await SeedStaffAsync(database, "alert.second", enabled: true);
        await SeedStaffAsync(database, "alert.disabled", enabled: false);
        var automation = ActionActor.Automation("automation-client");
        var lookalike = ActionActor.Automation(first.ToString("D"));
        var otherCasing = ActionActor.Automation("AUTOMATION-CLIENT");
        var firstStaff = ActionActor.Staff(first, [StaffRole.User]);
        var secondStaff = ActionActor.Staff(second, [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<ICaseAlertStore>();

        // Raised by the Automation Actor: named as Automation, replayed once, a second alert by a person.
        var raise = new RaiseCaseAlertRequest(caseId, automation, "automation-raise", "Ring the garage first.");
        var alertId = await services.GetRequiredService<RaiseCaseAlert>().ExecuteAsync(raise, CancellationToken.None);
        Assert.Equal(alertId, await services.GetRequiredService<RaiseCaseAlert>().ExecuteAsync(raise, CancellationToken.None));
        var section = services.GetRequiredService<GetCaseAlertsSection>();
        var read = await section.ExecuteAsync(new(caseId, firstStaff), CancellationToken.None);
        var listed = Assert.Single(read!.Active);
        Assert.Equal(ActorDisplayNames.Automation, listed.Alert.RaisedByName);
        Assert.Equal(CaseActivityActor.Of(automation), listed.Alert.RaisedBy);
        Assert.Equal(2, read.EnabledStaff);

        // Its own acknowledgement counts for itself alone: once, whatever the key, and for no one else.
        var acknowledge = services.GetRequiredService<AcknowledgeCaseAlert>();
        await acknowledge.ExecuteAsync(new(caseId, alertId, automation, "automation-ack"), CancellationToken.None);
        await acknowledge.ExecuteAsync(new(caseId, alertId, automation, "automation-ack-again"), CancellationToken.None);
        await acknowledge.ExecuteAsync(new(caseId, alertId, lookalike, "lookalike-ack"), CancellationToken.None);
        await acknowledge.ExecuteAsync(new(caseId, alertId, otherCasing, "other-casing-ack"), CancellationToken.None);
        listed = Assert.Single((await store.ListAsync(caseId, CancellationToken.None)).Alerts);
        Assert.Equal(3, listed.Alert.AcknowledgedBy.Count);
        Assert.Contains(CaseActivityActor.Of(automation), listed.Alert.AcknowledgedBy);
        Assert.Contains(CaseActivityActor.Of(otherCasing), listed.Alert.AcknowledgedBy);
        Assert.Contains(CaseActivityActor.Of(lookalike), listed.Alert.AcknowledgedBy);
        Assert.Equal(0, listed.AcknowledgedByEnabledStaff);

        // Each person still owes theirs, independently of the others and of the Automation Actor.
        await acknowledge.ExecuteAsync(new(caseId, alertId, firstStaff, "first-ack"), CancellationToken.None);
        listed = Assert.Single((await store.ListAsync(caseId, CancellationToken.None)).Alerts);
        Assert.Equal(1, listed.AcknowledgedByEnabledStaff);
        Assert.DoesNotContain(CaseActivityActor.Staff(second), listed.Alert.AcknowledgedBy);
        await acknowledge.ExecuteAsync(new(caseId, alertId, secondStaff, "second-ack"), CancellationToken.None);
        listed = Assert.Single((await store.ListAsync(caseId, CancellationToken.None)).Alerts);
        Assert.Equal(2, listed.AcknowledgedByEnabledStaff);
        Assert.Equal(5, listed.Alert.AcknowledgedBy.Count);

        // The Automation Actor cancels too, naming itself, and a cancelled alert takes no acknowledgement.
        var cancel = services.GetRequiredService<CancelCaseAlert>();
        await cancel.ExecuteAsync(new(caseId, alertId, automation, "automation-cancel"), CancellationToken.None);
        await cancel.ExecuteAsync(new(caseId, alertId, firstStaff, "second-cancel"), CancellationToken.None);
        var past = Assert.Single((await section.ExecuteAsync(new(caseId, firstStaff), CancellationToken.None))!.Past);
        Assert.Equal(CaseActivityActor.Of(automation), past.Cancellation?.CancelledBy);
        Assert.Equal(ActorDisplayNames.Automation, past.Cancellation?.CancelledByName);
        var before = past.Alert.AcknowledgedBy.Count;
        await acknowledge.ExecuteAsync(new(caseId, alertId, ActionActor.Automation("late-client"), "late-ack"), CancellationToken.None);
        Assert.Equal(before, Assert.Single((await store.ListAsync(caseId, CancellationToken.None)).Alerts).Alert.AcknowledgedBy.Count);
        Assert.Empty((await ReadForPageAsync(database, caseId)).Alerts);

        await using var context = await database.CreateContextAsync();
        var events = await context.CaseWorkflowEvents.AsNoTracking().Where(item => item.CaseId == caseId).ToArrayAsync();
        Assert.Single(events, item => item.EventType == RaiseCaseAlert.EventType
            && item.ActorKind == nameof(ActorKind.Automation));
        Assert.Equal(5, events.Count(item => item.EventType == AcknowledgeCaseAlert.EventType));
        Assert.Single(events, item => item.EventType == CancelCaseAlert.EventType);
    }

    /// <summary>The Automation Actor pins and unpins a note, and marks urgent, under its own identity.</summary>
    [Fact]
    public async Task TheAutomationActorPinsAndUnpinsANoteAndMarksUrgentUnderItsOwnIdentity()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var automation = ActionActor.Automation("automation-client");
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;

        await services.GetRequiredService<IAddCaseNote>().ExecuteAsync(
            new(caseId, automation, "automation-note", "Garage will ring.") { Pin = true }, CancellationToken.None);
        var pinned = Assert.Single((await ReadForPageAsync(database, caseId)).PinnedNotes);
        Assert.Equal(nameof(ActorKind.Automation), pinned.ActorKind);
        await using (var context = await database.CreateContextAsync())
        {
            var pin = await context.CaseNotePins.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
            Assert.Equal((nameof(ActorKind.Automation), "automation-client"), (pin.PinnedByActorKind, pin.PinnedByActorSubjectId));
        }

        var pins = services.GetRequiredService<SetCaseNotePin>();
        await pins.ExecuteAsync(new(caseId, pinned.NoteId, staff, "staff-unpin", Pinned: false), CancellationToken.None);
        Assert.Empty((await ReadForPageAsync(database, caseId)).PinnedNotes);
        await pins.ExecuteAsync(new(caseId, pinned.NoteId, automation, "automation-pin", Pinned: true), CancellationToken.None);
        await pins.ExecuteAsync(new(caseId, pinned.NoteId, automation, "automation-pin", Pinned: true), CancellationToken.None);
        Assert.Single((await ReadForPageAsync(database, caseId)).PinnedNotes);

        var urgency = services.GetRequiredService<SetCaseUrgency>();
        await urgency.ExecuteAsync(new(caseId, automation, "automation-urgent", true, 1), CancellationToken.None);
        Assert.Contains(caseId, await services.GetRequiredService<ICaseUrgencyStore>().FindUrgentAsync([caseId], CancellationToken.None));

        await using var check = await database.CreateContextAsync();
        var acts = await check.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.ActorKind == nameof(ActorKind.Automation))
            .Select(item => item.EventType)
            .ToArrayAsync();
        Assert.Contains(SetCaseNotePin.PinnedEventType, acts);
        Assert.Contains(SetCaseUrgency.MarkedEventType, acts);
    }

    /// <summary>
    /// The conversion to actor kind and subject carries every existing row across as the member of
    /// staff who acted, with the subject in the lower-case "D" form the code compares exactly, and
    /// keeps an open alert's empty cancellation empty.
    /// </summary>
    [Fact]
    public async Task TheActorIdentityMigrationCarriesExistingAlertsAcknowledgementsAndPinsAsStaff()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync("20261220221928_AddPrincipalReportFigureIndex");
        }

        // Ids with letters, so upper and lower case differ.
        var raiser = Guid.Parse("abcdefab-cdef-4abc-8def-abcdefabcd01");
        var canceller = Guid.Parse("abcdefab-cdef-4abc-8def-abcdefabcd02");
        var acknowledger = Guid.Parse("abcdefab-cdef-4abc-8def-abcdefabcd03");
        var pinner = Guid.Parse("abcdefab-cdef-4abc-8def-abcdefabcd04");
        var cancelledAlertId = Guid.NewGuid();
        var openAlertId = Guid.NewGuid();
        var caseId = await SeedCaseAsync(database, historicalSchema: true);
        Guid noteId;
        await using (var scope = database.CreateAsyncScope())
        {
            noteId = await scope.ServiceProvider.GetRequiredService<IAddCaseNote>().ExecuteAsync(
                new(caseId, ActionActor.Staff(pinner, [StaffRole.User]), "seed-note", "Garage will ring."),
                CancellationToken.None);
        }

        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO CaseAlerts (Id, CaseId, [Text], RaisedByStaffId, RaisedAtUtc, CancelledByStaffId, CancelledAtUtc)
                VALUES ({cancelledAlertId}, {caseId}, {"Hold the figures."}, {raiser}, {FixedUtcNow}, {canceller}, {FixedUtcNow.AddMinutes(1)});
                INSERT INTO CaseAlerts (Id, CaseId, [Text], RaisedByStaffId, RaisedAtUtc, CancelledByStaffId, CancelledAtUtc)
                VALUES ({openAlertId}, {caseId}, {"Ring the garage."}, {raiser}, {FixedUtcNow.AddMinutes(2)}, NULL, NULL);
                INSERT INTO CaseAlertAcknowledgements (AlertId, StaffId, AcknowledgedAtUtc)
                VALUES ({openAlertId}, {acknowledger}, {FixedUtcNow.AddMinutes(3)});
                INSERT INTO CaseNotePins (NoteId, CaseId, PinnedByStaffId, PinnedAtUtc)
                VALUES ({noteId}, {caseId}, {pinner}, {FixedUtcNow.AddMinutes(4)});
                """);
        }

        await database.MigrateAsync();

        await using var result = await database.CreateContextAsync();
        var cancelled = await result.CaseAlerts.AsNoTracking().SingleAsync(item => item.Id == cancelledAlertId);
        Assert.Equal(("Staff", raiser.ToString("D")), (cancelled.RaisedByActorKind, cancelled.RaisedByActorSubjectId));
        Assert.Equal(("Staff", canceller.ToString("D")), (cancelled.CancelledByActorKind, cancelled.CancelledByActorSubjectId));
        Assert.Equal(FixedUtcNow.AddMinutes(1), cancelled.CancelledAtUtc);
        var open = await result.CaseAlerts.AsNoTracking().SingleAsync(item => item.Id == openAlertId);
        Assert.Equal(("Staff", raiser.ToString("D")), (open.RaisedByActorKind, open.RaisedByActorSubjectId));
        Assert.Null(open.CancelledByActorKind);
        Assert.Null(open.CancelledByActorSubjectId);
        Assert.Null(open.CancelledAtUtc);
        var acknowledgement = await result.CaseAlertAcknowledgements.AsNoTracking().SingleAsync(item => item.AlertId == openAlertId);
        Assert.Equal(("Staff", acknowledger.ToString("D")), (acknowledgement.ActorKind, acknowledgement.ActorSubjectId));
        Assert.Equal(FixedUtcNow.AddMinutes(3), acknowledgement.AcknowledgedAtUtc);
        var pin = await result.CaseNotePins.AsNoTracking().SingleAsync(item => item.NoteId == noteId);
        Assert.Equal(("Staff", pinner.ToString("D")), (pin.PinnedByActorKind, pin.PinnedByActorSubjectId));

        // What the code reads is the person it was: their acknowledgement is still theirs.
        await using var after = database.CreateAsyncScope();
        var alerts = (await after.ServiceProvider.GetRequiredService<ICaseAlertStore>()
            .ListAsync(caseId, CancellationToken.None)).Alerts;
        Assert.Contains(
            CaseActivityActor.Staff(acknowledger),
            Assert.Single(alerts, item => item.Alert.AlertId == openAlertId).Alert.AcknowledgedBy);
    }

    [Fact]
    public async Task AColleaguesEditSessionTakesAnAcknowledgementAndNoRaiseOrCancel()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var raiser = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var reader = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<ICaseAlertStore>();
        await store.RaiseAsync(
            new(caseId, raiser, "raise", "Hold the figures."),
            FixedUtcNow, CancellationToken.None);
        var alertId = Assert.Single((await store.ListAsync(caseId, CancellationToken.None)).Alerts).Alert.AlertId;
        await using (var context = await database.CreateContextAsync())
        {
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.EditLeaseHolderKind, nameof(ActorKind.Staff))
                .SetProperty(item => item.EditLeaseHolder, raiser.SubjectId)
                .SetProperty(item => item.EditLeaseExpiresAtUtc, FixedUtcNow.AddMinutes(10)));
        }

        var readerId = Guid.Parse(reader.SubjectId);
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => store.RaiseAsync(
            new(caseId, reader, "raise-two", "Another."), FixedUtcNow, CancellationToken.None));
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => store.CancelAsync(
            new(caseId, alertId, reader, "cancel"), FixedUtcNow, CancellationToken.None));
        await store.AcknowledgeAsync(
            new(caseId, alertId, reader, "ack"), FixedUtcNow, CancellationToken.None);

        var listed = Assert.Single((await store.ListAsync(caseId, CancellationToken.None)).Alerts);
        Assert.Contains(CaseActivityActor.Staff(readerId), listed.Alert.AcknowledgedBy);
    }

    [Fact]
    public async Task ANoteIsPinnedAsItIsAddedAndUnpinnedAndAClosedCaseTakesNeither()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var notes = services.GetRequiredService<IAddCaseNote>();
        var pins = services.GetRequiredService<SetCaseNotePin>();
        var pages = services.GetRequiredService<ICaseQueryStore>();

        await notes.ExecuteAsync(new(caseId, actor, "note", "Garage will ring.") { Pin = true }, CancellationToken.None);
        var pinned = Assert.Single(await PinnedAsync());
        Assert.Equal("Garage will ring.", pinned.Text);
        var timeline = await pages.ListTimelineAsync(caseId, 1, 1, CancellationToken.None);
        Assert.Equal(pinned.NoteId, Assert.Single(timeline.PinnedNoteIds));
        Assert.Contains(timeline.History.Items, entry => entry.EventType == SetCaseNotePin.PinnedEventType);

        await pins.ExecuteAsync(new(caseId, pinned.NoteId, actor, "unpin", Pinned: false), CancellationToken.None);
        Assert.Empty(await PinnedAsync());
        await pins.ExecuteAsync(new(caseId, pinned.NoteId, actor, "pin", Pinned: true), CancellationToken.None);
        Assert.Single(await PinnedAsync());

        await using (var context = await database.CreateContextAsync())
        {
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.State, nameof(CaseLifecycleState.PrincipalCancelled)));
        }

        await Assert.ThrowsAsync<CaseTerminalMutationException>(() => pins.ExecuteAsync(
            new(caseId, pinned.NoteId, actor, "unpin-closed", Pinned: false), CancellationToken.None));
        await Assert.ThrowsAsync<CaseTerminalMutationException>(() => notes.ExecuteAsync(
            new(caseId, actor, "note-closed", "Late note.") { Pin = true }, CancellationToken.None));
        Assert.Single(await PinnedAsync());

        async Task<IReadOnlyList<CasePinnedNote>> PinnedAsync() =>
            (await ReadForPageAsync(database, caseId)).PinnedNotes;
    }

    [Fact]
    public async Task UrgencyActsAreAttributedSerializedAndReplayWithoutEndingAnEditSession()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var colleague = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using (var context = await database.CreateContextAsync())
        {
            Assert.False((await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).IsUrgent);
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.EditLeaseHolderKind, nameof(ActorKind.Staff))
                .SetProperty(item => item.EditLeaseHolder, actor.SubjectId)
                .SetProperty(item => item.EditLeaseExpiresAtUtc, FixedUtcNow.AddMinutes(10)));
        }

        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<ICaseUrgencyStore>();
        var second = secondScope.ServiceProvider.GetRequiredService<ICaseUrgencyStore>();
        var mark = new SetCaseUrgencyRequest(caseId, actor, "urgent-mark", true, 1);
        await Task.WhenAll(first.SetAsync(mark, FixedUtcNow, CancellationToken.None),
            second.SetAsync(mark, FixedUtcNow, CancellationToken.None));
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => first.SetAsync(
            new(caseId, colleague, "colleague-clear", false, 2), FixedUtcNow, CancellationToken.None));
        var noOp = new SetCaseUrgencyRequest(caseId, actor, "already-marked", true, 2);
        await first.SetAsync(noOp, FixedUtcNow, CancellationToken.None);
        await first.SetAsync(new(caseId, actor, "urgent-clear", false, 2), FixedUtcNow.AddMinutes(1), CancellationToken.None);
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => first.SetAsync(noOp, FixedUtcNow, CancellationToken.None));
        await first.SetAsync(mark, FixedUtcNow, CancellationToken.None);

        await using var read = await database.CreateContextAsync();
        var workflow = await read.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.False(workflow.IsUrgent);
        Assert.Equal(actor.SubjectId, workflow.EditLeaseHolder);
        Assert.Equal(FixedUtcNow.AddMinutes(10), workflow.EditLeaseExpiresAtUtc);
        Assert.False(await read.CaseWorkflowEvents.AsNoTracking()
            .AnyAsync(item => item.CaseId == caseId && item.OperationKey == noOp.OperationKey));
        var events = await read.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && (item.OperationKey == "urgent-mark" || item.OperationKey == "urgent-clear"))
            .OrderBy(item => item.AfterVersion).ToArrayAsync();
        Assert.Equal(2, events.Length);
        Assert.Equal(SetCaseUrgency.MarkedHistory, events[0].Reason);
        Assert.Equal(SetCaseUrgency.ClearedHistory, events[1].Reason);
        Assert.All(events, item => Assert.Equal(actor.SubjectId, item.ActorSubjectId));
        Assert.Equal(FixedUtcNow, events[0].OccurredAtUtc);
        Assert.Equal(events[0].BeforeVersion + 1, events[0].AfterVersion);
        Assert.Equal(events[0].AfterVersion, events[1].BeforeVersion);
        Assert.Equal(events[1].BeforeVersion + 1, events[1].AfterVersion);
    }

    [Fact]
    public async Task UrgencyRequiresCaseworkAndAnOpenUnarchivedCase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var set = scope.ServiceProvider.GetRequiredService<SetCaseUrgency>();
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => set.ExecuteAsync(
            new(caseId, ActionActor.SystemWorker("worker"), "worker-mark", true, 1), CancellationToken.None));
        await using (var context = await database.CreateContextAsync())
        {
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.State, nameof(CaseLifecycleState.PrincipalCancelled)));
        }
        await Assert.ThrowsAsync<CaseTerminalMutationException>(() => set.ExecuteAsync(
            new(caseId, actor, "closed-mark", true, 1), CancellationToken.None));
        await using (var context = await database.CreateContextAsync())
        {
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.State, nameof(CaseLifecycleState.ReportSent)));
        }
        await set.ExecuteAsync(new(caseId, actor, "late-mark", true, 1), CancellationToken.None);
        await using (var read = await database.CreateContextAsync())
        {
            Assert.True((await read.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).IsUrgent);
            await read.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.ArchivedAtUtc, FixedUtcNow)
                .SetProperty(item => item.ArchivedByKind, nameof(ActorKind.Staff))
                .SetProperty(item => item.ArchivedBySubjectId, actor.SubjectId)
                .SetProperty(item => item.ArchivedByRolesJson, "[]")
                .SetProperty(item => item.ArchiveReason, "Archived for the fixture"));
        }
        await Assert.ThrowsAsync<CaseArchivedException>(() => set.ExecuteAsync(
            new(caseId, actor, "archive-clear", false, 2), CancellationToken.None));
    }

    private static async Task<(IReadOnlyList<CaseAlert> Alerts, IReadOnlyList<CasePinnedNote> PinnedNotes)>
        ReadForPageAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        return await EfCaseAlertStore.ReadForPageAsync(context, workflow, CancellationToken.None);
    }

    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database, bool historicalSchema = false)
    {
        await using var context = await database.CreateContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        if (historicalSchema)
        {
            // This test runs the current model against the schema before the
            // court-parts column existed. Select only old columns of the
            // seeded Principal instead of inserting a current-model entity.
            var principal = await context.Principals.AsNoTracking()
                .Where(item => item.Code == QdosPrincipal.Code)
                .Select(item => new { item.Id, item.SequenceLineageId }).SingleAsync();
            principalId = principal.Id;
            lineageId = principal.SequenceLineageId;
        }
        else
        {
            context.AddRange(
                new OrganizationEntity { Role = "principal", Id = organizationId, Name = "Notes test", Version = 0 },
                new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = FixedUtcNow },
                new PrincipalEntity
                {
                    Id = principalId,
                    OrganizationId = organizationId,
                    SequenceLineageId = lineageId,
                    Code = "NOTE",
                    IsActive = true,
                    Version = 0
                });
        }
        context.AddRange(
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "notes-origin.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"notes:{receiptId:N}",
                ReceivedAtUtc = FixedUtcNow,
                ProcessedAtUtc = FixedUtcNow,
                SourceReaderKey = "notes-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "Notes test",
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
                Sequence = 3,
                Reference = "NOTE31003",
                Type = "audit",
                InitialState = "NotReady",
                CustodyState = "pending",
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = FixedUtcNow,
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
        if (historicalSchema)
        {
            await HistoricalCaseWorks.SaveWithPrimaryWorkAsync(context, caseId, FixedUtcNow);
        }
        else
        {
            await context.SaveChangesAsync();
        }
        return caseId;
    }
}
