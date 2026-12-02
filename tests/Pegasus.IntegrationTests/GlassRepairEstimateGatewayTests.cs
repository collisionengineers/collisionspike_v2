using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Glass;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.GlassProviderFixture;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Glass's repair-estimate gateway against a scripted
/// transport. Every stage the provider answers is played back from the shapes
/// the supplied captures record — the byte-order marked JSON, the login
/// redirect, the candidate fragment, the <c>start-ere</c> launch URL and the
/// <c>ere_callback_xml</c> relay — so the checks that matter (an application
/// failure inside an HTTP 200, an off-origin redirect, an ambiguous export) are
/// proven without a single live call.
///
/// <para>
/// Nothing here uses a real credential, registration, VIN, name or address: the
/// account is a synthetic name, the vehicle is the documented estate
/// registration AB12CDE, and the export is the parser suite's own synthetic
/// <c>&lt;Estimation&gt;</c> fixture.
/// </para>
/// </summary>
public sealed partial class GlassRepairEstimateGatewayTests
{
    private static readonly DateTimeOffset StartUtc = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    /// <summary>The export and its embedded calculation sheet, in that order.</summary>
    private static readonly string[] RetainedMediaTypes = ["application/xml", "application/pdf"];

    // ---------------------------------------------------------------- launch

    [Fact]
    public async Task ALaunchOpensTheEstimatorAtPegasusOwnCallbackAndKeepsTheProviderSessionToItself()
    {
        var harness = Harness.Create();

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(VehicleId, session.ProviderVehicleId);
        Assert.Equal(EreId, session.ProviderEstimateId);
        Assert.Null(session.FailureCode);

        var estimator = await harness.Gateway.GetEstimatorUrlAsync(
            harness.Engineer, session.Id, CancellationToken.None);
        Assert.NotNull(estimator);
        Assert.Equal(EstimatorBase.Host, estimator.Host);
        var query = QueryOf(estimator);
        Assert.Equal(CallbackBase.Host, new Uri(query["caller"]).Host);
        Assert.StartsWith(
            CallbackBase.AbsoluteUri + GlassRepairEstimateOptions.CallbackPath,
            query["caller"],
            StringComparison.Ordinal);
        // Only the caller moved: every other launch segment is the provider's.
        Assert.Equal("1788529734", query["WorkTime"]);
        Assert.Equal("D:/in.xml", query["inURI"]);
        Assert.Equal("D:/out.xml", query["outURI"]);
        Assert.Equal("glassnet", query["ucode"]);
        Assert.Equal("Test", query["scode"]);
        Assert.Equal("1005_1005_powered_by_eucomp", query["EuComp"]);
        Assert.DoesNotContain(EreSession, estimator.AbsoluteUri, StringComparison.Ordinal);
    }

    /// <summary>
    /// The estimate reads the vehicle's details after the portal's own
    /// fragments, as it opens one; only Get valuation's VIN read goes without.
    /// </summary>
    [Fact]
    public async Task ALaunchReadsTheVehicleDetailsAfterTheirFragments()
    {
        var harness = Harness.Create();

        await harness.LaunchAsync();

        var mva = harness.Mva;
        Assert.True(mva.IndexOf("/index/vehicle-details/") >= 0);
        Assert.True(mva.IndexOf("/index/vehicle-details/") < mva.IndexOf("/index/vehicle-detail-inline-fragment/"));
        Assert.True(mva.IndexOf("/index/vehicle-detail-inline-fragment/") < mva.IndexOf("/index/vehicle-details-value/"));
    }

    [Fact]
    public async Task TheSessionExistsBeforeAnythingIsCreatedInsideTheGlassAccount()
    {
        var harness = Harness.Create();

        await harness.LaunchAsync();

        Assert.Equal(
            new[]
            {
                GlassRepairEstimateSessionState.Prepared,
                GlassRepairEstimateSessionState.Prepared,
                GlassRepairEstimateSessionState.Launching,
                GlassRepairEstimateSessionState.Launching,
                GlassRepairEstimateSessionState.Launching,
                GlassRepairEstimateSessionState.Active,
            },
            harness.Store.History.Select(entry => entry.State));
        // Prepared is written before a single request reaches the provider, and
        // Launching before the stage that first creates state inside it.
        Assert.Equal(0, harness.Store.History[0].RequestsSoFar);
        Assert.Equal(harness.Mva.IndexOf("create-new-vehicle"), harness.Store.History[2].RequestsSoFar);
        Assert.Equal(harness.Mva.IndexOf("create-new-vehicle") + 1, harness.Store.History[3].RequestsSoFar);
        Assert.Equal(harness.Mva.IndexOf("start-ere"), harness.Store.History[4].RequestsSoFar);
    }

    [Theory]
    [InlineData("/", false, false)]
    [InlineData("/index/create-new-vehicle", true, false)]
    [InlineData("/ere/start-ere", true, true)]
    public async Task CancellationIsDurableAndOnlyKnownStagesResume(
        string interruptedPath, bool uncertain, bool vehicleRecorded)
    {
        using var cancelled = new CancellationTokenSource();
        var harness = Harness.Create(transport: inner => new InterruptedProvider(inner, interruptedPath, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.LaunchAsync(
            operationKey: "interrupted-launch", cancellationToken: cancelled.Token));
        var held = Assert.Single(harness.Store.Sessions.Values).Session;
        Assert.Equal(uncertain ? GlassRepairEstimateSessionState.Unknown : GlassRepairEstimateSessionState.Prepared, held.State);
        Assert.Equal(GlassFailure.Interrupted, held.FailureCode);
        var creates = harness.Mva.Count("GET /index/create-new-vehicle");
        var starts = harness.Mva.Count("POST /ere/start-ere");

        var restarted = Restarted(harness, harness.Store);
        var resumed = await restarted.ResumeAsync(
            new(harness.Engineer, held.Id, held.Version, Harness.CaseVersion, Harness.LeaseToken), CancellationToken.None);
        Assert.Equal(held.Id, resumed.Id);
        if (vehicleRecorded)
        {
            // The start went unanswered on a vehicle the session recorded. The
            // portal answers a start on a vehicle with the estimate it holds,
            // so the resume starts again there and makes no second vehicle.
            Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
            Assert.Equal(creates, harness.Mva.Count("GET /index/create-new-vehicle"));
            Assert.Equal(starts + 1, harness.Mva.Count("POST /ere/start-ere"));
            Assert.Equal(EreId, resumed.ProviderEstimateId);
        }
        else if (uncertain)
        {
            Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
            Assert.Equal(creates, harness.Mva.Count("GET /index/create-new-vehicle"));
            Assert.Equal(starts, harness.Mva.Count("POST /ere/start-ere"));
            restarted.Clock.Offset = TimeSpan.FromHours(9);
            var later = await restarted.ResumeAsync(
                new(harness.Engineer, resumed.Id, resumed.Version, Harness.CaseVersion, Harness.LeaseToken), CancellationToken.None);
            Assert.Equal(GlassRepairEstimateSessionState.Unknown, later.State);
            await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
                restarted.LaunchAsync(operationKey: "must-not-duplicate"));
        }
        else
        {
            Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
            Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
            Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        }
    }

    /// <summary>
    /// The named client abandons a slow request after its timeout, which
    /// surfaces as a cancellation the caller did not ask for. Before the
    /// session leaves Prepared nothing exists in the account, so the launch
    /// failed; after it, the provider may have acted, so the outcome is unknown.
    /// </summary>
    [Theory]
    [InlineData("/", false)]
    [InlineData("/index/create-new-vehicle", true)]
    [InlineData("/ere/start-ere", true)]
    public async Task AProviderRequestThatTimesOutSettlesByWhatTheProviderMayHaveDone(
        string timedOutPath, bool uncertain)
    {
        var harness = Harness.Create(transport: inner => new TimedOutProvider(inner, timedOutPath));

        var settled = await harness.LaunchAsync(operationKey: "timed-out-launch");

        Assert.Equal(
            uncertain ? GlassRepairEstimateSessionState.Unknown : GlassRepairEstimateSessionState.Failed,
            settled.State);
        Assert.Equal(uncertain ? GlassFailure.TransportUnknown : GlassFailure.TransportFailed, settled.FailureCode);
    }

    [Fact]
    public async Task ARecordedVehicleResumesAfterHostLossWithoutCreatingAnotherVehicle()
    {
        var before = Harness.Create();
        using var interrupted = new GatedStore(before.Store);
        var checkpoints = 0;
        interrupted.Refuse = material => material.Session.State == GlassRepairEstimateSessionState.Launching
            && material.Session.ProviderVehicleId is not null && ++checkpoints == 2
                ? new InvalidOperationException("Host stopped before the estimate-start checkpoint.") : null;
        var launch = Restarted(before, interrupted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => launch.LaunchAsync());
        var held = Assert.Single(before.Store.Sessions.Values).Session;
        Assert.Equal(GlassRepairEstimateSessionState.Launching, held.State);
        Assert.Equal(VehicleId, held.ProviderVehicleId);
        Assert.Null(held.ProviderEstimateId);

        var restarted = Restarted(before, before.Store);
        var resumed = await restarted.ResumeAsync(
            new(before.Engineer, held.Id, held.Version, Harness.CaseVersion, Harness.LeaseToken), CancellationToken.None);
        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(1, before.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(1, before.Mva.Count("POST /ere/start-ere"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "SqlServer")]
    public async Task ResumedFreshWritesRequireCurrentPersistedCaseAuthorityAndRetainItForImport(bool vehicleAlreadyRecorded)
    {
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        using var interrupted = new GatedStore(database.NewStore());
        var checkpoints = 0;
        interrupted.Refuse = material => (vehicleAlreadyRecorded
            ? material.Session.State == GlassRepairEstimateSessionState.Launching
                && material.Session.ProviderVehicleId is not null && ++checkpoints == 2
            : material.Session.State == GlassRepairEstimateSessionState.Prepared)
            ? new InvalidOperationException("Host stopped before fresh external work.") : null;
        var before = Harness.Create(store: interrupted, caseId: database.CaseId,
            engineerId: database.UserId, otherEngineerId: database.OtherUserId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => before.LaunchAsync());
        Guid sessionId;
        await using (var db = await database.Factory.CreateDbContextAsync())
            sessionId = (await db.Set<GlassRepairEstimateSessionEntity>().SingleAsync()).Id;
        var held = (await database.Store.GetAsync(sessionId, default))!.Session;
        Assert.Equal(vehicleAlreadyRecorded ? GlassRepairEstimateSessionState.Launching : GlassRepairEstimateSessionState.Prepared, held.State);
        Assert.Null(held.ProviderEstimateId);
        var requestsBefore = before.Mva.Requests.Count;
        var regainedToken = new string('b', 64);
        const long regainedVersion = Harness.CaseVersion + 1;
        await using (var db = await database.Factory.CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.Include(value => value.Case).SingleAsync(value => value.CaseId == database.CaseId);
            workflow.Version = regainedVersion;
            workflow.EditLeaseHolder = before.Engineer.SubjectId;
            workflow.EditLeaseHolderKind = nameof(ActorKind.Staff);
            workflow.EditLeaseTokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(regainedToken)));
            workflow.EditLeaseExpiresAtUtc = StartUtc.AddMinutes(15);
            db.Add(new CaseDataSnapshotEntity
            {
                WorkId = database.CaseId, OriginIntakeReceiptId = workflow.Case.OriginIntakeReceiptId,
                OriginSourceChannel = "manual_upload", OriginExternalReceiptToken = "glass-authority",
                OriginSourceHash = new string('0', 64), OriginReceivedAtUtc = StartUtc,
                SourceReaderKey = "glass-test", SourceReaderVersion = "1", CompletenessPolicyKey = "glass-test",
                CompletenessPolicyVersion = 1, AcceptedAtUtc = StartUtc,
                Fields =
                [
                    Field(CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Text, Registration),
                    Field(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, MileageMiles.ToString(CultureInfo.InvariantCulture))
                ]
            });
            await db.SaveChangesAsync();
        }
        var restarted = Restarted(before, database.NewStore(),
            new EfGlassRepairEstimateCaseAuthority(database.Factory, database.TimeProvider));
        var request = new GlassRepairEstimateResumeRequest(before.Engineer, held.Id, held.Version, regainedVersion, regainedToken);
        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => restarted.ResumeAsync(request with { LeaseToken = string.Empty }, default));
        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => restarted.ResumeAsync(request with { ExpectedCaseVersion = 0 }, default));
        // A version the Case has not reached is refused; an older one under the held lease
        // is accepted, because only system work can have moved it (operator, 6 October 2026).
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => restarted.ResumeAsync(request with { ExpectedCaseVersion = regainedVersion + 1 }, default));
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => restarted.ResumeAsync(request with { LeaseToken = Harness.LeaseToken }, default));
        await using (var db = await database.Factory.CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == database.CaseId);
            workflow.EditLeaseHolder = before.OtherEngineer.SubjectId;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => restarted.ResumeAsync(request, default));
        await using (var db = await database.Factory.CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == database.CaseId);
            // The lease lapsed and a colleague claimed the Case since: the regained token is
            // no authority any more. A lapse nobody claimed would carry on.
            workflow.EditLeaseHolder = before.Engineer.SubjectId;
            workflow.EditLeaseTokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(new string('c', 64))));
            workflow.EditLeaseExpiresAtUtc = StartUtc.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() => restarted.ResumeAsync(request, default));
        Assert.Equal(requestsBefore, before.Mva.Requests.Count);
        Assert.Equal(held, (await database.Store.GetAsync(sessionId, default))!.Session);
        await using (var db = await database.Factory.CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == database.CaseId);
            workflow.EditLeaseTokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(regainedToken)));
            workflow.EditLeaseExpiresAtUtc = StartUtc.AddMinutes(15);
            await db.SaveChangesAsync();
        }

        var resumed = await restarted.ResumeAsync(request, default);
        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(1, before.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(1, before.Mva.Count("POST /ere/start-ere"));
        var estimator = await restarted.Gateway.GetEstimatorUrlAsync(before.Engineer, held.Id, default);
        Assert.NotNull(estimator);
        var correlation = new Uri(QueryOf(estimator)["caller"]).Segments[^1];
        Assert.Equal(GlassRepairEstimateSessionState.Completed,
            (await restarted.CompleteAsync(resumed, correlation: correlation)).State);
        var import = Assert.Single(restarted.Import.Requests);
        Assert.Equal(regainedVersion, import.ExpectedVersion);
        Assert.Equal(regainedToken, import.EditLeaseToken);

        CaseDataFieldEntity Field(string name, string type, string value) => new()
        {
            WorkId = database.CaseId, FieldName = name, ValueKind = CaseDataCodes.Confirmed,
            ValueType = type, Value = value, SourceKind = CaseDataCodes.StaffCorrection,
            SourceIdentity = before.Engineer.SubjectId, SourceLabel = "Glass's authority fixture",
            PolicyKey = CaseDataPolicy.EditPolicyKey, PolicyVersion = CaseDataPolicy.EditPolicyVersion,
            ConfirmedByActor = before.Engineer.SubjectId, ConfirmedAtUtc = StartUtc
        };
    }

    [Theory]
    [InlineData("GET /index/create-new-vehicle", GlassFailure.VehicleRequest)]
    [InlineData("POST /ere/start-ere", GlassFailure.StartRequest)]
    [Trait("Category", "SqlServer")]
    public async Task OversizedWriteResponsesRemainUnknownAndReservedAcrossRestartAndLaterPresses(string path, string failureCode)
    {
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        var harness = Harness.Create(store: database.NewStore(), caseId: database.CaseId,
            engineerId: database.UserId, otherEngineerId: database.OtherUserId);
        harness.Mva.Set(path, new(HttpStatusCode.OK, new string('x', 4 * 1024 * 1024 + 1)));
        var unknown = await harness.LaunchAsync();
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, unknown.State);
        Assert.Equal(failureCode, unknown.FailureCode);
        Assert.NotNull(await database.ActiveAccountKeyAsync(unknown.Id));
        var creates = harness.Mva.Count("GET /index/create-new-vehicle");
        var starts = harness.Mva.Count("POST /ere/start-ere");
        Assert.Equal(1, creates);
        Assert.Equal(path.StartsWith("POST", StringComparison.Ordinal) ? 1 : 0, starts);

        var restarted = Restarted(harness, database.NewStore());
        var resumed = await restarted.ResumeAsync(new(harness.Engineer, unknown.Id, unknown.Version, Harness.CaseVersion, Harness.LeaseToken), default);
        restarted.Clock.Offset = TimeSpan.FromHours(9);
        var later = await restarted.ResumeAsync(new(harness.Engineer, resumed.Id, resumed.Version, Harness.CaseVersion, Harness.LeaseToken), default);
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, later.State);
        Assert.NotNull(await database.ActiveAccountKeyAsync(unknown.Id));
        var refusal = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() => restarted.LaunchAsync(operationKey: "no-second-write"));
        Assert.Equal(GlassRepairEstimateSessionConflict.ActiveAccount, refusal.Conflict);
        Assert.Equal(creates, harness.Mva.Count("GET /index/create-new-vehicle"));
        // A start that went unanswered is asked again on the vehicle the
        // session recorded at every press, however much later, since a
        // session has no lifetime; a vehicle that was never recorded is not.
        Assert.Equal(starts * 3, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(1, await database.SessionCountAsync());
    }

    [Fact]
    public async Task AnOversizedReadOnlyResponseRemainsADefinitePreWriteRefusal()
    {
        var harness = Harness.Create();
        harness.Mva.Set("GET /login/index", new(HttpStatusCode.OK, new string('x', 4 * 1024 * 1024 + 1)));
        var refused = await harness.LaunchAsync();
        Assert.Equal(GlassRepairEstimateSessionState.Failed, refused.State);
        Assert.False(GlassRepairEstimateSessionPolicy.OccupiesAccount(refused.State));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
    }

    [Fact]
    public async Task TheAjaxStagesAnnounceThemselvesAndTheLookupAsksForTheLondonMonth()
    {
        var harness = Harness.Create();

        await harness.LaunchAsync();

        var lookup = harness.Mva.Requests.Single(
            request => request.Path.Contains("get-vehicles", StringComparison.Ordinal));
        var month = TimeZoneInfo.ConvertTime(
                harness.Clock.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById("Europe/London"))
            .ToString("yyyyMM", CultureInfo.InvariantCulture);
        Assert.EndsWith(month, lookup.Path, StringComparison.Ordinal);
        Assert.Equal("XMLHttpRequest", lookup.Requested);
        Assert.Equal(MvaBase.AbsoluteUri + "index", lookup.Referer);
        // The session's own cookie jar is presented, never a shared one.
        Assert.Contains("NDP=session-cookie", lookup.Cookie ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADoubleClickOnLaunchGetsTheSessionTheFirstClickCreated()
    {
        var harness = Harness.Create();
        var first = await harness.LaunchAsync(operationKey: "launch-1");

        var second = await harness.LaunchAsync(operationKey: "launch-1");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(harness.Store.Sessions);
    }

    // ------------------------------------------------- prepare, then continue

    /// <summary>
    /// The launch's prepare half records the session and contacts nobody; the
    /// provider work belongs to the continuation, which only the owner can run.
    /// A replay of the operation key owes no second launch.
    /// </summary>
    [Fact]
    public async Task APreparedLaunchContactsTheProviderOnlyWhenItsWorkContinues()
    {
        var harness = Harness.Create();
        var request = new GlassRepairEstimateLaunchRequest(
            harness.Engineer, harness.CaseId, Harness.CaseVersion, Harness.LeaseToken, "split-launch", Guid.NewGuid());

        var step = await harness.Gateway.PrepareLaunchAsync(request, CancellationToken.None);

        Assert.Equal(GlassRepairEstimateContinuation.Launch, step.Continuation);
        Assert.Equal(GlassRepairEstimateSessionState.Prepared, step.Session.State);
        Assert.True(GlassRepairEstimateSessionPolicy.OccupiesAccount(step.Session.State));
        Assert.Empty(harness.Mva.Requests);

        var replay = await harness.Gateway.PrepareLaunchAsync(request, CancellationToken.None);
        Assert.Equal(step.Session.Id, replay.Session.Id);
        Assert.Equal(GlassRepairEstimateContinuation.None, replay.Continuation);
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.Gateway.ContinueLaunchAsync(new(harness.OtherEngineer, step.Session.Id), CancellationToken.None));
        Assert.Empty(harness.Mva.Requests);

        var launched = await harness.Gateway.ContinueLaunchAsync(
            new(harness.Engineer, step.Session.Id), CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Active, launched.State);
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(harness.Store.Sessions);
    }

    /// <summary>
    /// The return's prepare half claims the delivery, and keeps its message,
    /// before the provider hears anything; a repeat of it owes nothing; and
    /// the continuation relays exactly the message the claim kept, once.
    /// </summary>
    [Fact]
    public async Task AnAcceptedReturnIsClaimedBeforeTheProviderHearsAndItsOwnMessageIsRelayedOnce()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var callback = new GlassRepairEstimateCallback(
            harness.Engineer, session.Id, session.Version, harness.CorrelationOf(session.Id), SavedQuery);

        var step = await harness.Gateway.AcceptCallbackAsync(callback, CancellationToken.None);

        Assert.Equal(GlassRepairEstimateContinuation.Import, step.Continuation);
        Assert.Equal(GlassRepairEstimateSessionState.Importing, step.Session.State);
        Assert.NotNull(harness.Store.Material(session.Id).Session.CallbackConsumedAtUtc);
        Assert.Equal(0, harness.Mva.Count("GET /ere/ere-callback/"));

        var replay = await harness.Gateway.AcceptCallbackAsync(
            callback with { ExpectedVersion = step.Session.Version }, CancellationToken.None);
        Assert.Equal(GlassRepairEstimateContinuation.None, replay.Continuation);
        Assert.Equal(GlassRepairEstimateSessionState.Importing, replay.Session.State);

        Assert.DoesNotContain(SavedQuery, harness.Store.Material(session.Id).ProtectedProviderState, StringComparison.Ordinal);
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.Gateway.ContinueImportAsync(new(harness.OtherEngineer, session.Id), CancellationToken.None));
        Assert.Equal(0, harness.Mva.Count("GET /ere/ere-callback/"));

        var completed = await harness.Gateway.ContinueImportAsync(
            new(harness.Engineer, session.Id), CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        var relayed = harness.Mva.Requests.Single(
            request => request.Path.StartsWith("/ere/ere-callback/", StringComparison.Ordinal));
        Assert.Equal(SavedQuery, relayed.Query);
        Assert.Single(harness.Import.Requests);
        Assert.Equal(completed, await harness.Gateway.ContinueImportAsync(
            new(harness.Engineer, session.Id), CancellationToken.None));
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
    }

    /// <summary>
    /// An accepted return whose import never ran — a restart while it was
    /// queued — is settled Unknown, and the resume makes the relay from the
    /// message the claim kept: the saved estimate is not lost.
    /// </summary>
    [Fact]
    public async Task AReturnWhoseImportNeverRanIsRelayedByTheResumeFromTheKeptMessage()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var accepted = await harness.Gateway.AcceptCallbackAsync(
            new(harness.Engineer, session.Id, session.Version, harness.CorrelationOf(session.Id), SavedQuery),
            CancellationToken.None);
        var restarted = Restarted(harness, harness.Store);

        var unknown = await restarted.Gateway.SettleInterruptedAsync(
            harness.Engineer, accepted.Session.Id, CancellationToken.None);
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, unknown.State);
        Assert.Equal(0, harness.Mva.Count("GET /ere/ere-callback/"));

        var completed = await restarted.ResumeAsync(
            new(harness.Engineer, session.Id, unknown.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        var relayed = harness.Mva.Requests.Single(
            request => request.Path.StartsWith("/ere/ere-callback/", StringComparison.Ordinal));
        Assert.Equal(SavedQuery, relayed.Query);
        Assert.Single(restarted.Import.Requests);
    }

    /// <summary>
    /// The Web host cancels work that runs past its time cap. An import
    /// cancelled after its relay may have been heard stays Unknown and holds
    /// the account; the resume looks the export up and never relays again.
    /// </summary>
    [Fact]
    public async Task AnImportStoppedAtItsTimeCapIsUnknownAndIsLookedUpNeverRelayedAgain()
    {
        using var cancelled = new CancellationTokenSource();
        var harness = Harness.Create(transport: inner => new InterruptedProvider(inner, "/ere/ere-callback/", cancelled));
        var session = await harness.LaunchAsync();
        var step = await harness.Gateway.AcceptCallbackAsync(
            new(harness.Engineer, session.Id, session.Version, harness.CorrelationOf(session.Id), SavedQuery),
            CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Gateway.ContinueImportAsync(new(harness.Engineer, step.Session.Id), cancelled.Token));

        var stopped = harness.Store.Material(session.Id).Session;
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, stopped.State);
        Assert.Equal(GlassFailure.Interrupted, stopped.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.OccupiesAccount(stopped.State));
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));

        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, stopped.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        // The lookup re-proved the vehicle after the start, as the portal
        // shows it then (issue 1026), and started nothing.
        Assert.Equal(2, harness.Mva.Count("GET /index/vehicle-details-value/"));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(harness.Import.Requests);
    }

    /// <summary>
    /// A page that has just read a session hands it on: the estimator address,
    /// the settling of interrupted work and the acceptance of a return then
    /// read nothing more, and prove the owner and the correlation against what
    /// was handed on exactly as they do against what they read.
    /// </summary>
    [Fact]
    public async Task ASessionThePageAlreadyReadIsNotReadAgain()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var read = harness.Store.Material(session.Id);
        var reads = harness.Store.Reads;

        var estimator = await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, read, CancellationToken.None);

        Assert.Equal(
            await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, session.Id, CancellationToken.None),
            estimator);
        Assert.Equal(reads + 1, harness.Store.Reads);
        reads = harness.Store.Reads;
        Assert.Equal(session, await harness.Gateway.SettleInterruptedAsync(harness.Engineer, read, CancellationToken.None));
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.Gateway.GetEstimatorUrlAsync(harness.OtherEngineer, read, CancellationToken.None));
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.Gateway.AcceptCallbackAsync(
                new(harness.Engineer, session.Id, session.Version, "not-the-correlation", SavedQuery),
                read,
                CancellationToken.None));
        var step = await harness.Gateway.AcceptCallbackAsync(
            new(harness.Engineer, session.Id, session.Version, harness.CorrelationOf(session.Id), SavedQuery),
            read,
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateContinuation.Import, step.Continuation);
        Assert.Equal(reads, harness.Store.Reads);
    }

    /// <summary>
    /// Work that never ran — a host that stopped, a full queue — is settled
    /// once nothing runs for it: Prepared stays resumable, a claimed import is
    /// Unknown and may be closed, and an open session is left as it is.
    /// </summary>
    [Fact]
    public async Task InterruptedWorkIsSettledPreparedStaysResumableAndAClaimedImportIsUnknown()
    {
        var harness = Harness.Create();
        var step = await harness.Gateway.PrepareLaunchAsync(
            new(harness.Engineer, harness.CaseId, Harness.CaseVersion, Harness.LeaseToken, "settle-launch", Guid.NewGuid()),
            CancellationToken.None);

        var prepared = await harness.Gateway.SettleInterruptedAsync(harness.Engineer, step.Session.Id, CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Prepared, prepared.State);
        Assert.Equal(GlassFailure.Interrupted, prepared.FailureCode);
        Assert.Equal(prepared, await harness.Gateway.SettleInterruptedAsync(
            harness.Engineer, step.Session.Id, CancellationToken.None));
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.Gateway.SettleInterruptedAsync(harness.OtherEngineer, step.Session.Id, CancellationToken.None));
        Assert.Empty(harness.Mva.Requests);

        var launched = await harness.ResumeAsync(
            new(harness.Engineer, prepared.Id, prepared.Version, Harness.CaseVersion, Harness.LeaseToken));
        Assert.Equal(GlassRepairEstimateSessionState.Active, launched.State);
        Assert.Equal(launched, await harness.Gateway.SettleInterruptedAsync(
            harness.Engineer, launched.Id, CancellationToken.None));

        var estimator = await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, launched.Id, CancellationToken.None);
        var accepted = await harness.Gateway.AcceptCallbackAsync(
            new(harness.Engineer, launched.Id, launched.Version,
                new Uri(QueryOf(estimator!)["caller"]).Segments[^1], SavedQuery),
            CancellationToken.None);
        Assert.Equal(GlassRepairEstimateContinuation.Import, accepted.Continuation);

        var unknown = await harness.Gateway.SettleInterruptedAsync(harness.Engineer, launched.Id, CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, unknown.State);
        Assert.Equal(GlassFailure.Interrupted, unknown.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.CanClose(unknown.State));
        Assert.Equal(0, harness.Mva.Count("GET /ere/ere-callback/"));
    }

    [Fact]
    public async Task TwoEngineersOnDifferentGlassAccountsRunSideBySide()
    {
        var harness = Harness.Create();
        await harness.LaunchAsync(operationKey: "launch-1");

        var second = await harness.LaunchAsync(
            actor: harness.OtherEngineer, operationKey: "launch-2");

        Assert.Equal(GlassRepairEstimateSessionState.Active, second.State);
        Assert.Equal(2, harness.Store.Sessions.Count);
    }

    [Fact]
    public async Task TheSameGlassAccountUnderAnotherEngineerIsRefused()
    {
        var harness = Harness.Create();
        harness.Credentials.Give(harness.OtherEngineer, harness.OtherEngineerId, account: Harness.Account);
        await harness.LaunchAsync(operationKey: "launch-1");

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.LaunchAsync(actor: harness.OtherEngineer, operationKey: "launch-2"));

        Assert.Equal(GlassRepairEstimateSessionConflict.ActiveAccount, conflict.Conflict);
    }

    [Fact]
    public async Task AnEngineerWithNoEnabledGlassAccountCannotLaunch()
    {
        var harness = Harness.Create();
        harness.Credentials.Revoke(harness.Engineer);

        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.LaunchAsync());
        Assert.Empty(harness.Store.Sessions);
        Assert.Empty(harness.Mva.Requests);
    }

    [Fact]
    public async Task AStaleCaseVersionStopsTheLaunchBeforeTheProviderIsTouched()
    {
        var harness = Harness.Create();
        harness.CaseAuthority.Refusal = new CaseVersionConflictException(harness.CaseId, 4, 5);

        await Assert.ThrowsAsync<CaseVersionConflictException>(() => harness.LaunchAsync());
        Assert.Empty(harness.Store.Sessions);
        Assert.Empty(harness.Mva.Requests);
    }

    // -------------------------------------------- launch stage refusals (200)

    public static TheoryData<string, string, int, string, string?, string, GlassRepairEstimateSessionState>
        RefusedStages() => new()
    {
        {
            "login-csrf-missing",
            "GET /login/index",
            (int)HttpStatusCode.OK,
            "<form><input name=\"csrf_token\" value=\"nope\" /></form>",
            null,
            GlassFailure.LoginCsrf,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "login-form-rerendered",
            // A re-rendered login form inside an HTTP 200 is a refused sign-in.
            "POST /login/index",
            (int)HttpStatusCode.OK,
            "<form name=\"Form_Login\"></form>",
            null,
            GlassFailure.LoginRedirect,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "login-redirect-external",
            "POST /login/index",
            (int)HttpStatusCode.Found,
            string.Empty,
            "https://attacker.test/index",
            GlassFailure.LoginRedirect,
            GlassRepairEstimateSessionState.Failed
        },
        {
            // A rejected credential: the portal redirects to its own "Login
            // failed" page (glassesvaluation.har, 1 October 2026, issue 1030).
            "login-rejected",
            "POST /login/index",
            (int)HttpStatusCode.Found,
            string.Empty,
            "https://mva.test/login/login-failed",
            GlassFailure.LoginRejected,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "login-landing-form",
            "GET /index",
            (int)HttpStatusCode.OK,
            "<form name=\"Form_Login\">stocklistGrid</form>",
            null,
            GlassFailure.LoginLanding,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "lookup-unreadable",
            "GET /index/search-vrm/vrms_reg_no/AB12CDE/valuate/1/vrms_mileage/33000",
            (int)HttpStatusCode.OK,
            "<html>not json</html>",
            null,
            GlassFailure.LookupRequest,
            GlassRepairEstimateSessionState.Failed
        },
        {
            // Readable JSON that is not the portal's answer: no lookup field at
            // all. It is a bad request, never "not found", so no placeholder.
            "lookup-without-vrm-lookup",
            "GET /index/search-vrm/vrms_reg_no/AB12CDE/valuate/1/vrms_mileage/33000/nostocksearch/1",
            (int)HttpStatusCode.OK,
            "\uFEFF{\"stockcount\":0}",
            null,
            GlassFailure.LookupRequest,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "candidates-refused",
            "GET /three-phase-vehicle/get-vehicles",
            (int)HttpStatusCode.OK,
            "{\"success\":false,\"html\":\"\"}",
            null,
            GlassFailure.CandidatesRefused,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "candidates-none",
            "GET /three-phase-vehicle/get-vehicles",
            (int)HttpStatusCode.OK,
            "{\"success\":true,\"html\":\"<div class=\\\"three_phase_car_info car1\\\">N/C: 999999999</div>\"}",
            null,
            GlassFailure.CandidatesNone,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "candidates-ambiguous",
            "GET /three-phase-vehicle/get-vehicles",
            (int)HttpStatusCode.OK,
            "{\"success\":true,\"html\":\"<div class=\\\"three_phase_car_info car1\\\">N/C: "
                + NatCode + "</div><div class=\\\"three_phase_car_info car2\\\">N/C: " + NatCode + "</div>\"}",
            null,
            GlassFailure.CandidatesAmbiguous,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "vehicle-vrm-mismatch",
            // Created state may exist at Glass's, so this is uncertain and keeps
            // the account's live slot rather than being replaced.
            "GET /index/create-new-vehicle",
            (int)HttpStatusCode.OK,
            "\uFEFF{\"vrm\":\"ZZ99ZZZ\",\"id\":\"33584499\"}",
            null,
            GlassFailure.VehicleIdentity,
            GlassRepairEstimateSessionState.Unknown
        },
        {
            "vehicle-id-zero",
            "GET /index/create-new-vehicle",
            (int)HttpStatusCode.OK,
            "\uFEFF{\"vrm\":\"" + Registration + "\",\"id\":\"0\"}",
            null,
            GlassFailure.VehicleIdentity,
            GlassRepairEstimateSessionState.Unknown
        },
        {
            "details-profile-mismatch",
            "GET /index/vehicle-details-value/",
            (int)HttpStatusCode.OK,
            "<div>profile 9999 natcode " + NatCode + "</div>",
            null,
            GlassFailure.DetailsProfile,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "selection-count-ambiguous",
            "GET /index/get-selected-vehicle-count/grid/stocklistGrid",
            (int)HttpStatusCode.OK,
            "{\"grid\":\"stocklistGrid\",\"error\":false,\"count\":\"2\"}",
            null,
            GlassFailure.SelectCount,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "start-status-error",
            "POST /ere/start-ere",
            (int)HttpStatusCode.OK,
            "{\"message\":\"Profile not available\",\"status\":\"error\",\"ere_url\":\"\"}",
            null,
            GlassFailure.StartStatus,
            GlassRepairEstimateSessionState.Failed
        },
        {
            "start-url-missing-component",
            // A launch URL missing one of its own segments is not rewritten.
            "POST /ere/start-ere",
            (int)HttpStatusCode.OK,
            StartEre(LaunchUrl().Replace(
                "&EuComp=1005_1005_powered_by_eucomp", string.Empty, StringComparison.Ordinal)),
            null,
            GlassFailure.StartUrl,
            GlassRepairEstimateSessionState.Unknown
        },
        {
            "start-url-duplicate-caller",
            // Two callers is ambiguous; picking one would be a guess.
            "POST /ere/start-ere",
            (int)HttpStatusCode.OK,
            StartEre(LaunchUrl() + "&caller=" + Uri.EscapeDataString(
                "https://mva.test/ere/ere-callback/ere_id/9/ere_session/other")),
            null,
            GlassFailure.StartUrl,
            GlassRepairEstimateSessionState.Unknown
        },
        {
            "start-caller-external-host",
            "POST /ere/start-ere",
            (int)HttpStatusCode.OK,
            StartEre(LaunchUrl(caller:
                "https://attacker.test/ere/ere-callback/ere_id/1954488/ere_session/" + EreSession)),
            null,
            GlassFailure.StartCaller,
            GlassRepairEstimateSessionState.Unknown
        },
        {
            "start-caller-query-suffix",
            "POST /ere/start-ere",
            (int)HttpStatusCode.OK,
            StartEre(LaunchUrl(caller:
                "https://mva.test/ere/ere-callback/ere_id/1954488/ere_session/" + EreSession + "?x=1")),
            null,
            GlassFailure.StartCaller,
            GlassRepairEstimateSessionState.Unknown
        },
    };

    [Theory]
    [MemberData(nameof(RefusedStages))]
    public async Task AStageThatRefusesInsideAnHttp200StopsTheLaunchWhereItStopped(
        string scenario,
        string route,
        int statusCode,
        string body,
        string? location,
        string expectedFailure,
        GlassRepairEstimateSessionState expectedState)
    {
        _ = scenario; // Makes every theory row uniquely discoverable by the shard guard.
        var harness = Harness.Create();
        harness.Mva.Set(route, new((HttpStatusCode)statusCode, body, Location: location));

        var session = await harness.LaunchAsync();

        Assert.Equal(expectedState, session.State);
        Assert.Equal(expectedFailure, session.FailureCode);
        Assert.Null(session.ProviderEstimateId);
        if (scenario == "login-rejected")
        {
            // The landing page is never fetched and nothing signs in again:
            // the login page and the one post are the only requests.
            Assert.Equal(0, harness.Mva.Count("GET /index"));
            string[] expectedRequests = ["GET /login/index", "POST /login/index"];
            Assert.Equal(expectedRequests,
                harness.Mva.Requests.Select(request => $"{request.Method} {request.Path}").ToArray());
        }
    }

    // ----------------------------------------- a just-created vehicle's identity

    private const string DetailsValue = "GET /index/vehicle-details-value/";

    /// <summary>
    /// Issue 1030: Glass's answered a just-created vehicle's detail fragments
    /// wrongly twice in 28 production launches and rightly moments later. One
    /// wrong reading is read once more, and the launch goes on.
    /// </summary>
    [Fact]
    public async Task AJustCreatedVehicleThatIsNotIdentifiedAtFirstIsReadOnceMoreAndTheLaunchGoesOn()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        harness.Mva.Enqueue(
            DetailsValue,
            new(HttpStatusCode.OK, GlassProviderFixture.VehicleDetail(mileage: MileageMiles + 1)),
            new(HttpStatusCode.OK, GlassProviderFixture.VehicleDetail()));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Null(session.FailureCode);
        Assert.Equal(2, harness.Mva.Count(DetailsValue));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        // One stage line, as for any launch: the read-again is not a stage of its own.
        var stage = Assert.Single(logger.Messages, message => message.Contains("stage RequireVehicle", StringComparison.Ordinal));
        Assert.Contains("outcome Succeeded", stage, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("settled", StringComparison.Ordinal));
    }

    /// <summary>
    /// Two readings that both fail are read twice and no more: the second
    /// refusal is the one the session settles on, flagged as read again, and
    /// its flags name the first control that failed and how, never a value.
    /// </summary>
    [Theory]
    [InlineData("registration", "control=registration state=different")]
    [InlineData("mileage", "control=mileage state=different")]
    [InlineData("vehicle", "control=id state=different")]
    [InlineData("natcode", "control=natcode state=different")]
    [InlineData("missing", "control=mileage state=absent")]
    [InlineData("contradictory", "control=id state=contradictory")]
    [InlineData("duplicate", "control=mileage state=duplicate")]
    [InlineData("duplicate-unnamed", "state=duplicate")]
    public async Task ALaunchVehicleThatIsNotIdentifiedTwiceFailsWithTheControlNamedAndReadAgain(string mismatch, string flags)
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var detail = GlassProviderFixture.VehicleDetail(
            registration: mismatch == "registration" ? "XY99ZZZ" : Registration,
            mileage: mismatch == "mileage" ? MileageMiles + 1 : MileageMiles,
            vehicleId: mismatch == "vehicle" ? "9999" : VehicleId,
            natCode: mismatch == "natcode" ? "9999" : NatCode);
        detail = mismatch switch
        {
            "missing" => detail.Replace("name=\"mileage\"", "name=\"other\"", StringComparison.Ordinal),
            "contradictory" => detail + "<input name='id' value='9999'>",
            "duplicate" => detail.Replace("name=\"mileage\"", "name=\"mileage\" value=\"1\"", StringComparison.Ordinal),
            "duplicate-unnamed" => detail + "<input value=\"1\" value=\"2\">",
            _ => detail,
        };
        harness.Mva.Set(DetailsValue, new(HttpStatusCode.OK, detail));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.DetailsIdentity, session.FailureCode);
        Assert.Equal(2, harness.Mva.Count(DetailsValue));
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
        var settled = Assert.Single(logger.Messages, message => message.Contains("settled Failed", StringComparison.Ordinal));
        Assert.EndsWith($"glass.details.identity {flags} reread=1", settled, StringComparison.Ordinal);
        Assert.Single(logger.Messages, message => message.Contains("stage RequireVehicle outcome glass.details.identity", StringComparison.Ordinal));
    }

    /// <summary>
    /// A launch on a placeholder vehicle is not a read-again path: its own
    /// identity refusal is read once.
    /// </summary>
    [Fact]
    public async Task APlaceholderThatIsNotIdentifiedIsReadOnlyOnce()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        harness.Mva.Set(DetailsValue, new(HttpStatusCode.OK, GlassProviderFixture.PlaceholderDetail(vehicleId: "9999")));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.PlaceholderIdentity, session.FailureCode);
        Assert.Equal(1, harness.Mva.Count(DetailsValue));
    }

    /// <summary>
    /// The portal's own rule: a registration the account does not stock is
    /// looked up by the stock search itself and never searched afresh. The
    /// spike only ever ran stocked registrations, which is why the first live
    /// Case (LF62GOC, never valued in the account) failed at this stage.
    /// </summary>
    [Fact]
    public async Task ANewVehicleIsLookedUpWithoutAFreshSearch()
    {
        var harness = Harness.Create();
        harness.Mva.Set(
            "GET /index/search-vrm/vrms_reg_no/AB12CDE/valuate/1/vrms_mileage/33000",
            new(HttpStatusCode.OK,
                "\uFEFF{\"stockcount\":0,\"vehicle_id\":0,\"vrm_lookup\":1,\"natcode\":\"" + GlassProviderFixture.NatCode + "\"}"));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(0, harness.Mva.Count("GET /index/search-vrm/vrms_reg_no/AB12CDE/valuate/1/vrms_mileage/33000/nostocksearch/1"));
        Assert.Equal(1, harness.Mva.Count("GET /index/search-vrm/vrms_reg_no/AB12CDE/valuate/1/vrms_mileage/33000"));
    }

    // ------------------------------------------------ a plate Glass's does not know

    private const string StockSearch = "GET /index/search-vrm/vrms_reg_no/AB12CDE/valuate/1/vrms_mileage/33000";
    private const string FreshSearch = StockSearch + "/nostocksearch/1";
    private const string PlaceholderInsert = "POST /index/unqualified-vehicle-insert";

    /// <summary>
    /// Every answer the portal gives for a plate it cannot match, each on the
    /// route that is the lookup for it. The last field says whether the
    /// account stocked the plate, so the fresh search was the lookup.
    /// </summary>
    public static TheoryData<string, string, bool> LookupsWithoutATypeNumber() => new()
    {
        // The captured answer: a type number that is the JSON false (issue 996).
        { "natcode-false", UnknownPlate, false },
        { "natcode-absent-after-fresh-search", "﻿{\"stockcount\":0,\"vehicle_id\":0,\"vrm_lookup\":0}", true },
        { "natcode-blank", "{\"stockcount\":0,\"vehicle_id\":0,\"vrm_lookup\":0,\"natcode\":\"\"}", false },
        { "natcode-number", "{\"stockcount\":0,\"vehicle_id\":0,\"vrm_lookup\":1,\"natcode\":49205}", false },
        { "vrm-lookup-negative", "{\"stockcount\":0,\"vehicle_id\":0,\"vrm_lookup\":-1}", false },
    };

    /// <summary>
    /// The portal's own rule: an answer without a type number is "vehicle
    /// details have not been found". It is decided by the one search — the
    /// portal never repeats it — with no candidate read, and the launch goes
    /// on with a placeholder vehicle instead of stopping.
    /// </summary>
    [Theory]
    [MemberData(nameof(LookupsWithoutATypeNumber))]
    public async Task ALookupWithoutATypeNumberIsNotFoundInOneRequest(string name, string answer, bool stocked)
    {
        Assert.NotEmpty(name);
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        if (stocked)
        {
            harness.Mva.Set(StockSearch, new(HttpStatusCode.OK, "{\"stockcount\":3,\"vehicle_id\":\"33576604\",\"vrm_lookup\":0}"));
        }
        harness.Mva.Set(stocked ? FreshSearch : StockSearch, new(HttpStatusCode.OK, answer));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(PlaceholderVehicleId, session.ProviderVehicleId);
        Assert.Equal(stocked ? 1 : 0, harness.Mva.Count(FreshSearch));
        Assert.Equal(stocked ? 2 : 1, harness.Mva.Count(StockSearch));
        Assert.Equal(0, harness.Mva.Count("GET /three-phase-vehicle/get-vehicles"));
        Assert.Equal(0, harness.Mva.Count("GET /three-phase-vehicle/get-values"));
        Assert.Equal(0, harness.Mva.Count("GET /three-phase-vehicle/refresh-vrm-count"));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
    }

    /// <summary>
    /// Operator, 2 October 2026: a plate Glass's does not know still gets its
    /// estimate. The launch inserts the portal's own unqualified vehicle, posted
    /// as the operator's browser posted it with the Case registration as its
    /// model text, proves it by the placeholder rule, selects it and opens the
    /// estimator, where the Engineer identifies the real vehicle.
    /// </summary>
    [Fact]
    public async Task APlateTheProviderDoesNotKnowLaunchesOnAPlaceholderVehicle()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        ScriptUnknownPlate(harness.Mva);

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(PlaceholderVehicleId, session.ProviderVehicleId);
        Assert.Equal(EreId, session.ProviderEstimateId);
        Assert.Null(session.FailureCode);

        var insert = Assert.Single(harness.Mva.Requests, request => request.Path == "/index/unqualified-vehicle-insert");
        Assert.Equal("POST", insert.Method);
        Assert.Equal(
            new (string, string)[]
            {
                ("make", "*"), ("uqmodel", "*"), ("edit_make", "All"), ("edit_model", Registration), ("edit_trim", ""),
                ("edit_month", "01"), ("edit_year", "2025"), ("edit_plate", "25"), ("edit_cc", ""),
                ("edit_body", "default"), ("edit_bodytext", "Body type"), ("edit_fuel", "default"), ("edit_fueltext", "Fuel type"),
                ("edit_transm", "default"), ("edit_transmtext", "Transmission"), ("edit_gear", ""),
                ("edit_drive", "default"), ("edit_drivetext", "Drive/power train"),
            },
            FormPairs(insert.Body));
        Assert.Equal("XMLHttpRequest", insert.Requested);
        Assert.Equal("https://mva.test/index", insert.Referer);
        Assert.Contains("NDP=session-cookie", insert.Cookie, StringComparison.Ordinal);

        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(0, harness.Mva.Count("GET /three-phase-vehicle/get-vehicles"));
        Assert.Equal(1, harness.Mva.Count("GET /index/update-vehicle-select/grid/stocklistGrid/id/" + PlaceholderVehicleId + "/select/true"));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));

        Assert.Contains(logger.Messages, message => message.Contains("stage Lookup outcome glass.lookup.notfound", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("launches on a placeholder vehicle after lookup stockcount=0 vrm_lookup=0 natcode=absent", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("stage InsertPlaceholder outcome Succeeded", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("stage RequirePlaceholder outcome Succeeded", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains(Registration, StringComparison.Ordinal));

        var state = await harness.ProviderStateAsync(session.Id);
        Assert.True(state.GetProperty("placeholder").GetBoolean());
        Assert.Equal(PlaceholderNatCode, state.GetProperty("natCode").GetString());
    }

    public static TheoryData<string, string, string, GlassRepairEstimateSessionState, string> PlaceholderRefusals() => new()
    {
        { "insert-title-error", PlaceholderInsert, GlassProviderFixture.PlaceholderRefused, GlassRepairEstimateSessionState.Failed, GlassFailure.PlaceholderRefused },
        { "insert-no-id", PlaceholderInsert, PlaceholderInserted(string.Empty), GlassRepairEstimateSessionState.Unknown, GlassFailure.PlaceholderId },
        { "insert-id-zero", PlaceholderInsert, PlaceholderInserted("0"), GlassRepairEstimateSessionState.Unknown, GlassFailure.PlaceholderId },
        { "insert-not-json", PlaceholderInsert, "<html>not json</html>", GlassRepairEstimateSessionState.Unknown, GlassFailure.PlaceholderRequest },
        { "details-registration", "GET /index/vehicle-details-value/", PlaceholderDetail(registration: "ZZ99ZZZ"), GlassRepairEstimateSessionState.Failed, GlassFailure.PlaceholderIdentity },
        { "details-natcode-missing", "GET /index/vehicle-details-value/", PlaceholderDetail(natCode: string.Empty), GlassRepairEstimateSessionState.Failed, GlassFailure.PlaceholderIdentity },
        { "details-natcode-not-digits", "GET /index/vehicle-details-value/", PlaceholderDetail(natCode: "49A05"), GlassRepairEstimateSessionState.Failed, GlassFailure.PlaceholderIdentity },
        { "details-other-id", "GET /index/vehicle-details-value/", PlaceholderDetail(vehicleId: "9999"), GlassRepairEstimateSessionState.Failed, GlassFailure.PlaceholderIdentity },
        { "details-profile", "GET /index/vehicle-details-value/", PlaceholderDetail(profile: "9999"), GlassRepairEstimateSessionState.Failed, GlassFailure.DetailsProfile },
    };

    /// <summary>
    /// Each placeholder stage refuses with its own code. The insert changes
    /// the account, so anything but the portal's own validation refusal is an
    /// unknown outcome; the placeholder's detail form must be the placeholder
    /// and nothing else before it is selected.
    /// </summary>
    [Theory]
    [MemberData(nameof(PlaceholderRefusals))]
    public async Task APlaceholderStageThatRefusesStopsTheLaunchWhereItStopped(
        string name, string route, string body, GlassRepairEstimateSessionState expectedState, string expectedFailure)
    {
        Assert.NotEmpty(name);
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        harness.Mva.Set(route, new(HttpStatusCode.OK, body));

        var session = await harness.LaunchAsync();

        Assert.Equal(expectedState, session.State);
        Assert.Equal(expectedFailure, session.FailureCode);
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    [Fact]
    public async Task ALostPlaceholderInsertIsUnknownAndNeverRetried()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        harness.Mva.Set(PlaceholderInsert, new(HttpStatusCode.InternalServerError, string.Empty));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, session.State);
        Assert.Equal(GlassFailure.PlaceholderRequest, session.FailureCode);
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));

        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        // The account is still held: a fresh launch is refused, not stacked.
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.LaunchAsync(operationKey: "glass-launch-2"));
    }

    /// <summary>
    /// A placeholder launched with no plate and no mileage, and the Engineer
    /// identified the vehicle inside the estimator: the export may name no
    /// plate and no mileage, or the Case's own, and its type number is the
    /// Engineer's choice, recorded beside the placeholder's own.
    /// </summary>
    [Theory]
    [InlineData("", "0")]
    [InlineData("", "")]
    [InlineData(Registration, "33000")]
    [InlineData(" ab12 cde ", "0")]
    public async Task APlaceholderReturnIsAcceptedWithAnAbsentOrCasePlateAndMileage(string plate, string mileage)
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: plate, mileage: mileage, typeNumber: "987654321"),
            ContentType: "application/xml"));

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Single(harness.Import.Requests);
        Assert.Contains(logger.Messages, message =>
            message.Contains("returned a placeholder estimate identified as type number 987654321", StringComparison.Ordinal));
        var state = await harness.ProviderStateAsync(session.Id);
        Assert.Equal("987654321", state.GetProperty("returnedTypeNumber").GetString());
        Assert.Equal(PlaceholderNatCode, state.GetProperty("natCode").GetString());
    }

    public static TheoryData<string, string> PlaceholderExportsOfAnotherVehicle() => new()
    {
        { GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ", mileage: "0"), GlassFailure.IdentityRegistration },
        { GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "", mileage: "12345"), GlassFailure.IdentityMileage },
        {
            GlassEstimateXmlParserTests.GlassExport.BuildXml(
                registration: "",
                mileage: "0",
                positions: string.Empty,
                attachment: string.Empty,
                partsTotal: "0.00",
                labourTotal: "0.00",
                paintTotal: "0.00",
                netTotal: "0.00",
                vatMaterial: "0.00",
                grossTotal: "0.00"),
            GlassFailure.ExportEmpty
        },
    };

    [Theory]
    [MemberData(nameof(PlaceholderExportsOfAnotherVehicle))]
    public async Task APlaceholderReturnNamingAnotherVehicleIsRefused(string xml, string expectedFailure)
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, xml, ContentType: "application/xml"));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(expectedFailure, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// A resumed placeholder session is re-proved by the placeholder rule under
    /// the type number the launch recorded, never by a registration or mileage
    /// it does not have; a stock entry that no longer reads as that placeholder
    /// is refused and the session stays for reconciliation.
    /// </summary>
    [Fact]
    public async Task APlaceholderSessionReopensUnderItsRecordedTypeNumber()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();

        var reopened = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Active, reopened.State);
        Assert.Equal(2, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(
            "0",
            QueryOf(harness.Mva.Requests.Last(request => request.Path == "/ere/start-ere").Body!)["ere_id"]);
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(2, harness.Mva.Count("GET /index/vehicle-details-value/"));

        harness.Mva.Set(
            "GET /index/vehicle-details-value/", new(HttpStatusCode.OK, PlaceholderDetail(natCode: "49206", locked: true)));
        var refused = await harness.ResumeAsync(
            new(harness.Engineer, reopened.Id, reopened.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, refused.State);
        Assert.Equal(GlassFailure.PlaceholderIdentity, refused.FailureCode);
        Assert.Equal(2, harness.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>
    /// The lookup after a custody failure re-proves the placeholder by its
    /// own type number, which is why the export's type number is recorded
    /// beside it and never in its place.
    /// </summary>
    [Fact]
    public async Task APlaceholderSessionLooksItsExportUpAgainAfterCustodyFails()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "", mileage: "0", typeNumber: "987654321"),
            ContentType: "application/xml"));
        harness.Custody.Failure = new InvalidOperationException("Module checksum failed");

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, settled.State);
        Assert.Equal(GlassFailure.CustodyFailed, settled.FailureCode);
        var relays = harness.Mva.Count("GET /ere/ere-callback/");

        harness.Custody.Failure = null;
        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, settled.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(relays, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(harness.Import.Requests);
    }

    private const string ExportGrid = "GET /ere/export-vehicle/";

    /// <summary>The estimator requests a sheet is read by, in order.</summary>
    private static readonly string[] SheetRequests =
    [
        "/ere/acolib/aco_call_xml.php", "/ere/aco/aco.php", "/ere/aco/aco2.php", "/ere/aco/acofr.php",
        "/ere/aco/report.php", "/ere/aco/reppdf.php", "/ere/_tmp//Q0400400001testkey_1_2.pdf",
    ];

    /// <summary>
    /// Glass's publishes no export for an estimate held on an unqualified
    /// vehicle (three returns of three, issue 1928), so a placeholder's grid
    /// is asked once and, with nothing in it, the estimate is reopened as the
    /// portal reopens one and its calculation sheet is read from the
    /// estimator, retained as the session's PDF and imported. The
    /// estimator is sent its own cookie and never the portal's.
    /// </summary>
    [Fact]
    public async Task APlaceholderReturnWithNoExportLandsTheEstimatorsCalculationSheet()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set(ExportGrid, new(HttpStatusCode.OK, string.Empty));
        var sheet = CalculationSheet();
        ScriptEstimator(harness.Mva, sheet);

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Null(completed.FailureCode);
        Assert.Equal(1, harness.Mva.Count(ExportGrid));
        Assert.Equal(2, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(
            "0",
            QueryOf(harness.Mva.Requests.Last(request => request.Path == "/ere/start-ere").Body!)["ere_id"]);
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        var retained = Assert.Single(harness.Custody.Retained);
        Assert.Equal(GlassRepairEstimateGateway.PdfOccurrenceIdentity(session.Id), retained.OccurrenceIdentity);
        Assert.Equal($"glass-estimate-{EreId}.pdf", retained.FileName);
        Assert.Equal("application/pdf", retained.MediaType);
        Assert.Equal(sheet, retained.Content);
        var imported = Assert.Single(harness.Import.Requests);
        Assert.Equal(harness.Custody.OccurrenceIdOf("pdf"), imported.OccurrenceId);
        Assert.Equal(retained.Sha256, imported.Sha256);
        Assert.True(imported.GlassEstimate!.Placeholder);

        var estimator = harness.Mva.Requests
            .Where(request => request.Path.StartsWith("/ere/aco", StringComparison.Ordinal)
                || request.Path.StartsWith("/ere/_tmp/", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(SheetRequests, estimator.Select(request => request.Path));
        Assert.Null(estimator[0].Cookie);
        Assert.All(estimator.Skip(1), request => Assert.Equal(EstimatorCookie, request.Cookie));
        Assert.Contains("ksid=Q0400400001testkey", estimator[4].Query, StringComparison.Ordinal);
        Assert.Contains(logger.Messages, message =>
            message.Contains("stage CalculationSheet outcome Succeeded", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message =>
            message.Contains("returned a placeholder estimate identified as type number 987654321", StringComparison.Ordinal));
        var state = await harness.ProviderStateAsync(session.Id);
        Assert.Equal("987654321", state.GetProperty("returnedTypeNumber").GetString());
        Assert.Equal(PlaceholderNatCode, state.GetProperty("natCode").GetString());
    }

    /// <summary>
    /// What the gateway reconciles a sheet by is what its heading prints: the
    /// plate, the national code and, when the line is printed, the mileage. A
    /// placeholder's sheet prints the plate blank and no mileage line. The
    /// estimate is the one the import reads from the same bytes.
    /// </summary>
    [Theory]
    [InlineData("", null, null)]
    [InlineData("AB12 CDE", "33000 Miles", 33000)]
    [InlineData("AB12 CDE", "33,000 Miles", 33000)]
    [InlineData("AB12 CDE", "unknown", null)]
    public void ASheetStatesItsVehicle(string registration, string? mileageLine, int? mileage)
    {
        var bytes = CalculationSheet(registration, mileageLine, typeNumber: "112007001");

        var sheet = Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser.ReadGlassSheet(bytes);

        Assert.Equal(registration, sheet.Identity.RegistrationPlate);
        Assert.Equal(mileage, sheet.Identity.Mileage);
        Assert.Equal("112007001", sheet.Identity.TypeNumber);
        Assert.Equal(string.Empty, sheet.Identity.Vin);
        Assert.Null(sheet.CalculationSheet);
        Assert.Equal(336.00m, sheet.Estimate.SourceTotals!.Gross);
        Assert.Equal(
            sheet.Estimate.Lines.Count,
            new Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser().Parse(bytes).Lines.Count);
    }

    /// <summary>
    /// A sheet is reconciled by the placeholder rule as an export is: one
    /// that names another vehicle's plate is refused and nothing is imported.
    /// </summary>
    [Fact]
    public async Task APlaceholderSheetNamingAnotherVehicleIsRefused()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set(ExportGrid, new(HttpStatusCode.OK, string.Empty));
        ScriptEstimator(harness.Mva, CalculationSheet(registration: "ZZ99 ZZZ"));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(GlassFailure.IdentityRegistration, settled.FailureCode);
        Assert.Empty(harness.Custody.Retained);
        Assert.Empty(harness.Import.Requests);
    }

    public static TheoryData<string, string, int, string, string> UnreadableSheets() => new()
    {
        { "launch-blocked", EstimatorLaunch, 200, "<script>document.location.replace( 'blocked.html' );</script>", GlassFailure.DownloadRequest },
        { "launch-unread", EstimatorLaunch, 200, "<html></html>", GlassFailure.DownloadRequest },
        { "launch-redirect", EstimatorLaunch, 302, string.Empty, GlassFailure.DownloadRequest },
        { "key-absent", EstimatorKey, 200, "<html></html>", GlassFailure.DownloadRequest },
        { "report-refused", EstimatorReport, 500, string.Empty, GlassFailure.DownloadRequest },
        { "sheet-unnamed", EstimatorPrint, 200, "<html></html>", GlassFailure.DownloadRequest },
        { "sheet-gone", EstimatorSheet, 404, string.Empty, GlassFailure.DownloadRequest },
        { "sheet-not-a-pdf", EstimatorSheet, 200, "<html>not a sheet</html>", GlassFailure.ExportUnreadable },
        { "sheet-not-glass", EstimatorSheet, 200, "%PDF-1.4 not a document", GlassFailure.ExportUnreadable },
    };

    /// <summary>
    /// An estimator page that cannot be asked for or read, or a sheet that is
    /// not one, stops the session Failed under the export's own codes: the
    /// estimate is saved at Glass's and nothing was written there, so the
    /// owner can fetch it again.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableSheets))]
    public async Task ASheetThatCannotBeReadCanBeFetchedAgain(
        string name, string route, int status, string body, string expectedFailure)
    {
        Assert.NotEmpty(name);
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set(ExportGrid, new(HttpStatusCode.OK, string.Empty));
        ScriptEstimator(harness.Mva, CalculationSheet());
        harness.Mva.Set(route, new((HttpStatusCode)status, body));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(expectedFailure, settled.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(settled.State, settled.FailureCode));
        Assert.Empty(harness.Custody.Retained);
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// Custody failing on the sheet leaves the session Unknown, and a Resume
    /// signs in again, proves and selects the placeholder once, and reads the
    /// sheet again: the relay is never repeated and no vehicle is made.
    /// </summary>
    [Fact]
    public async Task APlaceholderSessionReadsItsSheetAgainAfterCustodyFails()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var session = await harness.LaunchAsync();
        harness.Mva.Set(ExportGrid, new(HttpStatusCode.OK, string.Empty));
        ScriptEstimator(harness.Mva, CalculationSheet());
        harness.Custody.Failure = new InvalidOperationException("Module checksum failed");

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, settled.State);
        Assert.Equal(GlassFailure.CustodyFailed, settled.FailureCode);
        var relays = harness.Mva.Count("GET /ere/ere-callback/");
        var proofs = harness.Mva.Count("GET /index/vehicle-details-value/");

        harness.Custody.Failure = null;
        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, settled.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(relays, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(proofs + 1, harness.Mva.Count("GET /index/vehicle-details-value/"));
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(3, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(2, harness.Mva.Count(EstimatorSheet));
        Assert.Single(harness.Import.Requests);
    }

    /// <summary>
    /// A plate Glass's knows keeps the wait: its empty grid is still an
    /// export that may be forming, and the estimator is not asked.
    /// </summary>
    [Fact]
    public async Task AKnownPlatesEmptyGridNeverReadsTheEstimator()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set(ExportGrid, new(HttpStatusCode.OK, string.Empty));
        ScriptEstimator(harness.Mva, CalculationSheet());

        var uncertain = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, uncertain.State);
        Assert.Equal(GlassFailure.ExportNone, uncertain.FailureCode);
        Assert.True(harness.Mva.Count(ExportGrid) > 1);
        Assert.Equal(0, harness.Mva.Count(EstimatorLaunch));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>The posted form as name/value pairs, decoded the way the portal reads them.</summary>
    private static (string, string)[] FormPairs(string? body) =>
        [.. (body ?? string.Empty).Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Select(parts => (
                Uri.UnescapeDataString(parts[0].Replace('+', ' ')),
                Uri.UnescapeDataString(parts.Length > 1 ? parts[1].Replace('+', ' ') : string.Empty)))];

    /// <summary>
    /// The candidate list is a read the portal's page makes straight after
    /// the lookup, so one that is not ready yet is read again rather than
    /// refused; the third empty answer is the refusal.
    /// </summary>
    [Fact]
    public async Task ACandidateListThatIsNotReadyYetIsReadAgain()
    {
        var harness = Harness.Create();
        harness.Mva.Enqueue(
            "GET /three-phase-vehicle/get-vehicles",
            new Reply(HttpStatusCode.OK, "{\"success\":false,\"html\":\"\"}"));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(2, harness.Mva.Count("GET /three-phase-vehicle/get-vehicles"));
    }

    [Fact]
    public async Task ACandidateListThatNeverComesIsReadThreeTimesAndNoMore()
    {
        var harness = Harness.Create();
        harness.Mva.Set(
            "GET /three-phase-vehicle/get-vehicles",
            new(HttpStatusCode.OK, "{\"success\":false,\"html\":\"\"}"));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.CandidatesRefused, session.FailureCode);
        Assert.Equal(3, harness.Mva.Count("GET /three-phase-vehicle/get-vehicles"));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    [Theory]
    [InlineData("GET /index/create-new-vehicle")]
    [InlineData("POST /ere/start-ere")]
    public async Task TheStagesThatChangeTheGlassAccountAreNeverRetried(string route)
    {
        var harness = Harness.Create();
        harness.Mva.Set(route, new(HttpStatusCode.InternalServerError, string.Empty));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, session.State);
        Assert.Equal(1, harness.Mva.Count(route));
    }

    // -------------------------------------------------------------- callback

    [Fact]
    public async Task ACompletedCallbackRetainsBothArtifactsAndLandsOneSpecInUse()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Null(completed.FailureCode);
        Assert.Equal(
            new[]
            {
                GlassRepairEstimateGateway.XmlOccurrenceIdentity(session.Id),
                GlassRepairEstimateGateway.PdfOccurrenceIdentity(session.Id),
            },
            harness.Custody.Retained.Select(item => item.OccurrenceIdentity));
        // A later session on the same estimate files each as the next Box
        // version of this one's file (operator, 4 November 2026).
        Assert.Equal(
            new string?[]
            {
                GlassRepairEstimateGateway.SeriesIdentity(EreId, "xml"),
                GlassRepairEstimateGateway.SeriesIdentity(EreId, "pdf"),
            },
            harness.Custody.Retained.Select(item => item.SeriesIdentity));
        Assert.Equal(RetainedMediaTypes, harness.Custody.Retained.Select(item => item.MediaType));
        Assert.All(harness.Custody.Retained, item => Assert.Equal(DocumentSemanticRole.CeEstimate, item.SemanticRole));

        var import = Assert.Single(harness.Import.Requests);
        Assert.Equal(harness.CaseId, import.CaseId);
        Assert.Equal(Harness.CaseVersion, import.ExpectedVersion);
        Assert.Equal(Harness.LeaseToken, import.EditLeaseToken);
        Assert.Equal(harness.Custody.Retained[0].Sha256, import.Sha256);
        // The returning staff member imports it, so it is the spec in use at once.
        Assert.True(RepairSpecificationPolicy.BecomesCurrentWhenCreated(import.Actor));

        var results = harness.Store.ResultsOf(session.Id)!;
        Assert.Contains($"\"importedEstimateId\":\"{harness.Import.EstimateId:D}\"", results, StringComparison.Ordinal);
        Assert.Contains("\"xml\":", results, StringComparison.Ordinal);
        Assert.Contains("\"pdf\":", results, StringComparison.Ordinal);
        Assert.NotNull(harness.Store.Material(session.Id).Session.CallbackConsumedAtUtc);
    }

    [Fact]
    public async Task TheRelayCarriesTheProvidersOwnQueryBackToItUntouched()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        await harness.CompleteAsync(session);

        var relay = harness.Mva.Requests.Single(
            request => request.Path.StartsWith("/ere/ere-callback/", StringComparison.Ordinal));
        Assert.Equal($"/ere/ere-callback/ere_id/{EreId}/ere_session/{EreSession}", relay.Path);
        Assert.Equal(SavedQuery, relay.Query);
        Assert.Equal(EstimatorBase.AbsoluteUri, relay.Referer);
    }

    [Fact]
    public async Task AnUnknownCorrelationIsRefusedAndChangesNothing()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.CompleteAsync(session, correlation: new string('f', 64)));

        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, conflict.Conflict);
        Assert.Equal(
            GlassRepairEstimateSessionState.Active, harness.Store.Material(session.Id).Session.State);
        Assert.Empty(harness.Import.Requests);
    }

    [Fact]
    public async Task AnIdenticalCallbackReplayReturnsWhatTheFirstOneProduced()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var completed = await harness.CompleteAsync(session);

        var replayed = await harness.CompleteAsync(session, expectedVersion: completed.Version);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, replayed.State);
        Assert.Single(harness.Import.Requests);
        Assert.Equal(2, harness.Custody.Retained.Count);
    }

    [Fact]
    public async Task ADifferentCallbackQueryForTheSameSessionIsRefusedAndChangesNothing()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        Assert.True(session.State == GlassRepairEstimateSessionState.Active,
            $"Launch must be Active before callback: State={session.State}, FailureCode={session.FailureCode}.");
        var completed = await harness.CompleteAsync(session);

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.CompleteAsync(
                session, expectedVersion: completed.Version, rawQuery: "?Total=1&DoSave=1&ErrMsg="));

        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, conflict.Conflict);
        Assert.Equal(
            GlassRepairEstimateSessionState.Completed, harness.Store.Material(session.Id).Session.State);
        Assert.Single(harness.Import.Requests);
    }

    [Fact]
    public async Task ACallbackPresentedByAnotherEngineerIsRefused()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.CompleteAsync(session, actor: harness.OtherEngineer));

        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, conflict.Conflict);
        Assert.Empty(harness.Import.Requests);
    }

    [Fact]
    public async Task ACallbackAtTheWrongSessionVersionIsRefused()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.CompleteAsync(session, expectedVersion: session.Version + 5));

        Assert.Equal(GlassRepairEstimateSessionConflict.Version, conflict.Conflict);
    }

    /// <summary>
    /// A session has no lifetime (operator, 9 October 2026; issue 1067): a
    /// saved return a day after the launch is relayed and imported as any
    /// other.
    /// </summary>
    [Fact]
    public async Task ASavedReturnDaysAfterLaunchIsImported()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Clock.Offset = TimeSpan.FromHours(24);

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Single(harness.Import.Requests);
    }

    [Fact]
    public async Task ACallbackAfterTheGlassCredentialWasReplacedExpiresTheSession()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Credentials.Give(harness.Engineer, harness.EngineerId, generation: 9);

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Expired, settled.State);
        Assert.Empty(harness.Import.Requests);
    }

    [Fact]
    public async Task ACancelledCalculationIsNotImported()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        var settled = await harness.CompleteAsync(session, rawQuery: "?Total=0&DoSave=0&ErrMsg=");

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(GlassFailure.CallbackNotSaved, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
        Assert.Empty(harness.Custody.Retained);
    }

    public static TheoryData<string, string> RefusedRelays() => new()
    {
        {
            "<html><body>Session expired</body></html>",
            GlassFailure.RelayShape
        },
        {
            Relay("\"1\", \"2\", 1954488, 1, \"\""),
            GlassFailure.RelayShape
        },
        {
            Relay("\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\", 999, 1, \"\""),
            GlassFailure.RelayEstimate
        },
        {
            Relay("\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\", 1954488, 0, \"\""),
            GlassFailure.RelayOutcome
        },
    };

    [Theory]
    [MemberData(nameof(RefusedRelays))]
    public async Task ARelayThatDoesNotConfirmTheSaveStopsTheSession(
        string body,
        string expectedFailure)
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ere/ere-callback/", new(HttpStatusCode.OK, body));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(expectedFailure, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
    }

    public static TheoryData<string, string, GlassRepairEstimateSessionState, bool> RefusedExports() => new()
    {
        {
            "<div>no exports yet</div>",
            GlassFailure.ExportNone,
            GlassRepairEstimateSessionState.Unknown,
            false
        },
        {
            "<a href=\"/ndp_download/one.xml\">a</a><a href=\"/ndp_download/two.xml\">b</a>",
            GlassFailure.ExportAmbiguous,
            GlassRepairEstimateSessionState.Failed,
            true
        },
        {
            "<a href=\"https://attacker.test/ndp_download/one.xml\">a</a>",
            GlassFailure.ExportOffOrigin,
            GlassRepairEstimateSessionState.Failed,
            true
        },
    };

    [Theory]
    [MemberData(nameof(RefusedExports))]
    public async Task AnExportThatIsNotExactlyOneSameOriginDocumentIsRefused(
        string grid, string expectedFailure, GlassRepairEstimateSessionState expectedState, bool refetchable)
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.OK, grid));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(expectedState, settled.State);
        Assert.Equal(expectedFailure, settled.FailureCode);
        Assert.Equal(refetchable, GlassRepairEstimateSessionPolicy.CanRefetchExport(settled.State, settled.FailureCode));
        Assert.Empty(harness.Import.Requests);
    }

    [Fact]
    public async Task AnOversizeExportIsRefusedRatherThanBuffered()
    {
        var harness = Harness.Create(maximumExportBytes: 512);
        var session = await harness.LaunchAsync();

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(GlassFailure.DownloadOversize, settled.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(settled.State, settled.FailureCode));
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// Issue 1031: a login redirect where the export grid should be is not a
    /// reason to lose the saved estimate. Glass's saved it and the relay
    /// succeeded, so the failure is the export's own code and Fetch again can
    /// look the export up with a fresh sign-in.
    /// </summary>
    [Fact]
    public async Task AnExportRequestRedirectedToTheLoginPageOffersAFetchAgain()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ere/export-vehicle/", new(
            HttpStatusCode.Found, string.Empty, Location: "https://mva.test/login"));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(GlassFailure.ExportRequest, settled.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(settled.State, settled.FailureCode));
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// Issue 1031: the relay answered by the login page's redirect may have
    /// been acted on, so the session is Unknown, never Failed, and the relay is
    /// never repeated. A Resume signs in again, looks the export up
    /// and lands the estimate. A 200 login page at the relay is another
    /// matter: it is the answer, and it is refused as RelayShape above.
    /// </summary>
    [Fact]
    public async Task ARelayRedirectedToTheLoginPageStaysUnknownUntilAResumeLooksTheExportUp()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ere/ere-callback/", new(
            HttpStatusCode.Found, string.Empty, Location: "https://mva.test/login"));

        var uncertain = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, uncertain.State);
        Assert.Equal(GlassFailure.RelayRequest, uncertain.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.OccupiesAccount(uncertain.State));
        Assert.Empty(harness.Import.Requests);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        var starts = harness.Mva.Count("POST /ere/start-ere");

        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, uncertain.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(starts, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(harness.Import.Requests);
        Assert.Contains(
            harness.Custody.Retained,
            item => item.OccurrenceIdentity == GlassRepairEstimateGateway.XmlOccurrenceIdentity(session.Id));
    }

    public static TheoryData<string, string> MismatchedExports() => new()
    {
        { GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ"), GlassFailure.IdentityRegistration },
        { GlassEstimateXmlParserTests.GlassExport.BuildXml(mileage: "12345"), GlassFailure.IdentityMileage },
        { GlassEstimateXmlParserTests.GlassExport.BuildXml(typeNumber: "999999999"), GlassFailure.IdentityNatCode },
        {
            // A real, well-formed Glass's document that costs nothing: valid to
            // parse, not an estimate to import.
            GlassEstimateXmlParserTests.GlassExport.BuildXml(
                positions: string.Empty,
                attachment: string.Empty,
                partsTotal: "0.00",
                labourTotal: "0.00",
                paintTotal: "0.00",
                netTotal: "0.00",
                vatMaterial: "0.00",
                grossTotal: "0.00"),
            GlassFailure.ExportEmpty
        },
        { "<Estimation><GlobalSetting /></Estimation>", GlassFailure.ExportUnreadable },
    };

    [Theory]
    [MemberData(nameof(MismatchedExports))]
    public async Task AnExportThatIsNotThisSessionsVehicleIsNeverImported(string xml, string expectedFailure)
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, xml, ContentType: "application/xml"));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(expectedFailure, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
        // Issue 1031: every refusal of a downloaded export keeps it as a
        // rejected export, the same occurrence and file name as a reader
        // refusal, so an Engineer's corrections inside Glass's are not lost.
        // Nothing is imported. The identity and empty refusals are kept but
        // are not offered a Fetch again: the export is not this session's
        // vehicle, or carries no estimate.
        var kept = Assert.Single(harness.Custody.Retained);
        Assert.Equal(GlassRepairEstimateGateway.RejectedXmlOccurrenceIdentity(session.Id), kept.OccurrenceIdentity);
        Assert.Equal(GlassRepairEstimateGateway.SeriesIdentity(EreId, "rejected-xml"), kept.SeriesIdentity);
        Assert.EndsWith("-rejected.xml", kept.FileName, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetBytes(xml), kept.Content);
        Assert.Contains("\"rejectedXml\":{", harness.Store.ResultsOf(session.Id)!, StringComparison.Ordinal);
        Assert.Equal(
            expectedFailure == GlassFailure.ExportUnreadable,
            GlassRepairEstimateSessionPolicy.CanRefetchExport(settled.State, settled.FailureCode));
    }

    /// <summary>
    /// An export naming no plate or no mileage is accepted only from a
    /// placeholder session; a vehicle the lookup found must be named in full.
    /// (Its own theory: rows of the one above share a display name once xUnit
    /// shortens the XML, and the shard guard reads that as a duplicate.)
    /// </summary>
    [Theory]
    [InlineData("registration", GlassFailure.IdentityRegistration)]
    [InlineData("mileage", GlassFailure.IdentityMileage)]
    public async Task AnOrdinaryExportMustNameItsPlateAndMileage(string blank, string expectedFailure)
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var xml = blank == "registration"
            ? GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "")
            : GlassEstimateXmlParserTests.GlassExport.BuildXml(mileage: "0");
        harness.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, xml, ContentType: "application/xml"));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(expectedFailure, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// Issue 916: the reader's refusal is kept twice over. The downloaded
    /// document stays on the Case as a rejected export, and the host log says
    /// which position was refused, in codes only.
    /// </summary>
    [Fact]
    public async Task AnExportTheReaderRefusesIsKeptOnTheCaseAndItsReasonIsLogged()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        var rejected = GlassEstimateXmlParserTests.GlassExport.BuildXml(
            positions: GlassEstimateXmlParserTests.GlassExport.Position("Text Line", "Replace", "Wing", time: "1.00"));
        harness.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, rejected, ContentType: "application/xml"));

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(GlassFailure.ExportUnreadable, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
        var kept = Assert.Single(harness.Custody.Retained);
        Assert.Equal(GlassRepairEstimateGateway.RejectedXmlOccurrenceIdentity(session.Id), kept.OccurrenceIdentity);
        Assert.Equal(GlassRepairEstimateGateway.SeriesIdentity(EreId, "rejected-xml"), kept.SeriesIdentity);
        Assert.EndsWith("-rejected.xml", kept.FileName, StringComparison.Ordinal);
        Assert.Equal("application/xml", kept.MediaType);
        Assert.Equal(DocumentSemanticRole.CeEstimate, kept.SemanticRole);
        Assert.Equal(Encoding.UTF8.GetBytes(rejected), kept.Content);
        Assert.Contains("\"rejectedXml\":{", harness.Store.ResultsOf(session.Id)!, StringComparison.Ordinal);
        var settledLine = Assert.Single(logger.Messages, message => message.Contains("settled Failed", StringComparison.Ordinal));
        Assert.Contains(GlassFailure.ExportUnreadable, settledLine, StringComparison.Ordinal);
        // R1209: the type is Glass's own name, kept in the log so the next fix knows what to read.
        Assert.Contains("Position 1 carries the unknown position type 'Text Line'", settledLine, StringComparison.Ordinal);
        Assert.DoesNotContain(Registration, settledLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(EreSession, settledLine, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue 916: a session that failed only because the reader refused the
    /// export fetches the same estimate again, once the reader accepts it. It
    /// signs in and selects the vehicle again; it makes no vehicle and starts
    /// no estimate.
    /// </summary>
    [Fact]
    public async Task AFailedExportIsFetchedAgainForTheSameEstimateWithoutANewVehicle()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, "<Estimation><GlobalSetting /></Estimation>", ContentType: "application/xml"));
        var failed = await harness.CompleteAsync(session);
        Assert.Equal(GlassFailure.ExportUnreadable, failed.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(failed.State, failed.FailureCode));
        Assert.False(GlassRepairEstimateSessionPolicy.OccupiesAccount(failed.State));
        var vehicles = harness.Mva.Count("GET /index/create-new-vehicle");
        var starts = harness.Mva.Count("POST /ere/start-ere");
        var relays = harness.Mva.Count("GET /ere/ere-callback/");
        var signIns = harness.Mva.Count("POST /login/index");
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, GlassEstimateXmlParserTests.GlassExport.BuildXml(), ContentType: "application/xml"));

        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, failed.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(vehicles, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(starts, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(relays, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(signIns + 1, harness.Mva.Count("POST /login/index"));
        // Issue 1026: the vehicle is proved again as the portal shows it
        // once it has an estimate, locked, without a second launch of it.
        Assert.Equal(2, harness.Mva.Count("GET /index/vehicle-details-value/"));
        Assert.Single(harness.Import.Requests);
        Assert.Contains(
            harness.Custody.Retained,
            item => item.OccurrenceIdentity == GlassRepairEstimateGateway.XmlOccurrenceIdentity(session.Id));
    }

    /// <summary>
    /// Issue 1031: a download that failed after the relay succeeded is fetched
    /// again for the same estimate, like an unreadable export: a fresh sign-in
    /// and the vehicle selected again, no new vehicle, estimate or relay.
    /// </summary>
    [Fact]
    public async Task AFailedDownloadIsFetchedAgainForTheSameEstimateWithoutANewVehicle()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(HttpStatusCode.NotFound, string.Empty));
        var failed = await harness.CompleteAsync(session);
        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        Assert.Equal(GlassFailure.DownloadRequest, failed.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(failed.State, failed.FailureCode));
        Assert.False(GlassRepairEstimateSessionPolicy.OccupiesAccount(failed.State));
        var vehicles = harness.Mva.Count("GET /index/create-new-vehicle");
        var starts = harness.Mva.Count("POST /ere/start-ere");
        var relays = harness.Mva.Count("GET /ere/ere-callback/");
        var signIns = harness.Mva.Count("POST /login/index");
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, GlassEstimateXmlParserTests.GlassExport.BuildXml(), ContentType: "application/xml"));

        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, failed.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(vehicles, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(starts, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(relays, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(signIns + 1, harness.Mva.Count("POST /login/index"));
        Assert.Single(harness.Import.Requests);
        Assert.Contains(
            harness.Custody.Retained,
            item => item.OccurrenceIdentity == GlassRepairEstimateGateway.XmlOccurrenceIdentity(session.Id));
    }

    /// <summary>
    /// Fetch again takes the account back, so it is refused while a newer live
    /// session holds it. The store's one-live-session rule decides this.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task AFetchAgainIsRefusedWhileAnotherLiveSessionHoldsTheAccount()
    {
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        var harness = Harness.Create(store: database.NewStore(), caseId: database.CaseId,
            engineerId: database.UserId, otherEngineerId: database.OtherUserId);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, "<Estimation><GlobalSetting /></Estimation>", ContentType: "application/xml"));
        var failed = await harness.CompleteAsync(session);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(failed.State, failed.FailureCode));
        var live = await harness.LaunchAsync(operationKey: "glass-launch-2");
        Assert.True(GlassRepairEstimateSessionPolicy.OccupiesAccount(live.State));

        var refusal = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.ResumeAsync(
                new(harness.Engineer, session.Id, failed.Version, Harness.CaseVersion, Harness.LeaseToken)));

        Assert.Equal(GlassRepairEstimateSessionConflict.ActiveAccount, refusal.Conflict);
    }

    /// <summary>
    /// Issue 1031: the export failures after a successful relay are the set a
    /// Fetch again is offered for, and only while the session is Failed. The
    /// identity and empty refusals keep their export but are not in it.
    /// </summary>
    [Theory]
    [InlineData(GlassFailure.ExportUnreadable, GlassRepairEstimateSessionState.Failed, true)]
    [InlineData(GlassFailure.ExportRequest, GlassRepairEstimateSessionState.Failed, true)]
    [InlineData(GlassFailure.ExportAmbiguous, GlassRepairEstimateSessionState.Failed, true)]
    [InlineData(GlassFailure.ExportOffOrigin, GlassRepairEstimateSessionState.Failed, true)]
    [InlineData(GlassFailure.DownloadRequest, GlassRepairEstimateSessionState.Failed, true)]
    [InlineData(GlassFailure.DownloadOversize, GlassRepairEstimateSessionState.Failed, true)]
    [InlineData(GlassFailure.ExportRequest, GlassRepairEstimateSessionState.Unknown, false)]
    [InlineData(GlassFailure.ExportEmpty, GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassFailure.IdentityRegistration, GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassFailure.IdentityMileage, GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassFailure.IdentityNatCode, GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassFailure.RelayShape, GlassRepairEstimateSessionState.Failed, false)]
    [InlineData(GlassFailure.CallbackNotSaved, GlassRepairEstimateSessionState.Failed, false)]
    public void OnlyAnExportFailureAfterASuccessfulRelayOffersAFetchAgain(
        string failureCode, GlassRepairEstimateSessionState state, bool refetchable)
    {
        Assert.Equal(refetchable, GlassRepairEstimateSessionPolicy.CanRefetchExport(state, failureCode));
    }

    /// <summary>
    /// An identity refusal keeps its export (issue 1031) yet offers no Fetch
    /// again, and a resume of it is refused.
    /// </summary>
    [Fact]
    public async Task AnIdentityRefusalIsRetainedButOffersNoFetchAgain()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ"),
            ContentType: "application/xml"));
        var failed = await harness.CompleteAsync(session);
        Assert.Equal(GlassFailure.IdentityRegistration, failed.FailureCode);
        Assert.False(GlassRepairEstimateSessionPolicy.CanRefetchExport(failed.State, failed.FailureCode));

        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.ResumeAsync(
            new(harness.Engineer, session.Id, failed.Version, Harness.CaseVersion, Harness.LeaseToken)));
    }

    /// <summary>
    /// Issue 923: custody that throws while the export is retained — the Box
    /// sign-in failing on the first return after Release 74 — is not an
    /// interruption. The session says custody failed, holds the account, and a
    /// resume fetches the export again and lands the estimate.
    /// </summary>
    [Fact]
    public async Task ACustodyThatThrowsOnTheReturnSettlesAsCustodyFailedAndAResumeLandsTheEstimate()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        harness.Custody.Failure = new InvalidOperationException("Module checksum failed");

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, settled.State);
        Assert.Equal(GlassFailure.CustodyFailed, settled.FailureCode);
        Assert.True(GlassRepairEstimateSessionPolicy.OccupiesAccount(settled.State));
        Assert.Empty(harness.Import.Requests);
        Assert.Contains(logger.Messages, message => message.Contains("could not retain an export", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains(GlassFailure.Interrupted, StringComparison.Ordinal));
        var relays = harness.Mva.Count("GET /ere/ere-callback/");

        harness.Custody.Failure = null;
        var completed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, settled.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(relays, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(harness.Import.Requests);
        Assert.Equal(2, harness.Custody.Retained.Count);
    }

    // ------------------------------------------------- waiting for the import

    [Fact]
    public async Task AStaleCaseLeaseKeepsTheArtifactsAndWaitsForTheEngineerToComeBack()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        harness.Import.Refusal = new CaseEditLeaseExpiredException(harness.CaseId, Harness.CaseVersion);

        var waiting = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.AwaitingImport, waiting.State);
        Assert.Null(waiting.FailureCode);
        Assert.Equal(2, harness.Custody.Retained.Count);
        Assert.Single(harness.Import.Requests);
        // The hold is said once in the host log with its reason: nothing failed
        // at Glass's, so the session records no code.
        Assert.Contains(logger.Messages, message =>
            message.Contains("holds its estimate for landing", StringComparison.Ordinal)
            && message.Contains(nameof(CaseEditLeaseExpiredException), StringComparison.Ordinal));

        harness.Import.Refusal = null;
        var completed = await harness.ResumeAsync(
            new GlassRepairEstimateResumeRequest(
                harness.Engineer, session.Id, waiting.Version, ExpectedCaseVersion: 12, LeaseToken: new string('b', 64)),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        // Only the import runs again: nothing is offered to custody a second time.
        Assert.Equal(2, harness.Custody.Retained.Count);
        Assert.Equal(2, harness.Import.Requests.Count);
        Assert.Equal(12, harness.Import.Requests[1].ExpectedVersion);
        Assert.Equal(new string('b', 64), harness.Import.Requests[1].EditLeaseToken);
        // The landing never ends the session it rides, on the return or on Resume.
        Assert.All(harness.Import.Requests, request => Assert.True(request.KeepsLease));
    }

    [Fact]
    public async Task ResumingAWaitingSessionWithoutTheCaseLeaseIsRefused()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Import.Refusal = new CaseEditLeaseExpiredException(harness.CaseId, Harness.CaseVersion);
        var waiting = await harness.CompleteAsync(session);

        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(
            () => harness.ResumeAsync(
                new GlassRepairEstimateResumeRequest(harness.Engineer, session.Id, waiting.Version, Harness.CaseVersion, string.Empty),
                CancellationToken.None));
    }

    [Fact]
    public async Task APendingRetentionKeepsItsIdentitiesAndIsResolvedThroughCustodyLater()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Custody.Disposition = CaseArtifactCustodyDisposition.Pending;

        var waiting = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.AwaitingImport, waiting.State);
        Assert.Empty(harness.Import.Requests);
        var results = harness.Store.ResultsOf(session.Id)!;
        Assert.Contains("\"status\":\"Pending\"", results, StringComparison.Ordinal);
        Assert.Contains(harness.Custody.DocumentIdOf("xml").ToString("D"), results, StringComparison.Ordinal);

        var completed = await harness.ResumeAsync(
            new GlassRepairEstimateResumeRequest(
                harness.Engineer, session.Id, waiting.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        // Resolved by asking custody what happened, never by offering the bytes again.
        Assert.Equal(2, harness.Custody.Retained.Count);
        Assert.Equal(2, harness.Custody.StatusQueries.Count);
        Assert.Single(harness.Import.Requests);
    }

    [Fact]
    public async Task ARetentionThatFailedStopsTheSessionWithNothingImported()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Custody.Disposition = CaseArtifactCustodyDisposition.Failed;

        var settled = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, settled.State);
        Assert.Equal(GlassFailure.CustodyFailed, settled.FailureCode);
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// A session that has recorded a stock vehicle holds it at Glass's under
    /// the registration it was made with; the Launching row stopped after
    /// the vehicle was recorded. A Prepared session holds nothing and is
    /// covered by <see cref="AResumeOfAPreparedSessionFollowsAChangedCaseRegistration"/>.
    /// </summary>
    [Theory]
    [InlineData("Launching")]
    [InlineData("Active")]
    [InlineData("AwaitingImport")]
    [InlineData("Unknown")]
    public async Task ResumeRefusesAChangedCaseRegistrationBeforeAnyProviderWorkAndKeepsTheHold(string state)
    {
        var harness = Harness.Create();
        GlassRepairEstimateSession session;
        if (state == "Launching")
        {
            using var interrupted = new GatedStore(harness.Store);
            var checkpoints = 0;
            interrupted.Refuse = material => material.Session.State == GlassRepairEstimateSessionState.Launching
                    && material.Session.ProviderVehicleId is not null && ++checkpoints == 2
                ? new InvalidOperationException("Stopped before provider work") : null;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Restarted(harness, interrupted).LaunchAsync());
            session = Assert.Single(harness.Store.Sessions.Values).Session;
        }
        else
        {
            session = await harness.LaunchAsync();
            if (state == "AwaitingImport")
            {
                harness.Import.Refusal = new CaseEditLeaseExpiredException(harness.CaseId, Harness.CaseVersion);
                session = await harness.CompleteAsync(session);
            }
            else if (state == "Unknown")
            {
                harness.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.OK, "<div>nothing published yet</div>"));
                session = await harness.CompleteAsync(session);
            }
        }
        Assert.Equal(Enum.Parse<GlassRepairEstimateSessionState>(state), session.State);
        var beforeResume = (await harness.Store.GetAsync(session.Id, default))!;
        harness.CaseAuthority.Facts = new("XY99ZZZ", MileageMiles, CaseAuthorityDouble.WorkId);
        var requests = harness.Mva.Requests.Count;
        var imports = harness.Import.Requests.Count;
        var refused = await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken), default));
        Assert.Contains("registration has changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(requests, harness.Mva.Requests.Count);
        Assert.Equal(imports, harness.Import.Requests.Count);
        Assert.Equal(beforeResume, await harness.Store.GetAsync(session.Id, default));
        Assert.True(GlassRepairEstimateSessionPolicy.OccupiesAccount(session.State));
    }

    /// <summary>
    /// A Prepared session has recorded no vehicle, so nothing at Glass's holds
    /// a registration: a corrected Case registration is not refused, and the
    /// resume is prepared before any provider work (operator, 10 October
    /// 2026; issue 1155).
    /// </summary>
    [Fact]
    public async Task AResumeOfAPreparedSessionFollowsAChangedCaseRegistration()
    {
        var harness = Harness.Create();
        using var interrupted = new GatedStore(harness.Store);
        interrupted.Refuse = material => material.Session.State == GlassRepairEstimateSessionState.Prepared
            ? new InvalidOperationException("Stopped before provider work") : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restarted(harness, interrupted).LaunchAsync());
        var session = Assert.Single(harness.Store.Sessions.Values).Session;
        Assert.Equal(GlassRepairEstimateSessionState.Prepared, session.State);
        harness.CaseAuthority.Facts = new("XY99ZZZ", MileageMiles, CaseAuthorityDouble.WorkId);
        var requests = harness.Mva.Requests.Count;

        var step = await harness.Gateway.PrepareResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken), default);

        Assert.Equal(session.Id, step.Session.Id);
        Assert.Equal(requests, harness.Mva.Requests.Count);
    }

    /// <summary>
    /// A corrected Case mileage does not stop the staff member's own live
    /// session: it continues on the stock vehicle, proved and imported
    /// against the mileage that vehicle was made with (operator, 9 October
    /// 2026; issue 1070).
    /// </summary>
    [Fact]
    public async Task AResumeAfterAMileageCorrectionContinuesOnTheRecordedVehicle()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.CaseAuthority.Facts = new(Registration, MileageMiles + 1, CaseAuthorityDouble.WorkId);

        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(GlassRepairEstimateSessionState.Completed, (await harness.CompleteAsync(resumed)).State);
        Assert.Equal(MileageMiles, Assert.Single(harness.Import.Requests).GlassEstimate!.MileageMiles);
    }

    [Theory]
    [InlineData("registration")]
    [InlineData("mileage")]
    [InlineData("vehicle")]
    [InlineData("natcode")]
    [InlineData("missing")]
    [InlineData("contradictory")]
    [InlineData("script")]
    [InlineData("profile")]
    public async Task ResumeProvesNamedProviderFieldsBeforeSelectingOrStarting(string mismatch)
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        // After a start the portal locks the profile control, so every page
        // here is the locked one except the profile row, whose control is
        // still enabled: a vehicle that shows no estimate is not this one.
        var detail = GlassProviderFixture.VehicleDetail(
            registration: mismatch == "registration" ? "XY99ZZZ" : Registration,
            mileage: mismatch == "mileage" ? MileageMiles + 1 : MileageMiles,
            vehicleId: mismatch == "vehicle" ? "9999" : VehicleId,
            natCode: mismatch == "natcode" ? "9999" : NatCode,
            profile: GlassProviderFixture.ProfileId,
            locked: mismatch != "profile");
        if (mismatch == "missing") { detail = detail.Replace("name=\"mileage\"", "name=\"other\"", StringComparison.Ordinal); }
        if (mismatch == "contradictory") { detail += "<input name='id' value='9999'>"; }
        if (mismatch == "script") { detail = "<!--" + detail + "--><script>" + detail + "</script>"; }
        // Correct-looking text elsewhere cannot rescue the wrong named field.
        detail += $"<script>var profile='{GlassProviderFixture.ProfileId}'; var natcode='{NatCode}';</script>";
        harness.Mva.Set("GET /index/vehicle-details-value/", new(HttpStatusCode.OK, detail));
        var detailReads = harness.Mva.Count("GET /index/vehicle-details-value/");
        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken), default);
        // A resumed vehicle is not new: the proof is read once and never again.
        Assert.Equal(detailReads + 1, harness.Mva.Count("GET /index/vehicle-details-value/"));
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
        Assert.Equal(mismatch is "profile" or "script" ? GlassFailure.DetailsProfile : GlassFailure.DetailsIdentity, resumed.FailureCode);
        // The refusal is logged with the flag the control showed, never a value.
        var settledLine = Assert.Single(logger.Messages, message => message.Contains("settled Unknown", StringComparison.Ordinal));
        if (mismatch is "profile" or "script")
        {
            Assert.Contains(
                mismatch == "profile" ? "glass.details.profile profile=enabled" : "glass.details.profile profile=absent",
                settledLine,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("profile=", settledLine, StringComparison.Ordinal);
            // The refusal names the first control that failed and how, never its value.
            var flags = mismatch switch
            {
                "registration" => "control=registration state=different",
                "mileage" => "control=mileage state=different",
                "vehicle" => "control=id state=different",
                "natcode" => "control=natcode state=different",
                "missing" => "control=mileage state=absent",
                _ => "control=id state=contradictory",
            };
            Assert.EndsWith($"glass.details.identity {flags}", settledLine, StringComparison.Ordinal);
        }
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(1, harness.Mva.Count("GET /index/get-selected-vehicle-count"));
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// Issue 1026: once an estimate exists the repair-profile control must be
    /// exactly one disabled select whose one selected option is the configured
    /// profile. Anything else leaves the session Unknown, and the host log
    /// says which flag the control showed, never a value.
    /// </summary>
    [Theory]
    [InlineData("other-profile", "not-selected")]
    [InlineData("nothing-selected", "not-selected")]
    [InlineData("two-selected", "not-selected")]
    [InlineData("enabled", "enabled")]
    [InlineData("absent", "absent")]
    [InlineData("two-controls", "multiple")]
    public async Task AResumeRequiresTheLockedProfileToSelectTheConfiguredProfile(string page, string flag)
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        // Not hex digits, so the session id in the log line cannot contain it.
        const string foreign = "foreign-profile";
        var locked = GlassProviderFixture.VehicleDetail(locked: true);
        var served = page switch
        {
            "other-profile" => GlassProviderFixture.VehicleDetail(profile: foreign, locked: true),
            "nothing-selected" => locked.Replace(" selected=\"selected\"", string.Empty, StringComparison.Ordinal),
            "two-selected" => locked.Replace(
                "</select>", $"<option value=\"{foreign}\" selected=\"selected\">Other</option></select>", StringComparison.Ordinal),
            "enabled" => GlassProviderFixture.VehicleDetail(),
            "absent" => locked.Replace("name=\"ere_profile\"", "name=\"other_control\"", StringComparison.Ordinal),
            _ => locked + "<select name=\"ere_profile\" disabled=\"1\"><option value=\""
                + GlassProviderFixture.ProfileId + "\" selected=\"selected\">Repair profile</option></select>",
        };
        harness.Mva.Set("GET /index/vehicle-details-value/", new(HttpStatusCode.OK, served));

        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken), default);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
        Assert.Equal(GlassFailure.DetailsProfile, resumed.FailureCode);
        var settledLine = Assert.Single(logger.Messages, message => message.Contains("settled Unknown", StringComparison.Ordinal));
        Assert.Contains(
            $"glass.details.profile profile={flag} required={GlassProviderFixture.ProfileId}",
            settledLine,
            StringComparison.Ordinal);
        Assert.DoesNotContain(foreign, settledLine, StringComparison.Ordinal);
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(1, harness.Mva.Count("GET /index/get-selected-vehicle-count"));
    }

    /// <summary>
    /// Before a start the rule is today's: a control the portal already shows
    /// locked belongs to a vehicle that has an estimate, which a launch never
    /// starts on, so nothing is selected or started.
    /// </summary>
    [Fact]
    public async Task ALaunchOnAVehicleThatAlreadyShowsALockedProfileIsRefusedBeforeAnyStart()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        harness.Mva.Set("GET /index/vehicle-details-value/", new(
            HttpStatusCode.OK, GlassProviderFixture.VehicleDetail(locked: true)));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.DetailsProfile, session.FailureCode);
        Assert.Contains(
            logger.Messages,
            message => message.Contains("settled Failed at glass.details.profile profile=disabled", StringComparison.Ordinal));
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>
    /// Glass's keeps repair profiles for the organisation, so every login
    /// should offer the configured one (operator, 9 October 2026). A login
    /// that does not is refused before anything is selected or started, and
    /// the host log says the profile is the cause and which one was required,
    /// never what the login offered (issue 1069).
    /// </summary>
    [Fact]
    public async Task ALaunchOnALoginThatDoesNotOfferTheConfiguredProfileIsRefusedNamingIt()
    {
        var logger = new CapturingLogger();
        // Not hex digits, so a session id in a log line cannot contain it.
        const string foreign = "foreign-profile";
        var harness = Harness.Create(logger: logger);
        harness.Mva.Set("GET /index/vehicle-details-value/", new(
            HttpStatusCode.OK, GlassProviderFixture.VehicleDetail(profile: foreign)));

        var session = await harness.LaunchAsync();

        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.DetailsProfile, session.FailureCode);
        Assert.Contains(logger.Messages, message => message.Contains(
            $"settled Failed at glass.details.profile profile=not-offered required={GlassProviderFixture.ProfileId}",
            StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains(foreign, StringComparison.Ordinal));
        Assert.Equal(0, harness.Mva.Count("GET /index/get-selected-vehicle-count"));
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>
    /// A start whose answer was lost is proved as not started and, only when
    /// the control is locked, as started. An unlocked control that lacks the
    /// configured profile is refused as not offered, not relabelled
    /// <c>enabled</c> by the second reading (issue 1069).
    /// </summary>
    [Fact]
    public async Task ARestartedStartOnALoginWithoutTheProfileKeepsTheNotOfferedFlag()
    {
        using var cancelled = new CancellationTokenSource();
        var harness = Harness.Create(transport: inner => new InterruptedProvider(inner, "/ere/start-ere", cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.LaunchAsync(
            operationKey: "interrupted-launch", cancellationToken: cancelled.Token));
        var held = Assert.Single(harness.Store.Sessions.Values).Session;
        var starts = harness.Mva.Count("POST /ere/start-ere");
        harness.Mva.Set("GET /index/vehicle-details-value/", new(
            HttpStatusCode.OK, GlassProviderFixture.VehicleDetail(profile: "9999")));
        var logger = new CapturingLogger();
        var restarted = Harness.Create(
            store: harness.Store,
            caseId: harness.CaseId,
            engineerId: harness.EngineerId,
            otherEngineerId: harness.OtherEngineerId,
            protection: harness.Protection,
            provider: harness.Mva,
            logger: logger);

        var resumed = await restarted.ResumeAsync(
            new(harness.Engineer, held.Id, held.Version, Harness.CaseVersion, Harness.LeaseToken), CancellationToken.None);

        Assert.Equal(GlassFailure.DetailsProfile, resumed.FailureCode);
        Assert.Contains(logger.Messages, message => message.Contains(
            $"glass.details.profile profile=not-offered required={GlassProviderFixture.ProfileId}",
            StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("profile=enabled", StringComparison.Ordinal));
        Assert.Equal(starts, harness.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>
    /// Issue 1026: Fetch again re-proves the vehicle after a start too, and
    /// its refusal settles Unknown through the same log line as every other
    /// settled stage, so the host log carries the flag.
    /// </summary>
    [Fact]
    public async Task AFetchAgainThatCannotProveTheLockedVehicleSettlesUnknownAndLogsWhy()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, "<Estimation><GlobalSetting /></Estimation>", ContentType: "application/xml"));
        var failed = await harness.CompleteAsync(session);
        Assert.True(GlassRepairEstimateSessionPolicy.CanRefetchExport(failed.State, failed.FailureCode));
        harness.Mva.Set("GET /index/vehicle-details-value/", new(HttpStatusCode.OK, GlassProviderFixture.VehicleDetail()));

        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, failed.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
        Assert.Equal(GlassFailure.DetailsProfile, resumed.FailureCode);
        var settledLine = Assert.Single(logger.Messages, message => message.Contains("settled Unknown", StringComparison.Ordinal));
        Assert.Contains("glass.details.profile profile=enabled", settledLine, StringComparison.Ordinal);
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
    }

    [Fact]
    public async Task ActiveResumeChecksAuthorityAndRenewsItForTheAutomaticImport()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var request = new GlassRepairEstimateResumeRequest(harness.Engineer, session.Id, session.Version,
            Harness.CaseVersion + 1, new string('b', 64));
        var count = harness.Mva.Requests.Count;
        harness.CaseAuthority.Refusal = new CaseVersionConflictException(harness.CaseId, Harness.CaseVersion, Harness.CaseVersion + 1);
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => harness.ResumeAsync(request, default));
        Assert.Equal(count, harness.Mva.Requests.Count);
        Assert.Equal(session, (await harness.Store.GetAsync(session.Id, default))!.Session);
        harness.CaseAuthority.Refusal = null;
        harness.CaseAuthority.Facts = new(" ab12 cde ", MileageMiles, CaseAuthorityDouble.WorkId);
        var resumed = await harness.ResumeAsync(request, default);
        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(2, harness.Mva.Count("GET /index/vehicle-details-value/"));
        Assert.Equal(GlassRepairEstimateSessionState.Completed, (await harness.CompleteAsync(resumed)).State);
        var imported = Assert.Single(harness.Import.Requests);
        Assert.Equal(request.ExpectedCaseVersion, imported.ExpectedVersion);
        Assert.Equal(request.LeaseToken, imported.EditLeaseToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ResumeCannotUseDisabledOrReplacedCredentials(bool waiting, bool replaced)
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        if (waiting)
        {
            harness.Import.Refusal = new CaseEditLeaseExpiredException(harness.CaseId, Harness.CaseVersion);
            session = await harness.CompleteAsync(session);
        }
        var beforeResume = (await harness.Store.GetAsync(session.Id, default))!;
        if (replaced) { harness.Credentials.Give(harness.Engineer, harness.EngineerId, generation: 9); }
        else { harness.Credentials.Revoke(harness.Engineer); }
        var requests = harness.Mva.Requests.Count;
        var imports = harness.Import.Requests.Count;
        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken), default));
        Assert.Equal(beforeResume, await harness.Store.GetAsync(session.Id, default));
        Assert.Equal(requests, harness.Mva.Requests.Count);
        Assert.Equal(imports, harness.Import.Requests.Count);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(Harness.CaseVersion, true)]
    public async Task ActiveResumeRequiresBothAuthorityFields(long version, bool missingLease)
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var requests = harness.Mva.Requests.Count;
        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, version, missingLease ? string.Empty : Harness.LeaseToken), default));
        Assert.Equal(session, (await harness.Store.GetAsync(session.Id, default))!.Session);
        Assert.Equal(requests, harness.Mva.Requests.Count);
        Assert.Empty(harness.Import.Requests);
    }

    [Fact]
    public async Task ResumedImportCannotBeClosedMidWriteAndRecoversRetainedSourcesAfterInterruption()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        harness.Import.Refusal = new CaseEditLeaseExpiredException(harness.CaseId, Harness.CaseVersion);
        var waiting = await harness.CompleteAsync(session);
        harness.Import.Refusal = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Import.BeforeReturn = async () => { entered.SetResult(); await release.Task; };
        var resumed = harness.ResumeAsync(
            new(harness.Engineer, session.Id, waiting.Version, Harness.CaseVersion, Harness.LeaseToken), default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var importing = (await harness.Store.GetAsync(session.Id, default))!.Session;
            Assert.Equal(GlassRepairEstimateSessionState.Importing, importing.State);
            await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.Gateway.CloseAsync(
                new(harness.Engineer, session.Id, importing.Version, true, "External editor closed"), default));
        }
        finally { release.TrySetException(new InvalidOperationException("Host interrupted before import answered")); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => resumed);
        var held = (await harness.Store.GetAsync(session.Id, default))!.Session;
        var providerRequests = harness.Mva.Requests.Count;
        harness.Import.BeforeReturn = null;
        var completed = await harness.ResumeAsync(
            new(harness.Engineer, held.Id, held.Version, Harness.CaseVersion, Harness.LeaseToken), default);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(providerRequests, harness.Mva.Requests.Count);
        Assert.Equal(2, harness.Custody.Retained.Count);
    }

    // ---------------------------------------------------------------- resume

    [Fact]
    public async Task ResumingALiveSessionReopensItUnderTheCallbackItAlreadyMinted()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var estimator = await harness.Gateway.GetEstimatorUrlAsync(
            harness.Engineer, session.Id, CancellationToken.None);

        var resumed = await harness.ResumeAsync(
            new GlassRepairEstimateResumeRequest(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        var reopened = await harness.Gateway.GetEstimatorUrlAsync(
            harness.Engineer, session.Id, CancellationToken.None);
        Assert.Equal(QueryOf(estimator!)["caller"], QueryOf(reopened!)["caller"]);
        // The grid selection is server-side state, so it is re-asserted, and the
        // existing estimate is reopened as the portal reopens one — ere_id 0 on
        // the vehicle, never the stored id (issue 1026) — not a second one started.
        Assert.Equal(2, harness.Mva.Count("GET /index/get-selected-vehicle-count/grid/stocklistGrid"));
        Assert.Equal(
            "0",
            QueryOf(harness.Mva.Requests.Last(request => request.Path == "/ere/start-ere").Body!)["ere_id"]);
        // The launch's own start did the same, and the vehicle was proved
        // again after it, locked, with the configured profile selected.
        Assert.Equal(2, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(2, harness.Mva.Count("GET /index/vehicle-details-value/"));
    }

    /// <summary>
    /// A resume follows the portal and starts with <c>ere_id</c> 0, then
    /// accepts only an answer naming one of the session's own estimates
    /// (issue 1026, operator 5 October 2026). Another id may be an estimate
    /// that start created, so the session is Unknown, the estimator is not
    /// opened, and the stage's own flags are logged.
    /// </summary>
    [Fact]
    public async Task AResumeThatTheProviderAnswersWithAnotherEstimateIsUnknownAndNeverOpened()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("POST /ere/start-ere", new(HttpStatusCode.OK, GlassProviderFixture.StartEre(
            GlassProviderFixture.LaunchUrl(
                $"https://mva.test/ere/ere-callback/ere_id/53768/ere_session/{GlassProviderFixture.EreSession}"))));

        var resumed = await harness.ResumeAsync(
            new GlassRepairEstimateResumeRequest(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
        Assert.Equal(GlassFailure.StartEreId, resumed.FailureCode);
        Assert.Equal(EreId, resumed.ProviderEstimateId);
        Assert.Null(await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, session.Id, CancellationToken.None));
        // The launch's start and the resume's, and nothing after the refusal.
        Assert.Equal(2, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Contains(
            logger.Messages,
            message => message.Contains("stage EstimatorUrlIssued outcome glass.start.ere_id", StringComparison.Ordinal));
        var settledLine = Assert.Single(logger.Messages, message => message.Contains("settled Unknown", StringComparison.Ordinal));
        Assert.Contains("glass.start.ere_id expected_ids=1 answered=53768", settledLine, StringComparison.Ordinal);
        Assert.DoesNotContain(EreSession, settledLine, StringComparison.Ordinal);
        Assert.Empty(harness.Import.Requests);
    }

    // ------------------------------------------------- a spec's own estimate

    /// <summary>
    /// A Glass's estimate belongs to its repair spec (operator, 6 October
    /// 2026). The first return makes the spec and records the stock vehicle on
    /// it; Glass's on that spec afterwards is a new session that reopens the
    /// same estimate on the same vehicle, as the portal does, and its return
    /// updates that spec.
    /// </summary>
    [Fact]
    public async Task GlassOnASpecThatBelongsToAnEstimateReopensItAndItsReturnUpdatesThatSpec()
    {
        var harness = Harness.Create();
        var first = await harness.LaunchAsync();
        Assert.Equal(GlassRepairEstimateSessionState.Completed, (await harness.CompleteAsync(first)).State);
        var made = Assert.Single(harness.Import.Requests);
        Assert.Null(made.EstimateId);
        Assert.Equal(
            new GlassEstimateLink(VehicleId, EreId, NatCode, Placeholder: false, Registration, MileageMiles),
            made.GlassEstimate);

        var reopened = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);

        Assert.NotEqual(first.Id, reopened.Id);
        Assert.Equal(GlassRepairEstimateSessionState.Active, reopened.State);
        Assert.Equal(VehicleId, reopened.ProviderVehicleId);
        Assert.Equal(EreId, reopened.ProviderEstimateId);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
        // The launch resolved the current work once, with the facts, and asked nothing of the Case again.
        Assert.Equal(CaseAuthorityDouble.WorkId, Assert.Single(harness.CaseAuthority.EstimateWorkIds));
        Assert.Equal(2, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(
            "0",
            QueryOf(harness.Mva.Requests.Last(request => request.Path == "/ere/start-ere").Body!)["ere_id"]);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, (await harness.CompleteAsync(reopened)).State);
        var updated = harness.Import.Requests[^1];
        Assert.Equal(2, harness.Import.Requests.Count);
        Assert.Equal(harness.Import.EstimateId, updated.EstimateId);
        Assert.Equal(made.GlassEstimate, updated.GlassEstimate);
    }

    /// <summary>
    /// Any spec that belongs to no Glass's estimate starts a new one, which
    /// is how a Case comes to hold a second Glass's spec.
    /// </summary>
    [Fact]
    public async Task GlassOnASpecThatBelongsToNoEstimateStartsANewOne()
    {
        var harness = Harness.Create();

        var session = await harness.LaunchAsync(specificationId: Guid.NewGuid());

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    /// <summary>
    /// Whoever holds the Case edit owns Glass's for it: a colleague's session
    /// still live on the same estimate ends when another staff member reopens
    /// it under their own account, and no second vehicle is made.
    /// </summary>
    [Fact]
    public async Task AnotherStaffMemberReopensTheSpecAndTheEarlierLiveSessionEnds()
    {
        var harness = Harness.Create();
        await harness.CompleteAsync(await harness.LaunchAsync());
        var earlier = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);
        Assert.Equal(GlassRepairEstimateSessionState.Active, earlier.State);

        var taken = await harness.LaunchAsync(
            harness.OtherEngineer, operationKey: "glass-launch-3", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Active, taken.State);
        Assert.Equal(harness.OtherEngineerId, taken.PegasusUserId);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, harness.Store.Sessions[earlier.Id].Session.State);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(3, harness.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>
    /// Staff who share one Glass's login share its one live slot, so the
    /// colleague's session on the estimate is the one holding the account. It
    /// still ends when the staff member holding the Case reopens the spec,
    /// rather than refusing the reopen as the account's live session: here it
    /// was left Unknown by custody that threw on its return, as a.QDOS26101's
    /// was on 9 October 2026.
    /// </summary>
    [Fact]
    public async Task AReopenOnASharedGlassLoginEndsTheColleaguesSessionHoldingIt()
    {
        var harness = Harness.Create();
        harness.Credentials.Give(harness.OtherEngineer, harness.OtherEngineerId, account: Harness.Account);
        await harness.CompleteAsync(await harness.LaunchAsync());
        var earlier = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);
        harness.Custody.Failure = new InvalidOperationException("Box temporarily reserved the name");
        var held = await harness.CompleteAsync(earlier);
        harness.Custody.Failure = null;
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, held.State);
        Assert.Equal(GlassFailure.CustodyFailed, held.FailureCode);

        var taken = await harness.LaunchAsync(
            harness.OtherEngineer, operationKey: "glass-launch-3", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Active, taken.State);
        Assert.Equal(harness.OtherEngineerId, taken.PegasusUserId);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, harness.Store.Sessions[earlier.Id].Session.State);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    /// <summary>
    /// A session reopening its spec's estimate makes nothing at Glass's, so a
    /// vehicle that cannot be proved is a plain failure that frees the
    /// account, and the next launch reopens the estimate again.
    /// </summary>
    [Fact]
    public async Task AReopenThatCannotProveItsVehicleFailsAndTheNextLaunchReopensAgain()
    {
        var harness = Harness.Create();
        await harness.CompleteAsync(await harness.LaunchAsync());
        harness.Mva.Set("GET /index/vehicle-details-value/", new(
            HttpStatusCode.OK, GlassProviderFixture.VehicleDetail(vehicleId: "99999999", locked: true)));

        var failed = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        Assert.Equal(GlassFailure.DetailsIdentity, failed.FailureCode);
        Assert.False(GlassRepairEstimateSessionPolicy.OccupiesAccount(failed.State));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));

        harness.Mva.Set("GET /index/vehicle-details-value/", new(
            HttpStatusCode.OK, GlassProviderFixture.VehicleDetail(locked: true)));
        var reopened = await harness.LaunchAsync(
            operationKey: "glass-launch-3", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Active, reopened.State);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    /// <summary>
    /// A reopen the provider answers with another estimate than the spec's
    /// own is still Unknown and never opened: it is the wrong vehicle, or an
    /// estimate reset at the portal.
    /// </summary>
    [Fact]
    public async Task AReopenTheProviderAnswersWithAnotherEstimateIsUnknownAndNeverOpened()
    {
        var harness = Harness.Create();
        await harness.CompleteAsync(await harness.LaunchAsync());
        harness.Mva.Set("POST /ere/start-ere", new(HttpStatusCode.OK, GlassProviderFixture.StartEre(
            GlassProviderFixture.LaunchUrl(
                $"https://mva.test/ere/ere-callback/ere_id/53768/ere_session/{GlassProviderFixture.EreSession}"))));

        var reopened = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, reopened.State);
        Assert.Equal(GlassFailure.StartEreId, reopened.FailureCode);
        Assert.Null(await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, reopened.Id, CancellationToken.None));
    }

    /// <summary>
    /// The estimate stands on the vehicle it was started for, which Glass's
    /// holds under its registration: a Case whose registration has changed
    /// since is refused before Glass's is contacted and before any session is
    /// recorded.
    /// </summary>
    [Fact]
    public async Task AReopenIsRefusedBeforeProviderWorkWhenTheCaseRegistrationHasChanged()
    {
        var harness = Harness.Create();
        await harness.CompleteAsync(await harness.LaunchAsync());
        var requests = harness.Mva.Requests.Count;
        harness.CaseAuthority.Facts = new("XY99ZZZ", MileageMiles, CaseAuthorityDouble.WorkId);

        var refused = await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() => harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId));

        Assert.Contains("registration has changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(requests, harness.Mva.Requests.Count);
        Assert.Single(harness.Store.Sessions);
    }

    /// <summary>
    /// A corrected Case mileage reopens the spec's estimate on its stock
    /// vehicle, which is proved and whose export is read against the mileage
    /// it was made with; the return updates the same spec and keeps its link
    /// (operator, 9 October 2026; issue 1070).
    /// </summary>
    [Fact]
    public async Task AReopenAfterAMileageCorrectionOpensTheOriginalEstimate()
    {
        var harness = Harness.Create();
        await harness.CompleteAsync(await harness.LaunchAsync());
        var made = Assert.Single(harness.Import.Requests);
        harness.CaseAuthority.Facts = new(Registration, MileageMiles + 1, CaseAuthorityDouble.WorkId);

        var reopened = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Active, reopened.State);
        Assert.Equal(VehicleId, reopened.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(
            "0",
            QueryOf(harness.Mva.Requests.Last(request => request.Path == "/ere/start-ere").Body!)["ere_id"]);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, (await harness.CompleteAsync(reopened)).State);
        var updated = harness.Import.Requests[^1];
        Assert.Equal(harness.Import.EstimateId, updated.EstimateId);
        Assert.Equal(made.GlassEstimate, updated.GlassEstimate);
    }

    /// <summary>
    /// A placeholder holds no registration or mileage at Glass's, so a Case
    /// whose plate is corrected afterwards reopens it, and its return may
    /// name the corrected plate (operator, 9 October 2026; issue 1070).
    /// </summary>
    [Fact]
    public async Task APlaceholderReopensAfterThePlateIsCorrected()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "", mileage: "0", typeNumber: "987654321"),
            ContentType: "application/xml"));
        await harness.CompleteAsync(await harness.LaunchAsync());
        Assert.True(Assert.Single(harness.Import.Requests).GlassEstimate!.Placeholder);
        harness.CaseAuthority.Facts = new("XY99ZZZ", MileageMiles + 1, CaseAuthorityDouble.WorkId);
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "XY99 ZZZ", mileage: "0", typeNumber: "987654321"),
            ContentType: "application/xml"));

        var reopened = await harness.LaunchAsync(
            operationKey: "glass-launch-2", specificationId: harness.Import.EstimateId);

        Assert.Equal(GlassRepairEstimateSessionState.Active, reopened.State);
        Assert.Equal(PlaceholderVehicleId, reopened.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(GlassRepairEstimateSessionState.Completed, (await harness.CompleteAsync(reopened)).State);
        Assert.Equal(harness.Import.EstimateId, harness.Import.Requests[^1].EstimateId);
    }

    /// <summary>
    /// A second launch on an account that holds a live session is refused by
    /// a read that names that session, before anything is inserted.
    /// </summary>
    [Fact]
    public async Task ASecondLaunchIsRefusedByNamingTheLiveSessionBeforeAnyInsert()
    {
        var harness = Harness.Create();
        var first = await harness.LaunchAsync(operationKey: "launch-1");
        var stored = harness.Store.Sessions.Count;

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.LaunchAsync(operationKey: "launch-2"));

        Assert.Equal(GlassRepairEstimateSessionConflict.ActiveAccount, conflict.Conflict);
        Assert.Equal(first.Id, conflict.SessionId);
        Assert.Equal(stored, harness.Store.Sessions.Count);
    }

    /// <summary>
    /// The owner can close a session that still holds the account, not only
    /// an uncertain one, and the account is free for the next launch.
    /// </summary>
    [Fact]
    public async Task AnOpenSessionCanBeClosedByItsOwnerAndTheAccountIsFreedForTheNextLaunch()
    {
        var harness = Harness.Create();
        var open = await harness.LaunchAsync(operationKey: "launch-1");
        Assert.Equal(GlassRepairEstimateSessionState.Active, open.State);

        var closed = await harness.Gateway.CloseAsync(
            new GlassRepairEstimateCloseRequest(harness.Engineer, open.Id, open.Version, true, "Closed in Glass's."),
            CancellationToken.None);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, closed.State);

        var next = await harness.LaunchAsync(operationKey: "launch-2");
        Assert.Equal(GlassRepairEstimateSessionState.Active, next.State);
        Assert.NotEqual(open.Id, next.Id);
    }

    [Fact]
    public async Task AnotherStaffAccountCannotReadOrResumeThisStaffMembersSession()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.Gateway.GetEstimatorUrlAsync(
                harness.OtherEngineer, session.Id, CancellationToken.None));
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => harness.ResumeAsync(
                new GlassRepairEstimateResumeRequest(harness.OtherEngineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken),
                CancellationToken.None));
    }

    // --------------------------------------------------------------- secrets

    [Fact]
    public async Task NothingTheProviderHandedOverIsReadableOnTheSession()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var completed = await harness.CompleteAsync(session);

        var material = harness.Store.Material(session.Id);
        foreach (var secret in new[] { EreSession, Harness.Password, Harness.LeaseToken, "session-cookie" })
        {
            Assert.DoesNotContain(secret, material.ProtectedProviderState, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, material.ResultArtifactsJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, completed.FailureCode ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, material.Session.ToString(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Harness.Account, material.Session.NormalizedExternalAccountKey, StringComparison.Ordinal);
    }

    // -------------------------------------------------- the real store, once

    /// <summary>
    /// The same launch → callback → import walk against the real store on
    /// LocalDB, because the stages this gateway relies on being durable — one
    /// live session per account, the immutable callback fingerprint consumed
    /// once, per-row version — are the database's rules and not this suite's
    /// substitute's.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task ThePersistedStagesSurviveTheRealStore()
    {
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        var harness = Harness.Create(
            store: new EfGlassRepairEstimateSessionStore(database.Factory, TimeProvider.System),
            caseId: database.CaseId,
            engineerId: database.UserId,
            otherEngineerId: database.OtherUserId);

        var session = await harness.LaunchAsync();
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.NotNull(await database.ActiveAccountKeyAsync(session.Id));

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.NotNull(await database.CallbackConsumedAtAsync(session.Id));
        // Completed releases the account's one live slot.
        Assert.Null(await database.ActiveAccountKeyAsync(session.Id));
        var results = await database.ResultArtifactsJsonAsync(session.Id);
        Assert.Contains($"\"importedEstimateId\":\"{harness.Import.EstimateId:D}\"", results!, StringComparison.Ordinal);
        var protectedSession = await database.ProtectedSessionAsync(session.Id);
        Assert.DoesNotContain(EreSession, protectedSession, StringComparison.Ordinal);
        Assert.DoesNotContain(Harness.Password, protectedSession, StringComparison.Ordinal);
    }

    /// <summary>
    /// The claim race on the persisted store: two deliveries of the same
    /// return read the session at one version, the database's version check
    /// admits one write, the other reads the record, and the provider hears
    /// the relay once. A gateway built afterwards over the same database, as a
    /// restarted host is, answers the replay from the durable record.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task TwoDeliveriesOfTheSameReturnRaceOnThePersistedStoreAndActOnce()
    {
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        using var gate = new GatedStore(new EfGlassRepairEstimateSessionStore(database.Factory, TimeProvider.System));
        var harness = Harness.Create(
            store: gate,
            caseId: database.CaseId,
            engineerId: database.UserId,
            otherEngineerId: database.OtherUserId);
        var session = await harness.LaunchAsync();
        gate.HoldNext(2);

        var outcomes = await Task.WhenAll(harness.CompleteAsync(session), harness.CompleteAsync(session));

        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Single(harness.Import.Requests);
        Assert.All(outcomes, outcome => Assert.Equal(session.Id, outcome.Id));
        Assert.All(outcomes, outcome => Assert.True(
            outcome.State is GlassRepairEstimateSessionState.Importing or GlassRepairEstimateSessionState.Completed,
            outcome.State.ToString()));
        var recorded = (await database.Store.GetAsync(session.Id, CancellationToken.None))!;
        Assert.Equal(GlassRepairEstimateSessionState.Completed, recorded.Session.State);
        Assert.NotNull(await database.CallbackConsumedAtAsync(session.Id));
        Assert.Contains(
            $"\"callbackQueryDigest\":\"{GlassRepairEstimateGateway.CallbackDigestOf(SavedQuery)}\"",
            recorded.ResultArtifactsJson,
            StringComparison.Ordinal);

        var restarted = Restarted(
            harness, new EfGlassRepairEstimateSessionStore(database.Factory, TimeProvider.System));
        var replayed = await restarted.CompleteAsync(
            recorded.Session, correlation: harness.CorrelationOf(session.Id));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, replayed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Single(harness.Import.Requests);
    }

    /// <summary>
    /// Two different returns racing on the persisted store: the one the
    /// database's version check admits is acted on and its fingerprint is the
    /// record's; the other is refused as a contradictory callback, before and
    /// after a restart.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task TwoDifferentReturnsRacingOnThePersistedStoreLeaveOneRecordAndOneRefusal()
    {
        const string otherQuery = "?Total=0&DoSave=1&ErrMsg=D%3A%2Fvar%2Fdb%2Feremware%2Fresponse%2Fother.xml";
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        using var gate = new GatedStore(new EfGlassRepairEstimateSessionStore(database.Factory, TimeProvider.System));
        var harness = Harness.Create(
            store: gate,
            caseId: database.CaseId,
            engineerId: database.UserId,
            otherEngineerId: database.OtherUserId);
        var session = await harness.LaunchAsync();
        gate.HoldNext(2);

        var first = harness.CompleteAsync(session);
        var second = harness.CompleteAsync(session, rawQuery: otherQuery);
        var refusals = new List<GlassRepairEstimateSessionConflictException>();
        var landed = new List<GlassRepairEstimateSession>();
        foreach (var delivery in new[] { first, second })
        {
            try
            {
                landed.Add(await delivery);
            }
            catch (GlassRepairEstimateSessionConflictException refusal)
            {
                refusals.Add(refusal);
            }
        }

        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, Assert.Single(refusals).Conflict);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, Assert.Single(landed).State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        var winner = first.IsCompletedSuccessfully ? SavedQuery : otherQuery;
        var loser = first.IsCompletedSuccessfully ? otherQuery : SavedQuery;
        Assert.Contains(
            $"\"callbackQueryDigest\":\"{GlassRepairEstimateGateway.CallbackDigestOf(winner)}\"",
            await database.ResultArtifactsJsonAsync(session.Id),
            StringComparison.Ordinal);

        var restarted = Restarted(
            harness, new EfGlassRepairEstimateSessionStore(database.Factory, TimeProvider.System));
        var current = (await database.Store.GetAsync(session.Id, CancellationToken.None))!.Session;
        var refused = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => restarted.CompleteAsync(current, correlation: harness.CorrelationOf(session.Id), rawQuery: loser));
        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, refused.Conflict);
        var replayed = await restarted.CompleteAsync(
            current, correlation: harness.CorrelationOf(session.Id), rawQuery: winner);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, replayed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
    }

    // ---------------------------------------------------------------- support

    private static Dictionary<string, string> QueryOf(Uri uri) => QueryOf(uri.Query);

    private static Dictionary<string, string> QueryOf(string query)
    {
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            parsed[Uri.UnescapeDataString(part[..separator])] =
                Uri.UnescapeDataString(part[(separator + 1)..]);
        }

        return parsed;
    }

    /// <summary>
    /// A clock that starts at a fixed moment and then runs, so a bounded poll
    /// finishes, while <see cref="Offset"/> jumps it forward to show that
    /// nothing depends on a session's age.
    /// </summary>
    internal sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private readonly long origin = Stopwatch.GetTimestamp();

        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() =>
            start + Offset + Stopwatch.GetElapsedTime(origin);
    }

    /// <summary>
    /// Pressing Glass's a day after the launch continues the staff member's
    /// own session as it does within the hour: the estimate is reopened on the
    /// recorded vehicle and nothing is made (operator, 9 October 2026; issue
    /// 1067).
    /// </summary>
    [Fact]
    public async Task PressingGlassDaysLaterContinuesTheOwnSession()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();
        var creates = harness.Mva.Count("GET /index/create-new-vehicle");
        var launches = harness.Mva.Count("POST /ere/start-ere");
        harness.Clock.Offset = TimeSpan.FromHours(24);

        Assert.NotNull(await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, session.Id, CancellationToken.None));
        var resumed = await harness.ResumeAsync(
            new GlassRepairEstimateResumeRequest(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(creates, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(launches + 1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(
            "0",
            QueryOf(harness.Mva.Requests.Last(request => request.Path == "/ere/start-ere").Body!)["ere_id"]);
        Assert.NotNull(await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, session.Id, CancellationToken.None));
    }

    // -------------------------------------------------------- callback claim

    /// <summary>
    /// Two deliveries of the same Save &amp; Exit that both read the session at
    /// the same version: the claim admits one, the other reads its record, and
    /// the provider hears the relay once.
    /// </summary>
    [Fact]
    public async Task TwoDeliveriesOfTheSameReturnActOnTheProviderOnce()
    {
        using var gate = new GatedStore(new MemorySessionStore(new TestClock(StartUtc)));
        var harness = Harness.Create(store: gate);
        var session = await harness.LaunchAsync();
        gate.HoldNext(2);

        var outcomes = await Task.WhenAll(harness.CompleteAsync(session), harness.CompleteAsync(session));

        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.All(outcomes, outcome => Assert.Equal(session.Id, outcome.Id));
        // The loser reads the record as it stands: still importing, or done.
        Assert.All(outcomes, outcome => Assert.True(
            outcome.State is GlassRepairEstimateSessionState.Importing or GlassRepairEstimateSessionState.Completed,
            outcome.State.ToString()));
        Assert.Single(harness.Import.Requests);
        var recorded = (await harness.Sessions.GetAsync(session.Id, CancellationToken.None))!.Session;
        Assert.Equal(GlassRepairEstimateSessionState.Completed, recorded.State);
        Assert.NotNull(recorded.CallbackConsumedAtUtc);
    }

    /// <summary>
    /// Two different messages racing for one session: the one the claim admits
    /// is acted on, the other is refused as a contradictory callback, and the
    /// record carries the fingerprint of the one that acted.
    /// </summary>
    [Fact]
    public async Task TwoDifferentReturnsRacingForOneSessionLeaveOneRecordAndOneRefusal()
    {
        const string otherQuery = "?Total=0&DoSave=1&ErrMsg=D%3A%2Fvar%2Fdb%2Feremware%2Fresponse%2Fother.xml";
        using var gate = new GatedStore(new MemorySessionStore(new TestClock(StartUtc)));
        var harness = Harness.Create(store: gate);
        var session = await harness.LaunchAsync();
        gate.HoldNext(2);

        var first = harness.CompleteAsync(session);
        var second = harness.CompleteAsync(session, rawQuery: otherQuery);
        var refusals = new List<Exception>();
        var landed = new List<GlassRepairEstimateSession>();
        foreach (var delivery in new[] { first, second })
        {
            try
            {
                landed.Add(await delivery);
            }
            catch (GlassRepairEstimateSessionConflictException refusal)
            {
                refusals.Add(refusal);
            }
        }

        var refused = Assert.Single(refusals);
        Assert.Equal(
            GlassRepairEstimateSessionConflict.Callback,
            ((GlassRepairEstimateSessionConflictException)refused).Conflict);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, Assert.Single(landed).State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        var relayed = harness.Mva.Requests.Single(
            request => request.Path.StartsWith("/ere/ere-callback/", StringComparison.Ordinal));
        var winner = first.IsCompletedSuccessfully ? SavedQuery : otherQuery;
        Assert.Equal(winner, relayed.Query);
        Assert.Contains(
            $"\"callbackQueryDigest\":\"{GlassRepairEstimateGateway.CallbackDigestOf(winner)}\"",
            (await harness.Sessions.GetAsync(session.Id, CancellationToken.None))!.ResultArtifactsJson,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The store refuses the claim: the fault surfaces, the provider was never
    /// touched, and the callback is still the Engineer's to deliver — through
    /// a fresh gateway, as after a restart.
    /// </summary>
    [Fact]
    public async Task AClaimTheStoreRefusesLeavesTheCallbackUnspentAndTheProviderUntouched()
    {
        using var gate = new GatedStore(new MemorySessionStore(new TestClock(StartUtc)));
        var harness = Harness.Create(store: gate);
        var session = await harness.LaunchAsync();
        gate.Refuse = material => material.Session.State == GlassRepairEstimateSessionState.Importing
            ? new IOException("The session store is unavailable.")
            : null;

        await Assert.ThrowsAsync<IOException>(() => harness.CompleteAsync(session));

        Assert.Equal(0, harness.Mva.Count("GET /ere/ere-callback/"));
        var untouched = (await harness.Sessions.GetAsync(session.Id, CancellationToken.None))!.Session;
        Assert.Equal(GlassRepairEstimateSessionState.Active, untouched.State);
        Assert.Null(untouched.CallbackConsumedAtUtc);

        gate.Refuse = null;
        var restarted = Restarted(harness, gate);
        var completed = await restarted.CompleteAsync(
            untouched, correlation: harness.CorrelationOf(session.Id));

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
    }

    /// <summary>
    /// The provider fails right after the claim: the outcome is on the record
    /// with the delivery's fingerprint, and a fresh gateway given the same
    /// message reads that record — it never relays again — while a different
    /// message is refused.
    /// </summary>
    [Fact]
    public async Task AFailureAfterTheClaimIsRecordedAndNeverRepeatedByARestartedHost()
    {
        using var gate = new GatedStore(new MemorySessionStore(new TestClock(StartUtc)));
        var harness = Harness.Create(store: gate);
        var session = await harness.LaunchAsync();
        harness.Mva.Enqueue("GET /ere/ere-callback/", new Reply(HttpStatusCode.InternalServerError, string.Empty));

        var settled = await harness.CompleteAsync(session);

        Assert.True(
            settled.State is GlassRepairEstimateSessionState.Failed or GlassRepairEstimateSessionState.Unknown,
            settled.State.ToString());
        Assert.NotNull(settled.FailureCode);
        var recorded = (await harness.Sessions.GetAsync(session.Id, CancellationToken.None))!;
        Assert.NotNull(recorded.Session.CallbackConsumedAtUtc);
        Assert.Contains(
            $"\"callbackQueryDigest\":\"{GlassRepairEstimateGateway.CallbackDigestOf(SavedQuery)}\"",
            recorded.ResultArtifactsJson,
            StringComparison.Ordinal);

        var restarted = Restarted(harness, gate);
        var replayed = await restarted.CompleteAsync(
            recorded.Session, correlation: harness.CorrelationOf(session.Id));
        Assert.Equal(settled.State, replayed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        var refused = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => restarted.CompleteAsync(
                recorded.Session,
                correlation: harness.CorrelationOf(session.Id),
                rawQuery: "?Total=0&DoSave=1&ErrMsg=D%3A%2Fvar%2Fdb%2Feremware%2Fresponse%2Fother.xml"));
        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, refused.Conflict);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
    }

    /// <summary>
    /// The export never appears within the wait: the session is Unknown with
    /// its claim, a restarted host answers the replay from the record, and the
    /// Engineer's resume looks the export up again — signing in, selecting the
    /// vehicle, reading — without a second relay or a second estimate.
    /// </summary>
    [Fact]
    public async Task AnUncertainExportStaysUnknownUntilAResumeLooksItUpAgain()
    {
        using var gate = new GatedStore(new MemorySessionStore(new TestClock(StartUtc)));
        var harness = Harness.Create(store: gate);
        var session = await harness.LaunchAsync();
        harness.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.OK, "<div>nothing published yet</div>"));

        var uncertain = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, uncertain.State);
        Assert.NotNull((await harness.Sessions.GetAsync(session.Id, CancellationToken.None))!.Session.CallbackConsumedAtUtc);
        var relaysBefore = harness.Mva.Count("GET /ere/ere-callback/");
        Assert.Equal(1, relaysBefore);

        var restarted = Restarted(harness, gate);
        var replayed = await restarted.CompleteAsync(uncertain, correlation: harness.CorrelationOf(session.Id));
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, replayed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));

        harness.Mva.Set("GET /ere/export-vehicle/", new(
            HttpStatusCode.OK, "<a href=\"/ndp_download/export_1.xml\">Download</a>"));
        var completed = await restarted.ResumeAsync(
            new GlassRepairEstimateResumeRequest(
                restarted.Engineer, session.Id, uncertain.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(1, harness.Mva.Count("GET /ere/ere-callback/"));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        Assert.Single(restarted.Import.Requests);
        Assert.Equal(
            new[]
            {
                GlassRepairEstimateGateway.XmlOccurrenceIdentity(session.Id),
                GlassRepairEstimateGateway.PdfOccurrenceIdentity(session.Id),
            },
            restarted.Custody.Retained.Select(item => item.OccurrenceIdentity));
    }

    /// <summary>The import is named by the occurrence custody minted, not the document (G23).</summary>
    [Fact]
    public async Task TheImportIsNamedByTheOccurrenceCustodyMinted()
    {
        var harness = Harness.Create();
        var session = await harness.LaunchAsync();

        await harness.CompleteAsync(session);

        var import = Assert.Single(harness.Import.Requests);
        Assert.Equal(harness.Custody.OccurrenceIdOf("xml"), import.OccurrenceId);
        Assert.NotEqual(harness.Custody.DocumentIdOf("xml"), import.OccurrenceId);
    }

    /// <summary>A second gateway over the same store, protector and provider: the host after a restart.</summary>
    private static Harness Restarted(Harness before, IGlassRepairEstimateSessionStore store,
        IGlassRepairEstimateCaseAuthority? authority = null) =>
        Harness.Create(
            store: store,
            caseId: before.CaseId,
            engineerId: before.EngineerId,
            otherEngineerId: before.OtherEngineerId,
            protection: before.Protection,
            provider: before.Mva,
            authority: authority);

    /// <summary>Keeps every formatted message the gateway logs.</summary>
    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<GlassRepairEstimateGateway>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class InterruptedProvider(
        HttpMessageHandler inner, string path, CancellationTokenSource cancelled) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (path == "/" || request.RequestUri!.AbsolutePath.StartsWith(path, StringComparison.Ordinal))
            {
                response.Dispose();
                cancelled.Cancel();
                throw new OperationCanceledException(cancelled.Token);
            }
            return response;
        }
    }

    /// <summary>What HttpClient throws when its timeout abandons a request.</summary>
    private sealed class TimedOutProvider(HttpMessageHandler inner, string path) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            path == "/" || request.RequestUri!.AbsolutePath.StartsWith(path, StringComparison.Ordinal)
                ? throw new TaskCanceledException(
                    "The request was canceled due to the configured HttpClient.Timeout.",
                    new TimeoutException())
                : base.SendAsync(request, cancellationToken);
    }

    private sealed class CaseAuthorityDouble(GlassRepairEstimateCaseFacts facts) : IGlassRepairEstimateCaseAuthority
    {
        public GlassRepairEstimateCaseFacts Facts { get; set; } = facts;
        public Exception? Refusal { get; set; }

        public Task<GlassRepairEstimateCaseFacts> RequireEditAuthorityAsync(
            ActionActor actor,
            Guid caseId,
            long expectedCaseVersion,
            string editLeaseToken,
            CancellationToken cancellationToken) =>
            Refusal is null
                ? Task.FromResult(Facts)
                : Task.FromException<GlassRepairEstimateCaseFacts>(Refusal);

        /// <summary>The Glass's estimate each repair spec belongs to, as an import records it.</summary>
        public Dictionary<Guid, GlassEstimateLink> Links { get; } = [];

        public Task<GlassEstimateLink?> FindEstimateAsync(
            Guid workId, Guid specificationId, CancellationToken cancellationToken)
        {
            EstimateWorkIds.Add(workId);
            return Task.FromResult(Links.GetValueOrDefault(specificationId));
        }

        /// <summary>The current work the case facts name, as the launch hands it to the estimate lookup.</summary>
        public static readonly Guid WorkId = Guid.NewGuid();

        /// <summary>The work id each estimate lookup was asked about.</summary>
        public List<Guid> EstimateWorkIds { get; } = [];

        public Task<Guid?> FindSpecificationAsync(
            Guid caseId, string vehicleId, CancellationToken cancellationToken) =>
            Task.FromResult(Links
                .Where(link => link.Value.VehicleId == vehicleId)
                .Select(link => (Guid?)link.Key)
                .FirstOrDefault());

        /// <summary>The repair specs of the work with their lines, as a build reads them.</summary>
        public Dictionary<Guid, RepairSpecificationVersion> Specifications { get; } = [];

        public Task<RepairSpecificationVersion?> FindBuildSourceAsync(
            Guid workId, Guid specificationId, CancellationToken cancellationToken) =>
            Task.FromResult(Specifications.GetValueOrDefault(specificationId));
    }

    private sealed class CredentialDouble : IPerUserExternalCredentialReader
    {
        private readonly Dictionary<string, PerUserExternalCredentialMaterial> held = new(StringComparer.Ordinal);

        /// <summary>
        /// The reference carries the canonical account key the credential
        /// store mints, never the account name: the one rule
        /// (<see cref="GlassAccountKey"/>) the Automation's login takes its
        /// key by too, so a staff login and the Automation's are one slot
        /// only when they are the same login.
        /// </summary>
        public void Give(ActionActor actor, Guid userId, string account = Harness.Account, long generation = 1) =>
            held[actor.SubjectId] = new(
                new(userId, ExternalCredentialProvider.GlassRepairEstimate, generation, GlassAccountKey.Of(account), true, 1),
                account,
                Harness.Password);

        public void Revoke(ActionActor actor) => held.Remove(actor.SubjectId);

        public Task<PerUserExternalCredentialMaterial?> GetEnabledAsync(
            ActionActor actor, ExternalCredentialProvider provider, CancellationToken cancellationToken) =>
            Task.FromResult(held.GetValueOrDefault(actor.SubjectId));

        public Task<PerUserExternalCredentialReference?> GetEnabledReferenceAsync(
            ActionActor actor, ExternalCredentialProvider provider, CancellationToken cancellationToken) =>
            Task.FromResult(held.GetValueOrDefault(actor.SubjectId)?.Reference);
    }

    private sealed class CustodyDouble : ICaseArtifactCustody, ICaseArtifactCustodyStatus
    {
        private readonly Dictionary<string, (Guid Document, Guid Version, Guid Occurrence)> identities =
            new(StringComparer.Ordinal);

        public CaseArtifactCustodyDisposition Disposition { get; set; } = CaseArtifactCustodyDisposition.Confirmed;

        public List<Retention> Retained { get; } = [];

        public List<(Guid Document, Guid Version, Guid Occurrence)> StatusQueries { get; } = [];

        public Guid DocumentIdOf(string kind) => identities[kind].Document;

        public Guid OccurrenceIdOf(string kind) => identities[kind].Occurrence;

        /// <summary>Thrown by the next retention, as a Box sign-in that cannot start is.</summary>
        public Exception? Failure { get; set; }

        public async Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken)
        {
            if (Failure is not null) { throw Failure; }
            using var buffer = new MemoryStream();
            await request.Content.CopyToAsync(buffer, cancellationToken);
            Retained.Add(new(
                request.OccurrenceIdentity,
                request.OperationKey,
                request.FileName,
                request.MediaType,
                request.Sha256,
                request.ContentLength,
                buffer.ToArray(),
                request.SemanticRole,
                request.SeriesIdentity));

            var kind = request.OccurrenceIdentity[(request.OccurrenceIdentity.LastIndexOf(':') + 1)..];
            var identity = identities.TryGetValue(kind, out var existing)
                ? existing
                : identities[kind] = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            return Result(identity, request.Sha256, request.ContentLength, request.MediaType, Disposition);
        }

        public Task<CaseArtifactCustodyResult> GetAsync(
            ActionActor actor, Guid caseId, Guid documentId, Guid versionId, Guid occurrenceId,
            CancellationToken cancellationToken)
        {
            StatusQueries.Add((documentId, versionId, occurrenceId));
            var retained = Retained.Single(
                item => identities[item.OccurrenceIdentity[(item.OccurrenceIdentity.LastIndexOf(':') + 1)..]]
                    .Occurrence == occurrenceId);
            return Task.FromResult(Result(
                (documentId, versionId, occurrenceId),
                retained.Sha256,
                retained.ContentLength,
                retained.MediaType,
                CaseArtifactCustodyDisposition.Confirmed));
        }

        public Task<CaseArtifactCustodyResult?> FindByOperationKeyAsync(
            ActionActor actor, Guid caseId, string operationKey, CancellationToken cancellationToken) =>
            Task.FromResult<CaseArtifactCustodyResult?>(null);

        private static CaseArtifactCustodyResult Result(
            (Guid Document, Guid Version, Guid Occurrence) identity,
            string sha256,
            long contentLength,
            string mediaType,
            CaseArtifactCustodyDisposition disposition) =>
            new(
                disposition,
                identity.Document,
                identity.Version,
                identity.Occurrence,
                BoxFileId: null,
                BoxVersionId: null,
                disposition == CaseArtifactCustodyDisposition.Confirmed ? sha256 : null,
                contentLength,
                mediaType,
                disposition == CaseArtifactCustodyDisposition.Failed ? "custody_refused" : null,
                disposition == CaseArtifactCustodyDisposition.Pending ? "staged/glass" : null);

        internal sealed record Retention(
            string OccurrenceIdentity,
            string OperationKey,
            string FileName,
            string MediaType,
            string Sha256,
            long ContentLength,
            byte[] Content,
            DocumentSemanticRole SemanticRole,
            string? SeriesIdentity);
    }

    private sealed class ImportDouble : IImportRawEstimate
    {
        public Guid EstimateId { get; } = Guid.NewGuid();

        public Exception? Refusal { get; set; }

        public Func<Task>? BeforeReturn { get; set; }

        public List<ImportRawEstimateRequest> Requests { get; } = [];

        /// <summary>Told the spec each import landed on: the one it named, or the new one.</summary>
        public Action<ImportRawEstimateRequest, Guid>? Landed { get; set; }

        public async Task<EstimateImportResult> ExecuteAsync(ImportRawEstimateRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (BeforeReturn is not null) { await BeforeReturn(); }
            if (Refusal is not null) { throw Refusal; }
            var landed = request.EstimateId ?? EstimateId;
            Landed?.Invoke(request, landed);
            return new EstimateImportResult(landed);
        }

        public Task<EstimateImportCheck> CheckAsync(ImportRawEstimateRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// An in-memory stand-in for <see cref="EfGlassRepairEstimateSessionStore"/>
    /// that keeps exactly the rules the gateway leans on: one live session per
    /// external account, replay by operation key, an immutable callback
    /// fingerprint consumed once, and per-row optimistic concurrency. The real
    /// store proves those rules against the database in
    /// <see cref="ThePersistedStagesSurviveTheRealStore"/> and in
    /// <see cref="GlassRepairEstimatePersistenceTests"/>; this one is here so
    /// the transport tests do not each need a database.
    /// </summary>
    internal sealed class MemorySessionStore(TimeProvider timeProvider) : IGlassRepairEstimateSessionStore
    {
        public Dictionary<Guid, GlassRepairEstimateSessionMaterial> Sessions { get; } = [];

        public List<(GlassRepairEstimateSessionState State, int RequestsSoFar)> History { get; } = [];

        public Func<int> RequestCount { get; set; } = () => 0;

        public GlassRepairEstimateSessionMaterial Material(Guid sessionId) => Sessions[sessionId];

        public string? ResultsOf(Guid sessionId) => Sessions[sessionId].ResultArtifactsJson;

        /// <summary>How many times the gateway has read a session from the store.</summary>
        public int Reads { get; private set; }

        public Task<GlassRepairEstimateSessionMaterial?> GetAsync(
            Guid sessionId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Sessions.GetValueOrDefault(sessionId));
        }

        public Task<GlassRepairEstimateSessionCreation> CreateAsync(
            GlassRepairEstimateSessionMaterial material, CancellationToken cancellationToken)
        {
            var session = material.Session;
            // The canonical key arrives minted by the credential store and is
            // kept unchanged, exactly as the real session store keeps it.
            var accountKey = session.NormalizedExternalAccountKey;
            var replay = Sessions.Values.SingleOrDefault(
                item => item.Session.OperationKey == session.OperationKey);
            if (replay is not null)
            {
                return replay.Session.CaseId == session.CaseId
                    && replay.Session.PegasusUserId == session.PegasusUserId
                    && replay.Session.OwnerKind == session.OwnerKind
                    && replay.Session.CredentialGeneration == session.CredentialGeneration
                    && replay.Session.NormalizedExternalAccountKey == accountKey
                    ? Task.FromResult(new GlassRepairEstimateSessionCreation(replay, Created: false))
                    : throw new GlassRepairEstimateSessionConflictException(
                        GlassRepairEstimateSessionConflict.OperationKey,
                        replay.Session.Id,
                        "Operation key already names another Glass's session.");
            }
            if (Sessions.Values.Any(item =>
                    item.Session.NormalizedExternalAccountKey == accountKey && Occupies(item.Session.State)))
            {
                throw new GlassRepairEstimateSessionConflictException(
                    GlassRepairEstimateSessionConflict.ActiveAccount,
                    session.Id,
                    "The Glass's account already holds a live session.");
            }

            var stored = new GlassRepairEstimateSessionMaterial(
                session with { NormalizedExternalAccountKey = accountKey },
                material.ProtectedProviderState,
                material.CallbackDigest,
                material.ResultArtifactsJson);
            Sessions[session.Id] = stored;
            History.Add((session.State, RequestCount()));
            return Task.FromResult(new GlassRepairEstimateSessionCreation(stored, Created: true));
        }

        public Task SaveAsync(
            GlassRepairEstimateSessionMaterial material, long expectedVersion, CancellationToken cancellationToken)
        {
            var session = material.Session;
            var current = Sessions[session.Id];
            if (current.CallbackDigest != material.CallbackDigest)
            {
                throw new GlassRepairEstimateSessionConflictException(
                    GlassRepairEstimateSessionConflict.Callback, session.Id, "A different callback.");
            }
            if (current.Session.Version != expectedVersion)
            {
                throw new GlassRepairEstimateSessionConflictException(
                    GlassRepairEstimateSessionConflict.Version, session.Id, "A different version.");
            }

            var consumed = current.Session.CallbackConsumedAtUtc
                ?? (session.State == GlassRepairEstimateSessionState.Importing
                    ? timeProvider.GetUtcNow()
                    : null);
            Sessions[session.Id] = new(
                session with
                {
                    NormalizedExternalAccountKey = current.Session.NormalizedExternalAccountKey,
                    Version = expectedVersion + 1,
                    CallbackConsumedAtUtc = consumed,
                },
                material.ProtectedProviderState,
                material.CallbackDigest,
                material.ResultArtifactsJson);
            History.Add((session.State, RequestCount()));
            return Task.CompletedTask;
        }

        public Task<GlassRepairEstimateSession?> FindLiveForAccountAsync(
            string normalizedExternalAccountKey, CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.Values
                .Select(item => item.Session)
                .FirstOrDefault(session =>
                    session.NormalizedExternalAccountKey == normalizedExternalAccountKey && Occupies(session.State)));

        public Task<GlassRepairEstimateSession?> FindAutomationActSessionAsync(
            Guid caseId, string operationKey, CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.Values
                .Select(item => item.Session)
                .Where(session => session.CaseId == caseId && session.OwnerKind == ActorKind.Automation)
                .OrderByDescending(session => session.CreatedAtUtc)
                .FirstOrDefault(session => GlassAutomationPositionPolicy.Find(session.Automation, operationKey) is not null));

        public async Task<GlassRepairEstimateSession> CloseAsync(
            GlassRepairEstimateCloseRequest request, CancellationToken cancellationToken)
        {
            var current = Sessions[request.SessionId];
            GlassRepairEstimateSessionPolicy.ValidateClosure(request, current.Session);
            await SaveAsync(new(current.Session with { State = GlassRepairEstimateSessionState.Cancelled, FailureCode = null },
                current.ProtectedProviderState, current.CallbackDigest, current.ResultArtifactsJson),
                request.ExpectedVersion, cancellationToken);
            return Sessions[request.SessionId].Session;
        }

        public Task SupersedeAsync(
            Guid caseId, string providerVehicleId, ActionActor actor, CancellationToken cancellationToken)
        {
            var live = Sessions.Values
                .Where(item => item.Session.CaseId == caseId
                    && item.Session.ProviderVehicleId == providerVehicleId
                    && !(Guid.TryParse(actor.SubjectId, out var own) && own == item.Session.PegasusUserId)
                    && Occupies(item.Session.State))
                .ToArray();
            if (live.FirstOrDefault(item => item.Session.State == GlassRepairEstimateSessionState.Importing) is { } landing)
            {
                throw new GlassRepairEstimateSessionConflictException(
                    GlassRepairEstimateSessionConflict.Importing, landing.Session.Id, "A return is landing.");
            }
            foreach (var item in live)
            {
                Sessions[item.Session.Id] = new(
                    item.Session with
                    {
                        State = GlassRepairEstimateSessionState.Cancelled,
                        FailureCode = null,
                        Version = item.Session.Version + 1,
                    },
                    item.ProtectedProviderState,
                    item.CallbackDigest,
                    item.ResultArtifactsJson);
            }
            return Task.CompletedTask;
        }

        private static bool Occupies(GlassRepairEstimateSessionState state) =>
            GlassRepairEstimateSessionPolicy.OccupiesAccount(state);

    }

    /// <summary>
    /// The real store's shape with two things a test can do to it: hold the
    /// next N saves until all N have arrived, so two deliveries reach the claim
    /// having read the same version, and refuse a save outright.
    /// </summary>
    private sealed class GatedStore(IGlassRepairEstimateSessionStore inner) : IGlassRepairEstimateSessionStore, IDisposable
    {
        private readonly SemaphoreSlim oneWriter = new(1, 1);
        private TaskCompletionSource? barrier;
        private int expected;
        private int arrived;

        public Func<GlassRepairEstimateSessionMaterial, Exception?>? Refuse { get; set; }

        public void HoldNext(int saves)
        {
            expected = saves;
            arrived = 0;
            barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<GlassRepairEstimateSessionMaterial?> GetAsync(Guid sessionId, CancellationToken cancellationToken) =>
            inner.GetAsync(sessionId, cancellationToken);

        public Task<GlassRepairEstimateSession> CloseAsync(
            GlassRepairEstimateCloseRequest request, CancellationToken cancellationToken) =>
            inner.CloseAsync(request, cancellationToken);

        public Task<GlassRepairEstimateSession?> FindLiveForAccountAsync(
            string normalizedExternalAccountKey, CancellationToken cancellationToken) =>
            inner.FindLiveForAccountAsync(normalizedExternalAccountKey, cancellationToken);

        public Task<GlassRepairEstimateSession?> FindAutomationActSessionAsync(
            Guid caseId, string operationKey, CancellationToken cancellationToken) =>
            inner.FindAutomationActSessionAsync(caseId, operationKey, cancellationToken);

        public Task SupersedeAsync(
            Guid caseId, string providerVehicleId, ActionActor actor, CancellationToken cancellationToken) =>
            inner.SupersedeAsync(caseId, providerVehicleId, actor, cancellationToken);

        public Task<GlassRepairEstimateSessionCreation> CreateAsync(
            GlassRepairEstimateSessionMaterial material, CancellationToken cancellationToken) =>
            inner.CreateAsync(material, cancellationToken);

        public async Task SaveAsync(
            GlassRepairEstimateSessionMaterial material, long expectedVersion, CancellationToken cancellationToken)
        {
            if (Refuse?.Invoke(material) is { } refusal)
            {
                throw refusal;
            }
            if (barrier is { } wait)
            {
                if (Interlocked.Increment(ref arrived) >= expected)
                {
                    wait.TrySetResult();
                }
                await wait.Task;
            }

            await oneWriter.WaitAsync(cancellationToken);
            try
            {
                await inner.SaveAsync(material, expectedVersion, cancellationToken);
            }
            finally
            {
                oneWriter.Release();
            }
        }

        public void Dispose() => oneWriter.Dispose();
    }

    /// <summary>
    /// The login the deployment holds for the Automation (R1177), read on
    /// each act as the host reads it: a made-up username a test may change.
    /// </summary>
    private sealed class AutomationLoginDouble
    {
        public string Username { get; set; } = Harness.AutomationAccount;

        public GlassAutomationAccountSource Source() => new(() => GlassAutomationAccount.Create(key =>
            key == GlassAutomationAccount.UsernameKey ? Username : Harness.AutomationPassword));
    }

    private sealed class Harness
    {
        internal const string Account = "a.engineer";
        internal const string Password = "not-a-real-password";
        internal const string AutomationAccount = "automation.login";
        internal const string AutomationPassword = "not-a-real-automation-password";
        internal const long CaseVersion = 11;
        internal static readonly string LeaseToken = new('a', 64);

        private readonly Dictionary<Guid, string> correlations = [];

        private Harness(
            GlassRepairEstimateGateway gateway,
            IGlassRepairEstimateSessionStore store,
            MemorySessionStore? memory,
            ScriptedGlass mva,
            CaseAuthorityDouble caseAuthority,
            CredentialDouble credentials,
            CustodyDouble custody,
            ImportDouble import,
            TestClock clock,
            IDataProtectionProvider protection,
            Guid caseId,
            Guid engineerId,
            Guid otherEngineerId,
            AutomationLoginDouble automationLogin)
        {
            Gateway = gateway;
            AutomationLogin = automationLogin;
            Protection = protection;
            Sessions = store;
            Memory = memory;
            Mva = mva;
            CaseAuthority = caseAuthority;
            Credentials = credentials;
            Custody = custody;
            Import = import;
            Clock = clock;
            CaseId = caseId;
            EngineerId = engineerId;
            OtherEngineerId = otherEngineerId;
            Engineer = ActionActor.Staff(engineerId, [StaffRole.User]);
            OtherEngineer = ActionActor.Staff(otherEngineerId, [StaffRole.User]);
            Credentials.Give(Engineer, engineerId);
            Credentials.Give(OtherEngineer, otherEngineerId, account: "b.engineer");
            // An import records the estimate on the spec it lands, as the
            // real import writes it in the spec's own transaction.
            Import.Landed = (request, specificationId) =>
            {
                if (request.GlassEstimate is { } link)
                {
                    CaseAuthority.Links[specificationId] = link;
                }
            };
        }

        public GlassRepairEstimateGateway Gateway { get; }

        public IGlassRepairEstimateSessionStore Sessions { get; }

        public MemorySessionStore Store => Memory
            ?? throw new InvalidOperationException("This harness drives the real store.");

        public ScriptedGlass Mva { get; }

        public CaseAuthorityDouble CaseAuthority { get; }

        public CredentialDouble Credentials { get; }

        public AutomationLoginDouble AutomationLogin { get; }

        /// <summary>The Automation actor, under a grant id: any grant acts on its sessions.</summary>
        public ActionActor Automation { get; } = ActionActor.Automation("automation-grant-1");

        public CustodyDouble Custody { get; }

        public ImportDouble Import { get; }

        public TestClock Clock { get; }

        /// <summary>Shared with a second harness that stands in for a restarted host.</summary>
        public IDataProtectionProvider Protection { get; }

        public string CorrelationOf(Guid sessionId) => correlations[sessionId];

        /// <summary>The session's protected provider state, read back as the gateway reads it.</summary>
        public async Task<System.Text.Json.JsonElement> ProviderStateAsync(Guid sessionId)
        {
            var material = await Sessions.GetAsync(sessionId, CancellationToken.None)
                ?? throw new InvalidOperationException("The session was not stored.");
            var plain = Protection.CreateProtector(GlassRepairEstimateGateway.ProtectionPurpose)
                .Unprotect(material.ProtectedProviderState);
            using var document = System.Text.Json.JsonDocument.Parse(plain);
            return document.RootElement.Clone();
        }

        public Guid CaseId { get; }

        public Guid EngineerId { get; }

        public Guid OtherEngineerId { get; }

        public ActionActor Engineer { get; }

        public ActionActor OtherEngineer { get; }

        private MemorySessionStore? Memory { get; }

        public static Harness Create(
            int maximumExportBytes = 16 * 1024 * 1024,
            IGlassRepairEstimateSessionStore? store = null,
            Guid? caseId = null,
            Guid? engineerId = null,
            Guid? otherEngineerId = null,
            IDataProtectionProvider? protection = null,
            ScriptedGlass? provider = null,
            Func<HttpMessageHandler, HttpMessageHandler>? transport = null,
            IGlassRepairEstimateCaseAuthority? authority = null,
            Microsoft.Extensions.Logging.ILogger<GlassRepairEstimateGateway>? logger = null)
        {
            var clock = new TestClock(StartUtc);
            var mva = provider ?? new ScriptedGlass();
            if (provider is null)
            {
                Script(mva);
            }
            var protector = protection ?? new EphemeralDataProtectionProvider();
            var memory = store is null ? new MemorySessionStore(clock) : null;
            if (memory is not null)
            {
                memory.RequestCount = () => mva.Requests.Count;
            }

            var options = new GlassRepairEstimateOptions(
                MvaBase,
                EstimatorBase,
                CallbackBase,
                ProfileId,
                ExportPollInterval: TimeSpan.FromMilliseconds(5),
                ExportTimeout: TimeSpan.FromMilliseconds(50),
                maximumExportBytes)
            {
                // The editor's own pace is a browser's; here it waits for nothing.
                EditorPause = TimeSpan.Zero,
            };
            var caseAuthority = new CaseAuthorityDouble(new(Registration, MileageMiles, CaseAuthorityDouble.WorkId));
            var credentials = new CredentialDouble();
            var automationLogin = new AutomationLoginDouble();
            var custody = new CustodyDouble();
            var import = new ImportDouble();
            var sessions = store ?? memory!;
            return new(
                new GlassRepairEstimateGateway(
                    sessions,
                    authority ?? caseAuthority,
                    credentials,
                    automationLogin.Source(),
                    custody,
                    custody,
                    import,
                    new ScriptedClientFactory(transport?.Invoke(mva) ?? mva),
                    protector,
                    options,
                    clock,
                    logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<GlassRepairEstimateGateway>.Instance),
                sessions,
                memory,
                mva,
                caseAuthority,
                credentials,
                custody,
                import,
                clock,
                protector,
                caseId ?? Guid.NewGuid(),
                engineerId ?? Guid.NewGuid(),
                otherEngineerId ?? Guid.NewGuid(),
                automationLogin);
        }

        /// <summary>A launch's prepare half and then its provider work, run inline as the Web host's executor runs it.</summary>
        public async Task<GlassRepairEstimateSession> LaunchAsync(
            ActionActor? actor = null,
            string operationKey = "glass-launch-1",
            Guid? specificationId = null,
            CancellationToken cancellationToken = default)
        {
            var launcher = actor ?? Engineer;
            var step = await Gateway.PrepareLaunchAsync(
                new GlassRepairEstimateLaunchRequest(
                    launcher, CaseId, CaseVersion, LeaseToken, operationKey, Guid.NewGuid())
                {
                    SpecificationId = specificationId,
                },
                cancellationToken);
            var launched = await ContinueAsync(launcher, step, cancellationToken);
            if (launched.State == GlassRepairEstimateSessionState.Active)
            {
                // The one-use token the provider will hand back, read where the
                // operator's browser would read it: out of the launch URL.
                var estimator = await Gateway.GetEstimatorUrlAsync(
                    launcher, launched.Id, CancellationToken.None);
                correlations[launched.Id] = new Uri(QueryOf(estimator!)["caller"]).Segments[^1];
            }

            return launched;
        }

        /// <summary>
        /// Import and open on a repair spec made outside Pegasus: the launch's
        /// prepare half with the build flag, then its provider work inline.
        /// </summary>
        public async Task<GlassRepairEstimateSession> BuildAsync(
            RepairSpecificationVersion outside, string operationKey = "glass-build-1")
        {
            CaseAuthority.Specifications[outside.SpecificationId] = outside;
            var step = await Gateway.PrepareLaunchAsync(
                new GlassRepairEstimateLaunchRequest(
                    Engineer, CaseId, CaseVersion, LeaseToken, operationKey, Guid.NewGuid())
                {
                    SpecificationId = outside.SpecificationId,
                    Build = true,
                },
                CancellationToken.None);
            return await ContinueAsync(Engineer, step, CancellationToken.None);
        }

        /// <summary>A resume's prepare half and then whatever provider work it owes.</summary>
        public async Task<GlassRepairEstimateSession> ResumeAsync(
            GlassRepairEstimateResumeRequest request, CancellationToken cancellationToken = default) =>
            await ContinueAsync(
                request.Actor,
                await Gateway.PrepareResumeAsync(request, cancellationToken),
                cancellationToken);

        /// <summary>A return accepted and then imported, as the callback page and the executor do it.</summary>
        public async Task<GlassRepairEstimateSession> CompleteAsync(
            GlassRepairEstimateSession session,
            ActionActor? actor = null,
            long? expectedVersion = null,
            string? correlation = null,
            string? rawQuery = null)
        {
            var returning = actor ?? Engineer;
            var query = rawQuery ?? SavedQuery;
            var step = await Gateway.AcceptCallbackAsync(
                new GlassRepairEstimateCallback(
                    returning,
                    session.Id,
                    expectedVersion ?? session.Version,
                    correlation ?? correlations[session.Id],
                    query),
                CancellationToken.None);
            return await ContinueAsync(returning, step, CancellationToken.None);
        }

        /// <summary>The provider work a step owes, run inline.</summary>
        public async Task<GlassRepairEstimateSession> ContinueAsync(
            ActionActor actor, GlassRepairEstimateStep step, CancellationToken cancellationToken) =>
            step.Continuation switch
            {
                GlassRepairEstimateContinuation.Launch =>
                    await Gateway.ContinueLaunchAsync(new(actor, step.Session.Id), cancellationToken),
                GlassRepairEstimateContinuation.Import =>
                    await Gateway.ContinueImportAsync(new(actor, step.Session.Id), cancellationToken),
                GlassRepairEstimateContinuation.Build =>
                    await Gateway.ContinueBuildAsync(new(actor, step.Session.Id), cancellationToken),
                GlassRepairEstimateContinuation.AutomationStart =>
                    await Gateway.ContinueAutomationStartAsync(new(actor, step.Session.Id), cancellationToken),
                GlassRepairEstimateContinuation.AutomationFinish =>
                    await Gateway.ContinueAutomationFinishAsync(new(actor, step.Session.Id), cancellationToken),
                _ => step.Session,
            };
    }
}
