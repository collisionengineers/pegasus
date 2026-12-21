using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Web.Mcp;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// What a tool reads from the resolved context instead of assuming the
/// Automation Actor: the actor, and the labels a
/// document, an estimate, a staged upload, a submitted source and the call's
/// own history row carry. For a member of staff signed in from Pegasus
/// Desktop the actor is the person and what is filed keeps its AI mark.
/// </summary>
public sealed class ConnectorActorContextTests
{
    private static readonly Guid StaffId = Guid.Parse("5a0f3a7e-93a5-4d0e-9d0e-2f1c1f6d7b11");

    private static readonly string[] Scopes = [AutomationMcp.CasesScope, AutomationMcp.SendScope];

    [Fact]
    public void TheAutomationActorKeepsItsLabels()
    {
        var context = AutomationActorContext.ForAutomation("pegasus-automation", Scopes, "trace-1");

        Assert.False(context.IsStaff);
        Assert.Equal(ActorKind.Automation, context.Actor.Kind);
        Assert.Equal("pegasus-automation", context.Actor.SubjectId);
        Assert.False(context.Actor.ViaConnector);
        Assert.False(context.Actor.ThroughAssistant);
        Assert.Equal("pegasus-automation", context.UploadOwner);
        Assert.Equal(ActorKind.Automation, context.UploadActor.Kind);
        Assert.Equal("pegasus-automation", context.UploadActor.SubjectId);
        Assert.Equal("automation:pegasus-automation", context.IntakeSubmitter);
        Assert.Equal(DocumentSource.Automation, context.DocumentSource);
        Assert.Equal("automation:", context.SourceIdentityPrefix);
        Assert.Equal(RepairSpecificationSourceRoute.AiDraft, context.EstimateRoute);
        Assert.True(context.EstimateAwaitsUse);
        Assert.Equal(AutomationMcpAuditor.AutomationAggregateType, context.AuditArea);
        Assert.Equal(Scopes, context.Scopes);
    }

    [Theory]
    [InlineData(StaffRole.User)]
    [InlineData(StaffRole.Engineer)]
    [InlineData(StaffRole.Administrator)]
    public void AMemberOfStaffIsTheActorAndWhatIsFiledKeepsItsAiMarkWhateverTheirRole(StaffRole role)
    {
        var context = AutomationActorContext.ForDesktop(StaffId, role, Scopes, "trace-2");

        Assert.True(context.IsStaff);
        Assert.Equal(ActorKind.Staff, context.Actor.Kind);
        Assert.Equal(StaffId.ToString("D"), context.Actor.SubjectId);
        Assert.Equal(role, Assert.Single(context.Actor.Roles));
        Assert.Same(context.Actor, context.UploadActor);
        Assert.Equal($"staff:{StaffId:D}", context.UploadOwner);
        Assert.Equal($"staff:{StaffId:D}", context.IntakeSubmitter);
        Assert.Equal(AutomationClientRegistry.DesktopAggregateType, context.AuditArea);
        Assert.False(context.Actor.ViaConnector);
        Assert.True(context.Actor.FromDesktop);
        Assert.True(context.Actor.ThroughAssistant);

        // Under their name, but marked AI.
        Assert.Equal(DocumentSource.Automation, context.DocumentSource);
        Assert.Equal("automation:", context.SourceIdentityPrefix);
        Assert.Equal(RepairSpecificationSourceRoute.AiDraft, context.EstimateRoute);
        Assert.True(context.EstimateAwaitsUse);
        Assert.False(RepairSpecificationPolicy.BecomesCurrentWhenCreated(
            context.Actor, context.EstimateRoute, awaitsUse: false));
        Assert.False(RepairSpecificationPolicy.BecomesCurrentWhenCreated(
            context.Actor, RepairSpecificationSourceRoute.Json, context.EstimateAwaitsUse));
    }

    /// <summary>
    /// Through a connector the actor is the same person with the same labels,
    /// in the connector's own Action logs area, and it carries the grant it
    /// was approved under.
    /// </summary>
    [Fact]
    public void AConnectorsActorIsThePersonWithItsMark()
    {
        var context = AutomationActorContext.ForConnector(StaffId, StaffRole.Engineer, "grant:7", Scopes, "trace-5");

        Assert.True(context.IsStaff);
        Assert.Equal(ActorKind.Staff, context.Actor.Kind);
        Assert.Equal(StaffId.ToString("D"), context.Actor.SubjectId);
        Assert.Equal(StaffRole.Engineer, Assert.Single(context.Actor.Roles));
        Assert.True(context.Actor.ViaConnector);
        Assert.Equal("grant:7", context.Actor.ConnectorGrant);
        Assert.Equal($"staff:{StaffId:D}", context.UploadOwner);
        Assert.Equal($"staff:{StaffId:D}", context.IntakeSubmitter);
        Assert.Equal(AutomationClientRegistry.ConnectorAggregateType, context.AuditArea);
        Assert.Equal(DocumentSource.Automation, context.DocumentSource);
        Assert.Equal(RepairSpecificationSourceRoute.AiDraft, context.EstimateRoute);
        Assert.True(context.EstimateAwaitsUse);
    }

    /// <summary>
    /// No tool reaches a right only an Administrator holds, so the refusal is
    /// held here at its one translation: a member of staff reads the
    /// operator's sentence, and the Automation Actor the sentence
    /// that names it.
    /// </summary>
    [Fact]
    public async Task ARefusedRightIsWordedForWhoeverTheCallIsMadeFor()
    {
        var user = AutomationActorContext.ForDesktop(StaffId, StaffRole.User, Scopes, "trace-3");
        Assert.False(StaffAuthorization.IsAuthorized(user.Actor, StaffAccessRight.ManageStaffAccounts));
        Assert.True(StaffAuthorization.IsAuthorized(user.Actor, StaffAccessRight.PerformCasework));

        var staffRefusal = await Assert.ThrowsAsync<McpException>(() =>
            AutomationMcpErrors.ExecuteAsync<int>(
                user,
                () =>
                {
                    StaffAuthorization.Require(user.Actor, StaffAccessRight.ManageStaffAccounts);
                    return Task.FromResult(0);
                }));
        Assert.Equal(Pegasus.Web.Presentation.OperatorLabels.DesktopSignIn.ActionNotAllowed, staffRefusal.Message);

        var automation = AutomationActorContext.ForAutomation("pegasus-automation", Scopes, "trace-4");
        var automationRefusal = await Assert.ThrowsAsync<McpException>(() =>
            AutomationMcpErrors.ExecuteAsync<int>(
                automation,
                () =>
                {
                    StaffAuthorization.Require(automation.Actor, StaffAccessRight.ManageStaffAccounts);
                    return Task.FromResult(0);
                }));
        Assert.Equal("The Automation actor is not authorized for this action.", automationRefusal.Message);
    }
    [Theory]
    [InlineData(ActorKind.Staff, "Sarah Patel", true)]
    [InlineData(ActorKind.Staff, null, false)]
    [InlineData(ActorKind.Automation, "Sarah Patel", false)]
    public async Task CaseLeaseConflictNamesOnlyAResolvedStaffHolder(ActorKind kind, string? name, bool named)
    {
        var caseId = Guid.NewGuid();
        var actor = ActionActor.Automation("automation");
        var frame = new CaseSectionFrame(
            new CaseSearchItem(caseId, "QDOS123", null, CaseType.Inspection, "QDOS",
                CaseLifecycleState.NotReady, null, null, null, null,
                DateTimeOffset.UtcNow, "mail", DateTimeOffset.UtcNow),
            null!, new CaseEditLeaseSnapshot(Guid.NewGuid().ToString("D"), kind, DateTimeOffset.UtcNow.AddMinutes(5), "key"));
        var message = await AutomationActorResolver.DescribeCaseLeaseConflictAsync(
            new FixedCaseFrame(frame), new FixedHolder(name), caseId, actor, CancellationToken.None);
        Assert.Equal(named ? "QDOS123 is currently being edited by Sarah Patel. Try again once they finish." : null, message);
        var context = AutomationActorContext.ForAutomation("automation", Scopes, "trace");
        context.DescribeCaseLeaseConflictAsync = _ => Task.FromResult(message);
        var error = await Assert.ThrowsAsync<McpException>(() => AutomationMcpErrors.ExecuteAsync<int>(context,
            () => throw new CaseEditLeaseConflictException(caseId, 9)));
        if (named) Assert.Equal(message, error.Message);
        else Assert.Contains("case edit authority is already held", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An estimate the import cannot take is a refusal that says why (production: 14 calls of
    /// pegasus_estimate_import answered "The automation action failed."); only an unexpected
    /// failure is that sentence, and only it is a fault the filter leaves logged at Error.
    /// </summary>
    [Fact]
    public async Task AnEstimateTheImportRejectsIsARefusalAndAnUnexpectedFailureIsAFault()
    {
        var context = AutomationActorContext.ForAutomation("automation", Scopes, "trace");
        var refusal = await Assert.ThrowsAsync<McpException>(() => AutomationMcpErrors.ExecuteAsync<int>(
            context, () => throw new EstimateParseRejectedException("The estimate format has not completed unambiguously.")));
        Assert.Equal("The estimate format has not completed unambiguously.", refusal.Message);
        Assert.True(AutomationRefusalFilter.IsRefusal(refusal));

        var fault = await Assert.ThrowsAsync<AutomationFaultException>(() => AutomationMcpErrors.ExecuteAsync<int>(
            context, () => throw new TimeoutException("sql")));
        Assert.Equal("The automation action failed.", fault.Message);
        Assert.IsType<TimeoutException>(fault.InnerException);
        Assert.False(AutomationRefusalFilter.IsRefusal(fault));
        Assert.False(AutomationRefusalFilter.IsRefusal(
            new McpProtocolException("bad", McpErrorCode.InvalidParams)));
    }

    [Theory]
    [InlineData("Held, Review")]
    [InlineData("Held,Review")]
    [InlineData("3")]
    [InlineData("99")]
    [InlineData("")]
    public void AnEnumNameIsOneDefinedNameNeverACombinationOrANumber(string value)
    {
        Assert.False(AutomationMcpErrors.TryParseName<CaseLifecycleState>(value, out _));
        Assert.Throws<McpException>(() => AutomationMcpErrors.ParseName<CaseLifecycleState>(value, "refused"));
        Assert.False(AutomationMcpErrors.TryParseName<CaseType>("Inspection, Audit", out _));
    }

    private static readonly string[] ExpectedCardSources = ["Glasses", "Cazana", "Brego", "SuperCap", "Cap", "ManualMarketResearch"];

    private static readonly string[] ExpectedGuideSources = ["Glasses", "Cazana", "Brego", "SuperCap", "Cap"];

    /// <summary>
    /// A wrong valuation source names what the tool takes, never a value Core refuses for it: a saved
    /// card is a guide or typed market research, a fetch is a guide, and neither is EngineersValue
    /// or AiMarketResearch.
    /// </summary>
    [Fact]
    public void AValuationSourceRefusalListsOnlyWhatTheToolTakes()
    {
        Assert.Equal(ExpectedCardSources, ValuationMcpTools.CardSourceNames);
        Assert.Equal(ExpectedGuideSources, ValuationMcpTools.GuideSourceNames);
        Assert.DoesNotContain(nameof(ValuationSource.EngineersValue), ValuationMcpTools.CardSourceNames);
        Assert.DoesNotContain(nameof(ValuationSource.AiMarketResearch), ValuationMcpTools.CardSourceNames);
        Assert.DoesNotContain(nameof(ValuationSource.ManualMarketResearch), ValuationMcpTools.GuideSourceNames);
    }

    [Theory]
    [InlineData("held", CaseLifecycleState.Held)]
    [InlineData(" ReportSent ", CaseLifecycleState.ReportSent)]
    public void AnEnumNameIsTakenInAnyCase(string value, CaseLifecycleState expected) =>
        Assert.Equal(expected, AutomationMcpErrors.ParseName<CaseLifecycleState>(value, "refused"));

    [Fact]
    public async Task UnreadableCaseLeaseKeepsTheExistingRefusal()
    {
        var context = AutomationActorContext.ForAutomation("automation", Scopes, "trace");
        context.DescribeCaseLeaseConflictAsync = _ => throw new InvalidOperationException("unavailable");
        var error = await Assert.ThrowsAsync<McpException>(() => AutomationMcpErrors.ExecuteAsync<int>(context,
            () => throw new CaseEditLeaseConflictException(Guid.NewGuid(), 9)));
        Assert.Contains("case edit authority is already held", error.Message, StringComparison.Ordinal);
        Assert.Contains("version 9", error.Message, StringComparison.Ordinal);
    }

    private sealed class FixedCaseFrame(CaseSectionFrame frame) : IGetCaseSectionFrame
    {
        public Task<CaseSectionFrame?> ExecuteAsync(GetCaseQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<CaseSectionFrame?>(frame);
    }

    private sealed class FixedHolder(string? name) : IDescribeCaseEditAuthorityHolder
    {
        public Task<CaseEditAuthorityHolder> ExecuteAsync(ActorKind? kind, string subject,
            ActionActor actor, CancellationToken cancellationToken) => Task.FromResult(new CaseEditAuthorityHolder(name));
    }

}
