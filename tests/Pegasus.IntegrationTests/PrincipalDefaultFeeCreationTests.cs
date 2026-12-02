using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A new Case starts with its Principal's default fee as its agreed fee
/// (operator, 5 October 2026), so the fee note is not a report blocker. The
/// value is the Principal's, tagged as such, until staff change it. It also
/// starts with a Good pre-incident condition under the default's recorder,
/// so the condition is not a report blocker either.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalDefaultFeeCreationTests
{
    /// <summary>
    /// The seeded Principals whose default fee is not the standard one: each
    /// follows the agreed fee its own fee notes show, before VAT.
    /// </summary>
    private static readonly (decimal Fee, string[] Codes)[] FeesApartFromTheStandard =
    [
        (180.00m, ["ABRAHAMS", "AMS", "AVI", "BC", "BLACK", "DFD", "KBS", "MP", "OAK", "PW", "QCL", "QDOS", "RJS", "SWAN", "TEN", "WLS", "YML"]),
        (100.00m, ["ALS", "AX"]),
        (80.00m, ["CW"]),
        (125.00m, ["ROZZII"]),
        (200.00m, ["NORTHONE", "TA"])
    ];

    [Fact]
    public async Task EverySeededPrincipalStartsAtItsOwnDefaultFee()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();

        var fees = await context.Principals.AsNoTracking().ToDictionaryAsync(item => item.Code, item => item.DefaultFee);

        Assert.Equal(150.00m, PrincipalDefaultFeePolicy.Standard);
        Assert.NotEmpty(fees);
        var apart = FeesApartFromTheStandard
            .SelectMany(group => group.Codes.Select(code => (code, group.Fee)))
            .ToDictionary(pair => pair.code, pair => pair.Fee);
        Assert.All(apart.Keys, code => Assert.True(fees.ContainsKey(code), code));
        foreach (var (code, fee) in fees)
        {
            Assert.Equal(apart.GetValueOrDefault(code, PrincipalDefaultFeePolicy.Standard), fee);
        }
    }

    [Fact]
    public async Task AnAcceptedCaseStartsWithItsPrincipalsDefaultFee()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, QdosPrincipal.Code);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        await SetQdosFeeAsync(factory.Services, 212.50m);

        await using var scope = factory.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>().ExecuteAsync(
            new(
                receipt.Id,
                0,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                $"case-accept:{Guid.NewGuid():N}",
                CaseType.Inspection,
                QdosPrincipal.Code,
                new(true, true)),
            CancellationToken.None);

        await AssertPrincipalFeeAsync(factory.Services, outcome.Identity.CaseId, "212.50");
    }

    [Fact]
    public async Task AManualCaseStartsWithItsPrincipalsDefaultFee()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        await SetQdosFeeAsync(factory.Services, 99.99m);

        await using var scope = factory.Services.CreateAsyncScope();
        var identity = await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                $"manual-create:{Guid.NewGuid():N}",
                QdosPrincipal.Code,
                CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "C-1", VehicleRegistration: "AB12CDE")),
            CancellationToken.None);

        await AssertPrincipalFeeAsync(factory.Services, identity.CaseId, "99.99");
    }

    private static async Task SetQdosFeeAsync(IServiceProvider services, decimal fee)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        await context.Principals
            .Where(item => item.Code == QdosPrincipal.Code)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.DefaultFee, fee));
    }

    private static async Task AssertPrincipalFeeAsync(IServiceProvider services, Guid caseId, string expected)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var fee = await context.CaseAssessmentFields.AsNoTracking().SingleAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.AgreedFee);
        Assert.Equal(expected, fee.Value);
        Assert.Equal(nameof(ActorKind.Automation), fee.RecordedByKind);
        Assert.Equal(PrincipalDefaultFeePolicy.RecorderId, fee.RecordedBy);

        var condition = await context.CaseAssessmentFields.AsNoTracking().SingleAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.VehicleCondition);
        Assert.Equal(VehicleConditionDefault.Code, condition.Value);
        Assert.Equal(nameof(ActorKind.Automation), condition.RecordedByKind);
        Assert.Equal(VehicleConditionDefault.RecorderId, condition.RecordedBy);
    }
}
