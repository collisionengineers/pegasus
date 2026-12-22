using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// Which contact a chat may belong to, what staff may do to the link, and
/// who may do it.
/// </summary>
public sealed class WhatsAppContactLinkingTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid OakwoodId = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid SecondOakwoodId = new("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid RepairerId = new("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid ChatId = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid OtherChatId = new("00000000-0000-0000-0000-0000000000c2");
    private static readonly string[] Members = ["447700900001", "447700900002", "447700900003"];
    private static readonly string[] OwnAndMember = ["447700900123", "447700900001"];
    private static readonly string[] OneMember = ["447700900001"];
    private static readonly string[] NoMembers = [];
    private static readonly string[] StoredFormats = ["+447700900001", "07700 900002"];
    private static readonly string[] NormalizedMembers = ["447700900001", "00447700900002"];
    private static readonly WhatsAppOwnNumbers Own = new("07700 900123".Split(';'));

    [Theory]
    [InlineData("Oakwood Repairs Ltd", "OAKWOODREPAIRS")]
    [InlineData("OAKWOOD  repairs Limited", "OAKWOODREPAIRS")]
    [InlineData("Smith & Jones Ltd", "SMITHANDJONES")]
    [InlineData("Smith and Jones", "SMITHANDJONES")]
    [InlineData("Oakwood Repairs (UK) Ltd", "OAKWOODREPAIRSUK")]
    [InlineData("Collision Engineers - Oakwood", "OAKWOOD")]
    [InlineData("Smith Engineers", "SMITHENGINEERS")]
    [InlineData("  ", "")]
    public void ANameIsComparedByItsLettersWithoutBusinessSuffixes(string name, string key)
    {
        Assert.Equal(key, WhatsAppContactMatcher.NameKey(name));
    }

    [Fact]
    public void AuditedSuggestionsAreOfferedWithTheEvidenceTheAuditFound()
    {
        Assert.Equal(0, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Audit, "audit=contact_details"));
        Assert.Equal(0, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Audit, "audit=mail"));
        Assert.Equal(1, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Audit, "audit=messages"));
        Assert.Equal(2, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Audit, "audit=name_only"));
        Assert.Equal(3, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Audit, "audit=other"));
        Assert.Equal(3, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Audit));
        Assert.Equal(0, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Phone));
        Assert.Equal(2, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.VerifiedBusinessName));
        Assert.Equal(3, WhatsAppLinkEvidence.Rank(WhatsAppLinkEvidence.Staff));
    }

    [Fact]
    public void SuggestedLinksViewRankOrdersLiveEvidenceBeforeAuditEvidence()
    {
        Assert.Equal(0, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Phone, "phone=447700900001"));
        Assert.Equal(1, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.SharedMembers, "shared_members=3"));
        Assert.Equal(2, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.VerifiedBusinessName, "verified_business_name=OAKWOOD"));
        Assert.Equal(2, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Name, "name=OAKWOOD"));
        Assert.Equal(3, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Audit, "audit=contact_details"));
        Assert.Equal(3, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Audit, "audit=mail"));
        Assert.Equal(4, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Audit, "audit=messages"));
        Assert.Equal(5, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Audit, "audit=name_only"));
        Assert.Equal(5, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Audit, "audit=other"));
        Assert.Equal(5, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Audit));
        Assert.Equal(6, WhatsAppLinkEvidence.ViewRank(WhatsAppLinkEvidence.Staff));
    }

    [Fact]
    public void AChatSavedAsAPersonAtAFirmIsKeyedByTheFirmThenByTheWholeName()
    {
        var person = WhatsAppContactMatcher.ChatNameKeys("Paul Mandy (Oakwood Repairs)");
        Assert.Equal(2, person.Count);
        Assert.Equal("OAKWOODREPAIRS", person[0]);
        Assert.Equal("PAULMANDYOAKWOODREPAIRS", person[1]);
        Assert.Equal("OAKWOODREPAIRSUK", Assert.Single(WhatsAppContactMatcher.ChatNameKeys("Oakwood Repairs (UK) Ltd")));
        Assert.Empty(WhatsAppContactMatcher.ChatNameKeys("  "));
    }

    [Fact]
    public void AContactWithBracketsInItsNameIsStillFoundByItsWholeName()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs (UK) Ltd", null, ContactRole.Repairer);

        var found = WhatsAppContactMatcher.Suggest(
            Input(chats: [Chat(ChatId, "Oakwood Repairs UK", true, null, NoMembers)], contacts: [oakwood]), Own);

        Assert.Equal(OakwoodId, Assert.Single(found).OrganizationId);
    }

    [Fact]
    public void ANumberThatIsTheContactsOwnSuggestsItFromAOneToOneChatOrAGroup()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs", "01234 567890", ContactRole.Repairer);
        var oneToOne = Chat(ChatId, "Someone", isGroup: false, counterparty: "441234567890", NoMembers);
        var group = Chat(OtherChatId, "Another", isGroup: true, null, ["441234567890", "447700900001"]);

        var suggestions = WhatsAppContactMatcher.Suggest(
            Input(chats: [oneToOne, group], contacts: [oakwood]), WhatsAppOwnNumbers.None);

        Assert.Equal(2, suggestions.Count);
        Assert.All(suggestions, item => Assert.Equal(OakwoodId, item.OrganizationId));
        Assert.All(suggestions, item => Assert.Equal(WhatsAppLinkEvidence.Phone, item.EvidenceKind));
        Assert.Equal("phone=441234567890", suggestions[0].EvidenceSummary);
    }

    [Fact]
    public void ACollisionEngineersNumberIsNoEvidenceAndNeitherIsAnEmptyOne()
    {
        var staffPhone = Contact(OakwoodId, "Oakwood Repairs", "07700 900123", ContactRole.Repairer);
        var noPhone = Contact(SecondOakwoodId, "Someone Else", null, ContactRole.Repairer);
        var group = Chat(ChatId, "Group", isGroup: true, null, OwnAndMember);

        Assert.Empty(WhatsAppContactMatcher.Suggest(Input(chats: [group], contacts: [staffPhone, noPhone]), Own));
        Assert.Single(WhatsAppContactMatcher.Suggest(Input(chats: [group], contacts: [staffPhone, noPhone]), WhatsAppOwnNumbers.None));
    }

    [Fact]
    public void ANumberTwoContactsShareSuggestsBothButANameTwoContactsShareSuggestsNeither()
    {
        var first = Contact(OakwoodId, "Oakwood Repairs", "01234 567890", ContactRole.Repairer);
        var second = Contact(SecondOakwoodId, "Oakwood Repairs Ltd", "01234 567890", ContactRole.ClaimSource);
        var named = Chat(ChatId, "Oakwood Repairs", isGroup: true, null, NoMembers);
        var dialled = Chat(OtherChatId, "Anyone", isGroup: false, "441234567890", NoMembers);

        var byName = WhatsAppContactMatcher.Suggest(Input(chats: [named], contacts: [first, second]), Own);
        var byPhone = WhatsAppContactMatcher.Suggest(Input(chats: [dialled], contacts: [first, second]), Own);

        Assert.Empty(byName);
        Assert.Equal(2, byPhone.Count);
    }

    [Fact]
    public void AChatNamedAsExactlyOneContactSuggestsItAndAShortNameSuggestsNothing()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs Ltd", null, ContactRole.Repairer);
        var short3 = Contact(RepairerId, "AB", null, ContactRole.Repairer);

        var found = WhatsAppContactMatcher.Suggest(
            Input(chats: [Chat(ChatId, "Paul Mandy (Oakwood Repairs)", true, null, NoMembers), Chat(OtherChatId, "AB", true, null, NoMembers)],
                contacts: [oakwood, short3]),
            Own);

        var only = Assert.Single(found);
        Assert.Equal((ChatId, OakwoodId, WhatsAppLinkEvidence.Name), (only.ChatId, only.OrganizationId, only.EvidenceKind));
    }

    [Fact]
    public void TwoMembersAContactsConfirmedChatAlsoHasSuggestTheContactButOneDoesNot()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs", null, ContactRole.Repairer);
        var confirmedMembers = new Dictionary<Guid, IReadOnlySet<string>>
        {
            [OakwoodId] = new HashSet<string>(Members, StringComparer.Ordinal)
        };
        var twoShared = Chat(ChatId, "New group", true, null, ["447700900001", "447700900002", "447700900099"]);
        var oneShared = Chat(OtherChatId, "Other group", true, null, OneMember);

        var suggestions = WhatsAppContactMatcher.Suggest(
            Input(chats: [twoShared, oneShared], contacts: [oakwood], confirmedMembers: confirmedMembers), Own);

        var only = Assert.Single(suggestions);
        Assert.Equal(ChatId, only.ChatId);
        Assert.Equal(WhatsAppLinkEvidence.SharedMembers, only.EvidenceKind);
        Assert.Equal("shared_members=2", only.EvidenceSummary);
    }

    [Fact]
    public void SharedMembersAreCountedWhateverFormatTheStoredNumbersAreIn()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs", null, ContactRole.Repairer);
        var confirmedMembers = new Dictionary<Guid, IReadOnlySet<string>>
        {
            [OakwoodId] = new HashSet<string>(StoredFormats, StringComparer.Ordinal)
        };
        var chat = Chat(ChatId, "New group", true, null, NormalizedMembers);

        var only = Assert.Single(WhatsAppContactMatcher.Suggest(
            Input(chats: [chat], contacts: [oakwood], confirmedMembers: confirmedMembers), Own));

        Assert.Equal("shared_members=2", only.EvidenceSummary);
    }

    [Fact]
    public void TheStrongestEvidenceForAContactIsTheOneKept()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs", "01234 567890", ContactRole.Repairer);
        var chat = Chat(ChatId, "Oakwood Repairs", true, null, ["441234567890"]);

        var only = Assert.Single(WhatsAppContactMatcher.Suggest(Input(chats: [chat], contacts: [oakwood]), Own));

        Assert.Equal(WhatsAppLinkEvidence.Phone, only.EvidenceKind);
    }

    [Fact]
    public void AnExistingLinkInAnyStateIsNotSuggestedAgainAndAConfirmedTypeIsNotOfferedASecondContact()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs", "01234 567890", ContactRole.Repairer);
        var secondRepairer = Contact(SecondOakwoodId, "Other Repairs", "01234 567891", ContactRole.Repairer);
        var principal = Contact(RepairerId, "A Principal", "01234 567892", ContactRole.Principal);
        var chat = Chat(ChatId, "Anyone", true, null, ["441234567890", "441234567891", "441234567892"]);

        var dismissedOnly = WhatsAppContactMatcher.Suggest(
            Input(chats: [chat], contacts: [oakwood], links: [(ChatId, OakwoodId)]), Own);
        var repairerConfirmed = WhatsAppContactMatcher.Suggest(
            Input(
                chats: [chat],
                contacts: [oakwood, secondRepairer, principal],
                links: [(ChatId, OakwoodId)],
                confirmedRoles: new Dictionary<Guid, IReadOnlySet<ContactRole>>
                {
                    [ChatId] = new HashSet<ContactRole> { ContactRole.Repairer }
                }),
            Own);

        Assert.Empty(dismissedOnly);
        var only = Assert.Single(repairerConfirmed);
        Assert.Equal(RepairerId, only.OrganizationId);
    }

    [Fact]
    public void DirectChatVerifiedBusinessNameSuggestsOneUniqueActiveContactAndHoldsGroupsAndConflicts()
    {
        var oakwood = Contact(OakwoodId, "Oakwood Repairs Ltd", "01234 567890", ContactRole.Repairer);
        var other = Contact(RepairerId, "Riverdale Bodyshop", "01234 567899", ContactRole.ClaimSource);
        var secondOakwood = Contact(SecondOakwoodId, "Oakwood Repairs Limited", null, ContactRole.ClaimSource);

        // Direct chat with a person's display name and a unique verified business name suggests Oakwood.
        var direct = Chat(ChatId, "Paul Mandy", isGroup: false, counterparty: "447700900555", NoMembers, verifiedBusinessName: "Oakwood Repairs");
        var directMatch = Assert.Single(WhatsAppContactMatcher.Suggest(Input(chats: [direct], contacts: [oakwood, other]), Own));
        Assert.Equal(OakwoodId, directMatch.OrganizationId);
        Assert.Equal(WhatsAppLinkEvidence.VerifiedBusinessName, directMatch.EvidenceKind);
        Assert.Equal("verified_business_name=OAKWOODREPAIRS", directMatch.EvidenceSummary);

        // Group chat never uses VerifiedBusinessName (direct chats only).
        var group = Chat(ChatId, "Workshop Group", isGroup: true, counterparty: null, NoMembers, verifiedBusinessName: "Oakwood Repairs");
        Assert.Empty(WhatsAppContactMatcher.Suggest(Input(chats: [group], contacts: [oakwood]), Own));

        // Ambiguous verified business name (two active contacts share NameKey) suggests neither.
        Assert.Empty(WhatsAppContactMatcher.Suggest(Input(chats: [direct], contacts: [oakwood, secondOakwood]), Own));

        // Conflict with phone match is held: phone match stays, conflicting verified business name is not offered.
        var phoneConflict = Chat(ChatId, "Paul Mandy", isGroup: false, counterparty: "441234567899", NoMembers, verifiedBusinessName: "Oakwood Repairs");
        var phoneOnly = Assert.Single(WhatsAppContactMatcher.Suggest(Input(chats: [phoneConflict], contacts: [oakwood, other]), Own));
        Assert.Equal(RepairerId, phoneOnly.OrganizationId);
        Assert.Equal(WhatsAppLinkEvidence.Phone, phoneOnly.EvidenceKind);

        // Conflict with chat display name is held: display name match stays, conflicting verified business name is not offered.
        var nameConflict = Chat(ChatId, "Riverdale Bodyshop", isGroup: false, counterparty: "447700900555", NoMembers, verifiedBusinessName: "Oakwood Repairs");
        var nameOnly = Assert.Single(WhatsAppContactMatcher.Suggest(Input(chats: [nameConflict], contacts: [oakwood, other]), Own));
        Assert.Equal(RepairerId, nameOnly.OrganizationId);
        Assert.Equal(WhatsAppLinkEvidence.Name, nameOnly.EvidenceKind);

        // Agreement with phone keeps stronger phone evidence.
        var phoneAgrees = Chat(ChatId, "Paul Mandy", isGroup: false, counterparty: "441234567890", NoMembers, verifiedBusinessName: "Oakwood Repairs");
        var phoneWins = Assert.Single(WhatsAppContactMatcher.Suggest(Input(chats: [phoneAgrees], contacts: [oakwood]), Own));
        Assert.Equal(WhatsAppLinkEvidence.Phone, phoneWins.EvidenceKind);

        // Dismissed pair is never suggested again; own number direct chat suggests nothing.
        Assert.Empty(WhatsAppContactMatcher.Suggest(Input(chats: [direct], contacts: [oakwood], links: [(ChatId, OakwoodId)]), Own));
        var ownDirect = Chat(ChatId, "CE Desk", isGroup: false, counterparty: "447700900123", NoMembers, verifiedBusinessName: "Oakwood Repairs");
        Assert.Empty(WhatsAppContactMatcher.Suggest(Input(chats: [ownDirect], contacts: [oakwood]), Own));
    }

    [Theory]
    [InlineData(null, WhatsAppLinkAction.Confirm, WhatsAppLinkStates.Confirmed)]
    [InlineData(WhatsAppLinkStates.Suggested, WhatsAppLinkAction.Confirm, WhatsAppLinkStates.Confirmed)]
    [InlineData(WhatsAppLinkStates.Dismissed, WhatsAppLinkAction.Confirm, WhatsAppLinkStates.Confirmed)]
    [InlineData(WhatsAppLinkStates.Confirmed, WhatsAppLinkAction.Confirm, null)]
    [InlineData(WhatsAppLinkStates.Suggested, WhatsAppLinkAction.Dismiss, WhatsAppLinkStates.Dismissed)]
    [InlineData(WhatsAppLinkStates.Confirmed, WhatsAppLinkAction.Dismiss, null)]
    [InlineData(WhatsAppLinkStates.Dismissed, WhatsAppLinkAction.Dismiss, null)]
    [InlineData(null, WhatsAppLinkAction.Dismiss, null)]
    [InlineData(WhatsAppLinkStates.Confirmed, WhatsAppLinkAction.Unlink, WhatsAppLinkStates.Dismissed)]
    [InlineData(WhatsAppLinkStates.Suggested, WhatsAppLinkAction.Unlink, null)]
    [InlineData(WhatsAppLinkStates.Suggested, WhatsAppLinkAction.SetNote, WhatsAppLinkStates.Suggested)]
    [InlineData(WhatsAppLinkStates.Confirmed, WhatsAppLinkAction.SetNote, WhatsAppLinkStates.Confirmed)]
    [InlineData(null, WhatsAppLinkAction.SetNote, null)]
    public void EachActionMovesALinkOnlyWhereItMay(string? current, WhatsAppLinkAction action, string? expected)
    {
        Assert.Equal(expected, WhatsAppLinkRules.Next(current, action));
    }

    [Fact]
    public async Task EveryStaffRoleMayDecideALinkAndTheAutomationActorMayNot()
    {
        var store = new RecordingLinks();
        var decide = new DecideWhatsAppChatContactLink(store, new FixedTimeProvider(Now));
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var engineer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var user = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var automation = ActionActor.Automation("connector");

        // The Automation Actor decides nothing and reads no link version.
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => decide.ExecuteAsync(Decision(automation, "key-0"), CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => decide.ReadLinkVersionsAsync(automation, ChatId, CancellationToken.None));
        Assert.Null(store.Decided);
        Assert.Null(store.VersionsChatId);

        await Assert.ThrowsAsync<ArgumentException>(
            () => decide.ExecuteAsync(Decision(administrator, " "), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => decide.ExecuteAsync(Decision(administrator, new string('k', 101)), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => decide.ExecuteAsync(
                Decision(administrator, "key-2", WhatsAppLinkAction.SetNote), CancellationToken.None));

        await decide.ExecuteAsync(Decision(administrator, " key-3 ", note: "  handler at the firm  "), CancellationToken.None);
        Assert.Equal("key-3", store.Decided!.OperationKey);
        Assert.Equal("handler at the firm", store.Decided.Note);
        Assert.Equal(Now, store.DecidedAt);

        await decide.ExecuteAsync(Decision(administrator, "key-4", WhatsAppLinkAction.SetNote, note: "   "), CancellationToken.None);
        Assert.Equal(string.Empty, store.Decided.Note);

        // A User, an Engineer and an Administrator each decide and read the link versions.
        var index = 5;
        foreach (var staff in new[] { user, engineer, administrator })
        {
            var key = $"key-{index}";
            await decide.ExecuteAsync(Decision(staff, key), CancellationToken.None);
            Assert.Equal(staff, store.Decided!.Actor);
            Assert.Equal(key, store.Decided.OperationKey);

            var versions = await decide.ReadLinkVersionsAsync(staff, ChatId, CancellationToken.None);
            Assert.Same(store.Versions, versions);
            Assert.Equal(ChatId, store.VersionsChatId);
            index++;
        }
    }

    [Fact]
    public async Task APassRecordsAtMost500SuggestionsAndNothingWhenThereAreNone()
    {
        var store = new RecordingLinks();
        var pass = new SuggestWhatsAppContactLinks(store, WhatsAppOwnNumbers.None, new FixedTimeProvider(Now));
        Assert.Equal(0, await pass.ExecuteAsync(CancellationToken.None));
        Assert.Null(store.AddedSuggestions);

        var contact = Contact(OakwoodId, "Oakwood Repairs", "01234 567890", ContactRole.Repairer);
        store.Input = Input(
            chats: [.. Enumerable.Range(0, SuggestWhatsAppContactLinks.MaximumPerPass + 20)
                .Select(index => Chat(Guid.NewGuid(), "Chat " + index.ToString(System.Globalization.CultureInfo.InvariantCulture), false, "441234567890", NoMembers))],
            contacts: [contact]);

        Assert.Equal(SuggestWhatsAppContactLinks.MaximumPerPass, await pass.ExecuteAsync(CancellationToken.None));
        Assert.Equal(SuggestWhatsAppContactLinks.MaximumPerPass, store.AddedSuggestions!.Count);
    }

    private static WhatsAppLinkDecision Decision(
        ActionActor actor,
        string key,
        WhatsAppLinkAction action = WhatsAppLinkAction.Confirm,
        string? note = null) =>
        new(actor, ChatId, OakwoodId, action, null, note, key);

    private static WhatsAppChatFacts Chat(
        Guid id,
        string name,
        bool isGroup,
        string? counterparty,
        IReadOnlyList<string> members,
        string? verifiedBusinessName = null) =>
        new(id, name, isGroup, counterparty, members, verifiedBusinessName);

    private static WhatsAppContactFacts Contact(Guid id, string name, string? telephone, ContactRole role) =>
        new(id, name, telephone, role);

    private static WhatsAppLinkingInput Input(
        IReadOnlyList<WhatsAppChatFacts> chats,
        IReadOnlyList<WhatsAppContactFacts> contacts,
        IReadOnlyList<(Guid, Guid)>? links = null,
        IReadOnlyDictionary<Guid, IReadOnlySet<ContactRole>>? confirmedRoles = null,
        IReadOnlyDictionary<Guid, IReadOnlySet<string>>? confirmedMembers = null) =>
        new(
            chats,
            contacts,
            new HashSet<(Guid, Guid)>(links ?? []),
            confirmedRoles ?? new Dictionary<Guid, IReadOnlySet<ContactRole>>(),
            confirmedMembers ?? new Dictionary<Guid, IReadOnlySet<string>>());

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingLinks : IWhatsAppContactLinks
    {
        public WhatsAppLinkingInput Input { get; set; } = WhatsAppContactLinkingTests.Input([], []);
        public WhatsAppLinkDecision? Decided { get; private set; }
        public DateTimeOffset? DecidedAt { get; private set; }
        public IReadOnlyList<WhatsAppSuggestion>? AddedSuggestions { get; private set; }
        public Guid? VersionsChatId { get; private set; }
        public Dictionary<Guid, long> Versions { get; } = [];

        public Task<WhatsAppLinkingInput> ReadLinkingInputAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Input);

        public Task<IReadOnlyDictionary<Guid, long>> ReadLinkVersionsAsync(Guid chatId, CancellationToken cancellationToken)
        {
            VersionsChatId = chatId;
            return Task.FromResult<IReadOnlyDictionary<Guid, long>>(Versions);
        }

        public Task<int> AddSuggestionsAsync(
            IReadOnlyList<WhatsAppSuggestion> suggestions, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            AddedSuggestions = suggestions;
            return Task.FromResult(suggestions.Count);
        }

        public Task<WhatsAppLinkDecisionResult> DecideAsync(
            WhatsAppLinkDecision decision, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Decided = decision;
            DecidedAt = nowUtc;
            return Task.FromResult(new WhatsAppLinkDecisionResult(Guid.NewGuid(), WhatsAppLinkStates.Confirmed, 1, false));
        }
    }
}
