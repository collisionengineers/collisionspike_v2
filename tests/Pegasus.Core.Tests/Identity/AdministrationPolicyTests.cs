using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Identity;

public sealed class AdministrationPolicyTests
{
    private static readonly int[] NoLifetime = [];
    private static readonly int[] ThreeDaysOnly = [3];
    private static readonly int[] FiveDays = [5];
    private static readonly int[] SevenDaysTwice = [7, 7];
    private static readonly int[] FourteenAndThree = [14, 3];
    private static readonly int[] ThreeAndFourteen = [3, 14];

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public async Task WorkflowRejectsInvalidChaseIntervalsBeforeStore(int interval)
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => command.ExecuteAsync(
            new(1, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]), "schedule")
            { ChaseIntervalDays = interval }, default));
        Assert.Equal("Chase interval must be between 1 and 365 days.", refused.Message);
        Assert.Null(store.UpdateRequest);
    }
    [Theory]
    [InlineData(-1)]
    [InlineData(366)]
    public async Task WorkflowRejectsOutOfRangeDueTargetsBeforeStore(int days)
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        foreach (var (request, label) in new (UpdateWorkflowConfigurationRequest, string)[]
        {
            (new(1, actor, "targets") { UnidentifiedTargetDays = days }, "Unidentified target"),
            (new(1, actor, "targets") { TriageTargetDays = days }, "Triage target"),
            (new(1, actor, "targets") { HeldTargetDays = days }, "Held decision target"),
            (new(1, actor, "targets") { ReviewTargetDays = days }, "Review target"),
            (new(1, actor, "targets") { AiDraftTargetDays = days }, "AI draft target")
        })
        {
            // The refusal names the setting and its range, with no parameter suffix.
            var refused = await Assert.ThrowsAsync<ArgumentException>(() => command.ExecuteAsync(request, default));
            Assert.Equal($"{label} must be between 0 and 365 days.", refused.Message);
        }

        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task WorkflowAcceptsZeroAndMaximumDueTargets()
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await command.ExecuteAsync(
            new(1, actor, "targets")
            {
                UnidentifiedTargetDays = 0,
                TriageTargetDays = 365,
                HeldTargetDays = 0,
                ReviewTargetDays = 365,
                AiDraftTargetDays = 0
            },
            default);

        var request = Assert.IsType<UpdateWorkflowConfigurationRequest>(store.UpdateRequest);
        Assert.Equal(0, request.UnidentifiedTargetDays);
        Assert.Equal(365, request.TriageTargetDays);
        Assert.Equal(0, request.AiDraftTargetDays);
    }

    [Fact]
    public void WorkflowConfigurationDefaultsAreTheStandardTargets()
    {
        var configuration = new CaseWorkflowConfiguration("case-workflow", 1);

        Assert.Equal(7, configuration.ChaseIntervalDays);
        Assert.Equal(0, configuration.UnidentifiedTargetDays);
        Assert.Equal(1, configuration.TriageTargetDays);
        Assert.Equal(7, configuration.HeldTargetDays);
        Assert.Equal(1, configuration.ReviewTargetDays);
        Assert.Equal(1, configuration.AiDraftTargetDays);
    }

    [Fact]
    public void SendAPhotoLinkStartsAsItDidBeforeItsSettingsExisted()
    {
        var configuration = new CaseWorkflowConfiguration("case-workflow", 1);

        Assert.Equal(PhotoCaptureMode.Guided, configuration.PhotoLinkStartMode);
        Assert.True(configuration.PhotoLinkStartLiveCameraOnly);
        Assert.True(configuration.PhotoLinkStartOriginals);
        Assert.Equal(CaptureLimits.LifetimeDays, configuration.PhotoLinkLifetimesOffered);
        Assert.Equal(CaptureLimits.DefaultLifetimeDays, configuration.PhotoLinkDefaultLifetimeDays);
    }

    /// <summary>
    /// A refusal names the rule it broke, so the page can say it beside the
    /// setting.
    /// </summary>
    [Fact]
    public async Task PhotoLinkSettingsOfferALifetimeAndStartOnOneTheyOfferOrNothingIsSaved()
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        foreach (var (offered, startsOn, rule) in new (int[] Offered, int StartsOn, PhotoLinkSendSettingsRule Rule)[]
        {
            (NoLifetime, 7, PhotoLinkSendSettingsRule.NoLifetimeOffered),
            (ThreeDaysOnly, 7, PhotoLinkSendSettingsRule.StartingLifetimeNotOffered),
            (FiveDays, 5, PhotoLinkSendSettingsRule.NotAllowed),
            (SevenDaysTwice, 7, PhotoLinkSendSettingsRule.NotAllowed)
        })
        {
            var refused = await Assert.ThrowsAsync<PhotoLinkSendSettingsRefusedException>(() => command.ExecuteAsync(
                new(1, actor, "photo-link-settings")
                {
                    PhotoLinkLifetimesOffered = offered,
                    PhotoLinkDefaultLifetimeDays = startsOn
                },
                default));
            Assert.Equal(rule, refused.Rule);
        }

        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task PhotoLinkSettingsAreSavedWithTheLifetimesShortestFirst()
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await command.ExecuteAsync(
            new(1, actor, "photo-link-settings")
            {
                PhotoLinkStartMode = PhotoCaptureMode.Quick,
                PhotoLinkStartLiveCameraOnly = false,
                PhotoLinkStartOriginals = false,
                PhotoLinkLifetimesOffered = FourteenAndThree,
                PhotoLinkDefaultLifetimeDays = 3
            },
            default);

        var request = Assert.IsType<UpdateWorkflowConfigurationRequest>(store.UpdateRequest);
        Assert.Equal(PhotoCaptureMode.Quick, request.PhotoLinkStartMode);
        Assert.False(request.PhotoLinkStartLiveCameraOnly);
        Assert.False(request.PhotoLinkStartOriginals);
        Assert.Equal(ThreeAndFourteen, request.PhotoLinkLifetimesOffered);
        Assert.Equal(3, request.PhotoLinkDefaultLifetimeDays);
    }

    [Fact]
    public async Task WorkflowConfigurationQueryRequiresAdministrator()
    {
        var store = new WorkflowStore();
        var query = new GetWorkflowConfiguration(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => query.ExecuteAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            default));

        Assert.Equal(0, store.ReadCount);
    }

    [Fact]
    public async Task WorkflowConfigurationUpdateRequiresAdministrator()
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => command.ExecuteAsync(
            new(
                1,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                "workflow-denied"),
            default));

        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task WorkflowConfigurationUpdateCarriesExpectedVersionAndActor()
    {
        var store = new WorkflowStore();
        var command = new UpdateWorkflowConfiguration(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        var updated = await command.ExecuteAsync(
            new(1, actor, "  workflow-op  "),
            default);

        Assert.Equal(2, updated.PolicyVersion);
        var request = Assert.IsType<UpdateWorkflowConfigurationRequest>(store.UpdateRequest);
        Assert.Same(actor, request.Actor);
        Assert.Equal(1, request.ExpectedVersion);
        Assert.Equal("workflow-op", request.OperationKey);
    }

    [Fact]
    public async Task ApprovedMailboxQueryRequiresAdministrator()
    {
        var store = new MailboxStore();
        var query = new ListApprovedMailboxes(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => query.ExecuteAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            default));

        Assert.Equal(0, store.ListCount);
    }

    [Fact]
    public async Task ApprovedMailboxUpdateRequiresAdministrator()
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => command.ExecuteAsync(
            new(
                Guid.NewGuid(),
                "instructions@collisionengineers.co.uk",
                [ApprovedMailboxRouteScope.Incoming],
                ApprovedMailboxState.Approved,
                1,
                ActionActor.SystemWorker("mailbox-policy-test"),
                "Attempted mailbox change",
                "mailbox-denied"),
            default));

        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task ApprovedMailboxUpdateNormalizesAddressAndRetainsExplicitScopes()
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var mailboxId = Guid.NewGuid();

        var updated = await command.ExecuteAsync(
            new(
                mailboxId,
                "  Instructions@CollisionEngineers.co.uk  ",
                [ApprovedMailboxRouteScope.Outgoing, ApprovedMailboxRouteScope.Incoming],
                ApprovedMailboxState.Approved,
                0,
                actor,
                "  mailbox-op  ",
                "  mailbox-identity  ",
                "  inbox-folder  ",
                "  sent-folder  "),
            default);

        Assert.Equal("instructions@collisionengineers.co.uk", updated.Address);
        var request = Assert.IsType<UpdateApprovedMailboxRequest>(store.UpdateRequest);
        Assert.Equal(
            new[]
            {
                ApprovedMailboxRouteScope.Incoming,
                ApprovedMailboxRouteScope.Outgoing
            },
            request.RouteScopes);
        Assert.Equal("mailbox-op", request.OperationKey);
        Assert.Equal("mailbox-identity", request.MailboxIdentity);
        Assert.Equal("inbox-folder", request.InboxFolderIdentity);
        Assert.Equal("sent-folder", request.SentFolderIdentity);
        Assert.True(updated.IdentityIsBound);
    }

    [Theory]
    [InlineData(null, "inbox-folder", "sent-folder")]
    [InlineData("mailbox-identity", null, "sent-folder")]
    [InlineData("mailbox-identity", "inbox-folder", null)]
    public async Task ApprovedMailboxCannotBeApprovedWithoutTheIdentitiesItsRoutesNeed(
        string? mailboxIdentity,
        string? inboxFolderIdentity,
        string? sentFolderIdentity)
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);

        var exception = await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(() =>
            command.ExecuteAsync(
                new(
                    Guid.NewGuid(),
                    "instructions@collisionengineers.co.uk",
                    [ApprovedMailboxRouteScope.Incoming, ApprovedMailboxRouteScope.Outgoing],
                    ApprovedMailboxState.Approved,
                    0,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                    "mailbox-op",
                    mailboxIdentity,
                    inboxFolderIdentity,
                    sentFolderIdentity),
                default));

        Assert.Equal(ApprovedMailboxUpdateError.MissingMailboxIdentity, exception.Error);
        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task DisabledMailboxIsSavedWhileItsTenantIdentitiesAreStillAwaited()
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);

        var saved = await command.ExecuteAsync(
            new(
                Guid.NewGuid(),
                "later@collisionengineers.co.uk",
                [ApprovedMailboxRouteScope.Incoming],
                ApprovedMailboxState.Disabled,
                0,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                "mailbox-op"),
            default);

        Assert.Equal(ApprovedMailboxState.Disabled, saved.State);
        Assert.Null(saved.MailboxIdentity);
        Assert.False(saved.IdentityIsBound);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("has\ttab")]
    public async Task ApprovedMailboxRejectsAnIdentityThatIsNotExact(string mailboxIdentity)
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);

        var exception = await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(() =>
            command.ExecuteAsync(
                new(
                    Guid.NewGuid(),
                    "instructions@collisionengineers.co.uk",
                    [ApprovedMailboxRouteScope.Incoming],
                    ApprovedMailboxState.Approved,
                    0,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                    "mailbox-op",
                    mailboxIdentity,
                    "inbox-folder"),
                default));

        Assert.Equal(ApprovedMailboxUpdateError.InvalidMailboxIdentity, exception.Error);
        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task ApprovedMailboxRejectsAMailboxIdentityLongerThanItsCursorKey()
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);

        var exception = await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(() =>
            command.ExecuteAsync(
                new(
                    Guid.NewGuid(),
                    "instructions@collisionengineers.co.uk",
                    [ApprovedMailboxRouteScope.Incoming],
                    ApprovedMailboxState.Approved,
                    0,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                    "mailbox-op",
                    new string('m', 101),
                    "inbox-folder"),
                default));

        Assert.Equal(ApprovedMailboxUpdateError.InvalidMailboxIdentity, exception.Error);
        Assert.Null(store.UpdateRequest);
    }

    [Fact]
    public async Task ApprovedMailboxUpdateRejectsUnsupportedAddressBeforeStore()
    {
        var store = new MailboxStore();
        var command = new UpdateApprovedMailbox(store);

        await Assert.ThrowsAsync<ArgumentException>(() => command.ExecuteAsync(
            new(
                Guid.NewGuid(),
                "not a mailbox",
                [ApprovedMailboxRouteScope.Incoming],
                ApprovedMailboxState.Approved,
                0,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                "mailbox-op"),
            default));

        Assert.Null(store.UpdateRequest);
    }

    /// <summary>
    /// The one send-ready rule (operator, 12 October 2026): only an Approved,
    /// activated, identified Outgoing mailbox with its Sent Items and a
    /// generation can send, and Sender names it only then.
    /// </summary>
    [Theory]
    [InlineData("ready", true)]
    [InlineData("incoming-only", false)]
    [InlineData("disabled", false)]
    [InlineData("not-activated", false)]
    [InlineData("unbound", false)]
    [InlineData("no-sent-folder", false)]
    [InlineData("no-generation", false)]
    public void OnlyASendReadyOutgoingMailboxCanSend(string shape, bool canSend)
    {
        var ready = new ApprovedMailbox(
            Guid.NewGuid(),
            "desk@collisionengineers.co.uk",
            [ApprovedMailboxRouteScope.Incoming, ApprovedMailboxRouteScope.Outgoing],
            ApprovedMailboxState.Approved,
            "desk-mailbox",
            "desk-inbox",
            "desk-sent",
            true,
            DateTimeOffset.UtcNow,
            1,
            1);
        var mailbox = shape switch
        {
            "incoming-only" => ready with { RouteScopes = [ApprovedMailboxRouteScope.Incoming] },
            "disabled" => ready with { State = ApprovedMailboxState.Disabled },
            "not-activated" => ready with { ActivatedAtUtc = null },
            "unbound" => ready with { IdentityIsBound = false },
            "no-sent-folder" => ready with { SentFolderIdentity = null },
            "no-generation" => ready with { Generation = 0 },
            _ => ready
        };

        Assert.Equal(canSend, mailbox.CanSend);
        Assert.Equal(canSend ? mailbox : null, new[] { mailbox }.Sender(mailbox.Id));
        Assert.Null(new[] { mailbox }.Sender(Guid.NewGuid()));
    }

    private sealed class WorkflowStore : IWorkflowConfigurationStore
    {
        public int ReadCount { get; private set; }

        public UpdateWorkflowConfigurationRequest? UpdateRequest { get; private set; }

        public Task<CaseWorkflowConfiguration> GetCurrentAsync(CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult(Current(1));
        }

        public Task<CaseWorkflowConfiguration> UpdateAsync(
            UpdateWorkflowConfigurationRequest request,
            CancellationToken cancellationToken)
        {
            UpdateRequest = request;
            return Task.FromResult(Current(request.ExpectedVersion + 1));
        }

        private static CaseWorkflowConfiguration Current(int version) =>
            new("case-workflow", version);
    }

    private sealed class MailboxStore : IApprovedMailboxStore
    {
        public int ListCount { get; private set; }

        public UpdateApprovedMailboxRequest? UpdateRequest { get; private set; }

        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken)
        {
            ListCount++;
            return Task.FromResult<IReadOnlyList<ApprovedMailbox>>([]);
        }

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request,
            CancellationToken cancellationToken)
        {
            UpdateRequest = request;
            return Task.FromResult(new ApprovedMailbox(
                request.MailboxId,
                request.Address,
                request.RouteScopes.ToArray(),
                request.State,
                request.MailboxIdentity,
                request.InboxFolderIdentity,
                request.SentFolderIdentity,
                request.MailboxIdentity is not null,
                request.State == ApprovedMailboxState.Approved ? DateTimeOffset.UtcNow : null,
                request.ExpectedVersion + 1));
        }

        public Task<bool> IsApprovedAsync(
            string mailboxAddress,
            ApprovedMailboxRouteScope routeScope,
            CancellationToken cancellationToken) => Task.FromResult(false);
    }
}
