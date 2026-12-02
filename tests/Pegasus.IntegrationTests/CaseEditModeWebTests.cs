using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Web.Presentation;
using Pegasus.Core.Workflow;
using Pegasus.IntegrationTests.Reports;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The workspace's own edit-mode actions that stay on <c>DetailsModel</c>: keeping the lease
/// alive and leaving it. Claiming and recovery are covered by the workspace tests.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseEditModeWebTests
{
    [Fact]
    public async Task CaseSaveWithBankFlagSavesTheCaseBeforeRecordingTheWording()
    {
        var store = new RecordingCaseDetailsStore
        {
            AcceptWorkspaceSaves = true,
            State = CaseLifecycleState.ReportPreparation
        };
        var bank = new RecordingUnroadworthyReasonBank(() => store.Saves.Count);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IUnroadworthyReasonBankStore>(services, bank);
            Substitute<ISaveUnroadworthyReason>(services, bank);
        });
        var reasonName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason);
        var before = store.CaseVersion;

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                DetailsModelOperationKey,
                "Save wording to the bank",
                (reasonName, "The brake line is severed."),
                ("saveUnroadworthyReason", "true")));

        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves);
        AssertLeasedMutation(workspace, saved, DetailsModelOperationKey, "Save wording to the bank", before);
        Assert.Equal("The brake line is severed.",
            saved.Settlement!.AssessmentFields![AssessmentVocabulary.UnroadworthyReason]);
        var bankRequest = Assert.Single(bank.Requests);
        Assert.Equal("The brake line is severed.", bankRequest.Text);
        Assert.Equal([1], bank.CaseSaveCountsAtRequest);
        Assert.Contains("data-case-editing=\"true\"", await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedCaseSaveDoesNotReachTheReasonBank()
    {
        var store = new RecordingCaseDetailsStore
        {
            AcceptWorkspaceSaves = true,
            State = CaseLifecycleState.ReportPreparation
        };
        var bank = new RecordingUnroadworthyReasonBank();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IUnroadworthyReasonBankStore>(services, bank);
            Substitute<ISaveUnroadworthyReason>(services, bank);
        });
        store.NextFailure = new InvalidOperationException("The case refused the command.");
        var reasonName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason);

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                DetailsModelOperationKey,
                "Save wording to the bank",
                (reasonName, "The brake line is severed."),
                ("saveUnroadworthyReason", "true")));

        AssertPrg(response, store.CaseId);
        Assert.Empty(bank.Requests);
        Assert.Equal(store.LeaseToken, InputValue(await workspace.GetWorkspaceAsync(), "editLeaseToken"));
    }

    [Fact]
    public async Task InvalidBankWordingDoesNotSaveTheCaseOrReachTheReasonBank()
    {
        var store = new RecordingCaseDetailsStore
        {
            AcceptWorkspaceSaves = true,
            State = CaseLifecycleState.ReportPreparation
        };
        var bank = new RecordingUnroadworthyReasonBank();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IUnroadworthyReasonBankStore>(services, bank);
            Substitute<ISaveUnroadworthyReason>(services, bank);
        });
        var reasonName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason);

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                DetailsModelOperationKey,
                "Save wording to the bank",
                (reasonName, ""),
                ("saveUnroadworthyReason", "true")));

        AssertPrg(response, store.CaseId);
        Assert.Empty(store.Saves);
        Assert.Empty(bank.Requests);
    }

    [Fact]
    public async Task AnonymousInvalidBankWordingIsChallengedBeforeValidation()
    {
        var store = new RecordingCaseDetailsStore
        {
            AcceptWorkspaceSaves = true,
            State = CaseLifecycleState.ReportPreparation
        };
        var bank = new RecordingUnroadworthyReasonBank();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IUnroadworthyReasonBankStore>(services, bank);
            Substitute<ISaveUnroadworthyReason>(services, bank);
        });
        workspace.Client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        var reasonName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason);

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                DetailsModelOperationKey,
                "Save wording to the bank",
                (reasonName, ""),
                ("saveUnroadworthyReason", "true")));

        // Anonymous is challenged to sign in; it is an authenticated account
        // without the standing to act that is refused outright.
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(
            "/Account/SignIn",
            response.Headers.Location!.OriginalString,
            StringComparison.Ordinal);
        Assert.Empty(store.Saves);
        Assert.Empty(bank.Requests);
    }

    [Fact]
    public async Task CaseSaveKeepsEditingAndIdentifiesOnlyTheCommittedCommand()
    {
        var store = new RecordingCaseDetailsStore { AcceptWorkspaceSaves = true };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));
        var before = store.CaseVersion;
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            Form(workspace.AntiforgeryToken,
                ("expectedVersion", before.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("claimNumber", "CLM-42")));
        AssertPrg(response, store.CaseId);
        Assert.Single(store.Saves);
        // Edit Case only: the save keeps the lease, so nothing is claimed after it.
        Assert.Single(store.Claims);
        var after = await workspace.GetWorkspaceAsync();
        Assert.Contains("data-case-editing=\"true\"", after, StringComparison.Ordinal);
        AssertEditorCommit(after, "case-edit-form", DetailsModelOperationKey, before);
        Assert.DoesNotContain("data-editor-commit=\"{", await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Save reads only the Case's frame and data, not its documents, history
    /// or tasks. The save keeps the session's lease and hands its next token
    /// back, so nothing is claimed after it and the Case's workflow row
    /// is not read again for a reclaim.
    /// </summary>
    [Fact]
    public async Task CaseSaveReadsTheEditBasisAndClaimsNothingAfter()
    {
        var store = new RecordingCaseDetailsStore { AcceptWorkspaceSaves = true };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));
        var before = store.CaseVersion;
        var editBasisReads = store.EditBasisReads;
        var workflowReads = store.WorkflowReads;

        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            Form(workspace.AntiforgeryToken,
                ("expectedVersion", before.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("claimNumber", "CLM-42")));

        AssertPrg(response, store.CaseId);
        Assert.Single(store.Saves);
        Assert.Single(store.Claims);
        Assert.Equal(editBasisReads + 1, store.EditBasisReads);
        Assert.Equal(workflowReads, store.WorkflowReads);
    }

    /// <summary>
    /// Save as you go (operator, 29 September 2026): the ribbon offers Done
    /// and the Case form's default Save now, never a Save that ends editing,
    /// and no unsaved-changes dialog is rendered. Every save is a commit of
    /// the open session: the save keeps the lease and issues its next token,
    /// which the page carries on with, whatever the form posts.
    /// </summary>
    [Fact]
    public async Task TheRibbonOffersDoneAndEverySaveKeepsEditing()
    {
        var store = new RecordingCaseDetailsStore { AcceptWorkspaceSaves = true };
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ILeaseCaseForEdit>(services, store);
        });
        var before = store.CaseVersion;
        var claimedToken = store.LeaseToken;
        // Decoded: the status words carry an ellipsis the encoder writes as an entity.
        var leased = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());
        Assert.Contains("form=\"case-edit-form\" class=\"btn btn--small\" data-case-save-now", leased, StringComparison.Ordinal);
        Assert.Contains("data-case-done-form", leased, StringComparison.Ordinal);
        Assert.Contains("form=\"case-finish-editing-form\" class=\"btn\" data-case-done", leased, StringComparison.Ordinal);
        Assert.Contains("data-lease-saving-text=\"Saving…\" data-lease-saved-text=\"Saved\"", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("finishEditing", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("edit-finish-confirm", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-save-first", leased, StringComparison.Ordinal);
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            Form(workspace.AntiforgeryToken,
                ("expectedVersion", before.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("finishEditing", "true"),
                ("claimNumber", "CLM-42")));
        AssertPrg(response, store.CaseId);
        Assert.Single(store.Saves);
        // The save kept the lease and issued its next token, so the session
        // claims nothing after it; a posted finishEditing, which no
        // control sends any more, changes nothing.
        Assert.Single(store.Claims);
        Assert.Empty(store.LeaseReleases);
        Assert.NotEqual(claimedToken, store.LeaseToken);
        var after = await workspace.GetWorkspaceAsync();
        Assert.Contains("data-case-editing=\"true\"", after, StringComparison.Ordinal);
        Assert.Equal(store.LeaseToken, InputValue(after, "editLeaseToken"));
        // The authority the next commit carries forward, named for the script.
        Assert.Contains("name=\"operationKey\" value=\"", after, StringComparison.Ordinal);
        Assert.True(Occurrences(after, "data-carry-forward") >= 3, "The Save form's version, lease and operation key carry forward.");
        Assert.DoesNotContain("handler=ClaimLease", RecordBar(after), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Engineer", false, true)]
    [InlineData("User", false, true)]
    [InlineData("Engineer", true, false)]
    [InlineData("User", true, false)]
    public async Task WorkspaceSaveUsesCoreFindingAndEligibleSignOffAuthority(
        string role, bool forgeSignOffAccount, bool reachesStore)
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.Review };
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            Substitute<IGetCaseEditBasis>(services, store);
            Substitute<IGetCasePageFrame>(services, store);
            Substitute<IGetCaseVehicleSection>(services, store);
            Substitute<IGetCaseValuationSection>(services, store);
            Substitute<IGetCaseNotesSection>(services, store);
            Substitute<IGetCaseFilesSection>(services, store);
            Substitute<ILeaseCaseForEdit>(services, store);
            Substitute<ICaseWorkflowQueries>(services, store);
            Substitute<IGetAssessmentAccess>(services, store);
            Substitute<IGetAssessmentWorkspace>(services, store);
            Substitute<ICaseReportSnapshotSource>(services, store);
            services.RemoveAll<ISaveCaseWorkspace>();
            services.AddScoped<ISaveCaseWorkspace>(provider => new SaveCaseWorkspace(store,
                provider.GetRequiredService<IStaffAccountQueries>()));
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", role);
        var initial = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var claim = await client.PostAsync($"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(AntiforgeryValue(initial), ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(initial, "operationKey"))));
        AssertPrg(claim, store.CaseId);
        var editing = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var outcomeName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.Outcome);
        Assert.True(editing.Contains($"name=\"{outcomeName}\"", StringComparison.Ordinal));
        var field = forgeSignOffAccount ? "signOffEngineerId" : outcomeName;
        var value = forgeSignOffAccount
            ? Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId.ToString("D") : "repairable";
        using var response = await client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            Form(AntiforgeryValue(editing), ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey), ("editLeaseToken", store.LeaseToken),
                ("reason", "Correct recorded settlement"), (field, value)));
        AssertPrg(response, store.CaseId);
        Assert.Equal(reachesStore ? 1 : 0, store.Saves.Count);
        if (reachesStore)
            Assert.Equal("repairable", store.Saves[0].Settlement!.AssessmentFields![AssessmentVocabulary.Outcome]);
        else
            Assert.Contains(forgeSignOffAccount ? "Sign-off Engineer" : "Outcome",
                ProposedValuesPanel(await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaseSavePreservesUnpostedAcceptedFactsWithoutPromotingSuggestions()
    {
        var store = new RecordingCaseDetailsStore();
        var data = (await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None))!;
        store.DataOverride = data with
        {
            Claim = new(new(data.Claim.Number.Confirmed! with { Kind = CaseDataValueKind.Fact },
                data.Claim.Number.Confirmed! with { Kind = CaseDataValueKind.Suggestion, Value = "CLM-99" }, null))
        };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));
        var html = await workspace.GetWorkspaceAsync();
        Assert.Equal("CLM-42", InputValue(html, "claimNumber"));
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            Form(workspace.AntiforgeryToken, ("expectedVersion", (store.CaseVersion - 1).ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey), ("editLeaseToken", store.LeaseToken),
                ("reason", "Corrected claimant spelling"), ("claimantName", "")));
        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves);
        Assert.Equal(store.CaseVersion - 1, saved.ExpectedVersion);
        Assert.Null(saved.Overview!.ClaimantName);
        Assert.Equal("CLM-42", saved.Overview.ClaimNumber);
        Assert.Null(saved.Inspection);
        Assert.Null(saved.Vehicle);
        Assert.Null(saved.Report);
        Assert.Null(saved.Settlement);
    }

    [Fact]
    public async Task EngineeringEditorsShareTheCaseSaveAndRetainClearsAndFalseOnConflict()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<IGetAssessmentAccess>(services, store);
            Substitute<IGetAssessmentWorkspace>(services, store);
            Substitute<ICaseReportSnapshotSource>(services, store);
        });
        var html = await workspace.GetWorkspaceAsync();
        // The Valuation commentary's words are its Report wording row (v45 E),
        // which this store's unprojectable report does not draw (v45 B);
        // CaseReportWordingWebTests holds that box to the Save form.
        foreach (var path in CaseWorkspaceLabels.Editors.Settlement.Keys
                     .Concat(CaseWorkspaceLabels.Editors.Report.Keys.Where(path => path != AssessmentVocabulary.ReportValuationCommentaryText))
                     .Concat(CaseWorkspaceLabels.Editors.Damage.Keys).Concat(CaseWorkspaceLabels.Editors.Vehicle.Keys)
                     .Append(AssessmentVocabulary.HistoryCheck).Append(AssessmentVocabulary.VehicleCondition))
        {
            var name = CaseWorkspaceLabels.Editors.FormName(path);
            // Administrator includes engineering authority; every editor uses
            // the same Case Save form, including engineering findings. The
            // temporary repair rows hide while the vehicle is roadworthy, but
            // their controls still render and still join the form.
            Assert.Matches($"<(input|textarea|select)[^>]*name=\"{Regex.Escape(name)}\"[^>]*form=\"case-edit-form\"", html);
        }
        Assert.Single(Regex.Matches(html, "id=\"case-edit-form\""));
        var vatName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.SettlementClaimantVatRegistered);
        Assert.Equal(1, Occurrences(html, $"name=\"{vatName}\""));
        var claimStart = html.IndexOf("id=\"section-claim\"", StringComparison.Ordinal);
        var settlementStart = html.IndexOf("id=\"section-settlement\"", StringComparison.Ordinal);
        var vatControl = html.IndexOf($"name=\"{vatName}\"", StringComparison.Ordinal);
        Assert.True(claimStart >= 0 && settlementStart > claimStart && vatControl >= 0);
        Assert.InRange(vatControl, claimStart, settlementStart);
        // The history check is the Vehicle section's own sub-panel rather
        // than a row among the vehicle's facts, in edit mode as in read mode.
        Assert.Contains("data-vehicle-history", html, StringComparison.Ordinal);
        Assert.Matches("<textarea[^>]*id=\"edit-vehicle-history\"[^>]*form=\"case-edit-form\"", html);
        // No Not recorded choice: a Case that records no condition picks Good.
        var condition = Regex.Match(html, "<select id=\"edit-vehicle-condition\".*?</select>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("value=\"\"", condition, StringComparison.Ordinal);
        Assert.Matches("<option value=\"good\" selected=\"selected\">", condition);
        Assert.True(store.MetadataReads > 0);

        var fields = new (string Name, string Value)[]
        {
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason), "Brake line severed"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.SettlementClaimantVatRegistered), "false"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.HistoryCheck), ""),
            // The Vehicle section renders this select in every engineering edit form.
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleCondition), "good"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.FeeDescriptionLines), "Engineering assessment"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportIncludeUnrelatedDamage), "false"),
            ("storagePerDay", "14.50"), ("recoveryCharge", "0")
        };
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(DetailsModelOperationKey, "Correct recorded settlement", fields));
        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves);
        AssertLeasedMutation(workspace, saved, DetailsModelOperationKey, "Correct recorded settlement");
        Assert.Null(saved.Overview);
        Assert.Equal("Brake line severed", saved.Settlement!.AssessmentFields![AssessmentVocabulary.UnroadworthyReason]);
        Assert.Equal("false", saved.Settlement.AssessmentFields[AssessmentVocabulary.SettlementClaimantVatRegistered]);
        Assert.Null(saved.Vehicle!.AssessmentFields![AssessmentVocabulary.HistoryCheck]);
        Assert.Equal("good", saved.Vehicle.AssessmentFields[AssessmentVocabulary.VehicleCondition]);
        Assert.Equal("Engineering assessment", saved.Report!.AssessmentFields![AssessmentVocabulary.FeeDescriptionLines]);
        Assert.Equal(new DateOnly(2031, 5, 6), saved.Report.ReportDate);
        Assert.Equal(14.50m, saved.Inspection!.StoragePerDay);
        Assert.Equal(0m, saved.Inspection.RecoveryCharge);

        var refused = await workspace.GetWorkspaceAsync();
        var panel = ProposedValuesPanel(refused);
        Assert.Contains("Vehicle history", panel, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.AbsentValue, panel, StringComparison.Ordinal);
        Assert.Contains("No", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("<input", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(store.LeaseToken, panel, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CaseLifecycleState.Held)]
    [InlineData(CaseLifecycleState.PrincipalCancelled)]
    public async Task CraftedEngineeringSaveIsRefusedOutsideTheCoreEditStates(CaseLifecycleState state)
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));
        store.State = state;
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(DetailsModelOperationKey, "Correct recorded settlement",
                (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason), "Brake line severed")));
        AssertPrg(response, store.CaseId);
        Assert.Empty(store.Saves);
        Assert.Contains("Unroadworthy reason", ProposedValuesPanel(await workspace.GetWorkspaceAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewStateOrdinaryEngineeringSaveByNonEngineerReachesTheStore()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.Review };
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            Substitute<IGetCaseEditBasis>(services, store);
            Substitute<IGetCasePageFrame>(services, store);
            Substitute<IGetCaseVehicleSection>(services, store);
            Substitute<IGetCaseValuationSection>(services, store);
            Substitute<IGetCaseNotesSection>(services, store);
            Substitute<IGetCaseFilesSection>(services, store);
            Substitute<ILeaseCaseForEdit>(services, store);
            Substitute<ICaseWorkflowQueries>(services, store);
            Substitute<IGetAssessmentAccess>(services, store);
            Substitute<IGetAssessmentWorkspace>(services, store);
            Substitute<ICaseReportSnapshotSource>(services, store);
            services.RemoveAll<ISaveCaseWorkspace>();
            services.AddScoped<ISaveCaseWorkspace>(provider => new SaveCaseWorkspace(store,
                provider.GetRequiredService<IStaffAccountQueries>()));
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");
        var initial = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var claim = await client.PostAsync($"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(AntiforgeryValue(initial),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(initial, "operationKey"))));
        AssertPrg(claim, store.CaseId);
        var editing = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var reasonName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason);
        Assert.Contains($"name=\"{reasonName}\"", editing, StringComparison.Ordinal);

        using var response = await client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            Form(AntiforgeryValue(editing),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                (reasonName, "Brake line severed")));

        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves);
        Assert.Equal("Brake line severed", saved.Settlement!.AssessmentFields![AssessmentVocabulary.UnroadworthyReason]);
    }

    [Fact]
    public async Task InvalidTypedEngineeringValueCannotBecomeASilentClear()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportSent };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(DetailsModelOperationKey, "Correct recorded settlement", ("recoveryCharge", "invalid amount")));
        AssertPrg(response, store.CaseId);
        Assert.Empty(store.Saves);
        Assert.Contains("invalid amount", ProposedValuesPanel(await workspace.GetWorkspaceAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAssessmentPathOutsideTheCaseEditorRefusesTheWholeSave()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportSent };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(DetailsModelOperationKey, "Correct recorded settlement",
                (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.UnroadworthyReason), "Brake line severed"),
                (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.RateCard), "standard")));
        AssertPrg(response, store.CaseId);
        Assert.Empty(store.Saves);
        Assert.Contains("Unroadworthy reason", ProposedValuesPanel(await workspace.GetWorkspaceAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAuthorizationRefusalKeepsTheProposedCaseValuesWithoutKeepingEditAuthority()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ILeaseCaseForEdit>(services, new NoResume(store));
        });
        store.NextFailure = new StaffAuthorizationException(StaffAccessRight.PerformCasework);
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(DetailsModelOperationKey, "Corrected claimant spelling",
                ("claimantName", "Rebecca Proposed")));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(store.Saves);
        var refused = await workspace.GetWorkspaceAsync();
        Assert.Contains("Rebecca Proposed", ProposedValuesPanel(refused), StringComparison.Ordinal);
        Assert.DoesNotContain(store.LeaseToken, refused, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"editLeaseToken\"", refused, StringComparison.Ordinal);
    }

    /// <summary>
    /// The store's lease port with no lease to resume: an account refused casework is refused the
    /// resume too (<see cref="CaseEditLeases"/> checks casework first), which the store does not model.
    /// </summary>
    private sealed class NoResume(RecordingCaseDetailsStore store) : ILeaseCaseForEdit
    {
        public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseEditLease> ClaimAsync(ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            ((ILeaseCaseForEdit)store).ClaimAsync(request, cancellationToken);

        public Task<CaseEditLease> HeartbeatAsync(HeartbeatCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            ((ILeaseCaseForEdit)store).HeartbeatAsync(request, cancellationToken);

        public Task<CaseEditLease?> ResumeAsync(ResumeCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<CaseEditLease?>(null);

        public Task ReleaseAsync(ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            ((ILeaseCaseForEdit)store).ReleaseAsync(request, cancellationToken);
    }

    /// <summary>
    /// Editing never expires while the page is open (operator, 6 October 2026), so the workspace
    /// renders no Renew editing control; Done leaves edit mode with the key it rendered.
    /// </summary>
    [Fact]
    public async Task WorkspaceLeavesEditModeWithTheOperationKeyItRenderedAndOffersNoRenew()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ILeaseCaseForEdit>(services, store);
        });
        var leased = await workspace.GetWorkspaceAsync();
        Assert.DoesNotContain("handler=RenewLease", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-renew", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("data-lease-expired-text", leased, StringComparison.Ordinal);
        Assert.DoesNotContain("Renew editing", leased, StringComparison.Ordinal);
        var releaseKey = HandlerFormInputValue(leased, "ReleaseLease", "operationKey");

        using var left = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ReleaseLease",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("operationKey", releaseKey),
                ("editLeaseToken", store.LeaseToken)));
        AssertPrg(left, store.CaseId);
        var release = Assert.Single(store.LeaseReleases);
        AssertClaimant(workspace, release.Actor);
        Assert.Equal(store.CaseId, release.CaseId);
        Assert.Equal(store.LeaseToken, release.LeaseToken);
        Assert.Equal(releaseKey, release.OperationKey);
        var afterRelease = await workspace.GetWorkspaceAsync();
        Assert.Contains("Edit mode was left safely.", afterRelease, StringComparison.Ordinal);
        AssertCarriesNoLease(afterRelease);
        Assert.Contains("handler=ClaimLease", afterRelease, StringComparison.Ordinal);
    }

    /// <summary>
    /// The workspace renders a heartbeat form so an open editor is never timed out
    /// mid-edit, and answers it without a redirect, a status message, or - crucially - any
    /// TempData write. TempData here is cookie-backed, so a beat that re-issued that cookie could
    /// race a form post the operator did make and lose them the token they are editing under.
    /// The answer carries the Case version, which system work moves under the lease, so the page
    /// can catch up with it (operator, 6 October 2026).
    /// </summary>
    [Fact]
    public async Task WorkspaceHeartbeatKeepsEditingAliveWithoutDisturbingTheOperatorsLeaseState()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ILeaseCaseForEdit>(services, store);
        });
        var leased = await workspace.GetWorkspaceAsync();
        var releaseKey = HandlerFormInputValue(leased, "ReleaseLease", "operationKey");
        // v26: the record's own heartbeat form (`data-case-heartbeat`), beaten
        // by case-workspace.js.
        Assert.Contains("data-case-heartbeat", leased, StringComparison.Ordinal);
        Assert.Contains(
            $"data-heartbeat-seconds=\"{(int)CaseEditAuthority.HeartbeatInterval.TotalSeconds}\"",
            leased,
            StringComparison.Ordinal);

        using var beat = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=HeartbeatLease",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));

        Assert.Equal(HttpStatusCode.OK, beat.StatusCode);
        Assert.Equal(store.CaseVersion, await HeartbeatVersionAsync(beat));
        var heartbeat = Assert.Single(store.LeaseHeartbeats);
        AssertClaimant(workspace, heartbeat.Actor);
        Assert.Equal(store.CaseId, heartbeat.CaseId);
        Assert.Equal(store.LeaseToken, heartbeat.LeaseToken);

        // System work moved the Case under the lease: the next beat answers the new version.
        store.AdvanceBySystemWork();
        using var caughtUp = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=HeartbeatLease",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));
        Assert.Equal(HttpStatusCode.OK, caughtUp.StatusCode);
        Assert.Equal(store.CaseVersion, await HeartbeatVersionAsync(caughtUp));

        // The operator is exactly where they were: same token, same keys.
        var afterBeat = await workspace.GetWorkspaceAsync();
        Assert.Equal(store.LeaseToken, InputValue(afterBeat, "editLeaseToken"));
        Assert.Equal(releaseKey, HandlerFormInputValue(afterBeat, "ReleaseLease", "operationKey"));
    }

    private static async Task<long> HeartbeatVersionAsync(HttpResponseMessage beat)
    {
        Assert.Equal("application/json", beat.Content.Headers.ContentType?.MediaType);
        using var answer = System.Text.Json.JsonDocument.Parse(await beat.Content.ReadAsStringAsync());
        return answer.RootElement.GetProperty("version").GetInt64();
    }

    [Fact]
    public async Task WorkspaceHeartbeatReportsALostLeaseAndIsRefusedWithoutItsAntiforgeryToken()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ILeaseCaseForEdit>(services, store);
        });

        store.NextFailure = new CaseEditLeaseExpiredException(store.CaseId, store.CaseVersion);
        using var lost = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=HeartbeatLease",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));

        // 409 is the browser's signal to stop beating; the page it lands on next already shows
        // the case's real edit state, so nothing is said here.
        Assert.Equal(HttpStatusCode.Conflict, lost.StatusCode);

        // A Case that no longer exists (a stale tab after a wipe) is a 404 with an empty
        // body, not a 500 and not the status page: the browser stops beating on it too.
        store.NextFailure = new KeyNotFoundException($"Case '{store.CaseId}' was not found.");
        using var gone = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=HeartbeatLease",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal(string.Empty, await gone.Content.ReadAsStringAsync());

        // A faulted store says nothing about the lease: the answer is the fault itself, never
        // the 409 the browser would read as the lease being gone.
        store.NextFailure = new InvalidOperationException("The lease store is unavailable.");
        using var faulted = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=HeartbeatLease",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));
        Assert.Equal(HttpStatusCode.InternalServerError, faulted.StatusCode);

        using var unprotected = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=HeartbeatLease",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = store.CaseId.ToString("D"),
                ["editLeaseToken"] = store.LeaseToken,
            }));

        Assert.Equal(HttpStatusCode.BadRequest, unprotected.StatusCode);
    }

    /// <summary>The value of one hidden input inside the form that posts to the named handler.</summary>
    /// <summary>
    /// The Case's repairer is an Inspect-at option that
    /// names the repairer it came from, and the Save carries the repairer the
    /// operator confirmed into the one Case edit.
    /// </summary>
    [Fact]
    public async Task InspectAtOffersTheRepairerAndTheSaveCarriesTheConfirmedRepairer()
    {
        var store = new RecordingCaseDetailsStore
        {
            RepairerAddress = "12 Kingsway, Leeds LS1 1AA",
            RepairerName = "Kingsway Accident Repair",
            PreviousInspectionAddresses = []
        };
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<Pegasus.Core.Address.IInspectionAddressChoicesQueries>(services, store);
        });
        var html = await workspace.GetWorkspaceAsync();

        Assert.Contains(
            System.Text.Encodings.Web.HtmlEncoder.Default.Encode(
                $"{OperatorLabels.CaseWorkspace.RepairerLocation} · Kingsway Accident Repair"),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "value=\"RepairerLocation\" data-address=\"12 Kingsway, Leeds LS1 1AA\"",
            html,
            StringComparison.Ordinal);
        Assert.Contains("name=\"repairerDirectoryId\"", html, StringComparison.Ordinal);

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(workspace.AntiforgeryToken,
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("reason", "Confirm the repairer"),
                ("repairerDirectoryId", string.Empty),
                ("repairerName", "Kingsway Accident Repair"),
                ("repairerAddress", "12 Kingsway, Leeds LS1 1AA"),
                ("inspectionAddress", "12 Kingsway, Leeds LS1 1AA")));

        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves);
        Assert.Equal("Kingsway Accident Repair", saved.Overview!.Repairer!.Name);
        Assert.Null(saved.Overview.Repairer.DirectoryOrganizationId);
        Assert.Equal("12 Kingsway, Leeds LS1 1AA", saved.Overview.RepairerAddress);
        Assert.Equal("12 Kingsway, Leeds LS1 1AA", saved.Inspection!.Address);
    }

    /// <summary>
    /// WP6 (issue 3): edit mode replaces the read panels rather than adding to
    /// them. One Case overview and one Inspection panel render in either mode,
    /// the editor keeps the read view's groups, and the claim number is named
    /// Claim reference — Our ref is the Case's own immutable reference.
    /// </summary>
    [Fact]
    public async Task EditModeReplacesTheReadPanelsRatherThanRenderingBothOfThem()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.Review };
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var editing = await workspace.GetWorkspaceAsync();

        // v26: one geometry for read and edit — the same Overview and
        // Inspection details sections render in either mode, the value box
        // and the control sharing each cell.
        Assert.Equal(1, Occurrences(editing, "id=\"section-overview\""));
        Assert.Equal(1, Occurrences(editing, ">Case details</h2>"));
        Assert.DoesNotContain("Edit Case data", editing, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(editing, CaseWorkspaceLabels.Inspection.SectionTitle + "</h2>"));
        // The editor's groups are the read view's groups.
        foreach (var group in new[] { "<h3>Case <", "<h3>Claim source <", "<h3>Principal <", "<h3>Claimant <" })
        {
            Assert.Equal(1, Occurrences(editing, group));
        }
        Assert.Contains(
            "<label for=\"f-claim-reference\">Claim reference</label>",
            editing,
            StringComparison.Ordinal);
        Assert.Contains("name=\"claimNumber\"", editing, StringComparison.Ordinal);
        // Case type, Our ref and Principal are the ribbon's facts and are not
        // repeated as greyed cells (v36 item E, 9 October 2026).
        Assert.DoesNotContain(">Our ref</span>", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("icon lk", editing, StringComparison.Ordinal);
        Assert.DoesNotContain(">Our ref</label>", editing, StringComparison.Ordinal);

        var reading = await ReadCaseAsync(new RecordingCaseDetailsStore());

        Assert.Equal(1, Occurrences(reading, "id=\"section-overview\""));
        Assert.Equal(1, Occurrences(reading, ">Case details</h2>"));
        Assert.Equal(1, Occurrences(reading, CaseWorkspaceLabels.Inspection.SectionTitle + "</h2>"));
        Assert.DoesNotContain("name=\"vehicleRegistration\"", reading, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"case-edit-form\"", reading, StringComparison.Ordinal);
    }

    private static string HandlerFormInputValue(string html, string handler, string name) =>
        InputValue(HandlerForm(html, handler), name);

    private static string HandlerForm(string html, string handler)
    {
        var form = Regex.Match(
            html,
            $"<form[^>]*handler={Regex.Escape(handler)}[^>]*>.*?</form>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(form.Success, $"The workspace must render the '{handler}' form.");
        return form.Value;
    }



    [Fact]
    public async Task HoldingTheEditLeaseDefersOnlyFilesNotesAndQueriesAndKeepsTheSingleEditorComplete()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await workspace.GetWorkspaceAsync();

        Assert.Equal(["files", "notes", "queries"], DeferredSections(html));
        Assert.Contains("id=\"section-files\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"section-notes\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"section-queries\"", html, StringComparison.Ordinal);
        Assert.Contains("section-placeholder", html, StringComparison.Ordinal);
        Assert.Equal(CaseSectionKeys, HostOrder(html));
        Assert.Equal(store.LeaseToken, InputValue(html, "editLeaseToken"));
        Assert.Equal(1, Occurrences(html, "id=\"case-edit-form\""));
        foreach (var field in new[]
        {
            "vehicleRegistration",
            "vehicleMake",
            "vehicleModel",
            "vehicleMileage",
            "inspectionAddress",
            "claimantName"
        })
        {
            Assert.Equal(1, Occurrences(html, $"name=\"{field}\""));
        }
    }

    [Fact]
    public async Task WrongHolderProjectionClearsProtectedLeaseAuthorityAndTheHolderResumes()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var claimOperationKey = InputValue(initialHtml, "operationKey");
        using var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", claimOperationKey)));
        AssertPrg(claimResponse, store.CaseId);

        var claimant = Assert.Single(store.Claims).Actor.SubjectId;

        // A staff subject identifier is always a GUID; a holder that is not one is the Automation
        // Actor, so a staff holder has to be shaped like one here to test the staff disclosure.
        var otherStaffId = Guid.NewGuid().ToString("D");
        store.LeaseHolder = otherStaffId;
        var wrongHolderHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.Contains(
            "Another member of staff is editing",
            wrongHolderHtml,
            StringComparison.Ordinal);
        Assert.DoesNotContain(otherStaffId, wrongHolderHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("name=\"editLeaseToken\"", wrongHolderHtml, StringComparison.Ordinal);

        store.LeaseHolder = claimant;
        var recoveryHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        // The holder is the staff member, not the window: their own lease is resumed, never
        // offered to them as a takeover of themselves.
        Assert.Equal(store.LeaseToken, InputValue(recoveryHtml, "editLeaseToken"));
        Assert.DoesNotContain(CaseWorkspaceLabels.Frame.TakeOver, RecordBar(recoveryHtml), StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", recoveryHtml, StringComparison.Ordinal);
        Assert.Single(store.Claims);
    }


    [Fact]
    public async Task ARefusedSaveKeepsTheProposedValuesForComparisonAndOffersNoApplyControl()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.RemoveAll<ISaveCaseWorkspace>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
                services.AddSingleton<ISaveCaseWorkspace>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var saveResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("reason", "Corrected claimant spelling"),
                ("claimantName", "Rebecca Proposed"),
                ("claimNumber", "CLM-99")));
        AssertPrg(saveResponse, store.CaseId);
        Assert.Single(store.Saves);

        var refusedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        Assert.Contains("Your change was not applied", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("You proposed", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("The case now holds", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("Rebecca Proposed", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("CLM-99", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("Corrected claimant spelling", refusedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(store.LeaseToken, refusedHtml, StringComparison.Ordinal);

        // Structural, not phrase-matching: the comparison panel is a table of values with no way
        // to put them back. Any form, button, or input inside it would be an apply/force path.
        var panel = ProposedValuesPanel(refusedHtml);
        Assert.DoesNotContain("<form", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<button", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<input", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<textarea", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<select", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("handler=", panel, StringComparison.OrdinalIgnoreCase);

        var clearedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.DoesNotContain("Your change was not applied", clearedHtml, StringComparison.Ordinal);
    }


    [Fact]
    public async Task AStaleVersionRefusalKeepsTheValuesAndResumesTheHoldersLease()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.RemoveAll<ISaveCaseWorkspace>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
                services.AddSingleton<ISaveCaseWorkspace>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using (var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(initialHtml, "operationKey")))))
        {
            AssertPrg(claimResponse, store.CaseId);
        }

        // Edit mode is genuinely active before the refusal, or the assertion below proves nothing.
        var editingHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.Contains("name=\"editLeaseToken\"", editingHtml, StringComparison.Ordinal);

        using (var saveResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(
                AntiforgeryValue(editingHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("reason", "Corrected claimant spelling"),
                ("claimantName", "Rebecca Proposed"))))
        {
            AssertPrg(saveResponse, store.CaseId);
        }

        var refusedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        Assert.Contains("Your change was not applied", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("Rebecca Proposed", refusedHtml, StringComparison.Ordinal);

        // The authority is still this editor's on the server, so the reloaded page resumes it on
        // the Case as it now stands: the refused values stay beside it for comparison only, and
        // the holder is never asked to take over their own lease.
        Assert.Equal(store.LeaseToken, InputValue(refusedHtml, "editLeaseToken"));
        Assert.DoesNotContain(CaseWorkspaceLabels.Frame.TakeOver, RecordBar(refusedHtml), StringComparison.Ordinal);
        Assert.Single(store.Claims);
    }


    [Fact]
    public async Task ARefusalOnOneCaseSurvivesAVisitToAnother()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        var otherStore = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISaveCaseWorkspace>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                var readers = new TwoCasePageReaders(store, otherStore);
                Substitute<IGetCasePageFrame>(services, readers);
                Substitute<IGetAssessmentWorkspace>(services, readers);
                services.AddSingleton<ISaveCaseWorkspace>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var saveResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("reason", "Corrected claimant spelling"),
                ("claimantName", "Rebecca Proposed")));
        AssertPrg(saveResponse, store.CaseId);

        // Another case is visited before the refused editor returns to theirs.
        using var otherCaseResponse = await client.GetAsync($"/Cases/{otherStore.CaseId:D}");
        Assert.Equal(HttpStatusCode.OK, otherCaseResponse.StatusCode);

        var refusedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.Contains("Your change was not applied", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("Rebecca Proposed", refusedHtml, StringComparison.Ordinal);
    }

    /// <summary>
    /// The QDOS26019 report: an editor who looks at another Case and comes back is still the
    /// holder on the server, though this browser forgot the token when the other Case rendered.
    /// They go straight back into edit mode on the same lease, never offered a takeover of
    /// themselves, and nothing is claimed again, even by an Edit on a page that went stale.
    /// </summary>
    [Fact]
    public async Task ReturningFromAnotherCaseResumesEditModeWithoutATakeover()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        var otherStore = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                var readers = new TwoCasePageReaders(store, otherStore);
                Substitute<IGetCasePageFrame>(services, readers);
                Substitute<IGetAssessmentWorkspace>(services, readers);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using (var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(initialHtml, "operationKey")))))
        {
            AssertPrg(claimResponse, store.CaseId);
        }
        Assert.Equal(store.LeaseToken, InputValue(
            await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}"),
            "editLeaseToken"));
        var resumesBeforeLeaving = store.Resumes.Count;

        var otherHtml = await GetHtmlAsync(client, $"/Cases/{otherStore.CaseId:D}");
        AssertCarriesNoLease(otherHtml);

        var returnedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        Assert.Equal(store.LeaseToken, InputValue(returnedHtml, "editLeaseToken"));
        Assert.Contains("data-case-release-beacon", returnedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Frame.TakeOver, RecordBar(returnedHtml), StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", returnedHtml, StringComparison.Ordinal);
        Assert.Equal(resumesBeforeLeaving + 1, store.Resumes.Count);
        Assert.Equal(store.CaseId, store.Resumes[^1].CaseId);

        // The Edit on the page first loaded before any lease existed is now stale: it resumes.
        using (var staleEdit = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N")))))
        {
            AssertPrg(staleEdit, store.CaseId);
        }
        Assert.Single(store.Claims);
        Assert.Equal(store.LeaseToken, InputValue(
            await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}"),
            "editLeaseToken"));
    }

    /// <summary>
    /// A lazily loaded section does not resolve who holds the lease, so it asks only whether one
    /// is live: under a colleague's lease it offers no Edit that could only be refused. Asking to
    /// edit stays the ribbon's.
    /// </summary>
    [Fact]
    public async Task ALazySectionUnderAColleaguesLeaseOffersNoEdit()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var free = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}/Section?section=vehicle");
        Assert.Contains("data-section-edit=\"vehicle\"", free, StringComparison.Ordinal);

        store.LeaseHolder = Guid.NewGuid().ToString("D");
        var held = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}/Section?section=vehicle");

        Assert.DoesNotContain("data-section-edit=", held, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ClaimLease", held, StringComparison.Ordinal);
    }

    /// <summary>
    /// Leaving the Case by a link ends edit mode: the page beacons its release as the operator
    /// goes. It is not an operator action, so it answers 204, leaves no message for the page the
    /// operator is heading to, and a second beacon for a lease already gone is still 204.
    /// </summary>
    [Fact]
    public async Task TheLeavingBeaconReleasesTheLeaseAndAnswersNoContent()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ILeaseCaseForEdit>(services, store);
        });
        var editing = await workspace.GetWorkspaceAsync();
        Assert.Contains("handler=ReleaseLeaseBeacon", editing, StringComparison.Ordinal);

        using var released = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ReleaseLeaseBeacon",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));

        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        var release = Assert.Single(store.LeaseReleases);
        Assert.Equal(store.LeaseToken, release.LeaseToken);
        Assert.Null(store.LeaseHolder);

        store.NextFailure = new CaseEditLeaseExpiredException(store.CaseId, store.CaseVersion);
        using var repeated = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ReleaseLeaseBeacon",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);

        var after = await workspace.GetWorkspaceAsync();
        AssertCarriesNoLease(after);
        Assert.DoesNotContain("Edit mode was left safely", after, StringComparison.Ordinal);
    }

    /// <summary>
    /// An action taken without pressing Edit (operator, 26 and 29 September
    /// 2026; issue 912) runs under a lease the handler claims for it: one
    /// claim on the Case's version, the command under that token, and the
    /// lease given back after it whatever the command answered. A
    /// command the Case refuses, or a request abandoned mid-command, frees
    /// the lease; a
    /// colleague's live lease refuses the claim in the claim's own words, so
    /// the command never runs and nothing is released. Place on Hold claims
    /// through the shared page model; the Generates claim through their own
    /// one-off lease in <c>DetailsModel</c>.
    /// </summary>
    [Theory]
    [InlineData("hold")]
    [InlineData("hold-refused")]
    [InlineData("hold-colleague")]
    [InlineData("hold-abandoned")]
    [InlineData("report")]
    [InlineData("report-notready")]
    [InlineData("report-throws")]
    [InlineData("report-colleague")]
    [InlineData("repair-spec")]
    [InlineData("image-pack")]
    public async Task AnActionOutsideEditModeRunsUnderALeaseClaimedForIt(string row)
    {
        var scenario = LeaseScenarioFor(row);
        var store = scenario.Store;
        var heldBefore = store.LeaseHolder;
        using var workspace = await OpenEngineerWorkspaceAsync(store, scenario.Ports, keepDatabase: scenario.KeepDatabase);
        var page = await GetHtmlAsync(workspace.Client, scenario.Page);
        Assert.DoesNotContain("data-case-editing=\"true\"", page, StringComparison.Ordinal);
        var fields = scenario.FromPage(page);

        store.NextFailure = scenario.Refusal;
        await scenario.Post(workspace, fields);

        Assert.Equal(scenario.Claims, store.Claims.Count);
        Assert.All(store.Claims, claim => Assert.Equal(store.CaseVersion, claim.ExpectedVersion));
        Assert.Equal(scenario.Ran, scenario.Commands());
        Assert.Equal(scenario.Releases, store.LeaseReleases.Count);
        Assert.All(store.LeaseReleases, release => Assert.Equal(store.LeaseToken, release.LeaseToken));
        Assert.Equal(heldBefore, store.LeaseHolder);
        var after = await workspace.GetWorkspaceAsync();
        Assert.DoesNotContain("data-case-editing=\"true\"", after, StringComparison.Ordinal);
        Assert.All(scenario.Says, said => Assert.Contains(said, after, StringComparison.Ordinal));
    }

    /// <summary>
    /// Generate report makes the separate fee note too (operator, 7 October
    /// 2026): once the report is confirmed the handler generates the fee note
    /// from the generation the report confirmed, under the one lease it
    /// claimed, and releases that lease once after both. Both run inside one
    /// custody batch, so the Case folder is proved once for the two (#1952).
    /// </summary>
    [Fact]
    public async Task GenerateReportOutsideEditModeMakesTheFeeNoteUnderTheSameLease()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        var generation = new AssessmentReportDraftWebTests.FakeCurrentGeneration(store.CaseId).Record;
        var generator = new RecordingGenerateReport
        {
            Outcome = CaseReportGenerationOutcome.Generated,
            Generation = generation,
        };
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
            ReadyReportPorts(services, store, generator));
        var form = GenerateReportForm(await ReportSectionAsync(workspace));

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=GenerateReport&section=report",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("operationKey", InputValue(form, "operationKey")),
                ("feeNoteOperationKey", InputValue(form, "feeNoteOperationKey")),
                ("expectedCaseVersion", InputValue(form, "expectedCaseVersion"))));

        AssertPrg(response, store.CaseId, "section=report");
        Assert.Single(store.Claims);
        Assert.Collection(
            generator.Requests,
            report =>
            {
                Assert.Equal(CaseReportArtifactKind.AssessmentReport, report.Kind);
                Assert.Equal(InputValue(form, "operationKey"), report.OperationKey);
                Assert.Equal(store.LeaseToken, report.LeaseToken);
            },
            feeNote =>
            {
                Assert.Equal(CaseReportArtifactKind.FeeNote, feeNote.Kind);
                Assert.Equal(InputValue(form, "feeNoteOperationKey"), feeNote.OperationKey);
                Assert.Equal(generation.Id, feeNote.TargetGenerationId);
                Assert.Equal(store.LeaseToken, feeNote.LeaseToken);
                Assert.Equal(store.CaseVersion, feeNote.ExpectedCaseVersion);
            });
        Assert.Equal([1, 1], generator.BatchDepthAtRequest);
        Assert.Equal(1, generator.BatchesClosed);
        Assert.Equal(0, generator.OpenBatches);
        var release = Assert.Single(store.LeaseReleases);
        Assert.Equal(store.LeaseToken, release.LeaseToken);
        Assert.Null(store.LeaseHolder);
    }

    /// <summary>
    /// A generation that fails says so in staff's words. A render refusal
    /// shows its own reason, as the preview does; a file that does not read
    /// back as it was stored names the document that was not generated and
    /// keeps the fault's own text back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedGenerationShowsTheRefusalsReasonOrNamesTheDocument(bool renderRefusal)
    {
        const string Reason = "The stored version of page-1-image-2.jpg has changed.";
        const string Fault = "The content hash does not match.";
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        var generator = new RecordingGenerateReport
        {
            Failure = renderRefusal ? new ReportRenderRejectedException(Reason) : new InvalidDataException(Fault)
        };
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
            ReadyReportPorts(services, store, generator));

        var after = await GenerateReportAndReadTheCaseAsync(workspace);

        Assert.Contains(
            renderRefusal ? Reason : CaseWorkspaceLabels.ReportDelivery.ReportNotGenerated,
            after,
            StringComparison.Ordinal);
        Assert.DoesNotContain(Fault, after, StringComparison.Ordinal);
    }

    /// <summary>
    /// A generation that ran out of time, or whose file Box would not take or
    /// give, comes back to the Case with a plain sentence of its own rather
    /// than the page's "could not confirm the action". The fault's own text is
    /// kept back, and the one-off lease is released.
    /// </summary>
    [Theory]
    [InlineData(typeof(OperationCanceledException), true)]
    [InlineData(typeof(TaskCanceledException), true)]
    [InlineData(typeof(TimeoutException), true)]
    [InlineData(typeof(HttpRequestException), false)]
    [InlineData(typeof(IOException), false)]
    public async Task AGenerationThatRanOutOfTimeOrCouldNotReachBoxSaysSo(Type fault, bool ranOutOfTime)
    {
        const string Fault = "The connection was reset.";
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        var generator = new RecordingGenerateReport
        {
            Failure = Assert.IsAssignableFrom<Exception>(Activator.CreateInstance(fault, Fault))
        };
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
            ReadyReportPorts(services, store, generator));

        var after = await GenerateReportAndReadTheCaseAsync(workspace);

        var expected = ranOutOfTime
            ? CaseWorkspaceLabels.ReportDelivery.TookTooLong(CaseReportArtifactKind.AssessmentReport)
            : CaseWorkspaceLabels.ReportDelivery.NotStoredInBox(CaseReportArtifactKind.AssessmentReport);
        var notices = Notices(after);
        Assert.Contains($"<span>{expected}</span>", notices, StringComparison.Ordinal);
        Assert.Contains("notice--danger", notices, StringComparison.Ordinal);
        Assert.DoesNotContain(Fault, after, StringComparison.Ordinal);
        Assert.Single(generator.Requests);
        Assert.Single(store.LeaseReleases);
        Assert.Null(store.LeaseHolder);
    }

    /// <summary>The sentences name the document that was asked for, in staff's words.</summary>
    [Theory]
    [InlineData(CaseReportArtifactKind.AssessmentReport, "The report")]
    [InlineData(CaseReportArtifactKind.FeeNote, "The fee note")]
    [InlineData(CaseReportArtifactKind.RepairSpecification, "The Repair Spec")]
    [InlineData(CaseReportArtifactKind.ImagePack, "The images")]
    public void TheFailureSentencesNameTheDocument(CaseReportArtifactKind kind, string document)
    {
        Assert.Equal(
            $"{document} took too long to generate.",
            CaseWorkspaceLabels.ReportDelivery.TookTooLong(kind));
        Assert.Equal(
            $"{document} could not be stored in Box just now.",
            CaseWorkspaceLabels.ReportDelivery.NotStoredInBox(kind));
    }

    /// <summary>
    /// A report still on its way to Box is not a success. The Case says so in
    /// the warning notice, never the green confirmation, and marks no report
    /// to open.
    /// </summary>
    [Fact]
    public async Task AReportStillBeingFiledIsAWarningNotAConfirmation()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        var generator = new RecordingGenerateReport { Outcome = CaseReportGenerationOutcome.Pending };
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
            ReadyReportPorts(services, store, generator));

        var after = await GenerateReportAndReadTheCaseAsync(workspace);

        var notices = Notices(after);
        Assert.Contains(
            "<div class=\"notice notice--warning mb-2\" role=\"status\" data-case-warning>",
            notices,
            StringComparison.Ordinal);
        Assert.Contains(
            $"<span>{CaseWorkspaceLabels.ReportDelivery.GenerationPending}</span>",
            notices,
            StringComparison.Ordinal);
        Assert.DoesNotContain("notice--success", notices, StringComparison.Ordinal);
        Assert.DoesNotContain("data-confirmation", notices, StringComparison.Ordinal);
        Assert.DoesNotContain("notice--danger", notices, StringComparison.Ordinal);
        Assert.DoesNotContain("data-open-on-arrival=\"true\"", after, StringComparison.Ordinal);
    }

    /// <summary>A generated report is the green confirmation, and no warning stands beside it.</summary>
    [Fact]
    public async Task AGeneratedReportIsAConfirmationNotAWarning()
    {
        var store = new RecordingCaseDetailsStore { State = CaseLifecycleState.ReportPreparation };
        var generator = new RecordingGenerateReport { Outcome = CaseReportGenerationOutcome.Generated };
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
            ReadyReportPorts(services, store, generator));

        var after = await GenerateReportAndReadTheCaseAsync(workspace);

        var notices = Notices(after);
        Assert.Contains("data-confirmation", notices, StringComparison.Ordinal);
        Assert.Contains(
            $"<span>{CaseWorkspaceLabels.ReportDelivery.ReportGenerated}</span>",
            notices,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-warning", notices, StringComparison.Ordinal);
    }

    /// <summary>Generate report pressed outside edit mode, and the Case as it reads afterwards.</summary>
    private static async Task<string> GenerateReportAndReadTheCaseAsync(LeasedWorkspace workspace)
    {
        var store = workspace.Store;
        var form = GenerateReportForm(await ReportSectionAsync(workspace));
        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=GenerateReport&section=report",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("operationKey", InputValue(form, "operationKey")),
                ("expectedCaseVersion", InputValue(form, "expectedCaseVersion"))));

        AssertPrg(response, store.CaseId, "section=report");
        return WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());
    }

    /// <summary>The notices the record states above its card.</summary>
    private static string Notices(string html)
    {
        var start = html.IndexOf("<div data-case-notices>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Case must render its notices.");
        var end = html.IndexOf("<article", start, StringComparison.Ordinal);
        Assert.True(end > start, "The record must follow its notices.");
        return html[start..end];
    }

    /// <summary>
    /// In edit mode Generate report posts under the session's own lease. Its
    /// form carries that lease and no save-first marker: every change is
    /// saved as it is made (operator, 29 September 2026), so the script only
    /// lets a change not yet sent land and then posts the form with the
    /// Case's new version. The handler claims and releases nothing.
    /// </summary>
    [Fact]
    public async Task GenerateReportInEditModeGeneratesUnderTheSessionsLeaseWithNoSaveFirst()
    {
        var store = new RecordingCaseDetailsStore
        {
            AcceptWorkspaceSaves = true,
            State = CaseLifecycleState.ReportPreparation
        };
        var generator = new RecordingGenerateReport();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            ReadyReportPorts(services, store, generator);
        });
        var form = GenerateReportForm(await ReportSectionAsync(workspace));
        Assert.DoesNotContain("data-case-save-first", form, StringComparison.Ordinal);
        Assert.DoesNotContain("data-save-first-dropped", form, StringComparison.Ordinal);
        Assert.Equal(store.LeaseToken, InputValue(form, "editLeaseToken"));

        using var saved = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(
                workspace.AntiforgeryToken,
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("claimNumber", "CLM-42")));
        AssertPrg(saved, store.CaseId);
        Assert.Single(store.Saves);
        var fresh = GenerateReportForm(await ReportSectionAsync(workspace));
        using var generated = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=GenerateReport&section=report",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("operationKey", InputValue(fresh, "operationKey")),
                ("editLeaseToken", InputValue(fresh, "editLeaseToken")),
                ("expectedCaseVersion", InputValue(fresh, "expectedCaseVersion"))));

        AssertPrg(generated, store.CaseId, "section=report");
        var request = Assert.Single(generator.Requests);
        Assert.Equal(store.LeaseToken, request.LeaseToken);
        Assert.Equal(store.CaseVersion, request.ExpectedCaseVersion);
        // Edit Case; the save keeps the lease: nothing more.
        Assert.Single(store.Claims);
        Assert.Empty(store.LeaseReleases);
    }

    /// <summary>
    /// While a colleague holds the Case's lease no companion Generate is
    /// offered in read mode, as Generate report is not.
    /// </summary>
    [Fact]
    public async Task AColleaguesLeaseOffersNoCompanionGenerate()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            LeaseHolder = Guid.NewGuid().ToString("D")
        };
        var generator = new RecordingGenerateReport();
        var generation = ConfirmedSeparateGeneration(store);
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
        {
            ReadyReportPorts(services, store, generator);
            Substitute<ICaseReportGenerationStore>(services, generation);
        }, keepDatabase: true);

        var html = await ReportSectionAsync(workspace);

        Assert.DoesNotContain("handler=GenerateRepairSpec", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=GenerateImagePack", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Report not ready label and the blocker list show outside edit mode
    /// too: the label in the Report head, the list in the aside's own Report
    /// not ready card, folded until opened, beside a Next action of one step
    /// (operator, 8 October 2026), never both in Report.
    /// </summary>
    [Fact]
    public async Task TheReportNotReadyLabelAndBlockersShowOutsideEditMode()
    {
        // The Case has its Engineer, so the report is its Next action's concern (#1213).
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            AssignedEngineerId = Guid.NewGuid()
        };
        using var workspace = await OpenEngineerWorkspaceAsync(store, services =>
            Substitute<ICaseReportSnapshotSource>(services, store));

        var html = await ReportSectionAsync(workspace);
        var report = Section(html, "section-report-title");
        var nextAction = NextActionRegex().Match(html);
        var card = ReportNotReadyRegex().Match(html);

        Assert.Contains("data-report-gate", report, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-not-ready", report, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"case-generate-report-form\"", report, StringComparison.Ordinal);
        Assert.True(nextAction.Success, "The Case aside must state its Next action.");
        Assert.DoesNotContain("data-report-not-ready", nextAction.Value, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(nextAction.Value, "data-next-label"));
        Assert.True(card.Success, "The Case aside must carry the Report not ready card.");
        Assert.Contains("data-collapse=\"case.aside.report\" data-collapse-folded", card.Value, StringComparison.Ordinal);
        Assert.Contains("is-collapsed", card.Value[..card.Value.IndexOf('>')], StringComparison.Ordinal);
    }

    /// <summary>A report with nothing blocking it, and the generation the page calls.</summary>
    private static void ReadyReportPorts(
        IServiceCollection services,
        RecordingCaseDetailsStore store,
        RecordingGenerateReport generator)
    {
        Substitute<ILeaseCaseForEdit>(services, store);
        Substitute<ICaseReportSnapshotSource>(
            services,
            new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        Substitute<IGenerateCaseReport>(services, generator);
    }

    private static Task<string> ReportSectionAsync(LeasedWorkspace workspace) =>
        GetHtmlAsync(workspace.Client, $"/Cases/{workspace.Store.CaseId:D}?section=report");

    private static string GenerateReportForm(string html)
    {
        var form = Regex.Match(
            html,
            "<form[^>]*id=\"case-generate-report-form\"[^>]*>.*?</form>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(form.Success, "The Report head must offer Generate report.");
        return form.Value;
    }

    /// <summary>
    /// A confirmed generation whose separate fee note is not yet made; its
    /// images are retried, so all three companion Generates stand.
    /// </summary>
    private static AssessmentReportDraftWebTests.FakeCurrentGeneration ConfirmedSeparateGeneration(
        RecordingCaseDetailsStore store) =>
        new(
            store.CaseId,
            imagePackStatus: CaseReportArtifactStatus.Pending,
            imagePackOperationKey: Guid.NewGuid().ToString("N"));

    /// <summary>
    /// One row of <see cref="AnActionOutsideEditModeRunsUnderALeaseClaimedForIt"/>:
    /// the Case and the ports the page runs over, the page the action posts
    /// from and what it posts, and what the post leaves behind.
    /// </summary>
    private sealed record LeaseScenario(
        RecordingCaseDetailsStore Store,
        Action<IServiceCollection> Ports,
        string Page,
        Func<string, (string Name, string Value)[]> FromPage,
        LeasePost Post,
        Exception? Refusal,
        int Claims,
        IReadOnlyList<LeaseCommand> Ran,
        Func<IReadOnlyList<LeaseCommand>> Commands,
        int Releases,
        string[] Says,
        bool KeepDatabase = false);

    /// <summary>
    /// A command as its port recorded it: the lease and version it ran under,
    /// and whether the staff member who claimed the lease ran it.
    /// </summary>
    private sealed record LeaseCommand(
        string LeaseToken,
        long Version,
        bool ByClaimant,
        CaseReportArtifactKind? Kind = null,
        Guid? Target = null);

    private static LeaseScenario LeaseScenarioFor(string row) => row switch
    {
        // The Actions menu's Place on Hold (operator, 29 September 2026): the
        // lease claimed for it is released after the command whatever it
        // answered, even though the command consumed it.
        "hold" => HoldScenario(
            "hold-outside-a-session", command: null, colleague: false, ran: true, released: true,
            says: ["The case was put on hold."]),
        // A command the Case refuses frees the lease claimed for it and says so.
        "hold-refused" => HoldScenario(
            "hold-refused", command: new RefusingHold(), colleague: false, ran: false, released: true,
            says: ["The case action was not applied"]),
        // A colleague's live lease refuses the claim in the claim's own words.
        "hold-colleague" => HoldScenario(
            "hold-while-a-colleague-edits", command: null, colleague: true, ran: false, released: false,
            says: ["Someone else is editing this case."]),
        // The browser went away mid-command.
        "hold-abandoned" => HoldScenario(
            "hold-abandoned", command: new AbandonedHold(), colleague: false, ran: false, released: true,
            says: []),
        // A generation never consumes the lease, so it is released whatever the
        // generation answers: Pending, NotReady, or a refusal thrown by it.
        "report" => GenerateScenario(
            "GenerateReport", CaseReportArtifactKind.AssessmentReport, colleague: false, says: []),
        "report-notready" => GenerateScenario(
            "GenerateReport", CaseReportArtifactKind.AssessmentReport, colleague: false,
            says: [CaseWorkspaceLabels.ReportDelivery.GenerationNotReady],
            outcome: CaseReportGenerationOutcome.NotReady),
        "report-throws" => GenerateScenario(
            "GenerateReport", CaseReportArtifactKind.AssessmentReport, colleague: false,
            says: ["The report snapshot was refused."],
            failure: new InvalidOperationException("The report snapshot was refused.")),
        // While a colleague holds the lease no Generate is offered, and a post
        // that tries anyway is refused with the claim's own wording.
        "report-colleague" => GenerateScenario(
            "GenerateReport", CaseReportArtifactKind.AssessmentReport, colleague: true,
            says: ["Someone else is editing this case."]),
        // The companion documents (issue 912) name the generation that is confirmed.
        "repair-spec" => GenerateScenario(
            "GenerateRepairSpec", CaseReportArtifactKind.RepairSpecification, colleague: false, says: []),
        "image-pack" => GenerateScenario(
            "GenerateImagePack", CaseReportArtifactKind.ImagePack, colleague: false, says: []),
        _ => throw new ArgumentOutOfRangeException(nameof(row), row, null),
    };

    private static LeaseScenario HoldScenario(
        string operationKey,
        IHoldCase? command,
        bool colleague,
        bool ran,
        bool released,
        string[] says)
    {
        var store = new RecordingCaseDetailsStore
        {
            LeaseHolder = colleague ? Guid.NewGuid().ToString("D") : null,
        };
        var id = store.CaseId.ToString("D");
        return new LeaseScenario(
            Store: store,
            Ports: services =>
            {
                Substitute<IHoldCase>(services, command ?? store);
                Substitute<ILeaseCaseForEdit>(services, store);
            },
            Page: $"/Cases/{id}",
            FromPage: _ =>
            [
                ("id", id),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", operationKey),
                ("editLeaseToken", string.Empty),
                ("reason", "Awaiting the claimant's photographs"),
            ],
            Post: command is AbandonedHold
                ? PostAbandoned($"/Cases/{id}/Workflow?handler=Hold")
                : PostThatRedirects(store.CaseId, $"/Cases/{id}/Workflow?handler=Hold", string.Empty),
            Refusal: colleague ? new CaseEditLeaseConflictException(store.CaseId, store.CaseVersion) : null,
            Claims: colleague ? 0 : 1,
            Ran: ran
                ? new[] { new LeaseCommand(store.LeaseToken, store.CaseVersion, ByClaimant: true) }
                : Array.Empty<LeaseCommand>(),
            Commands: () => store.Holds
                .Select(hold => new LeaseCommand(
                    hold.EditLeaseToken, hold.ExpectedVersion, ClaimedBy(store, hold.Actor.SubjectId)))
                .ToArray(),
            Releases: released ? 1 : 0,
            Says: says);
    }

    private static LeaseScenario GenerateScenario(
        string handler,
        CaseReportArtifactKind kind,
        bool colleague,
        string[] says,
        CaseReportGenerationOutcome outcome = CaseReportGenerationOutcome.Pending,
        Exception? failure = null)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            LeaseHolder = colleague ? Guid.NewGuid().ToString("D") : null,
        };
        var id = store.CaseId.ToString("D");
        var holders = new List<string?>();
        var generator = new RecordingGenerateReport
        {
            Outcome = outcome,
            Failure = failure,
            During = () => holders.Add(store.LeaseHolder),
        };
        var generation = kind == CaseReportArtifactKind.AssessmentReport
            ? null
            : ConfirmedSeparateGeneration(store);
        return new LeaseScenario(
            Store: store,
            Ports: services =>
            {
                ReadyReportPorts(services, store, generator);
                if (generation is not null)
                {
                    Substitute<ICaseReportGenerationStore>(services, generation);
                }
            },
            Page: $"/Cases/{id}?section=report",
            FromPage: html =>
            {
                if (colleague)
                {
                    Assert.DoesNotContain("id=\"case-generate-report-form\"", html, StringComparison.Ordinal);
                    return
                    [
                        ("id", id),
                        ("operationKey", Guid.NewGuid().ToString("N")),
                        ("expectedCaseVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                    ];
                }

                var form = generation is null ? GenerateReportForm(html) : HandlerForm(html, handler);
                Assert.DoesNotContain("name=\"editLeaseToken\"", form, StringComparison.Ordinal);
                var fields = new List<(string Name, string Value)>
                {
                    ("id", id),
                    ("operationKey", InputValue(form, "operationKey")),
                    ("expectedCaseVersion", InputValue(form, "expectedCaseVersion")),
                };
                if (generation is not null)
                {
                    fields.Add(("targetGenerationId", InputValue(form, "targetGenerationId")));
                }

                return fields.ToArray();
            },
            Post: PostThatRedirects(
                store.CaseId, $"/Cases/{id}?handler={handler}&section=report", "section=report"),
            Refusal: colleague ? new CaseEditLeaseConflictException(store.CaseId, store.CaseVersion) : null,
            Claims: colleague ? 0 : 1,
            Ran: colleague
                ? Array.Empty<LeaseCommand>()
                : new[] { new LeaseCommand(store.LeaseToken, store.CaseVersion, true, kind, generation?.Record.Id) },
            Commands: () => generator.Requests
                .Select((request, index) => new LeaseCommand(
                    request.LeaseToken,
                    request.ExpectedCaseVersion,
                    ClaimedBy(store, holders[index]),
                    request.Kind,
                    request.TargetGenerationId))
                .ToArray(),
            Releases: colleague ? 0 : 1,
            Says: says,
            KeepDatabase: generation is not null);
    }

    private static bool ClaimedBy(RecordingCaseDetailsStore store, string? subjectId) =>
        store.Claims.Any(claim => claim.Actor.SubjectId == subjectId);

    /// <summary>
    /// The post of a <see cref="LeaseScenario"/>, with the answer it must get.
    /// </summary>
    private delegate Task LeasePost(LeasedWorkspace workspace, (string Name, string Value)[] fields);

    /// <summary>
    /// A post answered by a redirect back to the Case with the given query.
    /// </summary>
    private static LeasePost PostThatRedirects(Guid caseId, string url, string query) =>
        async (workspace, fields) =>
        {
            using var response = await workspace.Client.PostAsync(
                url, Form(workspace.AntiforgeryToken, fields));
            AssertPrg(response, caseId, query);
        };

    /// <summary>
    /// A request abandoned mid-command may reach the caller as the
    /// cancellation itself, which is no answer to read.
    /// </summary>
    private static LeasePost PostAbandoned(string url) =>
        async (workspace, fields) =>
        {
            try
            {
                using var response = await workspace.Client.PostAsync(
                    url, Form(workspace.AntiforgeryToken, fields));
            }
            catch (OperationCanceledException)
            {
                // The host may surface the abandoned request to the caller.
            }
        };

    private sealed class RefusingHold : IHoldCase
    {
        public Task<CaseWorkflowRecord> ExecuteAsync(PutCaseOnHoldRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The hold was refused.");
    }

    private sealed class AbandonedHold : IHoldCase
    {
        public Task<CaseWorkflowRecord> ExecuteAsync(PutCaseOnHoldRequest request, CancellationToken cancellationToken) =>
            throw new OperationCanceledException("The request was abandoned.");
    }


    [Fact]
    public async Task RefusedRetentionKeepsEditorialValuesAndNeverIdentifiersOrRoutingFields()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISaveCaseWorkspace>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ISaveCaseWorkspace>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var taskId = Guid.NewGuid();
        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        // A long circumstances value is kept far past the old 300-character trim, and the
        // identifier and routing fields posted alongside it are never retained.
        var circumstances = new string('c', 1500);
        using var saveResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("reason", "Long circumstances"),
                ("accidentCircumstances", circumstances),
                ("taskId", taskId.ToString("D")),
                ("actionName", "release"),
                ("destination", "Review")));
        AssertPrg(saveResponse, store.CaseId);

        var refusedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var panel = ProposedValuesPanel(refusedHtml);

        Assert.Contains(circumstances, panel, StringComparison.Ordinal);
        Assert.DoesNotContain("Some values were too long", panel, StringComparison.Ordinal);
        Assert.DoesNotContain(taskId.ToString("D"), panel, StringComparison.Ordinal);
        Assert.DoesNotContain("Task id", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Action name", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("release", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Destination", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(GuidRegex(), VisibleText(panel));
    }


    [Fact]
    public async Task ARetainedValueTooLongToKeepIsReportedRatherThanTrimmedQuietly()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISaveCaseWorkspace>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ISaveCaseWorkspace>(store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var initialHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var saveResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            Form(
                AntiforgeryValue(initialHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", DetailsModelOperationKey),
                ("editLeaseToken", store.LeaseToken),
                ("accidentCircumstances", new string('c', 2500))));
        AssertPrg(saveResponse, store.CaseId);

        var refusedHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        Assert.Contains("Some values were too long to keep in full", refusedHtml, StringComparison.Ordinal);
        Assert.Contains("re-enter those in full", refusedHtml, StringComparison.Ordinal);
    }


    [Fact]
    public async Task ANonHolderSeesTheEditingStaffAccountByNameAndNeverItsIdentifier()
    {
        var holderId = Guid.Parse("0d3b5a41-6f3f-4a1e-9f0b-2c5d7e8a9b01");
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore { LeaseHolder = holderId.ToString("D") };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDescribeCaseEditAuthorityHolder>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<IDescribeCaseEditAuthorityHolder>(
                    new StubEditAuthorityHolders("r.hughes"));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var note = EditAuthorityNote(html);

        Assert.Contains("r.hughes is editing", note, StringComparison.Ordinal);
        // An open editor keeps its own lease alive, so no moment when editing
        // becomes available is knowable here, and naming one would be a broken promise.
        Assert.DoesNotContain("Editing becomes available", note, StringComparison.Ordinal);
        // A member of staff's lease is asked for.
        Assert.Contains("handler=RequestEdit", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(holderId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(GuidRegex(), VisibleText(note));
    }


    [Fact]
    public async Task AnUnresolvableHolderIsStillDisclosedWithoutAnIdentifier()
    {
        var holderId = Guid.Parse("0d3b5a41-6f3f-4a1e-9f0b-2c5d7e8a9b01");
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore { LeaseHolder = holderId.ToString("D") };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDescribeCaseEditAuthorityHolder>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<IDescribeCaseEditAuthorityHolder>(
                    new StubEditAuthorityHolders(displayName: null));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var note = EditAuthorityNote(html);

        Assert.Contains(
            "Another member of staff is editing",
            note,
            StringComparison.Ordinal);
        // An open editor keeps its own lease alive, so no moment when editing
        // becomes available is knowable here, and naming one would be a broken promise.
        Assert.DoesNotContain("Editing becomes available", note, StringComparison.Ordinal);
        Assert.DoesNotContain(holderId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(GuidRegex(), VisibleText(note));
    }

    /// <summary>
    /// The architecture (docs/architecture.md) requires the Automation Actor to stay attributable without impersonating staff, so a
    /// case it holds must never be reported as held by a member of staff.
    /// </summary>

    [Fact]
    public async Task AnAutomationHolderIsNamedAsAiAndNeverAsAMemberOfStaff()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore
        {
            LeaseHolder = "pegasus-automation",
            LeaseHolderKind = ActorKind.Automation
        };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDescribeCaseEditAuthorityHolder>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<IDescribeCaseEditAuthorityHolder>(
                    new StubEditAuthorityHolders(displayName: null, isAutomation: true));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var note = EditAuthorityNote(html);

        Assert.Contains("AI is editing", note, StringComparison.Ordinal);
        // An open editor keeps its own lease alive, so no moment when editing
        // becomes available is knowable here, and naming one would be a broken promise.
        Assert.DoesNotContain("Editing becomes available", note, StringComparison.Ordinal);
        Assert.DoesNotContain("member of staff", note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pegasus-automation", html, StringComparison.OrdinalIgnoreCase);
        AssertNoBannedVocabulary(note);
    }


    [Fact]
    public async Task EditModeCopyAvoidsBannedOperatorVocabularyInEveryState()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.RemoveAll<ISaveCaseWorkspace>();
                services.RemoveAll<IDescribeCaseEditAuthorityHolder>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
                services.AddSingleton<ISaveCaseWorkspace>(store);
                services.AddSingleton<IDescribeCaseEditAuthorityHolder>(
                    new StubEditAuthorityHolders("r.hughes"));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        // Available: nobody is editing.
        AssertNoBannedVocabulary(RecordBar(await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}")));

        // Holder: this staff member is editing, with the edit forms rendered.
        var availableHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using (var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(availableHtml),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(availableHtml, "operationKey")))))
        {
            AssertPrg(claimResponse, store.CaseId);
        }

        var holderHtml = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var holderRecord = RecordBar(holderHtml);
        Assert.Contains("id=\"case-finish-editing-form\"", holderRecord, StringComparison.Ordinal);
        Assert.Contains("form=\"case-finish-editing-form\"", holderRecord, StringComparison.Ordinal);
        Assert.Contains("form=\"case-edit-form\"", holderRecord, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(holderRecord, ">Done</span>"));
        Assert.Equal(1, Occurrences(holderRecord, ">Save now</span>"));
        // WP6: the way out of an edit and the form's default submit are on
        // the one action row; there is no Save that ends editing and no Cancel.
        Assert.Equal(1, Occurrences(StickyActionRow(holderHtml), ">Done</span>"));
        Assert.Equal(1, Occurrences(StickyActionRow(holderHtml), ">Save now</span>"));
        Assert.DoesNotContain(">Cancel</span>", holderRecord, StringComparison.Ordinal);
        Assert.DoesNotContain(">Save</span>", holderRecord, StringComparison.Ordinal);
        Assert.DoesNotContain("Finish editing", holderRecord, StringComparison.Ordinal);
        Assert.DoesNotContain("Save case data", holderRecord, StringComparison.Ordinal);
        AssertNoBannedVocabulary(holderRecord);

        // Recover: the same holder without the protected browser state.
        using (var recoveryClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        }))
        {
            var recoverHtml = await GetHtmlAsync(recoveryClient, $"/Cases/{store.CaseId:D}");
            Assert.Equal(store.LeaseToken, InputValue(recoverHtml, "editLeaseToken"));
            Assert.DoesNotContain(CaseWorkspaceLabels.Frame.TakeOver, RecordBar(recoverHtml), StringComparison.Ordinal);
            AssertNoBannedVocabulary(RecordBar(recoverHtml));
        }

        // Non-holder: someone else is editing.
        store.LeaseHolder = Guid.NewGuid().ToString("D");
        using (var otherClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        }))
        {
            var nonHolderHtml = await GetHtmlAsync(otherClient, $"/Cases/{store.CaseId:D}");
            Assert.Contains(
                "r.hughes is editing",
                EditAuthorityNote(nonHolderHtml),
                StringComparison.Ordinal);
            AssertNoBannedVocabulary(EditAuthorityNote(nonHolderHtml));
            // A member of staff's lease is asked for, never seized.
            var nonHolderBar = RecordBar(nonHolderHtml);
            Assert.Contains($">{CaseWorkspaceLabels.Frame.AskToEdit}<", nonHolderBar, StringComparison.Ordinal);
            Assert.Contains("handler=RequestEdit", nonHolderBar, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"takeOver\"", nonHolderBar, StringComparison.Ordinal);
            Assert.DoesNotContain($">{CaseWorkspaceLabels.Frame.TakeOver}<", nonHolderBar, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnAutomationHeldCaseOffersStaffTakeOverAndAPlainClaimIsStillRefused()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore
        {
            LeaseHolder = "pegasus-automation",
            LeaseHolderKind = ActorKind.Automation
        };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        // Staff may take over a lease the Automation Actor holds (operator, 15 October 2026).
        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        var bar = RecordBar(html);
        Assert.Contains("AI is editing", EditAuthorityNote(html), StringComparison.Ordinal);
        Assert.Contains("handler=ClaimLease", bar, StringComparison.Ordinal);
        Assert.Contains("name=\"takeOver\" value=\"true\"", bar, StringComparison.Ordinal);
        Assert.Contains($">{CaseWorkspaceLabels.Frame.TakeOver}<", bar, StringComparison.Ordinal);
        Assert.DoesNotContain($">{CaseWorkspaceLabels.Frame.EditCase}<", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"editLeaseToken\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("pegasus-automation", html, StringComparison.OrdinalIgnoreCase);

        store.NextFailure = new CaseEditLeaseConflictException(store.CaseId, store.CaseVersion);
        using var claimResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(html),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N"))));
        AssertPrg(claimResponse, store.CaseId);

        Assert.Empty(store.Claims);
        Assert.Equal("pegasus-automation", store.LeaseHolder);
        Assert.Equal(ActorKind.Automation, store.LeaseHolderKind);
        var afterRefusal = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.Contains("Someone else is editing this case.", afterRefusal, StringComparison.Ordinal);
        Assert.Contains("AI is editing", EditAuthorityNote(afterRefusal), StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"editLeaseToken\"", afterRefusal, StringComparison.Ordinal);

        using (var takeOverResponse = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(afterRefusal),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("takeOver", "true"))))
        {
            AssertPrg(takeOverResponse, store.CaseId);
        }

        var claim = Assert.Single(store.Claims);
        Assert.True(claim.TakeOver);
        Assert.Equal(ActorKind.Staff, claim.Actor.Kind);
        var editing = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.Equal(store.LeaseToken, InputValue(editing, "editLeaseToken"));
        Assert.DoesNotContain("data-edit-authority", editing, StringComparison.Ordinal);
    }

    /// <summary>
    /// Requests to edit: the editing page holds the long poll on the Case's
    /// lease and request, and draws the popup the holder answers in: Accept and Deny only, no
    /// close control, each posting the holder's own lease. A request already waiting when the
    /// page is drawn opens the popup on load and names who asks.
    /// </summary>
    [Fact]
    public async Task TheEditingPageWatchesForRequestsAndDrawsAnAcceptOrDenyPopupWithNoClose()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IDescribeCaseEditAuthorityHolder>(services, new StubEditAuthorityHolders("r.hughes")));

        var editing = await workspace.GetWorkspaceAsync();
        var bar = RecordBar(editing);
        Assert.Contains("data-case-edit-watch", bar, StringComparison.Ordinal);
        Assert.Contains("handler=WatchEditRequest", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-edit-withdraw", bar, StringComparison.Ordinal);
        var popup = EditRequestPopup(editing);
        Assert.Contains($">{CaseWorkspaceLabels.Frame.RequestToEdit}<", popup, StringComparison.Ordinal);
        Assert.Contains($">{CaseWorkspaceLabels.Frame.Accept}<", popup, StringComparison.Ordinal);
        Assert.Contains($">{CaseWorkspaceLabels.Frame.Deny}<", popup, StringComparison.Ordinal);
        Assert.Contains("data-edit-request-accept", popup, StringComparison.Ordinal);
        Assert.Contains("data-edit-request-deny", popup, StringComparison.Ordinal);
        Assert.DoesNotContain("dialog-close", popup, StringComparison.Ordinal);
        Assert.DoesNotContain(">Cancel<", popup, StringComparison.Ordinal);
        Assert.Equal(2, Occurrences(popup, "handler=AnswerEditRequest"));
        Assert.Contains("name=\"answer\" value=\"accept\"", popup, StringComparison.Ordinal);
        Assert.Contains("name=\"answer\" value=\"decline\"", popup, StringComparison.Ordinal);
        Assert.Equal(2, Occurrences(popup, $"name=\"editLeaseToken\" value=\"{store.LeaseToken}\""));
        Assert.DoesNotContain("data-dialog-open-on-load=\"true\"", popup, StringComparison.Ordinal);

        var requestId = Guid.NewGuid();
        store.EditRequest = new(
            requestId,
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            workspace.Claimant.SubjectId,
            IntakeWebApplicationFactory.FixedUtcNow,
            null);
        var asked = EditRequestPopup(await workspace.GetWorkspaceAsync());
        Assert.Contains("data-dialog-open-on-load=\"true\"", asked, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Frame.AsksToEdit("r.hughes"), asked, StringComparison.Ordinal);
        Assert.Equal(2, Occurrences(asked, $"value=\"{requestId:D}\""));
    }

    /// <summary>
    /// Ask to edit raises the request through the lease port with the page's version and its own
    /// operation key. A script request is answered in place with the request's state; without
    /// script the post returns to the Case, whose ribbon then draws the waiting line.
    /// </summary>
    [Fact]
    public async Task AskToEditRaisesTheRequestAndAnswersTheScriptWithItsState()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IDescribeCaseEditAuthorityHolder>(services, new StubEditAuthorityHolders("r.hughes")));
        store.LeaseHolder = Guid.NewGuid().ToString("D");
        var page = await workspace.GetWorkspaceAsync();
        var key = HandlerFormInputValue(RecordBar(page), "RequestEdit", "operationKey");

        using (var scripted = await PostScriptAsync(workspace, "RequestEdit", RequestEditFields(store, key)))
        {
            Assert.Equal(HttpStatusCode.OK, scripted.StatusCode);
            Assert.Equal("pending", await JsonStringAsync(scripted, "state"));
        }
        var raised = Assert.Single(store.EditRequestsRaised);
        AssertClaimant(workspace, raised.Actor);
        Assert.Equal(store.CaseId, raised.CaseId);
        Assert.Equal(store.CaseVersion, raised.ExpectedVersion);
        Assert.Equal(key, raised.OperationKey);

        store.RaiseOutcome = CaseEditRequestOutcome.AutomationHeld;
        using (var automation = await PostScriptAsync(workspace, "RequestEdit", RequestEditFields(store, key)))
        {
            Assert.Equal("automation-held", await JsonStringAsync(automation, "state"));
        }
        store.NextFailure = new CaseEditRequestRefusedException(store.CaseId, store.CaseVersion, CaseEditRequestRefusal.AlreadyAsked);
        using (var refused = await PostScriptAsync(workspace, "RequestEdit", RequestEditFields(store, key)))
        {
            Assert.Equal("already-asked", await JsonStringAsync(refused, "state"));
        }

        store.RaiseOutcome = CaseEditRequestOutcome.Pending;
        using var plain = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=RequestEdit",
            Form(workspace.AntiforgeryToken, RequestEditFields(store, key)));
        AssertPrg(plain, store.CaseId);
    }

    /// <summary>
    /// The long poll answers the Case's lease and request as JSON with the stamp the page
    /// sends back next: a page that has seen nothing, or has seen a different stamp, is answered
    /// at once. The holder is the viewer and is not named; the one asking is.
    /// </summary>
    [Fact]
    public async Task TheWatchAnswersTheLeaseAndTheRequestWithItsStamp()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IDescribeCaseEditAuthorityHolder>(services, new StubEditAuthorityHolders("r.hughes")));
        var requestId = Guid.NewGuid();
        var requestedAt = IntakeWebApplicationFactory.FixedUtcNow;
        store.EditRequest = new(
            requestId,
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            workspace.Claimant.SubjectId,
            requestedAt,
            null);
        store.EditRequestStamp = "stamp-7";

        foreach (var known in new[] { null, "stamp-6" })
        {
            var fields = new List<(string Name, string Value)> { ("id", store.CaseId.ToString("D")) };
            if (known is not null)
            {
                fields.Add(("stamp", known));
            }
            using var watched = await workspace.Client.PostAsync(
                $"/Cases/{store.CaseId:D}?handler=WatchEditRequest",
                Form(workspace.AntiforgeryToken, [.. fields]));
            Assert.Equal(HttpStatusCode.OK, watched.StatusCode);
            using var answer = System.Text.Json.JsonDocument.Parse(await watched.Content.ReadAsStringAsync());
            var root = answer.RootElement;
            Assert.Equal("stamp-7", root.GetProperty("stamp").GetString());
            Assert.Equal(store.CaseVersion, root.GetProperty("version").GetInt64());
            var holder = root.GetProperty("holder");
            Assert.True(holder.GetProperty("isViewer").GetBoolean());
            Assert.False(holder.GetProperty("isAi").GetBoolean());
            var request = root.GetProperty("request");
            Assert.Equal(requestId, request.GetProperty("id").GetGuid());
            Assert.Equal("pending", request.GetProperty("state").GetString());
            Assert.Equal("r.hughes", request.GetProperty("requester").GetString());
            Assert.False(request.GetProperty("isViewer").GetBoolean());
            Assert.False(request.GetProperty("isAi").GetBoolean());
            Assert.Equal(
                requestedAt + CaseEditAuthority.RequestAnswerWindow,
                request.GetProperty("answerBy").GetDateTimeOffset());
        }
    }

    /// <summary>
    /// Accept and Deny carry the holder's own lease and the request they answer; a script
    /// is answered 204. A request already gone, or a lease already lost, is 409 so the page draws
    /// the Case as it stands. The asking page's withdrawal is a beacon and answers 204 whatever it
    /// found.
    /// </summary>
    [Fact]
    public async Task AnswersCarryTheHoldersLeaseAndAWithdrawalAlwaysAnswersNoContent()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });
        var requestId = Guid.NewGuid();
        (string Name, string Value)[] Answer(string answer, string? token) =>
            token is null
                ? [("id", store.CaseId.ToString("D")), ("requestId", requestId.ToString("D")), ("answer", answer)]
                : [("id", store.CaseId.ToString("D")), ("requestId", requestId.ToString("D")), ("answer", answer), ("editLeaseToken", token)];

        using (var accepted = await PostScriptAsync(workspace, "AnswerEditRequest", Answer("accept", store.LeaseToken)))
        {
            Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        }
        var accept = Assert.Single(store.EditRequestAnswers);
        AssertClaimant(workspace, accept.Actor);
        Assert.Equal(store.CaseId, accept.CaseId);
        Assert.Equal(requestId, accept.RequestId);
        Assert.Equal(CaseEditRequestAnswer.Accepted, accept.Answer);
        Assert.Equal(store.LeaseToken, accept.LeaseToken);

        using (var declined = await PostScriptAsync(workspace, "AnswerEditRequest", Answer("decline", store.LeaseToken)))
        {
            Assert.Equal(HttpStatusCode.NoContent, declined.StatusCode);
        }
        Assert.Equal(CaseEditRequestAnswer.Declined, store.EditRequestAnswers[1].Answer);
        Assert.Equal(store.LeaseToken, store.EditRequestAnswers[1].LeaseToken);

        store.NextFailure = new CaseEditLeaseExpiredException(store.CaseId, store.CaseVersion);
        using (var lost = await PostScriptAsync(workspace, "AnswerEditRequest", Answer("decline", store.LeaseToken)))
        {
            Assert.Equal(HttpStatusCode.Conflict, lost.StatusCode);
        }

        store.NextFailure = new InvalidOperationException("The request was already answered.");
        using (var withdrawn = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=AnswerEditRequest",
            Form(workspace.AntiforgeryToken, Answer("withdraw", null))))
        {
            Assert.Equal(HttpStatusCode.NoContent, withdrawn.StatusCode);
        }
        Assert.Equal(2, store.EditRequestAnswers.Count);
    }

    /// <summary>
    /// The asking page's ribbon: while the holder may still answer it reads
    /// "Waiting for {holder} to answer…", offers nothing and carries the withdrawal beacon; a
    /// request the holder never answered offers Take over anyway; a denial says so beside Ask to
    /// edit. Each carries the long poll with the state it drew.
    /// </summary>
    [Fact]
    public async Task TheAskingPageWaitsThenOffersTakeOverAnywayOrSaysItWasDeclined()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IDescribeCaseEditAuthorityHolder>(services, new StubEditAuthorityHolders("r.hughes")));
        var colleague = Guid.NewGuid().ToString("D");
        store.LeaseHolder = colleague;
        var requestId = Guid.NewGuid();
        var request = new CaseEditRequestSnapshot(
            requestId,
            ActorKind.Staff,
            workspace.Claimant.SubjectId,
            colleague,
            IntakeWebApplicationFactory.FixedUtcNow,
            null);
        store.EditRequest = request;

        var waiting = RecordBar(await workspace.GetWorkspaceAsync());
        Assert.Contains("data-edit-request-waiting", waiting, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Frame.WaitingFor("r.hughes"), WebUtility.HtmlDecode(waiting), StringComparison.Ordinal);
        Assert.Contains("data-edit-request-drawn=\"pending\"", waiting, StringComparison.Ordinal);
        Assert.Contains("data-case-edit-withdraw", waiting, StringComparison.Ordinal);
        Assert.Contains("name=\"answer\" value=\"withdraw\"", waiting, StringComparison.Ordinal);
        Assert.Contains($"value=\"{requestId:D}\"", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=RequestEdit", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ClaimLease", waiting, StringComparison.Ordinal);

        store.EditRequest = request with
        {
            RequestedAtUtc = IntakeWebApplicationFactory.FixedUtcNow - CaseEditAuthority.RequestAnswerWindow - TimeSpan.FromSeconds(1)
        };
        var unanswered = RecordBar(await workspace.GetWorkspaceAsync());
        Assert.Contains($">{CaseWorkspaceLabels.Frame.TakeOverAnyway}<", unanswered, StringComparison.Ordinal);
        Assert.Contains("handler=ClaimLease", unanswered, StringComparison.Ordinal);
        Assert.Contains("name=\"takeOver\" value=\"true\"", unanswered, StringComparison.Ordinal);
        Assert.Contains("data-edit-request-drawn=\"unanswered\"", unanswered, StringComparison.Ordinal);
        Assert.DoesNotContain("data-edit-request-waiting", unanswered, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-edit-withdraw", unanswered, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=RequestEdit", unanswered, StringComparison.Ordinal);

        store.EditRequest = request with { Answer = CaseEditRequestAnswer.Declined };
        var declined = RecordBar(await workspace.GetWorkspaceAsync());
        Assert.Contains("data-edit-request-declined", declined, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Frame.Declined("r.hughes"), WebUtility.HtmlDecode(declined), StringComparison.Ordinal);
        Assert.Contains($">{CaseWorkspaceLabels.Frame.AskToEdit}<", declined, StringComparison.Ordinal);
        Assert.Contains("handler=RequestEdit", declined, StringComparison.Ordinal);
        Assert.Contains("data-edit-request-drawn=\"declined\"", declined, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-edit-withdraw", declined, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", declined, StringComparison.Ordinal);
    }

    private static (string Name, string Value)[] RequestEditFields(RecordingCaseDetailsStore store, string operationKey) =>
    [
        ("id", store.CaseId.ToString("D")),
        ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
        ("operationKey", operationKey)
    ];

    /// <summary>A post as case-workspace.js sends it, asking for the in-place answer.</summary>
    private static async Task<HttpResponseMessage> PostScriptAsync(
        LeasedWorkspace workspace,
        string handler,
        (string Name, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{workspace.Store.CaseId:D}?handler={handler}")
        {
            Content = Form(workspace.AntiforgeryToken, fields)
        };
        request.Headers.Add("X-Requested-With", "fetch");
        return await workspace.Client.SendAsync(request);
    }

    private static async Task<string?> JsonStringAsync(HttpResponseMessage response, string property)
    {
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var answer = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return answer.RootElement.GetProperty(property).GetString();
    }

    private static string EditRequestPopup(string html)
    {
        var start = html.IndexOf("id=\"case-edit-request-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The request popup is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The request popup is not closed.");
        return html[start..end];
    }

    /// <summary>
    /// The vocabulary `docs/design/README.md` bans from operator copy, including
    /// identifiers ("Voice, labels and necessary copy"). Applied to this feature's own panels;
    /// GUID debt elsewhere on the case page (the Engineer field) predates this work and belongs
    /// to the queued case-container rework.
    /// </summary>
    private static void AssertNoBannedVocabulary(string sectionHtml)
    {
        var visible = VisibleText(sectionHtml);
        foreach (var banned in new[]
        {
            "lease", "opaque", "token", "expiry", "projection", "ingress", "bounded",
            "artifact", "durable", "aggregate", "caller", "composed", "composition",
            "bytes", "hash", "operation key", "correlation"
        })
        {
            Assert.DoesNotContain(banned, visible, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotMatch(GuidRegex(), visible);
    }


    private static string EditAuthorityNote(string html)
    {
        var start = html.IndexOf("data-edit-authority", StringComparison.Ordinal);
        Assert.True(start >= 0, "The edit-authority note is not rendered.");
        var end = html.IndexOf("</span>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The edit-authority note is not closed.");
        return html[start..end];
    }

    /// <summary>
    /// v26: the refused editor's proposed values are a sub-panel of Overview
    /// (`[data-proposed-values]`) rather than a section of their own.
    /// </summary>

    private static string ProposedValuesPanel(string html)
    {
        var start = html.IndexOf("data-proposed-values", StringComparison.Ordinal);
        Assert.True(start >= 0, "The proposed-values panel is not rendered.");
        var end = html.IndexOf("</table>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The proposed-values panel is not closed.");
        return html[start..end];
    }

    private sealed class StubEditAuthorityHolders(string? displayName, bool isAutomation = false)
        : IDescribeCaseEditAuthorityHolder
    {
        public Task<CaseEditAuthorityHolder> ExecuteAsync(
            ActorKind? holderKind,
            string holderSubjectId,
            ActionActor actor,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new CaseEditAuthorityHolder(displayName, isAutomation));
        }
    }

    private sealed class TwoCasePageReaders(
        RecordingCaseDetailsStore first,
        RecordingCaseDetailsStore second) : IGetCasePageFrame, IGetAssessmentWorkspace
    {
        public Task<CasePageFrame?> ExecuteAsync(
            GetCaseSectionQuery query,
            CancellationToken cancellationToken) =>
            query.CaseId == first.CaseId
                ? ((IGetCasePageFrame)first).ExecuteAsync(query, cancellationToken)
                : query.CaseId == second.CaseId
                    ? ((IGetCasePageFrame)second).ExecuteAsync(query, cancellationToken)
                    : Task.FromResult<CasePageFrame?>(null);

        public Task<AssessmentWorkspace?> ExecuteAsync(
            GetAssessmentWorkspaceQuery query,
            CancellationToken cancellationToken) =>
            query.CaseId == first.CaseId
                ? ((IGetAssessmentWorkspace)first).ExecuteAsync(query, cancellationToken)
                : query.CaseId == second.CaseId
                    ? ((IGetAssessmentWorkspace)second).ExecuteAsync(query, cancellationToken)
                    : Task.FromResult<AssessmentWorkspace?>(null);
    }

    private sealed class RecordingUnroadworthyReasonBank :
        IUnroadworthyReasonBankStore,
        ISaveUnroadworthyReason
    {
        private readonly Func<int>? caseSaveCount;

        public RecordingUnroadworthyReasonBank(Func<int>? caseSaveCount = null) =>
            this.caseSaveCount = caseSaveCount;

        public List<SaveUnroadworthyReasonRequest> Requests { get; } = [];
        public List<int> CaseSaveCountsAtRequest { get; } = [];

        public Task<IReadOnlyList<UnroadworthyReason>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UnroadworthyReason>>([]);

        public Task<UnroadworthyReason?> AddAsync(
            SaveUnroadworthyReasonRequest request, string normalized, CancellationToken cancellationToken) =>
            Task.FromResult<UnroadworthyReason?>(null);

        public Task<UnroadworthyReasonChange> RewordAsync(
            Guid id, string renderedText, string normalized, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<UnroadworthyReasonChange> RemoveAsync(
            Guid id, string renderedText, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<UnroadworthyReason?> ExecuteAsync(
            SaveUnroadworthyReasonRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (caseSaveCount is { } count)
            {
                CaseSaveCountsAtRequest.Add(count());
            }
            return Task.FromResult<UnroadworthyReason?>(new(
                Guid.NewGuid(), request.Text, request.Actor.SubjectId, DateTimeOffset.UtcNow));
        }
    }

}
