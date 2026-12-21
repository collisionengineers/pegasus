using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Triage;

namespace Pegasus.Core.Tests.Triage;

public sealed class TriageCaseLinkValidationTests
{
    private static readonly ActionActor Actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    private static TriageCaseLinkRequest Request(string token = "", string reason = "Same vehicle.") =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, 2, Actor, "operation-key", reason, token);

    [Fact]
    public void TheArgumentsCheckLeavesTheCaseTokenToTheCaller()
    {
        TriageLifecycleRules.ValidateCaseLinkArguments(Request(token: string.Empty));
        TriageLifecycleRules.ValidateCaseLinkArguments(Request(token: "   "));
    }

    [Fact]
    public void TheFullCheckStillRequiresTheCaseToken()
    {
        var blank = Assert.Throws<ArgumentException>(() => TriageLifecycleRules.ValidateCaseLink(Request(token: " ")));
        Assert.Contains("An active case edit lease token is required.", blank.Message, StringComparison.Ordinal);
        TriageLifecycleRules.ValidateCaseLink(Request(token: "case-token"));
    }

    [Fact]
    public void TheArgumentsCheckRefusesWhatIsWrongInTheRequest()
    {
        var noReason = Assert.Throws<ArgumentException>(() => TriageLifecycleRules.ValidateCaseLinkArguments(Request(reason: " ")));
        Assert.Contains("A reason is required.", noReason.Message, StringComparison.Ordinal);
    }
}
