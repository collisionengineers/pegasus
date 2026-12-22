using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;

namespace Pegasus.Core.Tests.Lifecycle;

public sealed class InsurerAuditReportsTests
{
    private static readonly SaveInsurerAuditReportsRequest Save = new(
        ThirdPartyInsurers.Hastings,
        ClaimSourceAuditReports.Allow,
        1,
        ActionActor.Staff(Guid.Parse("6a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b"), [StaffRole.Administrator]),
        "save");

    [Fact]
    public async Task OnlyAnAdministratorReadsOrChangesASetting()
    {
        var store = new RecordingStore();
        var administration = new InsurerAuditReportsAdministration(store);
        var engineer = ActionActor.Staff(Guid.Parse("a0c6b7f1-5d1e-4b62-9a0b-6a3a2f1d8c44"), [StaffRole.Engineer]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => administration.ListAsync(engineer, default));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => administration.SaveAsync(Save with { Actor = engineer }, default));
        Assert.Null(store.Saved);

        await administration.SaveAsync(Save, default);
        Assert.Equal(Save, store.Saved);
    }

    [Fact]
    public async Task ASaveNamesARecognisedInsurerAKnownSettingAndAVersion()
    {
        var store = new RecordingStore();
        var administration = new InsurerAuditReportsAdministration(store);
        foreach (var request in new[]
        {
            Save with { Insurer = "Hastings Direct" },
            Save with { Setting = (ClaimSourceAuditReports)3 },
            Save with { ExpectedVersion = 0 },
            Save with { OperationKey = " " }
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => administration.SaveAsync(request, default));
        }

        Assert.Null(store.Saved);
    }

    private sealed class RecordingStore : IInsurerAuditReportsStore
    {
        public SaveInsurerAuditReportsRequest? Saved { get; private set; }

        public Task<IReadOnlyList<InsurerAuditReports>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<InsurerAuditReports>>([]);

        public Task<InsurerAuditReports> SaveAsync(
            SaveInsurerAuditReportsRequest request, CancellationToken cancellationToken)
        {
            Saved = request;
            return Task.FromResult(new InsurerAuditReports(request.Insurer, request.Setting, request.ExpectedVersion + 1));
        }
    }
}
