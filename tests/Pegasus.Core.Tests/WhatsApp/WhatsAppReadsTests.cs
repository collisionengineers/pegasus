using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>What the Case page and the WhatsApp page may read, and how a page and a file are asked for.</summary>
public sealed class WhatsAppReadsTests
{
    private static readonly Guid CaseId = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid MessageId = new("00000000-0000-0000-0000-0000000000f1");
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void APageIsOneToAHundredMessagesAndHasAPositionOnlyWithBothParts()
    {
        Assert.Equal(WhatsAppPage.DefaultTake, new WhatsAppPage(null, null, 0).Normalized().Take);
        Assert.Equal(WhatsAppPage.MaximumTake, new WhatsAppPage(null, null, 5000).Normalized().Take);
        Assert.Equal(7, new WhatsAppPage(null, null, 7).Normalized().Take);

        var half = new WhatsAppPage(At, null, 10).Normalized();
        Assert.Null(half.BeforeUtc);
        Assert.Null(half.BeforeId);
        var whole = new WhatsAppPage(At, MessageId, 10).Normalized();
        Assert.Equal(At, whole.BeforeUtc);
        Assert.Equal(MessageId, whole.BeforeId);
        var filter = new WhatsAppMessageListFilter(WhatsAppMessageDirection.Outbound, true, At);
        var filtered = new WhatsAppPage(null, null, 9999) { MessageFilter = filter }.Normalized();
        Assert.Equal(filter, filtered.MessageFilter);
        Assert.Equal(WhatsAppPage.MaximumTake, filtered.Take);
    }

    [Fact]
    public async Task OnlyStaffAndAutomationReadAndTheStoreIsAskedForANormalizedPage()
    {
        var reads = new RecordingReads();
        var read = new ReadCaseWhatsApp(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.CountAsync(principal, CaseId, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.LinkedAsync(principal, CaseId, null, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.FromContactAsync(principal, CaseId, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.CountAsync(staff, Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.FromContactAsync(staff, Guid.Empty, null, null, CancellationToken.None));
        Assert.Null(reads.Page);

        Assert.Equal(3, await read.CountAsync(staff, CaseId, CancellationToken.None));
        await read.LinkedAsync(staff, CaseId, new WhatsAppPage(null, null, 9999), CancellationToken.None);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Page!.Take);
        await read.FromContactAsync(staff, CaseId, null, null, CancellationToken.None);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Page.Take);
        Assert.Null(reads.Filter!.Text);
        Assert.Null(reads.Filter.SinceUtc);

        await read.FromContactAsync(
            staff, CaseId, new WhatsAppContactFeedFilter(At, "  AB12  ", CaseId), null, CancellationToken.None);
        Assert.Equal(At, reads.Filter!.SinceUtc);
        Assert.Equal("AB12", reads.Filter.Text);
        Assert.Equal(CaseId, reads.Filter.NotOnCaseId);
        Assert.Null(reads.Filter.Registration);

        await read.FromContactAsync(
            staff, CaseId, new WhatsAppContactFeedFilter(null, "  ", null, "  ab12 cde  "), null, CancellationToken.None);
        Assert.Null(reads.Filter!.Text);
        Assert.Equal("ab12 cde", reads.Filter.Registration);
        await read.FromContactAsync(
            staff, CaseId, new WhatsAppContactFeedFilter(null, null, null, new string('x', 500)), null, CancellationToken.None);
        Assert.Equal(WhatsAppChatQuery.MaximumSearchLength, reads.Filter!.Registration!.Length);
    }

    [Fact]
    public async Task ACasesContactsAreReadOnlyForStaffAndAutomationAndNeedACase()
    {
        var read = new ReadCaseWhatsApp(new RecordingReads());
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var contact = Assert.Single(await read.ContactsAsync(staff, CaseId, CancellationToken.None));
        Assert.Equal("principal", contact.Role);
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.ContactsAsync(ActionActor.Principal(Guid.NewGuid()), CaseId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.ContactsAsync(staff, Guid.Empty, CancellationToken.None));
    }

    [Fact]
    public async Task APagesDetailsAreReadOnlyForStaffAndAutomation()
    {
        var reads = new RecordingReads();
        var read = new ReadCaseWhatsApp(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.DetailsAsync(ActionActor.Principal(Guid.NewGuid()), [], CancellationToken.None));
        Assert.Equal(0, reads.DetailReads);

        await read.DetailsAsync(staff, [], CancellationToken.None);
        Assert.Equal(1, reads.DetailReads);
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => read.DetailsAsync(staff, null!, CancellationToken.None));
        Assert.Equal(1, reads.DetailReads);
    }

    [Theory]
    [InlineData("Private", true)]
    [InlineData("CE internal", true)]
    [InlineData("Business", false)]
    [InlineData("private", false)]
    [InlineData(null, false)]
    public void OnlyPrivateAndCeInternalChatsAreHiddenFromTheDefaultList(string? category, bool hidden) =>
        Assert.Equal(hidden, WhatsAppAuditCategories.HiddenByDefault(category));

    [Fact]
    public async Task AFileOpensWithItsTypeOrAGenericOneAndNothingKeptReadsAsNothing()
    {
        var reads = new RecordingReads { Media = new("whatsapp-staging/" + new string('A', 64), "image/jpeg", "plate.jpg") };
        var staging = new RecordingStaging { Content = "bytes"u8.ToArray() };
        var open = new ReadWhatsAppMedia(reads, staging);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => open.ExecuteAsync(ActionActor.Principal(Guid.NewGuid()), MessageId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => open.ExecuteAsync(staff, Guid.Empty, CancellationToken.None));

        var file = await open.ExecuteAsync(staff, MessageId, CancellationToken.None);
        Assert.Equal("image/jpeg", file!.ContentType);
        Assert.Equal("plate.jpg", file.FileName);
        Assert.Equal("bytes"u8.ToArray(), file.Content.ToArray());

        reads.Media = new(reads.Media!.StorageKey, " ", null);
        Assert.Equal(ReadWhatsAppMedia.FallbackContentType, (await open.ExecuteAsync(staff, MessageId, CancellationToken.None))!.ContentType);

        staging.Content = null;
        Assert.Null(await open.ExecuteAsync(staff, MessageId, CancellationToken.None));
        reads.Media = null;
        Assert.Null(await open.ExecuteAsync(staff, MessageId, CancellationToken.None));
    }

    [Fact]
    public async Task AMessagesSmallPictureOpensAsAJpegForStaffAndReadsAsNothingWithoutOne()
    {
        var reads = new RecordingReads { Thumbnail = "bytes"u8.ToArray() };
        var open = new ReadWhatsAppMedia(reads, new RecordingStaging());
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => open.ThumbnailAsync(ActionActor.Principal(Guid.NewGuid()), MessageId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => open.ThumbnailAsync(staff, Guid.Empty, CancellationToken.None));

        var picture = await open.ThumbnailAsync(staff, MessageId, CancellationToken.None);
        Assert.Equal("image/jpeg", picture!.ContentType);
        Assert.Null(picture.FileName);
        Assert.Equal("bytes"u8.ToArray(), picture.Content.ToArray());

        reads.Thumbnail = null;
        Assert.Null(await open.ThumbnailAsync(staff, MessageId, CancellationToken.None));
    }

    [Fact]
    public async Task AWindowIsAskedForFiveEitherSideByDefaultAtMostTwentyAndNeedsItsMessage()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.WindowAsync(ActionActor.Principal(Guid.NewGuid()), MessageId, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.WindowAsync(staff, Guid.Empty, null, null, CancellationToken.None));
        Assert.Null(reads.Window);

        await read.WindowAsync(staff, MessageId, null, null, CancellationToken.None);
        Assert.Equal((5, 5), reads.Window);
        await read.WindowAsync(staff, MessageId, 500, -3, CancellationToken.None);
        Assert.Equal((20, 0), reads.Window);
        await read.WindowAsync(staff, MessageId, 0, 7, CancellationToken.None);
        Assert.Equal((0, 7), reads.Window);
    }

    [Fact]
    public async Task TheUndecidedListingIsAskedForANormalizedPageAndCutsOffAtTheRulesLookBack()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.UndecidedAsync(ActionActor.Principal(Guid.NewGuid()), null, At, CancellationToken.None));
        Assert.Null(reads.NotRetainedAfter);

        await read.UndecidedAsync(staff, null, At, CancellationToken.None);
        Assert.Equal(At - ReadWhatsAppChats.YieldToAssociationFor, reads.NotRetainedAfter);
        Assert.Equal(
            WhatsAppBurstIntake.FileWait + WhatsAppCaseAssociationPolicy.RecentWindowOverlap,
            ReadWhatsAppChats.YieldToAssociationFor);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Page!.Take);
        var page = new WhatsAppPage(At, MessageId, 9999)
        {
            MessageFilter = new(WhatsAppMessageDirection.Outbound, true, At)
        };
        await read.UndecidedAsync(staff, page, At, CancellationToken.None);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Page.Take);
        Assert.Equal(MessageId, reads.Page.BeforeId);
        Assert.Null(reads.Page.MessageFilter);
    }

    [Fact]
    public async Task TheListingByWhenAMessageWasKeptTakesItsWindowAPageAndTheMessageFilter()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.RetainedAsync(ActionActor.Principal(Guid.NewGuid()), null, At, null, CancellationToken.None));
        Assert.Null(reads.RetainedAfter);

        await read.RetainedAsync(staff, null, At, null, CancellationToken.None);
        Assert.Equal(At, reads.RetainedAfter);
        Assert.Null(reads.RetainedUntil);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Page!.Take);

        var page = new WhatsAppPage(At, MessageId, 9999)
        {
            MessageFilter = new(WhatsAppMessageDirection.Inbound, true, At)
        };
        await read.RetainedAsync(staff, page, At, At.AddHours(1), CancellationToken.None);
        Assert.Equal(At, reads.RetainedAfter);
        Assert.Equal(At.AddHours(1), reads.RetainedUntil);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Page.Take);
        Assert.Equal(MessageId, reads.Page.BeforeId);
        Assert.Equal(page.MessageFilter, reads.Page.MessageFilter);
    }

    [Fact]
    public async Task TheChatListIsAskedForANormalizedQueryAndAThreadNeedsItsChat()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.ListAsync(principal, null, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.ThreadAsync(principal, MessageId, null, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.SearchAsync(principal, "plate", null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.ThreadAsync(staff, Guid.Empty, null, CancellationToken.None));
        Assert.Null(reads.Chats);

        await read.ListAsync(staff, new(WhatsAppChatScope.Groups, "  oakwood  ", -4, 9999), CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.Groups, reads.Chats!.Scope);
        Assert.Equal("oakwood", reads.Chats.Search);
        Assert.Equal(0, reads.Chats.Skip);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Chats.Take);
        await read.ListAsync(
            staff, new(WhatsAppChatScope.Unread, null, 0, 10, WhatsAppContactFilter.NoContact, "  Business "), CancellationToken.None);
        Assert.Equal(WhatsAppContactFilter.NoContact, reads.Chats.Contact);
        Assert.Equal("Business", reads.Chats.AuditSeedCategory);
        await read.ListAsync(staff, null, CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.All, reads.Chats.Scope);
        Assert.Equal(WhatsAppContactFilter.Any, reads.Chats.Contact);
        Assert.Null(reads.Chats.Search);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Chats.Take);

        Assert.Null(await read.ThreadAsync(staff, MessageId, null, CancellationToken.None));
        Assert.Null(reads.Page);
    }

    [Fact]
    public async Task TheChatCountIsAskedForANormalizedQueryWithoutThePageAndNeedsStaff()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.CountChatsAsync(principal, null, CancellationToken.None));
        Assert.Null(reads.Counted);
        Assert.Null(reads.Chats);

        Assert.Equal(7, await read.CountChatsAsync(
            staff, new(WhatsAppChatScope.Unread, "  oakwood  ", -4, 0, WhatsAppContactFilter.NoContact, "  Business "),
            CancellationToken.None));
        Assert.Equal(WhatsAppChatScope.Unread, reads.Counted!.Scope);
        Assert.Equal("oakwood", reads.Counted.Search);
        Assert.Equal(0, reads.Counted.Skip);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Counted.Take);
        Assert.Equal(WhatsAppContactFilter.NoContact, reads.Counted.Contact);
        Assert.Equal("Business", reads.Counted.AuditSeedCategory);
        // The count reads no page.
        Assert.Null(reads.Chats);
    }

    [Fact]
    public async Task TheSuggestedLinksListRequiresStaffAndNormalizesQueryToSuggestedLinksScope()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.ListSuggestedLinksAsync(principal, null, CancellationToken.None));
        Assert.Null(reads.SuggestedLinks);

        await read.ListSuggestedLinksAsync(
            staff,
            new(WhatsAppChatScope.Groups, "  oakwood  ", -5, 9999, WhatsAppContactFilter.Repairer, "  All "),
            CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.SuggestedLinks, reads.SuggestedLinks!.Scope);
        Assert.Equal("oakwood", reads.SuggestedLinks.Search);
        Assert.Equal(0, reads.SuggestedLinks.Skip);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.SuggestedLinks.Take);
        Assert.Equal(WhatsAppContactFilter.Repairer, reads.SuggestedLinks.Contact);
        Assert.Equal("All", reads.SuggestedLinks.AuditSeedCategory);

        await read.ListSuggestedLinksAsync(staff, null, CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.SuggestedLinks, reads.SuggestedLinks.Scope);
        Assert.Equal(WhatsAppContactFilter.Any, reads.SuggestedLinks.Contact);
        Assert.Null(reads.SuggestedLinks.Search);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.SuggestedLinks.Take);
    }

    [Fact]
    public async Task OnlyAdministratorsSetAChatsFileIntake()
    {
        var commands = new RecordingCommands();
        var set = new SetWhatsAppChatFileIntake(commands, new FixedTimeProvider(At));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => set.ExecuteAsync(new(staff, CaseId, true, 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, Guid.Empty, true, 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, CaseId, true, -1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, CaseId, true, 1, "  "), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, CaseId, true, 1, new string('k', 101)), CancellationToken.None));
        Assert.Null(commands.Change);

        await set.ExecuteAsync(new(administrator, CaseId, null, 3, " key "), CancellationToken.None);
        Assert.Equal("key", commands.Change!.OperationKey);
        Assert.Null(commands.Change.Collect);
        Assert.Equal(At, commands.ChangedAt);
    }

    [Fact]
    public async Task EveryMemberOfStaffAndTheAutomationActorSetAChatsCategory()
    {
        var categories = new RecordingCategories();
        var set = new SetWhatsAppChatCategory(categories, new FixedTimeProvider(At));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => set.ExecuteAsync(new(ActionActor.SystemWorker("worker"), CaseId, "Private", 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, Guid.Empty, "Private", 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, CaseId, "Private", -1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, CaseId, "Private", 1, "  "), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, CaseId, "Private", 1, new string('k', 101)), CancellationToken.None));
        // "All" asks a list for every chat; it is not a category a chat can have.
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, CaseId, WhatsAppAuditCategories.All, 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, CaseId, "Personal", 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(staff, CaseId, "", 1, "k"), CancellationToken.None));
        Assert.Null(categories.Change);

        await set.ExecuteAsync(new(staff, CaseId, " ce INTERNAL ", 3, " key "), CancellationToken.None);
        Assert.Equal(WhatsAppAuditCategories.CeInternal, categories.Change!.Category);
        Assert.Equal("key", categories.Change.OperationKey);
        Assert.Equal(At, categories.ChangedAt);

        await set.ExecuteAsync(new(ActionActor.Automation("grant-1"), CaseId, "private", 4, "key-2"), CancellationToken.None);
        Assert.Equal(WhatsAppAuditCategories.Private, categories.Change!.Category);
        Assert.Equal(ActorKind.Automation, categories.Change.Actor.Kind);
    }

    [Fact]
    public async Task ABlankSearchFindsNothingWithoutAskingTheStoreAndALongOneIsCut()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        Assert.Empty(await read.SearchAsync(staff, "   ", null, CancellationToken.None));
        Assert.Empty(await read.SearchAsync(staff, null, null, CancellationToken.None));
        Assert.Null(reads.Searched);

        await read.SearchAsync(staff, new string('x', 500), null, CancellationToken.None);
        Assert.Equal(WhatsAppChatQuery.MaximumSearchLength, reads.Searched!.Length);
    }

    [Fact]
    public async Task TheOverviewIsReadInOfficeDaysOverSevenDaysWithTodayIncluded()
    {
        var reads = new RecordingReads();
        var chats = new ReadWhatsAppChats(reads);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            chats.OverviewAsync(ActionActor.Principal(Guid.NewGuid()), At, CancellationToken.None));
        Assert.Null(reads.Overview);

        // 00:30 on 7 May in the office is still 6 May in UTC.
        await chats.OverviewAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            new DateTimeOffset(2031, 5, 6, 23, 30, 0, TimeSpan.Zero),
            CancellationToken.None);
        Assert.Equal(new DateTimeOffset(2031, 5, 6, 23, 0, 0, TimeSpan.Zero), reads.Overview!.Value.Today);
        Assert.Equal(new DateTimeOffset(2031, 4, 30, 23, 0, 0, TimeSpan.Zero), reads.Overview.Value.Period);
    }

    [Fact]
    public void ASetOfPicturesIsOneSendersOnOneDayWithTheSameCasesAndNoWordsAfterTheFirst()
    {
        var first = new WhatsAppPictureSetPart(true, "me", At, true, "Undecided", [CaseId]);
        var next = first with { TimestampUtc = At + WhatsAppBurstIntake.Gap, CarriesWords = false };

        Assert.True(WhatsAppPictureSets.Continues(first, first, next, 1));
        Assert.False(WhatsAppPictureSets.Continues(first, first, next, WhatsAppPictureSets.MaximumPictures));
        Assert.False(WhatsAppPictureSets.Continues(first with { IsPicture = false }, first, next, 1));
        Assert.False(WhatsAppPictureSets.Continues(first, first, next with { IsPicture = false }, 1));
        Assert.False(WhatsAppPictureSets.Continues(first, first, next with { CarriesWords = true }, 1));
        Assert.False(WhatsAppPictureSets.Continues(first, first, next with { SenderKey = "ce" }, 1));
        Assert.False(WhatsAppPictureSets.Continues(first, first, next with { Decision = "NoCaseNeeded" }, 1));
        Assert.False(WhatsAppPictureSets.Continues(first, first, next with { CaseIds = [] }, 1));
        Assert.False(WhatsAppPictureSets.Continues(
            first, first, next with { TimestampUtc = next.TimestampUtc.AddSeconds(1) }, 1));
        // The gap runs from the last picture of the set, not the first.
        Assert.True(WhatsAppPictureSets.Continues(
            first, next, next with { TimestampUtc = next.TimestampUtc.AddSeconds(1) }, 2));
    }

    [Fact]
    public async Task AContactsChatsNeedAContactAndABlankNameOrNoContactsReadNothing()
    {
        var reads = new RecordingReads();
        var chats = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await Assert.ThrowsAsync<ArgumentException>(() => chats.ForContactAsync(staff, Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => chats.FindForContactAsync(staff, Guid.Empty, "oak", CancellationToken.None));
        Assert.Empty(await chats.FindForContactAsync(staff, Guid.NewGuid(), "  ", CancellationToken.None));
        Assert.Null(reads.FoundBy);
        await chats.FindForContactAsync(staff, Guid.NewGuid(), "  oak  ", CancellationToken.None);
        Assert.Equal("oak", reads.FoundBy);
        await chats.FindForContactAsync(staff, Guid.NewGuid(), new string('x', 300), CancellationToken.None);
        Assert.Equal(WhatsAppChatQuery.MaximumSearchLength, reads.FoundBy!.Length);
        Assert.Empty(await chats.CountConfirmedAsync(staff, [], CancellationToken.None));
        Assert.Equal(0, reads.ContactCounts);
    }

    private sealed class RecordingReads : IWhatsAppReads
    {
        public Task<WhatsAppCaseTarget?> FindCaseByReferenceAsync(string reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<WhatsAppActionTarget>> ReadActionTargetsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => throw new NotSupportedException();

        public WhatsAppPage? Page { get; private set; }
        public WhatsAppChatQuery? Chats { get; private set; }
        public WhatsAppChatQuery? SuggestedLinks { get; private set; }
        public string? Searched { get; private set; }
        public WhatsAppMediaReference? Media { get; set; }

        public Task<WhatsAppChatPage> ListChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken)
        {
            Chats = query;
            return Task.FromResult(new WhatsAppChatPage([], 0));
        }

        public WhatsAppChatQuery? Counted { get; private set; }

        public Task<int> CountChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken)
        {
            Counted = query;
            return Task.FromResult(7);
        }

        public Task<WhatsAppSuggestedLinkPage> ListSuggestedLinksAsync(
            WhatsAppChatQuery query, CancellationToken cancellationToken)
        {
            SuggestedLinks = query;
            return Task.FromResult(new WhatsAppSuggestedLinkPage([], 0));
        }

        public (DateTimeOffset Today, DateTimeOffset Period)? Overview { get; private set; }

        public Task<WhatsAppOverview> ReadOverviewAsync(
            DateTimeOffset todayStartUtc, DateTimeOffset periodStartUtc, CancellationToken cancellationToken)
        {
            Overview = (todayStartUtc, periodStartUtc);
            return Task.FromResult(WhatsAppOverview.NoChats);
        }

        public Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken) =>
            Task.FromResult<WhatsAppChatHeader?>(null);

        public string? FoundBy { get; private set; }
        public int ContactCounts { get; private set; }

        public Task<IReadOnlyList<WhatsAppContactChat>> ListContactChatsAsync(
            Guid organizationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WhatsAppContactChat>>([]);

        public Task<IReadOnlyList<WhatsAppContactChat>> FindChatsForContactAsync(
            Guid organizationId, string text, CancellationToken cancellationToken)
        {
            FoundBy = text;
            return Task.FromResult<IReadOnlyList<WhatsAppContactChat>>([]);
        }

        public Task<IReadOnlyDictionary<Guid, int>> CountConfirmedChatsAsync(
            IReadOnlyList<Guid> organizationIds, CancellationToken cancellationToken)
        {
            ContactCounts++;
            return Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>());
        }

        public (int Before, int After)? Window { get; private set; }

        public Task<WhatsAppMessageWindow?> ReadWindowAsync(
            Guid messageId, int before, int after, CancellationToken cancellationToken)
        {
            Window = (before, after);
            return Task.FromResult<WhatsAppMessageWindow?>(null);
        }

        public Task<IReadOnlyList<WhatsAppThreadMessage>> ListThreadAsync(
            Guid chatId, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppThreadMessage>>([]);
        }

        public Task<IReadOnlyList<WhatsAppMessageRow>> SearchMessagesAsync(
            string text, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Searched = text;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public DateTimeOffset? NotRetainedAfter { get; private set; }

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListUndecidedAsync(
            WhatsAppPage page, DateTimeOffset notRetainedAfterUtc, CancellationToken cancellationToken)
        {
            Page = page;
            NotRetainedAfter = notRetainedAfterUtc;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public DateTimeOffset? RetainedAfter { get; private set; }
        public DateTimeOffset? RetainedUntil { get; private set; }

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListRetainedAsync(
            WhatsAppPage page,
            DateTimeOffset retainedAfterUtc,
            DateTimeOffset? retainedUntilUtc,
            CancellationToken cancellationToken)
        {
            Page = page;
            RetainedAfter = retainedAfterUtc;
            RetainedUntil = retainedUntilUtc;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken) => Task.FromResult(3);

        public Task<IReadOnlyList<WhatsAppCaseContact>> ListCaseContactsAsync(
            Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WhatsAppCaseContact>>([new(Guid.NewGuid(), "Oakwood", "principal")]);

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
            Guid caseId, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public WhatsAppContactFeedFilter? Filter { get; private set; }

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
            Guid organizationId, WhatsAppContactFeedFilter filter, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Filter = filter;
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public int DetailReads { get; private set; }

        public Task<WhatsAppPageDetails> ReadPageDetailsAsync(
            IReadOnlyList<WhatsAppMessageRow> page, CancellationToken cancellationToken)
        {
            DetailReads++;
            return Task.FromResult(new WhatsAppPageDetails(
                new Dictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>>(),
                new Dictionary<Guid, IReadOnlyList<WhatsAppContactChip>>()));
        }

        public Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Media);

        public byte[]? Thumbnail { get; set; }

        public Task<byte[]?> FindThumbnailAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Thumbnail);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingCommands : IWhatsAppChatFileIntake
    {
        public WhatsAppChatFileIntakeChange? Change { get; private set; }
        public DateTimeOffset? ChangedAt { get; private set; }

        public Task<WhatsAppChatFileIntakeResult> SetAsync(
            WhatsAppChatFileIntakeChange change, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Change = change;
            ChangedAt = nowUtc;
            return Task.FromResult(new WhatsAppChatFileIntakeResult(change.Collect, change.ExpectedVersion + 1, false));
        }
    }

    private sealed class RecordingCategories : IWhatsAppChatCategory
    {
        public WhatsAppChatCategoryChange? Change { get; private set; }
        public DateTimeOffset? ChangedAt { get; private set; }

        public Task<WhatsAppChatCategoryResult> SetAsync(
            WhatsAppChatCategoryChange change, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Change = change;
            ChangedAt = nowUtc;
            return Task.FromResult(new WhatsAppChatCategoryResult(change.Category, change.ExpectedVersion + 1, false));
        }
    }

    private sealed class RecordingStaging : IWhatsAppMediaStaging
    {
        public byte[]? Content { get; set; }

        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(Content is null ? default(ReadOnlyMemory<byte>?) : new ReadOnlyMemory<byte>(Content));

        public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken) => Task.FromResult(Content is not null);

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
