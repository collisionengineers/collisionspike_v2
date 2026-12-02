using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class InspectionAddressChoicesPersistenceTests
{
    [Fact]
    public async Task StoragePersistsAndPrincipalHistoryIsDistinctNewestFirst()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = AutomationMcpTestSupport.WithAutomationMcp(baseFactory);
        var currentId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(factory);
        var priorIds = await CloneCasesAsync(factory, currentId, 4);
        var duplicateOlderId = priorIds[0];
        var duplicateNewerId = priorIds[1];
        var newestId = priorIds[2];
        var imageBasedId = priorIds[3];

        await SaveInspectionAsync(factory, currentId, "99 Current Road", "14 Storage Lane");
        await SaveInspectionAsync(factory, duplicateOlderId, "1 Previous Street");
        await SaveInspectionAsync(factory, duplicateNewerId, "1 previous street");
        await SaveInspectionAsync(factory, newestId, "2 Newer Avenue");
        await SaveInspectionAsync(
            factory,
            imageBasedId,
            Ext18InspectionAddressPolicy.ImageBasedAssessment,
            mode: CaseInspectionMode.ImageBasedAssessment);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            await SetConfirmationTimeAsync(context, duplicateOlderId, new(2031, 5, 1, 9, 0, 0, TimeSpan.Zero));
            await SetConfirmationTimeAsync(context, duplicateNewerId, new(2031, 5, 2, 9, 0, 0, TimeSpan.Zero));
            await SetConfirmationTimeAsync(context, newestId, new(2031, 5, 3, 9, 0, 0, TimeSpan.Zero));
        }

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var services = verificationScope.ServiceProvider;
        var projection = await services.GetRequiredService<ICaseDataQueries>()
            .GetAsync(currentId, CaseWorkSelector.Current, CancellationToken.None);
        var previous = await services.GetRequiredService<IInspectionAddressChoicesQueries>()
            .GetPreviousAddressesAsync(currentId, CancellationToken.None);

        Assert.Equal("14 Storage Lane", projection?.Inspection.StorageLocation?.Confirmed?.Value);
        Assert.Equal(
            CaseDataSourceKind.StaffCorrection,
            projection?.Inspection.StorageLocation?.Confirmed?.Source.Kind);
        Assert.Null(projection?.Inspection.RepairerAddress?.Current?.Value);
        Assert.Equal(["2 Newer Avenue", "1 previous street"], previous);
        Assert.DoesNotContain("99 Current Road", previous);
        Assert.DoesNotContain(Ext18InspectionAddressPolicy.ImageBasedAssessment, previous);
    }

    /// <summary>
    /// A Case offers the active reviewed inspection locations linked to its
    /// Principal, ordered by name alone (docs/product/vehicle-checks-and-valuations.md: reference data "may rank
    /// suggestions but never choose an address").
    /// </summary>
    [Fact]
    public async Task ReviewedLocationsAreThePrincipalsActiveLinkedRowsInNameOrder()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = AutomationMcpTestSupport.WithAutomationMcp(baseFactory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Guid casePrincipalId;
        Guid otherPrincipalId;
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            casePrincipalId = await context.Cases.Where(item => item.Id == caseId)
                .Select(item => item.PrincipalId).SingleAsync();
            otherPrincipalId = await context.Principals.Where(item => item.Id != casePrincipalId)
                .OrderBy(item => item.Code).Select(item => item.Id).FirstAsync();
        }
        var locations = services.GetRequiredService<IInspectionLocationAdministration>();
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        async Task<Guid> SaveLocationAsync(string name, string address, bool active, Guid principalId) =>
            (await locations.SaveAsync(
                new(
                    administrator,
                    name,
                    address,
                    "TE1 1ST",
                    active,
                    "register",
                    $"row-{name}",
                    new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero),
                    [principalId],
                    $"inspection-location:{name}"),
                CancellationToken.None)).Id;
        var charlie = await SaveLocationAsync("Charlie Yard", "3 Test Street, Testtown", true, casePrincipalId);
        var alpha = await SaveLocationAsync("Alpha Body Centre", "1 Test Street, Testtown", true, casePrincipalId);
        await SaveLocationAsync("Bravo Garage", "2 Test Street, Testtown", false, casePrincipalId);
        await SaveLocationAsync("Delta Depot", "4 Test Street, Testtown", true, otherPrincipalId);

        var offered = await services.GetRequiredService<IInspectionAddressChoicesQueries>()
            .GetDirectoryLocationsAsync(caseId, CancellationToken.None);

        Assert.Equal(
            [
                new DirectoryInspectionLocation(alpha, "Alpha Body Centre", "1 Test Street, Testtown"),
                new DirectoryInspectionLocation(charlie, "Charlie Yard", "3 Test Street, Testtown")
            ],
            offered);
        await Assert.ThrowsAsync<ArgumentException>(() => services.GetRequiredService<IInspectionAddressChoicesQueries>()
            .GetDirectoryLocationsAsync(Guid.Empty, CancellationToken.None));
    }

    [Fact]
    public async Task AutomationDetailsUpdatePreservesStorageLocation()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = AutomationMcpTestSupport.WithAutomationMcp(baseFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("http://localhost")
        });
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(factory);
        await SaveInspectionAsync(factory, caseId, "99 Current Road", "14 Storage Lane");
        var version = await AutomationMcpTestSupport.GetWorkflowVersionAsync(factory, caseId);
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, "automation.cases");
        var lease = await AutomationMcpTestSupport.BeginEditAsync(client, token, caseId, version, 41);

        using var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                42,
                "pegasus_case_update_details",
                new
                {
                    caseId,
                    expectedVersion = lease.CaseVersion,
                    editLeaseToken = lease.LeaseToken,
                    operationKey = $"mcp:inspect-at-{Guid.NewGuid():N}",
                    reason = "Updated an unrelated case detail",
                    claimantName = "Updated claimant"
                }));
        _ = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var projection = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("14 Storage Lane", projection?.Inspection.StorageLocation?.Confirmed?.Value);
    }

    private static async Task SaveInspectionAsync(
        WebApplicationFactory<Program> factory,
        Guid caseId,
        string address,
        string? storageLocation = null,
        CaseInspectionMode mode = CaseInspectionMode.PhysicalAddress)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var current = await services.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The accepted case was not found.");
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var lease = await services.GetRequiredService<CaseEditLeases>()
            .ClaimAsync(
                new(caseId, current.Version, actor, $"lease-{Guid.NewGuid():N}"),
                CancellationToken.None);
        await services.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                current.Version,
                actor,
                $"save-{Guid.NewGuid():N}",
                "Confirmed inspection choice fixture",
                lease.Token)
            {
                Inspection = new(
                    mode == CaseInspectionMode.ImageBasedAssessment
                        ? CaseReportAddressTreatment.ImageBasedAssessment
                        : CaseReportAddressTreatment.PhysicalVehicleLocation,
                    address,
                    null,
                    storageLocation,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null)
            },
            CancellationToken.None);
    }

    private static async Task<Guid[]> CloneCasesAsync(
        WebApplicationFactory<Program> factory,
        Guid sourceCaseId,
        int count)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var sourceCase = await context.Cases.AsNoTracking()
            .SingleAsync(item => item.Id == sourceCaseId);
        var sourceSnapshot = await context.CaseDataSnapshots.AsNoTracking()
            .SingleAsync(item => item.WorkId == sourceCaseId);
        var ids = new Guid[count];
        for (var index = 0; index < count; index++)
        {
            var caseId = Guid.NewGuid();
            ids[index] = caseId;
            var sequence = sourceCase.Sequence + index + 1;
            var clone = new CaseEntity
            {
                Id = caseId,
                PrincipalId = sourceCase.PrincipalId,
                SequenceLineageId = sourceCase.SequenceLineageId,
                Year = sourceCase.Year,
                Sequence = sequence,
                Reference = $"{sourceCase.Reference}-H{index + 1}",
                Type = sourceCase.Type,
                InitialState = sourceCase.InitialState,
                CustodyState = sourceCase.CustodyState,
                OriginIntakeReceiptId = sourceCase.OriginIntakeReceiptId,
                InstructionComplete = sourceCase.InstructionComplete,
                ImagesComplete = sourceCase.ImagesComplete,
                CreatedAtUtc = sourceCase.CreatedAtUtc.AddMinutes(index + 1),
                ConcurrencyToken = Guid.NewGuid()
            };
            context.Cases.Add(clone);
            context.CaseDataSnapshots.Add(new()
            {
                WorkId = caseId,
                OriginIntakeReceiptId = sourceSnapshot.OriginIntakeReceiptId,
                OriginSourceChannel = sourceSnapshot.OriginSourceChannel,
                OriginExternalReceiptToken = sourceSnapshot.OriginExternalReceiptToken,
                OriginSourceHash = sourceSnapshot.OriginSourceHash,
                OriginReceivedAtUtc = sourceSnapshot.OriginReceivedAtUtc,
                SourceReaderKey = sourceSnapshot.SourceReaderKey,
                SourceReaderVersion = sourceSnapshot.SourceReaderVersion,
                ExtractionPolicyKey = sourceSnapshot.ExtractionPolicyKey,
                ExtractionPolicyVersion = sourceSnapshot.ExtractionPolicyVersion,
                CompletenessPolicyKey = sourceSnapshot.CompletenessPolicyKey,
                CompletenessPolicyVersion = sourceSnapshot.CompletenessPolicyVersion,
                CompletenessPolicySatisfied = sourceSnapshot.CompletenessPolicySatisfied,
                AcceptedAtUtc = sourceSnapshot.AcceptedAtUtc.AddMinutes(index + 1)
            });
            context.CaseWorkflows.Add(new()
            {
                CaseId = caseId,
                Case = clone,
                State = nameof(CaseLifecycleState.NotReady),
                ConcurrencyToken = Guid.NewGuid()
            });
        }
        await context.SaveChangesAsync();
        return ids;
    }

    private static Task<int> SetConfirmationTimeAsync(
        PegasusDbContext context,
        Guid caseId,
        DateTimeOffset confirmedAtUtc) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseDataFields SET ConfirmedAtUtc = {confirmedAtUtc} WHERE WorkId = {caseId} AND FieldName = {"inspection_address"} AND ValueKind = {"confirmed"}");
}
