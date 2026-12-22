using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Workflow;

public sealed class WorkflowProfileTests
{
    private static readonly Guid ProfileId = Guid.Parse("7d1a3c52-0b6e-4a0f-8f0e-5d2b9c4e6a71");

    private static readonly ActionActor Administrator =
        ActionActor.Staff(Guid.Parse("6a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b"), [StaffRole.Administrator]);

    private static readonly ActionActor Engineer =
        ActionActor.Staff(Guid.Parse("a0c6b7f1-5d1e-4b62-9a0b-6a3a2f1d8c44"), [StaffRole.Engineer]);

    [Fact]
    public async Task ASaveKeepsEverySwitchAsPostedAndTrimsTheName()
    {
        var store = new RecordingStore();
        var requires = new WorkflowProfileRequirements { VehicleMileage = false, Images = false };

        await new SaveWorkflowProfile(store).ExecuteAsync(
            Save("  Court work  ") with { Requires = requires }, CancellationToken.None);

        Assert.Equal("Court work", store.Saved!.Name);
        Assert.Equal(requires, store.Saved.Requires);
    }

    [Fact]
    public async Task EachPromptMustBeOneOfTheThree()
    {
        var store = new RecordingStore();
        var unknown = (CreateAuditPrompt)3;
        foreach (var request in new[]
        {
            Save("Court work") with { Prompt = unknown }, Save("Court work") with { StandaloneAuditPrompt = unknown }
        })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                new SaveWorkflowProfile(store).ExecuteAsync(request, CancellationToken.None));
        }

        Assert.Null(store.Saved);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ANameIsRequired(string name) =>
        Assert.Equal(WorkflowProfileError.NameMissing, await SaveRefusalAsync(Save(name)));

    [Fact]
    public async Task ANameHoldsAHundredCharactersAndNoMore()
    {
        var store = new RecordingStore();
        await new SaveWorkflowProfile(store).ExecuteAsync(Save(new string('a', 100)), CancellationToken.None);

        Assert.Equal(100, store.Saved!.Name.Length);
        Assert.Equal(WorkflowProfileError.NameTooLong, await SaveRefusalAsync(Save(new string('a', 101))));
    }

    [Fact]
    public async Task TheDefaultKeepsItsNameAndIsNeverRemoved()
    {
        var store = new RecordingStore();
        var save = Save(WorkflowProfile.DefaultName) with { ProfileId = WorkflowProfile.DefaultId, ExpectedVersion = 1 };
        await new SaveWorkflowProfile(store).ExecuteAsync(save, CancellationToken.None);

        Assert.Equal(WorkflowProfile.DefaultId, store.Saved!.ProfileId);
        Assert.Equal(WorkflowProfileError.DefaultIsFixed, await SaveRefusalAsync(save with { Name = "Standard" }));
        var refusal = await Assert.ThrowsAsync<WorkflowProfileException>(() =>
            new RemoveWorkflowProfile(store).ExecuteAsync(
                new(WorkflowProfile.DefaultId, 1, Administrator, "remove"), CancellationToken.None));
        Assert.Equal(WorkflowProfileError.DefaultIsFixed, refusal.Error);
        Assert.Null(store.Removed);
    }

    [Fact]
    public async Task OnlyAnAdministratorReadsOrChangesProfiles()
    {
        var store = new RecordingStore();

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new ListWorkflowProfiles(store).ExecuteAsync(Engineer, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new SaveWorkflowProfile(store).ExecuteAsync(
                Save("Court work") with { Actor = Engineer }, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new RemoveWorkflowProfile(store).ExecuteAsync(
                new(ProfileId, 1, Engineer, "remove"), CancellationToken.None));
        Assert.Null(store.Saved);
        Assert.Null(store.Removed);
    }

    private static SaveWorkflowProfileRequest Save(string name) =>
        new(ProfileId, name, new(), 0, Administrator, "save");

    private static async Task<WorkflowProfileError> SaveRefusalAsync(SaveWorkflowProfileRequest request)
    {
        var store = new RecordingStore();
        var refusal = await Assert.ThrowsAsync<WorkflowProfileException>(() =>
            new SaveWorkflowProfile(store).ExecuteAsync(request, CancellationToken.None));
        Assert.Null(store.Saved);
        return refusal.Error;
    }

    private sealed class RecordingStore : IWorkflowProfileStore
    {
        public SaveWorkflowProfileRequest? Saved { get; private set; }

        public RemoveWorkflowProfileRequest? Removed { get; private set; }

        public Task<IReadOnlyList<WorkflowProfileUse>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WorkflowProfileUse>>([]);

        public Task<WorkflowProfile> SaveAsync(
            SaveWorkflowProfileRequest request, CancellationToken cancellationToken)
        {
            Saved = request;
            return Task.FromResult(
                new WorkflowProfile(request.ProfileId, request.Name, request.Requires, request.ExpectedVersion + 1));
        }

        public Task RemoveAsync(RemoveWorkflowProfileRequest request, CancellationToken cancellationToken)
        {
            Removed = request;
            return Task.CompletedTask;
        }
    }
}
