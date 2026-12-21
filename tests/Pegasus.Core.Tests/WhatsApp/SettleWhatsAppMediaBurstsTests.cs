using System.Security.Cryptography;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>Quiet bursts from chats whose files Pegasus wants are filed as one intake submission.</summary>
public sealed class SettleWhatsAppMediaBurstsTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid ChatId = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid CaseA = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid CaseB = new("00000000-0000-0000-0000-00000000000b");
    private static readonly byte[] Bytes = [1, 2, 3];

    [Fact]
    public void ABurstFilesToTheOneCaseEveryMessageOfItIsLinkedToAndToNoneOtherwise()
    {
        Assert.Equal(CaseA, WhatsAppBurstIntake.DeclaredCase([[CaseA], [CaseA, CaseA]]));
        Assert.Equal(CaseA, WhatsAppBurstIntake.DeclaredCase([[CaseA, CaseB], [CaseA]]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[CaseA, CaseB], [CaseA, CaseB]]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[CaseA], [CaseB]]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[CaseA], []]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([[], []]));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([]));
    }

    [Fact]
    public void TheBurstsTokensAreNamedByItsFirstMessageAndFollowTheGroupMemberShape()
    {
        var first = new Guid("00000000-0000-0000-0000-0000000000f1");

        Assert.Equal("wa-" + first.ToString("N"), WhatsAppBurstIntake.GroupToken(first));
        Assert.Equal(WhatsAppBurstIntake.GroupToken(first), WhatsAppBurstIntake.MemberToken(first, 0));
        Assert.Equal(WhatsAppBurstIntake.GroupToken(first) + ":2", WhatsAppBurstIntake.MemberToken(first, 2));
        Assert.Equal(TimeSpan.FromMinutes(5), WhatsAppBurstIntake.UncachedFileWait);
        Assert.Equal(TimeSpan.FromHours(1), WhatsAppBurstIntake.FileWait);
        Assert.True(WhatsAppBurstIntake.Quiet < WhatsAppBurstIntake.UncachedFileWait);
    }

    [Fact]
    public void FileAndQuietWaitsUseSendArrivalsWhenTheyComeAfterTheirMessageTimes()
    {
        var messageTime = At;
        var firstArrival = At.AddHours(3);
        var lastMessageTime = At.AddSeconds(20);
        var newestArrival = firstArrival.AddSeconds(25);

        Assert.Equal(firstArrival, WhatsAppBurstIntake.FileWaitBaseUtc(messageTime, firstArrival));
        Assert.Equal(newestArrival, WhatsAppBurstIntake.QuietBaseUtc(lastMessageTime, newestArrival));
    }

    [Fact]
    public void FileAndQuietWaitsFallBackToTheirMessageTimesWithoutRecordedArrivals()
    {
        Assert.Equal(At, WhatsAppBurstIntake.FileWaitBaseUtc(At, null));
        Assert.Equal(At.AddSeconds(20), WhatsAppBurstIntake.QuietBaseUtc(At.AddSeconds(20), null));
    }

    [Fact]
    public void FileWaitSendGroupsUseTwoMinuteGapsAndKeepAnAlbumTogether()
    {
        var groups = WhatsAppBurstIntake.SendGroups(
        [
            new(Guid.NewGuid(), ChatId, "sender", null, At),
            new(Guid.NewGuid(), ChatId, "sender", null, At.AddMinutes(2)),
            new(Guid.NewGuid(), ChatId, "sender", null, At.AddMinutes(4).AddSeconds(1)),
            new(Guid.NewGuid(), ChatId, "sender", "album", At.AddMinutes(8)),
            new(Guid.NewGuid(), ChatId, "other-sender", "album", At.AddHours(1)),
            new(Guid.NewGuid(), ChatId, "sender", "album", At.AddHours(2))
        ]);

        Assert.Collection(
            groups,
            group => Assert.Equal(2, group.Count),
            group => Assert.Single(group),
            group => Assert.Equal(2, group.Count),
            group => Assert.Single(group));
    }

    [Fact]
    public async Task AQuietBurstIsSubmittedAsOneWhatsAppGroupInTimeOrderAndEachMessageIsMarked()
    {
        var first = Image(1, At);
        var second = Image(2, At.AddSeconds(5));
        var store = new FakeStore(Burst(first.MessageId, [second, first], CaseA));
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(1, 2, 3, 0), summary);
        var request = Assert.Single(group.Requests);
        Assert.Equal(IntakeSourceChannel.WhatsApp, request.Channel);
        Assert.Equal(WhatsAppBurstIntake.GroupToken(first.MessageId), request.SubmissionToken);
        Assert.Equal(IntakeActorIdentity.WhatsAppBurst, request.Actor);
        Assert.Equal(CaseA, request.DeclaredCaseId);
        Assert.Equal([0, 1], request.Files.Select(file => file.Ordinal).ToArray());
        Assert.Equal(
            [WhatsAppBurstIntake.MemberToken(first.MessageId, 0), WhatsAppBurstIntake.MemberToken(first.MessageId, 1)],
            request.Files.Select(file => file.Source.SourceIdentity.ExternalReceiptToken).ToArray());
        Assert.All(request.Files, file => Assert.Equal(IntakeSourceChannel.WhatsApp, file.Source.SourceIdentity.Channel));
        Assert.Equal(first.FileName, request.Files[0].Source.FileName);
        Assert.Equal(Bytes.Length, request.Files[0].Source.ContentLength);
        Assert.Equal(
            [first.MessageId, second.MessageId],
            store.Marked.Select(member => member.MessageId).ToArray());
        Assert.Single(store.Completed);
        Assert.Equal(first.MessageId, store.Completed[0]);
        Assert.Equal(At.AddMinutes(5), store.MarkedAt);
    }

    [Fact]
    public async Task AFileThatCannotBeReadIsSetAsideForGoodAndTheOthersAreFiledWithoutIt()
    {
        var kept = Image(1, At);
        var lost = Image(2, At.AddSeconds(5));
        var store = new FakeStore(Burst(kept.MessageId, [kept, lost]));
        var group = new FakeGroupSubmission();
        var staging = new FakeStaging(Bytes) { Missing = { lost.StagedBlobKey } };
        var settle = new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        var request = Assert.Single(group.Requests);
        Assert.Single(request.Files);
        Assert.Null(request.DeclaredCaseId);
        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 1), summary);
        Assert.Equal(
            [(kept.MessageId, WhatsAppBurstIntake.GroupToken(kept.MessageId)), (lost.MessageId, WhatsAppBurstIntake.SkippedKey)],
            store.Marked.Select(member => (member.MessageId, member.MemberToken)).OrderBy(member => member.MessageId).ToArray());
    }

    [Fact]
    public async Task ABurstWithNoReadableFileIsSetAsideSoItNeverHoldsBackNewerBursts()
    {
        var empty = Image(1, At);
        var huge = Image(2, At.AddMinutes(1));
        var store = new FakeStore(Burst(empty.MessageId, [empty]), Burst(huge.MessageId, [huge]));
        var group = new FakeGroupSubmission();
        var staging = new FakeStaging(Bytes)
        {
            Missing = { empty.StagedBlobKey },
            Oversized = { huge.StagedBlobKey }
        };
        var settle = new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Empty(group.Requests);
        Assert.Equal(new WhatsAppBurstSummary(0, 0, 3, 2), summary);
        Assert.All(store.Marked, member => Assert.Equal(WhatsAppBurstIntake.SkippedKey, member.MemberToken));
        Assert.Equal(2, store.Marked.Count);
    }

    [Fact]
    public async Task ABurstWhoseEarlierSubmissionNoLongerMatchesIsSetAsideAndDoesNotStopTheOthers()
    {
        var bad = Image(1, At);
        var good = Image(2, At.AddMinutes(1));
        var store = new FakeStore(Burst(bad.MessageId, [bad]), Burst(good.MessageId, [good]));
        var group = new FakeGroupSubmission { ConflictFor = WhatsAppBurstIntake.GroupToken(bad.MessageId) };
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 1), summary);
        Assert.Equal(
            [(bad.MessageId, WhatsAppBurstIntake.SkippedKey), (good.MessageId, WhatsAppBurstIntake.GroupToken(good.MessageId))],
            store.Marked.Select(member => (member.MessageId, member.MemberToken)).OrderBy(member => member.MessageId).ToArray());
        Assert.Single(store.Abandoned, bad.MessageId);
        Assert.Single(store.Completed, good.MessageId);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settle.ExecuteAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task AnImageLinkedToAnotherCaseThanItsSiblingsMakesTheBurstReadLikeAnyOther()
    {
        var one = Image(1, At);
        var two = Image(2, At.AddSeconds(5));
        var store = new FakeStore(new WhatsAppBurst(
            one.MessageId,
            ChatId,
            [one, two],
            new Dictionary<Guid, IReadOnlyList<Guid>> { [one.MessageId] = [CaseA], [two.MessageId] = [] }));
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Null(Assert.Single(group.Requests).DeclaredCaseId);
    }

    [Fact]
    public async Task PendingClaimRecoveryReplaysFrozenMembershipAndDeclaredCaseBeforeNewBursts()
    {
        var b = Image(2, At.AddSeconds(10));
        var c = Image(3, At.AddSeconds(20));
        var a = Image(1, At);
        var pendingClaim = new WhatsAppBurstClaim(
            b.MessageId,
            ChatId,
            WhatsAppBurstIntake.GroupToken(b.MessageId),
            CaseA,
            b.TimestampUtc,
            [
                new(b.MessageId, 0, WhatsAppBurstIntake.MemberToken(b.MessageId, 0), b.TimestampUtc, b.StagedBlobKey, b.MimeType, b.FileName),
                new(c.MessageId, 1, WhatsAppBurstIntake.MemberToken(b.MessageId, 1), c.TimestampUtc, c.StagedBlobKey, c.MimeType, c.FileName)
            ]);
        var store = new FakeStore(Burst(a.MessageId, [a])) { PendingClaims = [pendingClaim] };
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(2, 3, 3, 0), summary);
        Assert.Equal(2, group.Requests.Count);
        Assert.Equal(WhatsAppBurstIntake.GroupToken(b.MessageId), group.Requests[0].SubmissionToken);
        Assert.Equal(CaseA, group.Requests[0].DeclaredCaseId);
        Assert.Equal(
            [WhatsAppBurstIntake.MemberToken(b.MessageId, 0), WhatsAppBurstIntake.MemberToken(b.MessageId, 1)],
            group.Requests[0].Files.Select(file => file.Source.SourceIdentity.ExternalReceiptToken).ToArray());
        Assert.Equal(WhatsAppBurstIntake.GroupToken(a.MessageId), group.Requests[1].SubmissionToken);
        Assert.Single(group.Requests[1].Files);
    }

    [Fact]
    public async Task LostConcurrentClaimDoesNotSubmitOrSkipAnyMessage()
    {
        var one = Image(1, At);
        var store = new FakeStore(Burst(one.MessageId, [one])) { RejectClaims = true };
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)));

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(0, 0, 3, 0), summary);
        Assert.Empty(group.Requests);
        Assert.Empty(store.Marked);
    }

    [Fact]
    public async Task ASetTooLargeForOneSubmissionIsCutInPictureOrderAndEveryPictureIsFiled()
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var staging = LargeStaging(images);
        var store = new FakeStore(Burst(images[0].MessageId, images));
        var group = new FakeGroupSubmission();

        var summary = await new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(5)))
            .ExecuteAsync(5, CancellationToken.None);

        // 4 pictures of a third of the size each, plus a little: two to a submission.
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(4, summary.Images);
        Assert.Equal([2, 2], group.Requests.Select(request => request.Files.Count).ToArray());
        Assert.Equal(
            [[images[0].MessageId, images[1].MessageId], [images[2].MessageId, images[3].MessageId]],
            store.Claimed.Select(claim => claim.Members.Select(member => member.MessageId).ToArray()).ToArray());
        Assert.All(store.Claimed, claim => Assert.Null(claim.InheritedPlateRegistration));
    }

    [Fact]
    public async Task ASetOfManyPicturesIsNotCutByTheirNumber()
    {
        var many = Enumerable.Range(1, 25).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var store = new FakeStore(Burst(many[0].MessageId, many));
        var group = new FakeGroupSubmission();

        var summary = await new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(25, summary.Images);
        Assert.Single(store.Claimed);
        Assert.Equal(25, Assert.Single(group.Requests).Files.Count);
    }

    [Fact]
    public async Task ATypedSetCutBySizeCarriesTheTypedRegistrationOnEveryPartAndInheritsNoPlate()
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images) with { TypedRegistration = "AB12CDE" });

        await new SettleWhatsAppMediaBursts(
                store, LargeStaging(images), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine())
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(2, store.Claimed.Count);
        Assert.All(store.Claimed, claim =>
        {
            Assert.Equal("AB12CDE", claim.TypedRegistration);
            Assert.Null(claim.InheritedPlateRegistration);
        });
    }

    [Fact]
    public async Task APlatedRunCutBySizeKeepsItsPlateOnEveryPartAndClosePicturesWithNoPlateStillBelongToIt()
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));

        await new SettleWhatsAppMediaBursts(
                store,
                LargeStaging(images),
                new FakeGroupSubmission(),
                new FixedTime(At.AddMinutes(5)),
                new SequenceEngine("AB12CDE", "", "", ""))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(2, store.Claimed.Count);
        Assert.All(store.Claimed, claim =>
        {
            Assert.Null(claim.TypedRegistration);
            Assert.Null(claim.DeclaredCaseId);
            Assert.Equal("AB12CDE", claim.InheritedPlateRegistration);
        });
    }

    [Fact]
    public async Task AVehiclesPicturesAreAssignedBeforeAnyRunIsCutBySize()
    {
        // A at 0 s, a picture with no plate at 10 s, B at 11 s: the picture
        // with no plate goes with B (it is nearer), whatever the size cut.
        var images = new[]
        {
            Image(1, At),
            Image(2, At.AddSeconds(10)),
            Image(3, At.AddSeconds(11))
        };
        var store = new FakeStore(Burst(images[0].MessageId, images));

        await new SettleWhatsAppMediaBursts(
                store,
                LargeStaging(images),
                new FakeGroupSubmission(),
                new FixedTime(At.AddMinutes(5)),
                new SequenceEngine("AB12CDE", "", "EF34GHI"))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(
            [[images[0].MessageId], [images[1].MessageId, images[2].MessageId]],
            store.Claimed.Select(claim => claim.Members.Select(member => member.MessageId).ToArray()).ToArray());
        Assert.All(store.Claimed, claim => Assert.Null(claim.InheritedPlateRegistration));
    }

    [Fact]
    public async Task AllPartsOfARunAreClaimedWithItsPlateInOneStepBeforeAnyIsSubmitted()
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        var settle = new SettleWhatsAppMediaBursts(
            store,
            LargeStaging(images),
            new FakeGroupSubmission { CrashOnFirst = true },
            new FixedTime(At.AddMinutes(5)),
            new SequenceEngine("AB12CDE", "", "", ""));

        // The Worker stops while the first part is being submitted.
        await Assert.ThrowsAsync<InvalidOperationException>(() => settle.ExecuteAsync(5, CancellationToken.None));

        Assert.Equal(1, store.ClaimCalls);
        Assert.Equal(2, store.Claimed.Count);
        Assert.All(store.Claimed, claim =>
        {
            Assert.Equal("AB12CDE", claim.InheritedPlateRegistration);
            Assert.False(claim.RunUnresolved);
        });
    }

    [Theory]
    [InlineData("!", "AB12CDE", "", "")]
    [InlineData("AB12CDE", "", "", "!")]
    public async Task EveryPartOfARunWhoseReadFailedGoesToStaffWhicheverSideOfTheCutTheFailureIsOn(
        string first, string second, string third, string fourth)
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));

        await new SettleWhatsAppMediaBursts(
                store,
                LargeStaging(images),
                new FakeGroupSubmission(),
                new FixedTime(At.AddMinutes(5)),
                new SequenceEngine(first, second, third, fourth))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(2, store.Claimed.Count);
        Assert.All(store.Claimed, claim =>
        {
            Assert.Null(claim.InheritedPlateRegistration);
            Assert.True(claim.RunUnresolved);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASizeCutNeverCreatesAUnanimityTheRunDidNotHave(bool failedRead)
    {
        // 9 pictures cut 8 + 1; only the ninth is linked to a Case by staff. The
        // cut must not make the single-picture part a set linked on every picture.
        var images = Enumerable.Range(1, 9).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var linked = images.ToDictionary(
            image => image.MessageId,
            image => (IReadOnlyList<Guid>)(image == images[8] ? [CaseA] : []));
        var store = new FakeStore(new WhatsAppBurst(images[0].MessageId, ChatId, images, linked) { StaffLinkedCaseIds = linked });
        var plates = Enumerable.Repeat("AB12CDE", 9).ToArray();
        if (failedRead)
        {
            plates[0] = "!";
        }

        await new SettleWhatsAppMediaBursts(
                store,
                EightAndOneStaging(images),
                new FakeGroupSubmission(),
                new FixedTime(At.AddMinutes(5)),
                new SequenceEngine(plates))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal([8, 1], store.Claimed.Select(claim => claim.Members.Count).ToArray());
        Assert.All(store.Claimed, claim =>
        {
            Assert.Null(claim.DeclaredCaseId);
            Assert.Equal(images[0].MessageId, claim.RunKey);
            Assert.Equal(failedRead, claim.RunUnresolved);
        });
    }

    [Fact]
    public async Task ALinkOnEverySurvivingPictureOfARunCutBySizeDeclaresItsCaseOnEveryPart()
    {
        var images = Enumerable.Range(1, 9).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var linked = images.ToDictionary(image => image.MessageId, _ => (IReadOnlyList<Guid>)[CaseA]);
        var store = new FakeStore(new WhatsAppBurst(images[0].MessageId, ChatId, images, linked) { StaffLinkedCaseIds = linked });

        await new SettleWhatsAppMediaBursts(
                store, EightAndOneStaging(images), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine())
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal([8, 1], store.Claimed.Select(claim => claim.Members.Count).ToArray());
        Assert.All(store.Claimed, claim => Assert.Equal(CaseA, claim.DeclaredCaseId));
    }

    private static WhatsAppBurstImage Hashed(WhatsAppBurstImage image) =>
        image with { Sha256 = image.MessageId.ToString("N") + image.MessageId.ToString("N") };

    [Fact]
    public async Task ASetEveryPictureOfWhichIsHeldCreatesNothingAndReadsNoPlate()
    {
        var images = Enumerable.Range(1, 3).Select(index => Hashed(Image(index, At.AddSeconds(index * 5)))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        store.Held.UnionWith(images.Select(image => image.Sha256!));
        var engine = new SequenceEngine();
        var staging = new FakeStaging(Bytes);
        var group = new FakeGroupSubmission();

        var summary = await new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(5)), engine)
            .ExecuteAsync(5, CancellationToken.None);

        var marked = Assert.Single(store.HeldSets);
        Assert.Equal(images.Select(image => image.MessageId), marked.Pictures.Select(picture => picture.MessageId));
        Assert.Null(marked.DeclaredCaseId);
        Assert.Empty(store.Claimed);
        Assert.Empty(group.Requests);
        Assert.Equal(0, engine.Calls);
        Assert.Equal(0, staging.Reads);
        Assert.Equal(0, staging.Lengths);
        Assert.Equal(0, summary.Bursts);
        Assert.Equal(3, summary.AlreadyHeld);
    }

    [Fact]
    public async Task AMixedSetGoesThroughWholeAndIsNotMarked()
    {
        var images = Enumerable.Range(1, 3).Select(index => Hashed(Image(index, At.AddSeconds(index * 5)))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        store.Held.UnionWith(images.Take(2).Select(image => image.Sha256!));

        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine("AB12CDE", "AB12CDE", "AB12CDE"))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Empty(store.HeldSets);
        Assert.Equal(3, Assert.Single(store.Claimed).Members.Count);
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(0, summary.AlreadyHeld);
    }

    [Fact]
    public async Task APictureWithNoHashIsNeverJudgedHeld()
    {
        var images = Enumerable.Range(1, 2).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));

        await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine("AB12CDE", "AB12CDE"))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Empty(store.HeldQueries);
        Assert.Empty(store.HeldSets);
        Assert.Single(store.Claimed);
    }

    [Fact]
    public async Task ATwoVehicleRunWithOneVehicleHeldMarksThatVehicleAndFilesTheOther()
    {
        var images = Enumerable.Range(1, 4).Select(index => Hashed(Image(index, At.AddSeconds(index * 5)))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        store.Held.UnionWith(images.Take(2).Select(image => image.Sha256!));
        var group = new FakeGroupSubmission();

        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)),
                new SequenceEngine("AB12CDE", "AB12CDE", "XY34ZZZ", "XY34ZZZ"))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(
            images.Take(2).Select(image => image.MessageId),
            Assert.Single(store.HeldSets).Pictures.Select(picture => picture.MessageId));
        var claim = Assert.Single(store.Claimed);
        Assert.Equal(images.Skip(2).Select(image => image.MessageId), claim.Members.Select(member => member.MessageId));
        Assert.Equal(2, summary.AlreadyHeld);
        Assert.Equal(1, summary.Bursts);
    }

    [Fact]
    public async Task ASetLinkedToACaseIsJudgedAgainstThatCaseAlone()
    {
        var images = Enumerable.Range(1, 2).Select(index => Hashed(Image(index, At.AddSeconds(index * 5)))).ToArray();
        var linked = images.ToDictionary(image => image.MessageId, _ => (IReadOnlyList<Guid>)[CaseA]);
        var burst = new WhatsAppBurst(images[0].MessageId, ChatId, images, linked) { StaffLinkedCaseIds = linked };

        // Another Case holds the bytes: the link to this Case still files them.
        var elsewhere = new FakeStore(burst);
        elsewhere.Held.UnionWith(images.Select(image => image.Sha256!));
        await new SettleWhatsAppMediaBursts(
                elsewhere, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine())
            .ExecuteAsync(5, CancellationToken.None);
        Assert.Empty(elsewhere.HeldSets);
        Assert.Equal(CaseA, Assert.Single(elsewhere.Claimed).DeclaredCaseId);
        Assert.All(elsewhere.HeldQueries, query => Assert.Equal(CaseA, query.DeclaredCaseId));

        // The linked Case holds them: nothing is created.
        var onTheCase = new FakeStore(burst);
        onTheCase.HeldOnCase[CaseA] = [.. images.Select(image => image.Sha256!)];
        await new SettleWhatsAppMediaBursts(
                onTheCase, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine())
            .ExecuteAsync(5, CancellationToken.None);
        Assert.Equal(CaseA, Assert.Single(onTheCase.HeldSets).DeclaredCaseId);
        Assert.Empty(onTheCase.Claimed);
    }

    [Fact]
    public async Task SetsAlreadyHeldDoNotUseTheSlotsOrPlateReadsOfNewSets()
    {
        var held = Enumerable.Range(1, 6)
            .Select(index => new[] { Hashed(Image(index * 10, At.AddSeconds(index))), Hashed(Image((index * 10) + 1, At.AddSeconds(index))) })
            .ToArray();
        var fresh = new[] { Hashed(Image(100, At.AddSeconds(30))), Hashed(Image(101, At.AddSeconds(30))) };
        var bursts = held.Select(images => Burst(images[0].MessageId, images)).Append(Burst(fresh[0].MessageId, fresh)).ToArray();
        var store = new FakeStore(bursts);
        foreach (var images in held)
        {
            store.Held.UnionWith(images.Select(image => image.Sha256!));
        }

        var engine = new SequenceEngine("AB12CDE", "AB12CDE");
        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), engine)
            .ExecuteAsync(1, CancellationToken.None);

        // One slot, six held sets ahead of the new one: the new set still files.
        Assert.Equal(6, store.HeldSets.Count);
        Assert.Equal(fresh.Select(image => image.MessageId), Assert.Single(store.Claimed).Members.Select(member => member.MessageId));
        Assert.Equal(2, engine.Calls);
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(12, summary.AlreadyHeld);
    }

    [Fact]
    public async Task ASetThatChangedUnderneathIsLeftForTheNextPass()
    {
        var images = Enumerable.Range(1, 2).Select(index => Hashed(Image(index, At.AddSeconds(index * 5)))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images)) { RejectHeldMarks = true };
        store.Held.UnionWith(images.Select(image => image.Sha256!));

        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine())
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Empty(store.HeldSets);
        Assert.Empty(store.Claimed);
        Assert.Equal(0, summary.AlreadyHeld);
    }

    [Fact]
    public async Task ARunCutBySizeIsJudgedHeldAsTheWholeRun()
    {
        var images = Enumerable.Range(1, 9).Select(index => Hashed(Image(index, At.AddSeconds(index * 5)))).ToArray();
        var plates = Enumerable.Repeat("AB12CDE", 9).ToArray();

        // Eight of nine held: the run is not held, and goes through cut 8 + 1.
        var partly = new FakeStore(Burst(images[0].MessageId, images));
        partly.Held.UnionWith(images.Take(8).Select(image => image.Sha256!));
        await new SettleWhatsAppMediaBursts(
                partly, EightAndOneStaging(images), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine(plates))
            .ExecuteAsync(5, CancellationToken.None);
        Assert.Empty(partly.HeldSets);
        Assert.Equal([8, 1], partly.Claimed.Select(claim => claim.Members.Count).ToArray());

        // All nine held: one mark of the whole run, nothing claimed.
        var wholly = new FakeStore(Burst(images[0].MessageId, images));
        wholly.Held.UnionWith(images.Select(image => image.Sha256!));
        await new SettleWhatsAppMediaBursts(
                wholly, EightAndOneStaging(images), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), new SequenceEngine())
            .ExecuteAsync(5, CancellationToken.None);
        Assert.Equal(9, Assert.Single(wholly.HeldSets).Pictures.Count);
        Assert.Empty(wholly.Claimed);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("someX")]
    [InlineData("lastOnlyX")]
    [InlineData("allX")]
    [InlineData("allXAndLastY")]
    [InlineData("allXAndFirstEightY")]
    [InlineData("allXAndAllY")]
    [InlineData("allXBySystem")]
    [InlineData("allXByStaffAndLastYBySystem")]
    public async Task ARunCutBySizeReachesTheDestinationTheSameRunReachesUncut(string pattern)
    {
        var images = Enumerable.Range(1, 9).Select(index => Image(index, At.AddSeconds(index * 5))).ToArray();
        var linked = new Dictionary<Guid, IReadOnlyList<Guid>>();
        var staff = new Dictionary<Guid, IReadOnlyList<Guid>>();
        for (var index = 0; index < images.Length; index++)
        {
            var last = index == images.Length - 1;
            List<Guid> cases = pattern switch
            {
                "someX" => index < 4 ? [CaseA] : [],
                "lastOnlyX" => last ? [CaseA] : [],
                "allX" or "allXBySystem" => [CaseA],
                "allXAndLastY" or "allXByStaffAndLastYBySystem" => last ? [CaseA, CaseB] : [CaseA],
                "allXAndFirstEightY" => last ? [CaseA] : [CaseA, CaseB],
                "allXAndAllY" => [CaseA, CaseB],
                _ => []
            };
            linked[images[index].MessageId] = cases;
            staff[images[index].MessageId] = pattern switch
            {
                "allXBySystem" => [],
                "allXByStaffAndLastYBySystem" => [CaseA],
                _ => cases
            };
        }

        async Task<Guid?[]> DeclaredAsync(FakeStaging staging, int parts)
        {
            var store = new FakeStore(new WhatsAppBurst(images[0].MessageId, ChatId, images, linked) { StaffLinkedCaseIds = staff });
            await new SettleWhatsAppMediaBursts(
                    store, staging, new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)),
                    new SequenceEngine(Enumerable.Repeat("AB12CDE", 9).ToArray()))
                .ExecuteAsync(5, CancellationToken.None);
            Assert.Equal(parts, store.Claimed.Count);
            return [.. store.Claimed.Select(claim => claim.DeclaredCaseId)];
        }

        var uncut = await DeclaredAsync(new FakeStaging(Bytes), 1);
        var cut = await DeclaredAsync(EightAndOneStaging(images), 2);

        Assert.All(cut, declared => Assert.Equal(uncut[0], declared));
        if (pattern is "allX" or "allXAndLastY" or "allXAndFirstEightY" or "allXByStaffAndLastYBySystem")
        {
            Assert.Equal(CaseA, uncut[0]);
        }
    }

    // Nine pictures of a ninth of a submission and a little more: eight fit, nine do not.
    private static FakeStaging EightAndOneStaging(params WhatsAppBurstImage[] images)
    {
        var budget = IntakeEnvelopeLimits.MaximumBatchContentLength - IntakeEnvelopeLimits.MultipartOverhead;
        var large = budget / 9 + 1024;
        var staging = new FakeStaging(Bytes);
        foreach (var image in images)
        {
            staging.Reported[image.StagedBlobKey] = large;
        }

        return staging;
    }

    [Fact]
    public async Task ASetWaitingForItsReadsMeasuresItsFilesButDownloadsOnlyThoseItReads()
    {
        var images = Enumerable.Range(1, 25).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var staging = new FakeStaging(Bytes);
        var store = new FakeStore(Burst(images[0].MessageId, images));

        await new SettleWhatsAppMediaBursts(
                store,
                staging,
                new FakeGroupSubmission(),
                new FixedTime(At.AddMinutes(5)),
                new SequenceEngine([.. Enumerable.Repeat("AB12CDE", 25)]))
            .ExecuteAsync(5, CancellationToken.None);

        // 20 reads in the pass's allowance, the rest of the set waits: every
        // file is measured, none is downloaded for that, and nothing is claimed.
        Assert.Equal(25, staging.Lengths);
        Assert.Equal(20, staging.Reads);
        Assert.Empty(store.Claimed);
    }

    private static FakeStaging LargeStaging(params WhatsAppBurstImage[] images)
    {
        // Each picture a third of a submission and a little more: two fit, three do not.
        var budget = IntakeEnvelopeLimits.MaximumBatchContentLength - IntakeEnvelopeLimits.MultipartOverhead;
        var large = budget / 3 + 1024;
        var staging = new FakeStaging(Bytes);
        foreach (var image in images)
        {
            staging.Reported[image.StagedBlobKey] = large;
        }

        return staging;
    }

    [Fact]
    public async Task TemporarilyMissingPendingClaimFilePreservesClaimAndAllowsUnrelatedBurstsToProgress()
    {
        var b = Image(2, At.AddSeconds(10));
        var c = Image(3, At.AddSeconds(20));
        var unrelated = Image(4, At.AddMinutes(5));
        var pendingClaim = new WhatsAppBurstClaim(
            b.MessageId,
            ChatId,
            WhatsAppBurstIntake.GroupToken(b.MessageId),
            CaseA,
            b.TimestampUtc,
            [
                new(b.MessageId, 0, WhatsAppBurstIntake.MemberToken(b.MessageId, 0), b.TimestampUtc, b.StagedBlobKey, b.MimeType, b.FileName),
                new(c.MessageId, 1, WhatsAppBurstIntake.MemberToken(b.MessageId, 1), c.TimestampUtc, c.StagedBlobKey, c.MimeType, c.FileName)
            ], At);
        var staging = new FakeStaging(Bytes) { Missing = { c.StagedBlobKey } };
        var store = new FakeStore(Burst(unrelated.MessageId, [unrelated])) { PendingClaims = [pendingClaim] };
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(10)));

        // Even with maximumBursts = 1, the deferred pending claim must not starve the unrelated burst.
        var summary = await settle.ExecuteAsync(1, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 0), summary);
        Assert.Empty(store.Abandoned);
        Assert.Equal([unrelated.MessageId], store.Completed);
        Assert.Equal(WhatsAppBurstIntake.GroupToken(unrelated.MessageId), Assert.Single(group.Requests).SubmissionToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OneHourReleaseFilesHeldMembersOrEndsTheClaim(bool allMissing, bool unreadable)
    {
        var missing = Image(1, At);
        var kept = Image(2, At.AddSeconds(1));
        var claim = new WhatsAppBurstClaim(
            missing.MessageId, ChatId, WhatsAppBurstIntake.GroupToken(missing.MessageId), null, At,
            [new(missing.MessageId, 0, WhatsAppBurstIntake.MemberToken(missing.MessageId, 0), At, missing.StagedBlobKey, missing.MimeType, missing.FileName),
             new(kept.MessageId, 1, WhatsAppBurstIntake.MemberToken(missing.MessageId, 1), kept.TimestampUtc, kept.StagedBlobKey, kept.MimeType, kept.FileName)], At);
        var store = new FakeStore { PendingClaims = [claim] };
        var staging = new FakeStaging(Bytes) { Missing = { missing.StagedBlobKey } };
        if (allMissing) staging.Missing.Add(kept.StagedBlobKey);
        if (unreadable) staging.Oversized.Add(kept.StagedBlobKey);
        var group = new FakeGroupSubmission();

        await new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddHours(1)))
            .ExecuteAsync(1, CancellationToken.None);

        if (allMissing)
        {
            Assert.Empty(store.PendingClaims);
            Assert.Empty(group.Requests);
        }
        else if (unreadable)
        {
            Assert.Equal(kept.MessageId, Assert.Single(store.Abandoned));
            Assert.Empty(group.Requests);
        }
        else
        {
            var request = Assert.Single(group.Requests);
            Assert.Equal(WhatsAppBurstIntake.GroupToken(kept.MessageId), request.SubmissionToken);
            Assert.Single(request.Files);
            Assert.Equal(kept.MessageId, Assert.Single(store.Completed));
        }
    }

    [Fact]
    public async Task AlreadyCommittedPendingClaimCompletesWithoutNeedingStagedBlobs()
    {
        var b = Image(2, At.AddSeconds(10));
        var pendingClaim = new WhatsAppBurstClaim(
            b.MessageId,
            ChatId,
            WhatsAppBurstIntake.GroupToken(b.MessageId),
            CaseA,
            b.TimestampUtc,
            [new(b.MessageId, 0, WhatsAppBurstIntake.MemberToken(b.MessageId, 0), b.TimestampUtc, b.StagedBlobKey, b.MimeType, b.FileName)]);
        var staging = new FakeStaging(Bytes) { Missing = { b.StagedBlobKey } };
        var store = new FakeStore { PendingClaims = [pendingClaim], CommittedClaims = { b.MessageId } };
        var group = new FakeGroupSubmission();
        var settle = new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(10)));

        var summary = await settle.ExecuteAsync(1, CancellationToken.None);

        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 0), summary);
        Assert.Empty(group.Requests);
        Assert.Empty(store.Abandoned);
        Assert.Equal([b.MessageId], store.Completed);
    }

    [Fact]
    public async Task PagedAndResumablePendingSweepRecoversFifthAndBeyondUnavailableClaimsAtBudgetOne()
    {
        var images = Enumerable.Range(1, 26).Select(i => Image(i, At.AddSeconds(i))).ToArray();
        var pendingClaims = images
            .Select((img, index) => new WhatsAppBurstClaim(
                img.MessageId,
                ChatId,
                WhatsAppBurstIntake.GroupToken(img.MessageId),
                null,
                img.TimestampUtc,
                [new(img.MessageId, 0, WhatsAppBurstIntake.MemberToken(img.MessageId, 0), img.TimestampUtc, img.StagedBlobKey, img.MimeType, img.FileName)],
                At.AddMinutes(1).AddSeconds(index)))
            .ToList();

        // Claims 1..4 are missing, #5 is ready, #6..#25 (20 claims = single-pass cap) are missing, #26 is ready.
        var staging = new FakeStaging(Bytes);
        for (var i = 0; i < 25; i++)
        {
            if (i != 4)
            {
                staging.Missing.Add(images[i].StagedBlobKey);
            }
        }

        var store = new FakeStore { PendingClaims = pendingClaims };
        var group = new FakeGroupSubmission();

        // Pass 1 at maximumBursts=1 pages past the oldest 4 unavailable claims and recovers #5.
        var firstPass = await new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(10)))
            .ExecuteAsync(1, CancellationToken.None);
        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 0), firstPass);
        Assert.Equal([images[4].MessageId], store.Completed);

        // Pass 2 hits the bounded per-pass scan cap across #6..#25 without spinning forever.
        var secondPass = await new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(11)))
            .ExecuteAsync(1, CancellationToken.None);
        Assert.Equal(new WhatsAppBurstSummary(0, 0, 3, 0), secondPass);

        // Pass 3 resumes via LastAttemptedAtUtc at #26 instead of restarting at #1..#4.
        var thirdPass = await new SettleWhatsAppMediaBursts(store, staging, group, new FixedTime(At.AddMinutes(12)))
            .ExecuteAsync(1, CancellationToken.None);
        Assert.Equal(new WhatsAppBurstSummary(1, 1, 3, 0), thirdPass);
        Assert.Equal([images[4].MessageId, images[25].MessageId], store.Completed);
    }

    [Fact]
    public void AFileNameTheDocumentStoreWouldRefuseIsNotUsableAndOneAtTheLimitIs()
    {
        Assert.Equal("Front.jpg", WhatsAppFileNames.Usable("  Front.jpg "));
        Assert.Equal(new string('n', 251) + ".jpg", WhatsAppFileNames.Usable(new string('n', 251) + ".jpg"));
        Assert.Null(WhatsAppFileNames.Usable(new string('n', 252) + ".jpg"));
        Assert.Null(WhatsAppFileNames.Usable("a/b.jpg"));
        Assert.Null(WhatsAppFileNames.Usable("a\\b.jpg"));
        Assert.Null(WhatsAppFileNames.Usable(".."));
        Assert.Null(WhatsAppFileNames.Usable("."));
        Assert.Null(WhatsAppFileNames.Usable("bad\u0007.jpg"));
        Assert.Null(WhatsAppFileNames.Usable("   "));
        Assert.Null(WhatsAppFileNames.Usable(null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ABurstTheSenderTypedARegistrationForFilesToAnotherVehiclesCaseOnlyWhenStaffLinkedIt(
        bool staffLinked, bool declared)
    {
        var first = Image(1, At);
        var burst = Burst(first.MessageId, [first], CaseA) with
        {
            TypedRegistration = "EF34GHI",
            StaffLinkedCaseIds = new Dictionary<Guid, IReadOnlyList<Guid>>
            {
                [first.MessageId] = staffLinked ? [CaseA] : []
            },
            CaseRegistrations = new Dictionary<Guid, string?> { [CaseA] = "AB12CDE" }
        };
        var store = new FakeStore(burst);
        var group = new FakeGroupSubmission();

        await new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)))
            .ExecuteAsync(5, CancellationToken.None);

        var claim = Assert.Single(store.Claimed);
        Assert.Equal(declared ? CaseA : (Guid?)null, claim.DeclaredCaseId);
        Assert.Equal(declared ? null : "EF34GHI", claim.TypedRegistration);
        Assert.Equal(claim.DeclaredCaseId, Assert.Single(group.Requests).DeclaredCaseId);
    }

    [Fact]
    public async Task ABurstTheSenderTypedARegistrationForCarriesItOnItsClaim()
    {
        var first = Image(1, At);
        var burst = Burst(first.MessageId, [first]) with { TypedRegistration = "AB12CDE" };
        var store = new FakeStore(burst);

        await new SettleWhatsAppMediaBursts(store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)))
            .ExecuteAsync(5, CancellationToken.None);

        var claim = Assert.Single(store.Claimed);
        Assert.Equal("AB12CDE", claim.TypedRegistration);
        Assert.Null(claim.DeclaredCaseId);
    }

    [Fact]
    public async Task AnUnlabelledBurstIsCutByItsPlatesBeforeAnythingIsClaimed()
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        var group = new FakeGroupSubmission();
        var engine = new SequenceEngine("AB12CDE", "AB12CDE", "EF34GHI", "EF34GHI");

        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), group, new FixedTime(At.AddMinutes(5)), engine)
            .ExecuteAsync(5, CancellationToken.None);

        // One listed burst, cut into two sets by its plates.
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(4, summary.Images);
        Assert.Equal(
            [[images[0].MessageId, images[1].MessageId], [images[2].MessageId, images[3].MessageId]],
            store.Claimed.Select(claim => claim.Members.Select(member => member.MessageId).ToArray()).ToArray());
        Assert.All(store.Claimed, claim =>
        {
            Assert.Null(claim.DeclaredCaseId);
            Assert.Null(claim.TypedRegistration);
        });
        Assert.Equal(4, store.PlateReads.Count);
    }

    [Fact]
    public async Task ADifferentUnsureLaterAlbumIsClaimedSeparately()
    {
        var sha = Convert.ToHexString(SHA256.HashData(Bytes));
        var images = Enumerable.Range(0, 4).Select(index =>
        {
            var image = Image(index + 1, At.AddSeconds(index < 2 ? index : 30));
            return image with
            {
                AlbumKey = index < 2 ? "first" : "second",
                PlateRead = new(image.StagedBlobKey, sha, VrmRecognitionOutcomeKind.Suggested,
                    index < 2 ? "WU19VRL" : "LX671WW", index < 2 ? 0.89 : 0.72, "e", "1", "h", null, null)
            };
        }).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        var engine = new SequenceEngine();

        await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), engine)
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(0, engine.Calls);
        Assert.Equal(2, store.Claimed.Count);
        Assert.Equal(images.Take(2).Select(image => image.MessageId), store.Claimed[0].Members.Select(member => member.MessageId));
        Assert.Equal(images.Skip(2).Select(image => image.MessageId), store.Claimed[1].Members.Select(member => member.MessageId));
    }

    [Fact]
    public async Task AReadAlreadyTakenOfTheSameFileIsNotTakenAgain()
    {
        var sha = Convert.ToHexString(SHA256.HashData(Bytes));
        var images = Enumerable.Range(1, 2)
            .Select(index =>
            {
                var image = Image(index, At.AddSeconds(index));
                return image with
                {
                    PlateRead = new(image.StagedBlobKey, sha, VrmRecognitionOutcomeKind.Suggested, "AB12CDE", 0.95, "e", "1", "h", null, null)
                };
            })
            .ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images));
        var engine = new SequenceEngine();

        await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), engine)
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(0, engine.Calls);
        Assert.Empty(store.PlateReads);
        Assert.Single(store.Claimed);
    }

    [Fact]
    public async Task ABurstAStaffLinkOrATypedRegistrationDecidesIsNotReadBeforeClaim()
    {
        var images = Enumerable.Range(1, 2).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var linked = Burst(images[0].MessageId, images, CaseA);
        var typed = Burst(images[0].MessageId, images) with { TypedRegistration = "AB12CDE" };
        var engine = new SequenceEngine();

        foreach (var burst in new[] { linked, typed })
        {
            var store = new FakeStore(burst);
            await new SettleWhatsAppMediaBursts(
                    store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), engine)
                .ExecuteAsync(5, CancellationToken.None);
            Assert.Single(store.Claimed);
            Assert.Equal(2, store.Claimed[0].Members.Count);
        }

        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task ASetWhosePicturesOutrunThePassesReadingBudgetWaitsAndKeepsTheReadsTaken()
    {
        var first = Enumerable.Range(1, 15).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var second = Enumerable.Range(101, 15).Select(index => Image(index, At.AddMinutes(1).AddSeconds(index))).ToArray();
        var store = new FakeStore(Burst(first[0].MessageId, first), Burst(second[0].MessageId, second));
        var engine = new SequenceEngine(Enumerable.Repeat("AB12CDE", 30).ToArray());

        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)), engine)
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(1, summary.Bursts);
        Assert.Single(store.Claimed);
        Assert.Equal(SettleWhatsAppMediaBursts.MaximumPlateReadsPerPass, store.PlateReads.Count);
    }

    [Fact]
    public async Task ASetWhoseReadAnotherPassKeptFirstWaitsForTheNextPass()
    {
        var images = Enumerable.Range(1, 2).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var store = new FakeStore(Burst(images[0].MessageId, images)) { KeepPlateReads = false };

        var summary = await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)),
                new SequenceEngine("AB12CDE", "EF34GHI"))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(0, summary.Bursts);
        Assert.Empty(store.Claimed);
    }

    [Fact]
    public async Task APlateCutSetStaffLinkedOnEveryPictureOfItIsDeclaredToThatCaseWhileItsNeighbourIsNot()
    {
        var images = Enumerable.Range(1, 4).Select(index => Image(index, At.AddSeconds(index))).ToArray();
        var burst = Burst(images[0].MessageId, images) with
        {
            StaffLinkedCaseIds = new Dictionary<Guid, IReadOnlyList<Guid>>
            {
                [images[0].MessageId] = [CaseA],
                [images[1].MessageId] = [CaseA],
                [images[2].MessageId] = [],
                [images[3].MessageId] = []
            }
        };
        var store = new FakeStore(burst);

        await new SettleWhatsAppMediaBursts(
                store, new FakeStaging(Bytes), new FakeGroupSubmission(), new FixedTime(At.AddMinutes(5)),
                new SequenceEngine("AB12CDE", "AB12CDE", "EF34GHI", "EF34GHI"))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal([CaseA, (Guid?)null], store.Claimed.Select(claim => claim.DeclaredCaseId).ToArray());
    }

    private sealed class SequenceEngine(params string[] plates) : IVrmRecognitionEngine
    {
        private readonly Queue<string> queue = new(plates);

        public int Calls { get; private set; }

        public Task<VrmRecognitionResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
        {
            Calls++;
            var plate = queue.Dequeue();
            if (plate.Length == 0)
            {
                return Task.FromResult(new VrmRecognitionResult(
                    VrmRecognitionOutcomeKind.NoReadableResult, [], "engine", "1", "hash"));
            }

            if (plate == "!")
            {
                return Task.FromResult(new VrmRecognitionResult(
                    VrmRecognitionOutcomeKind.TechnicalFailure, [], "engine", "1", "hash", "failed", "The read failed."));
            }

            return Task.FromResult(new VrmRecognitionResult(
                VrmRecognitionOutcomeKind.Suggested,
                [new VrmPlateCandidate(plate, plate, 0.95, null)],
                "engine",
                "1",
                "hash"));
        }
    }

    private static WhatsAppBurst Burst(Guid first, WhatsAppBurstImage[] images, Guid? linkedCase = null) =>
        new(
            first,
            ChatId,
            images,
            images.ToDictionary(
                image => image.MessageId,
                image => (IReadOnlyList<Guid>)(linkedCase is { } kase ? [kase] : [])));

    private static WhatsAppBurstImage Image(int number, DateTimeOffset at) =>
        new(
            new Guid($"00000000-0000-0000-0000-{number:D12}"),
            at,
            "whatsapp-staging/" + new string((char)('A' + (number % 26)), 60) + number.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
            "image/jpeg",
            $"shot-{number}.jpg");

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeStore(params WhatsAppBurst[] bursts) : IWhatsAppBurstStore
    {
        public List<WhatsAppBurstClaim> PendingClaims { get; init; } = [];
        public HashSet<Guid> CommittedClaims { get; } = [];
        public bool RejectClaims { get; init; }
        public List<WhatsAppBurstMember> Marked { get; } = [];
        public List<WhatsAppBurstClaim> Claimed { get; } = [];
        public List<Guid> Completed { get; } = [];
        public List<Guid> Abandoned { get; } = [];
        public DateTimeOffset? MarkedAt { get; private set; }

        /// <summary>The hashes Pegasus holds on any Case or open record (no Case declared).</summary>
        public HashSet<string> Held { get; } = new(StringComparer.Ordinal);

        /// <summary>The hashes Pegasus holds on one Case, asked about when a Case is declared.</summary>
        public Dictionary<Guid, HashSet<string>> HeldOnCase { get; } = [];

        public bool RejectHeldMarks { get; init; }
        public List<(string[] Hashes, Guid? DeclaredCaseId)> HeldQueries { get; } = [];
        public List<WhatsAppAlreadyHeldSet> HeldSets { get; } = [];

        public Task<IReadOnlySet<string>> FindHeldHashesAsync(
            IReadOnlyCollection<string> sha256s, Guid? declaredCaseId, CancellationToken cancellationToken)
        {
            HeldQueries.Add(([.. sha256s], declaredCaseId));
            var source = declaredCaseId is { } declared
                ? HeldOnCase.GetValueOrDefault(declared) ?? []
                : Held;
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(
                sha256s.Where(source.Contains), StringComparer.Ordinal));
        }

        public Task<bool> MarkAlreadyHeldAsync(
            WhatsAppAlreadyHeldSet held, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            if (RejectHeldMarks)
            {
                return Task.FromResult(false);
            }

            HeldSets.Add(held);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<WhatsAppBurstClaim>> ListPendingClaimsAsync(
            int maximumClaims, WhatsAppBurstClaimPosition? after, CancellationToken cancellationToken)
        {
            IEnumerable<WhatsAppBurstClaim> ordered = PendingClaims
                .Where(item => !Completed.Contains(item.FirstMessageId) && !Abandoned.Contains(item.FirstMessageId))
                .OrderBy(item => item.LastAttemptedAtUtc.HasValue ? 1 : 0)
                .ThenBy(item => item.LastAttemptedAtUtc ?? DateTimeOffset.MinValue)
                .ThenBy(item => item.ClaimedAtUtc)
                .ThenBy(item => item.FirstMessageId);
            if (after is not null)
            {
                ordered = ordered.Where(item =>
                {
                    if (after.LastAttemptedAtUtc is { } afterAttempted)
                    {
                        return item.LastAttemptedAtUtc is { } currentAttempted
                            && (currentAttempted > afterAttempted
                                || (currentAttempted == afterAttempted
                                    && (item.ClaimedAtUtc > after.ClaimedAtUtc
                                        || (item.ClaimedAtUtc == after.ClaimedAtUtc
                                            && item.FirstMessageId.CompareTo(after.FirstMessageId) > 0))));
                    }

                    return item.LastAttemptedAtUtc is not null
                        || item.ClaimedAtUtc > after.ClaimedAtUtc
                        || (item.ClaimedAtUtc == after.ClaimedAtUtc
                            && item.FirstMessageId.CompareTo(after.FirstMessageId) > 0);
                });
            }

            return Task.FromResult<IReadOnlyList<WhatsAppBurstClaim>>([.. ordered.Take(maximumClaims)]);
        }

        public Task<IReadOnlyList<WhatsAppBurst>> ListSettledAsync(
            DateTimeOffset nowUtc, int maximumBursts, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WhatsAppBurst>>([.. bursts.Take(maximumBursts)]);

        public List<(Guid MessageId, WhatsAppStoredPlateRead Read)> PlateReads { get; } = [];

        public bool KeepPlateReads { get; init; } = true;

        public Task<bool> RecordPlateReadAsync(Guid messageId, WhatsAppStoredPlateRead read, CancellationToken cancellationToken)
        {
            PlateReads.Add((messageId, read));
            return Task.FromResult(KeepPlateReads);
        }

        public Task<IReadOnlyList<WhatsAppBurstClaim>?> ClaimAllAsync(
            IReadOnlyList<WhatsAppBurstClaim> claims, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            if (RejectClaims)
            {
                return Task.FromResult<IReadOnlyList<WhatsAppBurstClaim>?>(null);
            }

            foreach (var claim in claims)
            {
                Claimed.Add(claim);
                foreach (var member in claim.Members)
                {
                    Marked.Add(new(member.MessageId, member.MemberToken));
                }
            }

            ClaimCalls++;
            MarkedAt = nowUtc;
            return Task.FromResult<IReadOnlyList<WhatsAppBurstClaim>?>(claims);
        }

        public int ClaimCalls { get; private set; }

        public Task CompleteClaimAsync(Guid firstMessageId, DateTimeOffset nowUtc, WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken)
        {
            Completed.Add(firstMessageId);
            return Task.CompletedTask;
        }

        public Task<bool> TryCompleteCommittedClaimAsync(Guid firstMessageId, DateTimeOffset nowUtc, WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken)
        {
            if (!CommittedClaims.Contains(firstMessageId))
            {
                return Task.FromResult(false);
            }

            Completed.Add(firstMessageId);
            return Task.FromResult(true);
        }

        public Task DeferPendingClaimAsync(Guid firstMessageId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            for (var index = 0; index < PendingClaims.Count; index++)
            {
                if (PendingClaims[index].FirstMessageId == firstMessageId)
                {
                    PendingClaims[index] = PendingClaims[index] with { LastAttemptedAtUtc = nowUtc };
                    break;
                }
            }

            return Task.CompletedTask;
        }

        public Task<WhatsAppBurstClaimRelease> ReleaseUnheldMembersAsync(
            WhatsAppBurstClaim claim, IReadOnlyCollection<Guid> unheldMessageIds,
            DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            var kept = claim.Members.Where(member => !unheldMessageIds.Contains(member.MessageId)).ToList();
            PendingClaims.Remove(claim);
            if (kept.Count == 0)
            {
                return Task.FromResult(new WhatsAppBurstClaimRelease(true, null));
            }

            var first = kept[0];
            var remaining = claim with
            {
                FirstMessageId = first.MessageId,
                SubmissionToken = WhatsAppBurstIntake.GroupToken(first.MessageId),
                Members = [.. kept.Select((member, ordinal) => member with
                {
                    Ordinal = ordinal,
                    MemberToken = WhatsAppBurstIntake.MemberToken(first.MessageId, ordinal)
                })]
            };
            PendingClaims.Add(remaining);
            return Task.FromResult(new WhatsAppBurstClaimRelease(true, remaining));
        }

        public Task AbandonClaimAsSkippedAsync(Guid firstMessageId, DateTimeOffset nowUtc, WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken)
        {
            Abandoned.Add(firstMessageId);
            var claim = PendingClaims.FirstOrDefault(item => item.FirstMessageId == firstMessageId);
            if (claim is not null)
            {
                foreach (var member in claim.Members)
                {
                    Marked.RemoveAll(item => item.MessageId == member.MessageId);
                    Marked.Add(new(member.MessageId, WhatsAppBurstIntake.SkippedKey));
                }
            }
            else
            {
                for (var index = 0; index < Marked.Count; index++)
                {
                    if (WhatsAppBurstIntake.TryReadFirstMessageId(Marked[index].MemberToken, out var firstId)
                        && firstId == firstMessageId)
                    {
                        Marked[index] = new(Marked[index].MessageId, WhatsAppBurstIntake.SkippedKey);
                    }
                }
            }

            return Task.CompletedTask;
        }

        public Task MarkSubmittedAsync(
            IReadOnlyList<WhatsAppBurstMember> members, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Marked.AddRange(members);
            MarkedAt = nowUtc;
            return Task.CompletedTask;
        }

        public Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken) => Task.FromResult(3);
    }

    private sealed class FakeStaging(byte[] content) : IWhatsAppMediaStaging
    {
        public HashSet<string> Missing { get; } = [];
        public HashSet<string> Oversized { get; } = [];
        /// <summary>A length the store reports for a key, whatever its (small) content is.</summary>
        public Dictionary<string, long> Reported { get; } = new(StringComparer.Ordinal);
        public int Reads { get; private set; }
        public int Lengths { get; private set; }

        public Task<long?> LengthAsync(string storageKey, CancellationToken cancellationToken)
        {
            Lengths++;
            return Task.FromResult(
                Missing.Contains(storageKey)
                    ? (long?)null
                    : Oversized.Contains(storageKey)
                        ? IntakeEnvelopeLimits.MaximumContentLength + 1L
                        : Reported.TryGetValue(storageKey, out var reported)
                            ? reported
                            : content.Length);
        }

        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Missing.Contains(storageKey)
                ? default(ReadOnlyMemory<byte>?)
                : Oversized.Contains(storageKey)
                    ? new ReadOnlyMemory<byte>(new byte[IntakeEnvelopeLimits.MaximumContentLength + 1])
                    : new ReadOnlyMemory<byte>(content));
        }

        public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult(!Missing.Contains(storageKey));

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeGroupSubmission : IGroupedIntakeSubmission
    {
        public List<StreamedGroupedIntakeSubmissionRequest> Requests { get; } = [];
        public string? ConflictFor { get; init; }
        public bool CrashOnFirst { get; init; }

        public Task<GroupedIntakeSubmissionResult> ExecuteStreamedAsync(
            StreamedGroupedIntakeSubmissionRequest request, CancellationToken cancellationToken = default)
        {
            if (CrashOnFirst && Requests.Count == 0)
            {
                throw new InvalidOperationException("The Worker stopped.");
            }

            if (request.SubmissionToken == ConflictFor)
            {
                throw new InvalidDataException("The submission group is missing a file member.");
            }

            Requests.Add(request);
            return Task.FromResult<GroupedIntakeSubmissionResult>(null!);
        }
    }
}
