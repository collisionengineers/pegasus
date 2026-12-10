using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Assessment;

public sealed class GlassRepairEstimateSessionPolicyTests
{
    private static readonly Guid EngineerId = Guid.NewGuid();
    private static readonly ActionActor Engineer = ActionActor.Staff(EngineerId, [StaffRole.Engineer]);

    [Theory]
    [InlineData(GlassRepairEstimateSessionState.AwaitingGlass, true)]
    [InlineData(GlassRepairEstimateSessionState.Prepared, true)]
    [InlineData(GlassRepairEstimateSessionState.Launching, true)]
    [InlineData(GlassRepairEstimateSessionState.Active, true)]
    [InlineData(GlassRepairEstimateSessionState.AwaitingImport, true)]
    [InlineData(GlassRepairEstimateSessionState.Unknown, true)]
    [InlineData(GlassRepairEstimateSessionState.Importing, false)]
    [InlineData(GlassRepairEstimateSessionState.Completed, false)]
    [InlineData(GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassRepairEstimateSessionState.Expired, false)]
    [InlineData(GlassRepairEstimateSessionState.Cancelled, false)]
    public void EverySessionThatHoldsTheAccountCanBeClosedExceptOneMidImport(
        GlassRepairEstimateSessionState state, bool closable)
    {
        Assert.Equal(closable, GlassRepairEstimateSessionPolicy.CanClose(state));

        var closure = () => GlassRepairEstimateSessionPolicy.ValidateClosure(
            new(Engineer, Guid.NewGuid(), 3, ExternalSessionClosed: true, "Closed in Glass's."),
            Session(state));
        if (closable)
        {
            closure();
        }
        else
        {
            Assert.Throws<GlassRepairEstimateRefusalException>(closure);
        }
    }

    [Theory]
    [InlineData(GlassRepairEstimateSessionState.Prepared, true)]
    [InlineData(GlassRepairEstimateSessionState.Launching, true)]
    [InlineData(GlassRepairEstimateSessionState.Importing, true)]
    [InlineData(GlassRepairEstimateSessionState.Active, false)]
    [InlineData(GlassRepairEstimateSessionState.AwaitingImport, false)]
    [InlineData(GlassRepairEstimateSessionState.Unknown, false)]
    [InlineData(GlassRepairEstimateSessionState.Completed, false)]
    [InlineData(GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassRepairEstimateSessionState.Expired, false)]
    [InlineData(GlassRepairEstimateSessionState.Cancelled, false)]
    public void OnlyTheStatesRunningProviderWorkHoldsAreSettledWhenNothingRuns(
        GlassRepairEstimateSessionState state, bool awaits)
    {
        Assert.Equal(awaits, GlassRepairEstimateSessionPolicy.AwaitsProviderWork(state));
    }

    [Theory]
    [InlineData("glass.export.none", null, true)]
    [InlineData("glass.transport.unknown", null, true)]
    [InlineData("glass.export.request", "status=503", true)]
    [InlineData("glass.export.request", "regex=timeout", false)]
    [InlineData("glass.download.request", "sheet=createreport", true)]
    [InlineData("glass.download.request", "sheet=sheet", true)]
    [InlineData("glass.download.request", "sheet=pdf status=503", true)]
    [InlineData("glass.download.request", "sheet=blocked", false)]
    [InlineData("glass.download.oversize", null, false)]
    [InlineData("glass.export.unreadable", null, false)]
    public void OnlyRetrievalFailuresGlassCanAnswerLaterWait(string code, string? detail, bool expected)
    {
        Assert.Equal(expected, GlassRepairEstimateSessionPolicy.ShouldWaitForGlass(code, detail, retrieval: true));
        Assert.False(GlassRepairEstimateSessionPolicy.ShouldWaitForGlass(code, detail, retrieval: false));
    }

    [Theory]
    [InlineData("glass.export.none")]
    [InlineData("glass.transport.unknown")]
    public void OnlyAProvedExpiredWaitAddsFetchAgain(string code)
    {
        Assert.False(GlassRepairEstimateSessionPolicy.CanRefetchExport(GlassRepairEstimateSessionState.Failed, code));
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(GlassRepairEstimateSessionState.Failed, code, gaveUpWaiting: true));
        Assert.False(GlassRepairEstimateSessionPolicy.CanRefetchExport(GlassRepairEstimateSessionState.Unknown, code, gaveUpWaiting: true));
    }

    [Fact]
    public void WaitingReleasesTheAccountAndCanBeClosed()
    {
        Assert.False(GlassRepairEstimateSessionPolicy.OccupiesAccount(GlassRepairEstimateSessionState.AwaitingGlass));
        Assert.True(GlassRepairEstimateSessionPolicy.CanClose(GlassRepairEstimateSessionState.AwaitingGlass));
    }

    [Fact]
    public void ClosureStillNeedsTheConfirmationAndAReasonFromTheOwner()
    {
        Assert.Throws<GlassRepairEstimateRefusalException>(() =>
            GlassRepairEstimateSessionPolicy.ValidateClosure(
                new(Engineer, Guid.NewGuid(), 3, ExternalSessionClosed: false, "Closed in Glass's."),
                Session(GlassRepairEstimateSessionState.Active)));
        Assert.Throws<GlassRepairEstimateRefusalException>(() =>
            GlassRepairEstimateSessionPolicy.ValidateClosure(
                new(Engineer, Guid.NewGuid(), 3, ExternalSessionClosed: true, " "),
                Session(GlassRepairEstimateSessionState.Active)));
        Assert.Throws<GlassRepairEstimateRefusalException>(() =>
            GlassRepairEstimateSessionPolicy.ValidateClosure(
                new(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), Guid.NewGuid(), 3, true, "Closed."),
                Session(GlassRepairEstimateSessionState.Active)));
    }

    [Fact]
    public void AUserOwnerMayCloseItsSessionWhileOtherStaffAndNonHumanActorsAreRefused()
    {
        var userOwner = ActionActor.Staff(EngineerId, [StaffRole.User]);
        var session = Session(GlassRepairEstimateSessionState.Active);

        GlassRepairEstimateSessionPolicy.ValidateClosure(
            new(userOwner, Guid.NewGuid(), 3, true, "Closed in Glass's."),
            session);

        foreach (var actor in new[]
        {
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            ActionActor.Automation("pegasus-automation"),
            ActionActor.SystemWorker("worker"),
            ActionActor.Principal(Guid.NewGuid())
        })
        {
            Assert.Throws<GlassRepairEstimateRefusalException>(() =>
                GlassRepairEstimateSessionPolicy.ValidateClosure(
                    new(actor, Guid.NewGuid(), 3, true, "Closed in Glass's."),
                    session));
        }
    }

    [Theory]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.export.unreadable", true)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.export.request", true)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.export.ambiguous", true)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.export.off_origin", true)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.download.request", true)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.download.oversize", true)]
    [InlineData(GlassRepairEstimateSessionState.Unknown, "glass.export.request", false)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.export.empty", false)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.identity.registration", false)]
    [InlineData(GlassRepairEstimateSessionState.Failed, null, false)]
    [InlineData(GlassRepairEstimateSessionState.Unknown, "glass.export.unreadable", false)]
    [InlineData(GlassRepairEstimateSessionState.Completed, "glass.export.unreadable", false)]
    public void OnlyAFailedSessionWhoseExportCouldNotBeReadOrFetchedFetchesItAgain(
        GlassRepairEstimateSessionState state, string? failureCode, bool expected) =>
        Assert.Equal(expected, GlassRepairEstimateSessionPolicy.CanRefetchExport(state, failureCode));

    [Theory]
    [InlineData("glass.export.unreadable")]
    [InlineData("glass.export.request")]
    [InlineData("glass.export.ambiguous")]
    [InlineData("glass.export.off_origin")]
    [InlineData("glass.download.request")]
    [InlineData("glass.download.oversize")]
    [InlineData("glass.identity.registration")]
    [InlineData("glass.identity.mileage")]
    [InlineData("glass.identity.natcode")]
    [InlineData("glass.export.empty")]
    public void LatestConfirmedFailedUnimportedStaffOrConnectorReturnCanBeReopened(string failureCode)
    {
        var session = Session(GlassRepairEstimateSessionState.Failed) with
        {
            FailureCode = failureCode,
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
            OwnerKind = ActorKind.Automation,
        };

        var selected = GlassRepairEstimateSessionPolicy.LatestRefusedReturn(
            [new(session, RelayConfirmed: true, ImportedEstimateId: null)]);

        Assert.NotNull(selected);
        Assert.Equal(session.Id, selected.Session.Id);
    }

    [Fact]
    public void AFailedFetchAgainRetrievalOutcomeStillQualifiesWithoutHistoricalRefusalState()
    {
        var session = Session(GlassRepairEstimateSessionState.Failed) with
        {
            FailureCode = "glass.export.ambiguous",
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
        };

        Assert.NotNull(GlassRepairEstimateSessionPolicy.LatestRefusedReturn(
            [new(session, RelayConfirmed: true, ImportedEstimateId: null)]));
    }

    [Theory]
    [InlineData("glass.export.none")]
    [InlineData("glass.transport.unknown")]
    public void AConfirmedReturnWhoseRetrievalWaitGaveUpStillQualifies(string failureCode)
    {
        var session = Session(GlassRepairEstimateSessionState.Failed) with
        {
            FailureCode = failureCode,
            GaveUpWaitingForGlass = true,
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
        };

        Assert.NotNull(GlassRepairEstimateSessionPolicy.LatestRefusedReturn(
            [new(session, RelayConfirmed: true, ImportedEstimateId: null)]));
    }

    [Fact]
    public void LaterImportedReturnSupersedesAnEarlierRefusalEvenForAnotherEstimate()
    {
        var refusal = Session(GlassRepairEstimateSessionState.Failed) with
        {
            FailureCode = GlassRepairEstimateSessionPolicy.ExportUnreadableFailureCode,
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
        };
        var imported = Session(GlassRepairEstimateSessionState.Completed) with
        {
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 31, 0, TimeSpan.Zero),
        };

        Assert.Null(GlassRepairEstimateSessionPolicy.LatestRefusedReturn(
        [
            new(refusal, RelayConfirmed: true, ImportedEstimateId: null),
            new(imported, RelayConfirmed: true, ImportedEstimateId: Guid.NewGuid()),
        ]));
    }

    [Fact]
    public void AnUnconfirmedLaterSessionDoesNotSupersedeTheConfirmedRefusal()
    {
        var refusal = Session(GlassRepairEstimateSessionState.Failed) with
        {
            FailureCode = GlassRepairEstimateSessionPolicy.ExportEmptyFailureCode,
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
        };
        var closedReopen = Session(GlassRepairEstimateSessionState.Cancelled) with
        {
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 31, 0, TimeSpan.Zero),
        };

        var selected = GlassRepairEstimateSessionPolicy.LatestRefusedReturn(
        [
            new(refusal, RelayConfirmed: true, ImportedEstimateId: null),
            new(closedReopen, RelayConfirmed: false, ImportedEstimateId: null),
        ]);

        Assert.NotNull(selected);
        Assert.Equal(refusal.Id, selected.Session.Id);
    }

    [Theory]
    [InlineData(GlassRepairEstimateSessionState.AwaitingImport, "glass.export.unreadable", null)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.custody.failed", null)]
    [InlineData(GlassRepairEstimateSessionState.Failed, "glass.export.unreadable", "imported")]
    public void LatestConfirmedOutcomeThatIsNotAnEligibleFailedRefusalSuppressesOlderRefusal(
        GlassRepairEstimateSessionState state, string failureCode, string? imported)
    {
        var earlier = Session(GlassRepairEstimateSessionState.Failed) with
        {
            FailureCode = GlassRepairEstimateSessionPolicy.ExportUnreadableFailureCode,
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
        };
        var later = Session(state) with
        {
            FailureCode = failureCode,
            CallbackConsumedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 31, 0, TimeSpan.Zero),
        };

        Assert.Null(GlassRepairEstimateSessionPolicy.LatestRefusedReturn(
        [
            new(earlier, RelayConfirmed: true, ImportedEstimateId: null),
            new(later, RelayConfirmed: true, ImportedEstimateId: imported is null ? null : Guid.NewGuid()),
        ]));
    }

    /// <summary>
    /// Only a changed registration on a real stock vehicle refuses a reopen or
    /// a resume, in the operator's words (9 October 2026, issue 1070). A
    /// corrected mileage continues on the registration and mileage the vehicle
    /// was made with; a placeholder holds neither at Glass's and continues on
    /// what the Case records now.
    /// </summary>
    [Theory]
    [InlineData("XY99 ZZZ", 33000L, false, null, 0L)]
    [InlineData("ab12cde", 33001L, false, "AB12 CDE", 33000L)]
    [InlineData("ab12 cde", 33001L, false, "AB12 CDE", 33000L)]
    [InlineData("XY99 ZZZ", 33001L, true, "XY99 ZZZ", 33001L)]
    public void OnlyAChangedRegistrationOnARealVehicleRefusesAReopenOrAResume(
        string registration, long mileage, bool placeholder, string? continuesOn, long continuesAt)
    {
        var link = new GlassEstimateLink("33576604", "1954488", "123456789", placeholder, "AB12 CDE", 33000);
        var reopen = () => GlassRepairEstimateSessionPolicy.RequireUnchangedEstimateVehicle(
            link, registration, mileage);
        var resume = () => GlassRepairEstimateSessionPolicy.RequireUnchangedVehicle(
            "AB12 CDE", 33000, placeholder, vehicleRecorded: true, registration, mileage);

        if (continuesOn is null)
        {
            Assert.Equal(
                "The Case registration has changed since this Glass's estimate was started. "
                + "Restore the original vehicle details to reopen it.",
                Assert.Throws<GlassRepairEstimateRefusalException>(() => reopen()).Message);
            Assert.Equal(
                "The Case registration has changed since this Glass's session started. "
                + "The session still holds the account. Restore the original vehicle details to resume, "
                + "or close the external session and confirm its closure before launching again.",
                Assert.Throws<GlassRepairEstimateRefusalException>(() => resume()).Message);
        }
        else
        {
            Assert.Equal((continuesOn, continuesAt), reopen());
            Assert.Equal((continuesOn, continuesAt), resume());
        }
    }

    /// <summary>
    /// A session that has recorded no stock vehicle yet holds nothing at
    /// Glass's, so a corrected mileage or a corrected registration is the
    /// one it goes on to use (operator, 10 October 2026; issue 1155).
    /// </summary>
    [Theory]
    [InlineData("ab12cde", 33001L)]
    [InlineData("XY99 ZZZ", 33001L)]
    public void ASessionWithNoVehicleYetFollowsTheCase(string registration, long mileage) =>
        Assert.Equal(
            (registration, mileage),
            GlassRepairEstimateSessionPolicy.RequireUnchangedVehicle(
                "AB12 CDE", 33000, placeholder: false, vehicleRecorded: false, registration, mileage));

    /// <summary>
    /// A session a connector runs is its person's through a connector of
    /// theirs, whatever its grant, and one in the Glass's window is its
    /// person's there: neither is acted on the other way, by another person or
    /// by the Automation actor. One that names no member of staff is nobody's.
    /// </summary>
    [Fact]
    public void ASessionIsItsPersonsWhereTheyRunIt()
    {
        var connectorSession = ConnectorSession(GlassRepairEstimateSessionState.Active);
        var windowSession = Session(GlassRepairEstimateSessionState.Active);
        var connector = Connector(EngineerId, "grant:one");

        GlassRepairEstimateSessionPolicy.RequireActor(connector, connectorSession);
        GlassRepairEstimateSessionPolicy.RequireActor(Connector(EngineerId, "grant:two"), connectorSession);
        GlassRepairEstimateSessionPolicy.RequireActor(Engineer, windowSession);

        foreach (var (actor, session) in new[]
        {
            (Engineer, connectorSession),
            (connector, windowSession),
            (Connector(Guid.NewGuid(), "grant:one"), connectorSession),
            (ActionActor.Automation("pegasus-automation"), connectorSession),
            (ActionActor.Automation("pegasus-automation"), windowSession),
            (connector, connectorSession with { PegasusUserId = Guid.Empty }),
        })
        {
            Assert.Throws<GlassRepairEstimateSessionConflictException>(() =>
                GlassRepairEstimateSessionPolicy.RequireActor(actor, session));
        }
    }

    /// <summary>
    /// Any member of staff may close a session a connector runs, with a
    /// reason, one that names no member of staff included. The Automation
    /// actor, a system worker and a Principal close nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaffMayCloseAConnectorsSessionWithAReason(bool namesItsPerson)
    {
        var connectorSession = ConnectorSession(GlassRepairEstimateSessionState.Active);
        if (!namesItsPerson)
        {
            connectorSession = connectorSession with { PegasusUserId = Guid.Empty };
        }
        foreach (var actor in new[]
        {
            Engineer,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            Connector(EngineerId, "grant:one"),
        })
        {
            Assert.True(GlassRepairEstimateSessionPolicy.MayClose(actor, connectorSession));
            GlassRepairEstimateSessionPolicy.ValidateClosure(
                new(actor, connectorSession.Id, 3, true, "The connector stopped."), connectorSession);
            Assert.Throws<GlassRepairEstimateRefusalException>(() =>
                GlassRepairEstimateSessionPolicy.ValidateClosure(
                    new(actor, connectorSession.Id, 3, true, " "), connectorSession));
        }

        foreach (var actor in new[]
        {
            ActionActor.Automation("pegasus-automation"),
            ActionActor.SystemWorker("worker"),
            ActionActor.Principal(Guid.NewGuid()),
        })
        {
            Assert.False(GlassRepairEstimateSessionPolicy.MayClose(actor, connectorSession));
            Assert.Throws<GlassRepairEstimateRefusalException>(() =>
                GlassRepairEstimateSessionPolicy.ValidateClosure(
                    new(actor, connectorSession.Id, 3, true, "Closed."), connectorSession));
        }
    }

    /// <summary>
    /// Staff run Glass's sessions, in the window and through their connector;
    /// the Automation actor, the system worker and a Principal never do. Use
    /// repair spec stays staff's alone in Pegasus itself, so the Automation
    /// actor and a connector are refused it.
    /// </summary>
    [Fact]
    public void OnlyStaffRunSessionsAndOnlyStaffInPegasusPutASpecInUse()
    {
        GlassRepairEstimateSessionPolicy.RequireSessionActor(Engineer);
        GlassRepairEstimateSessionPolicy.RequireSessionActor(Connector(EngineerId, "grant:one"));
        foreach (var actor in new[]
        {
            ActionActor.Automation("pegasus-automation"),
            ActionActor.SystemWorker("worker"),
            ActionActor.Principal(Guid.NewGuid()),
        })
        {
            Assert.Throws<InvalidOperationException>(() =>
                GlassRepairEstimateSessionPolicy.RequireSessionActor(actor));
        }

        RepairSpecificationPolicy.RequireStaffAuthor(Engineer);
        foreach (var actor in new[] { ActionActor.Automation("pegasus-automation"), Connector(EngineerId, "grant:one") })
        {
            var refused = Assert.Throws<InvalidOperationException>(() =>
                RepairSpecificationPolicy.RequireStaffAuthor(actor));
            Assert.Equal("Only authenticated staff can put a repair specification in use.", refused.Message);
        }
    }

    private static ActionActor Connector(Guid staffId, string grantId) =>
        ActionActor.StaffViaConnector(staffId, [StaffRole.Engineer], grantId);

    private static GlassRepairEstimateSession ConnectorSession(GlassRepairEstimateSessionState state) =>
        Session(state) with { OwnerKind = ActorKind.Automation };

    private static GlassRepairEstimateSession Session(GlassRepairEstimateSessionState state) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            EngineerId,
            CredentialGeneration: 1,
            "account-key",
            state,
            Version: 3,
            OperationKey: "op",
            DateTimeOffset.UnixEpoch,
            ProviderVehicleId: null,
            ProviderEstimateId: null,
            FailureCode: null);
}
