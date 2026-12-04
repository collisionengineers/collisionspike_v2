using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Vehicle page — the DVLA and MOT lookup — and the Case workspace's
/// Vehicle section that calls it.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseVehicleWebTests
{
    [Fact]
    public async Task CaseOverviewUsesAcceptedFactsAndLeavesVehicleFactsInVehicleSection()
    {
        var store = new RecordingCaseDetailsStore();
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        var make = data.Vehicle.Make.Confirmed
            ?? throw new InvalidOperationException("The vehicle fixture has no confirmed make.");
        var model = data.Vehicle.Model.Confirmed
            ?? throw new InvalidOperationException("The vehicle fixture has no confirmed model.");
        var registration = data.Vehicle.Registration.Confirmed
            ?? throw new InvalidOperationException("The vehicle fixture has no confirmed registration.");
        var circumstances = data.Accident.Circumstances.Confirmed
            ?? throw new InvalidOperationException("The vehicle fixture has no confirmed circumstances.");

        CaseField<string> Values(CaseDataValue<string> source, string fact, string? confirmed = null) =>
            new(
                source with
                {
                    Value = fact,
                    Kind = CaseDataValueKind.Fact,
                    ConfirmedByActor = null,
                    ConfirmedAtUtc = null
                },
                null,
                confirmed is null ? null : source with { Value = confirmed });

        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with
            {
                Registration = new(null, null, registration),
                Make = Values(make, "Fact make", "Confirmed make"),
                Model = Values(model, "Fact model")
            },
            Accident = data.Accident with
            {
                Circumstances = Values(circumstances, "Fact circumstances")
            }
        };
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}");
        var overview = OverviewPanel(html);

        Assert.Contains("Fact circumstances", overview, StringComparison.Ordinal);
        Assert.Contains("<label for=\"f-incident-date\">Incident date</label>", overview, StringComparison.Ordinal);
        Assert.DoesNotContain("Incident detail", overview, StringComparison.Ordinal);
        Assert.DoesNotContain("Confirmed make Fact model", overview, StringComparison.Ordinal);
        Assert.DoesNotContain("AB12CDE", overview, StringComparison.Ordinal);
        Assert.DoesNotContain("Fact make", overview, StringComparison.Ordinal);
        // WP6: while the lease is held the vehicle's identity is edited where
        // it is read, still through the record's one Save form.
        Assert.Contains(
            "id=\"edit-make\" class=\"fi\" name=\"vehicleMake\" form=\"case-edit-form\" maxlength=\"100\" value=\"Confirmed make\"",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "id=\"edit-model\" class=\"fi\" name=\"vehicleModel\" form=\"case-edit-form\" maxlength=\"100\" value=\"Fact model\"",
            html,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The combined description an instruction states instead of a make and a
    /// model stays on the record as its own source field, but the section no
    /// longer draws a row for it: the operator acts on Make and Model, and the
    /// description is neither of them.
    /// </summary>
    [Fact]
    public async Task TheSourceDescriptionStaysOnTheRecordAndLeavesTheVehicleSection()
    {
        var store = new RecordingCaseDetailsStore();
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with
            {
                Make = new(null, null, null),
                Model = new(null, null, null),
                Description = new(
                    new(
                        "SEAT LEON SPORT TDI 105",
                        CaseDataValueKind.Fact,
                        new(
                            CaseDataSourceKind.IntakeEvidence,
                            "receipt-token",
                            "attachment-6 page-1",
                            "qdos_instruction",
                            8)),
                    null,
                    null)
            }
        };
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(
            workspace.Client,
            $"/Cases/{store.CaseId:D}?section=vehicle");

        var held = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("SEAT LEON SPORT TDI 105", held!.Vehicle.Description.Fact!.Value);

        Assert.DoesNotContain("Source vehicle description", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SEAT LEON SPORT TDI 105", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"vehicleDescription\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VehiclePageBindsTheLookupRequest()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IRequestVehicleLookup>(services, store));

        using var requested = await workspace.PostAsync(
            "Vehicle?handler=RequestVehicleLookup",
            workspace.MutationForm("request-lookup", "Registration on the instruction", ("registration", "AB12 CDE")));

        AssertPrg(requested, store.CaseId, "?section=vehicle");

        var lookup = Assert.Single(store.LookupRequests);
        AssertClaimant(workspace, lookup.Actor);
        Assert.Equal(store.CaseVersion, lookup.ExpectedCaseVersion);
        Assert.Equal(store.LeaseToken, lookup.EditLeaseToken);
        Assert.Equal("request-lookup", lookup.OperationKey);
        Assert.Equal("AB12 CDE", lookup.Registration);

        await AssertRefusalKeepsEditModeAsync(
            workspace,
            "Vehicle?handler=RequestVehicleLookup",
            workspace.MutationForm("request-lookup-2", "Try again", ("registration", "AB12CDE")));
    }

    /// <summary>
    /// Vehicle checks: the two refresh controls post the one
    /// lookup handler the case already has, because a single lookup returns
    /// both the vehicle record and the MOT observations. The recorded checks
    /// are the case's own lookup observations.
    /// </summary>
    [Fact]
    public async Task VehicleSectionDrawsOneLookupAndNoLegacyChecksSurface()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = LookupEvidence() };
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.Contains(
            System.Net.WebUtility.HtmlEncode(CaseWorkspaceLabels.Vehicle.LookupDvlaMot),
            html,
            StringComparison.Ordinal);
        Assert.Equal(
            1,
            CountOccurrences(html, $"/Cases/{store.CaseId:D}/Vehicle?handler=RequestVehicleLookup"));
        Assert.Contains("AB12CDE", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Vehicle checks", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Recorded checks", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Refresh DVLA", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Refresh DVSA/MOT", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The lookup is the section's one command and Core refuses it without the
    /// edit authority, so a read-only visit draws no handler at all.
    /// </summary>
    [Fact]
    public async Task TheLookupRendersOnlyInEditContext()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = LookupEvidence() };

        var readOnly = await ReadOnlyVehicleSectionAsync(store);

        Assert.DoesNotContain("handler=RequestVehicleLookup", readOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=AcceptVehicleSuggestion", readOnly, StringComparison.Ordinal);

        using var workspace = await EnterEditModeAsync(store, _ => { });
        var editing = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.Equal(
            1,
            CountOccurrences(editing, $"/Cases/{store.CaseId:D}/Vehicle?handler=RequestVehicleLookup"));
        Assert.DoesNotContain("handler=AcceptVehicleSuggestion", editing, StringComparison.Ordinal);
    }

    /// <summary>
    /// One mileage, stated once, with the provenance its report code is read
    /// from.
    /// </summary>
    [Fact]
    public async Task MileageShowsOneBoxWithItsProvenance()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = LookupEvidence() };
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with
            {
                Mileage = LookedUp(49_089L),
                MileageUnit = LookedUp("Miles")
            }
        };

        var html = await ReadOnlyVehicleSectionAsync(store);

        var mileage = MileageCell(html);

        // One odometer figure in the mileage box, its source tag in the cell's
        // label line (the one tag system, 23 September 2026), and the Mileage
        // source cell reading the same word.
        Assert.Equal(1, CountOccurrences(html, "49,089"));
        Assert.Contains("49,089 mi", mileage, StringComparison.Ordinal);
        Assert.DoesNotContain("src-tag", mileage, StringComparison.Ordinal);
        Assert.Contains(
            "<span class=\"lbl\">Mileage<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"Lookup\">Lookup</span></span>",
            html,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 9 October 2026 (a.QDOS26092): a vehicle before its first MOT has no
    /// odometer reading for the lookup to fill, and the empty box says why
    /// rather than reading as a lookup that never ran. A figure staff enter
    /// replaces it.
    /// </summary>
    [Fact]
    public async Task AnEmptyMileageWithNoMotHistorySaysSo()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = NoMotHistoryEvidence() };
        var entered = await ReadOnlyVehicleSectionAsync(store);
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with { Mileage = new(null, null, null), MileageUnit = new(null, null, null) }
        };

        var empty = await ReadOnlyVehicleSectionAsync(store);

        Assert.Contains(CaseWorkspaceLabels.Vehicle.NoMotHistory, MileageCell(empty), StringComparison.Ordinal);
        Assert.Contains(
            "<span class=\"lbl\">Mileage<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"Lookup\">Lookup</span></span>",
            empty,
            StringComparison.Ordinal);
        Assert.Contains("42,000 mi", MileageCell(entered), StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.NoMotHistory, entered, StringComparison.Ordinal);
    }

    /// <summary>
    /// 4 December 2026 (#2429): a lookup whose estimate rests on a reading more
    /// than 18 months old names that reading's month in the empty Mileage box,
    /// with the Lookup tag, instead of filling a figure. A mileage entered
    /// replaces it.
    /// </summary>
    [Fact]
    public async Task AnOutdatedEstimateNamesTheLastReadingInsteadOfAFigure()
    {
        var readOn = new DateOnly(2021, 3, 29);
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = OutdatedEstimateEvidence() };
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with { Mileage = new(null, null, null), MileageUnit = new(null, null, null) }
        };

        var empty = await ReadOnlyVehicleSectionAsync(store);
        var entered = await ReadOnlyVehicleSectionAsync(
            new RecordingCaseDetailsStore { VehicleLookupEvidence = OutdatedEstimateEvidence() });

        Assert.Contains(
            CaseWorkspaceLabels.Vehicle.LastMotReading(readOn),
            MileageCell(empty),
            StringComparison.Ordinal);
        Assert.Contains(
            "<span class=\"lbl\">Mileage<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"Lookup\">Lookup</span></span>",
            empty,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            CaseWorkspaceLabels.Vehicle.LastMotReading(readOn),
            entered,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 4 December 2026: the Mileage box's hover title names the last MOT reading
    /// and the day of its test, whatever the box holds; the edit box carries it
    /// too, and a lookup with no reading to name carries none.
    /// </summary>
    [Fact]
    public async Task TheMileageBoxNamesTheLastMotReadingOnHover()
    {
        const string title = "title=\"Last MOT: 40,393 mi on 29 Mar 2021\" data-vehicle-mileage-read>";
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = OutdatedEstimateEvidence() };
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with { Mileage = new(null, null, null), MileageUnit = new(null, null, null) }
        };

        var empty = await ReadOnlyVehicleSectionAsync(store);
        var entered = await ReadOnlyVehicleSectionAsync(
            new RecordingCaseDetailsStore { VehicleLookupEvidence = OutdatedEstimateEvidence() });

        Assert.Contains(title, empty, StringComparison.Ordinal);
        Assert.Contains(title, entered, StringComparison.Ordinal);

        using var workspace = await EnterEditModeAsync(store, _ => { });
        var editing = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.Matches(
            "id=\"edit-mileage\"[^>]*title=\"Last MOT: 40,393 mi on 29 Mar 2021\"",
            editing);
    }

    /// <summary>
    /// With no MOT reading to name, the Mileage box carries no hover title.
    /// </summary>
    [Fact]
    public async Task AMileageBoxWithNoMotReadingCarriesNoTitle()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = NoMotHistoryEvidence() };
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with { Mileage = new(null, null, null), MileageUnit = new(null, null, null) }
        };

        var empty = await ReadOnlyVehicleSectionAsync(store);
        var entered = await ReadOnlyVehicleSectionAsync(
            new RecordingCaseDetailsStore { VehicleLookupEvidence = NoMotHistoryEvidence() });

        Assert.DoesNotContain("title=\"Last MOT", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("title=\"Last MOT", entered, StringComparison.Ordinal);
    }

    /// <summary>
    /// 4 December 2026: the hover title reads one whole mile count and the day
    /// of the test in short form.
    /// </summary>
    [Fact]
    public void TheLastMotTitleNamesTheReadingAndItsTestDay() =>
        Assert.Equal(
            "Last MOT: 40,393 mi on 29 Mar 2021",
            CaseWorkspaceLabels.Vehicle.LastMotTitle(40_393, new DateOnly(2021, 3, 29)));

    /// <summary>
    /// A lookup fills the fields the case left empty, so the values themselves
    /// are the lookup's answer and each says so.
    /// </summary>
    [Fact]
    public async Task LookupFilledValuesRenderWithLookupProvenance()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = LookupEvidence() };
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with
            {
                Make = LookedUp("Ford"),
                Model = LookedUp("Transit"),
                Year = LookedUp("2018")
            }
        };

        var html = await ReadOnlyVehicleSectionAsync(store);

        // Each cell's label line carries the lookup's text tag, the value box
        // only the value (the one tag system, 23 September 2026).
        const string lookupTag = "<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"Lookup\">Lookup</span>";
        foreach (var (label, value) in new[] { ("Make", "Ford"), ("Model", "Transit"), ("Year", "2018") })
        {
            Assert.Matches(
                "<span class=\"lbl\">" + label + Regex.Escape(lookupTag) + "</span>\\s*<div class=\"fv\">" + value + "</div>",
                html);
        }
        Assert.DoesNotContain("class=\"prov\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The mileage source follows the figure and is never picked (operator, 12
    /// October 2026): a looked-up figure reads Lookup, in edit mode as well,
    /// and a figure staff typed reads Custom. The cell carries the words the
    /// script swaps in as soon as the box is edited.
    /// </summary>
    [Fact]
    public async Task TheMileageSourceFollowsTheFigure()
    {
        var lookupStore = new RecordingCaseDetailsStore { VehicleLookupEvidence = LookupEvidence() };
        var data = await lookupStore.GetAsync(lookupStore.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        lookupStore.DataOverride = data with
        {
            Vehicle = data.Vehicle with { Mileage = LookedUp(49_089L) }
        };
        using var lookupWorkspace = await EnterEditModeAsync(lookupStore, _ => { });

        var lookupHtml = await GetHtmlAsync(
            lookupWorkspace.Client,
            $"/Cases/{lookupStore.CaseId:D}?section=vehicle");

        Assert.Contains("name=\"vehicleMileage\"", lookupHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("vehicleMileageSource", lookupHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("edit-mileage-source", lookupHtml, StringComparison.Ordinal);
        Assert.Matches(
            "<div class=\"fc ro\" data-mileage-source data-mileage-opened=\"49089\"\\s+"
            + "data-source-word=\"Lookup\" data-custom-word=\"Custom\"",
            lookupHtml);
        Assert.Matches(
            "<span class=\"lbl\">Mileage source</span>\\s*<div class=\"fv\">Lookup</div>",
            lookupHtml);

        var staffStore = new RecordingCaseDetailsStore();
        var staffData = await staffStore.GetAsync(staffStore.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        staffStore.DataOverride = staffData with
        {
            Vehicle = staffData.Vehicle with
            {
                Mileage = new(
                    new(
                        52_000L,
                        CaseDataValueKind.Fact,
                        new(CaseDataSourceKind.StaffCorrection, "staff", "Staff edit", "case-edit", 1)),
                    null,
                    null)
            }
        };

        var staffHtml = await ReadOnlyVehicleSectionAsync(staffStore);

        Assert.Matches(
            "<span class=\"lbl\">Mileage source</span>\\s*<div class=\"fv\">Custom</div>",
            staffHtml);
    }

    /// <summary>
    /// A figure the lookup estimated from the MOT history reads Estimated in
    /// the Mileage source cell (operator, 16 October 2026); the Mileage box
    /// keeps its Lookup tag.
    /// </summary>
    [Fact]
    public async Task AnEstimatedFigureReadsEstimated()
    {
        var store = new RecordingCaseDetailsStore { VehicleLookupEvidence = LookupEvidence() };
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        store.DataOverride = data with
        {
            Vehicle = data.Vehicle with
            {
                Mileage = new(
                    new(
                        47_500L,
                        CaseDataValueKind.Fact,
                        new(
                            CaseDataSourceKind.VehicleLookup,
                            "estimated-observation",
                            "DVLA lookup",
                            MotMileageEstimationPolicy.MethodKey,
                            MotMileageEstimationPolicy.MethodVersion)),
                    null,
                    null)
            }
        };

        var html = await ReadOnlyVehicleSectionAsync(store);

        Assert.Matches(
            "<div class=\"fc ro\" data-mileage-source data-mileage-opened=\"47500\"\\s+"
            + $"data-source-word=\"{CaseWorkspaceLabels.Vehicle.MileageSourceEstimated}\"",
            html);
        Assert.Matches(
            $"<span class=\"lbl\">{CaseWorkspaceLabels.Vehicle.MileageSourceLabel}</span>\\s*"
            + $"<div class=\"fv\">{CaseWorkspaceLabels.Vehicle.MileageSourceEstimated}</div>",
            html);
        var lookup = OperatorLabels.SourceTagWord.Lookup.Word;
        Assert.Contains(
            $"<span class=\"lbl\">{CaseWorkspaceLabels.Vehicle.Mileage}<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"{lookup}\">{lookup}</span></span>",
            html,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The history check is prose about the vehicle, not one of its facts, so
    /// it is titled and read as its own area rather than a row in the grid.
    /// </summary>
    [Fact]
    public async Task VehicleHistoryIsItsOwnLabelledArea()
    {
        var store = new RecordingCaseDetailsStore();

        var readOnly = await ReadOnlyVehicleSectionAsync(store);

        Assert.Contains("data-vehicle-history>", readOnly, StringComparison.Ordinal);
        Assert.Contains("<h3>Vehicle history", readOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"edit-vehicle-history\"", readOnly, StringComparison.Ordinal);

        using var workspace = await EnterEditModeAsync(store, _ => { });
        var editing = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.Contains("data-vehicle-history>", editing, StringComparison.Ordinal);
        Assert.Contains("<h3>Vehicle history", editing, StringComparison.Ordinal);
        // The Engineer fields on Vehicle join the edit session in Not ready.
        Assert.Contains("id=\"edit-vehicle-condition\"", editing, StringComparison.Ordinal);
        Assert.Contains("id=\"edit-vehicle-history\"", editing, StringComparison.Ordinal);
    }

    /// <summary>
    /// A host without Experian connected still names it where its control
    /// would sit (operator decisions D7/D22): the Vehicle history sub-panel's
    /// `.rt` line says Experian is not connected, with no button, no handler
    /// and no <c>data-condition</c> tooltip behind it.
    /// </summary>
    [Fact]
    public async Task WithoutExperianConnectedTheSeamIsNamedWithNoHandler()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");
        var seam = ExperianSeam(html);

        // Said once, on the Vehicle history sub-panel; the section head carries no pill (v36 item K, 9 October 2026).
        Assert.DoesNotContain("data-vehicle-experian-seam", html, StringComparison.Ordinal);
        Assert.Contains("class=\"rt\"", seam, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.ExperianSeamCondition, seam, StringComparison.Ordinal);
        Assert.DoesNotContain("<button", seam, StringComparison.Ordinal);
        Assert.DoesNotContain("data-condition", seam, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=RunExperianCheck", html, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.RunExperianCheck, html, StringComparison.Ordinal);
    }

    /// <summary>
    /// With Experian connected, Run Experian check stands on the
    /// Vehicle history sub-panel while its text is editable and there is a
    /// registration to check; reading, the area carries neither the
    /// button nor the not-connected line.
    /// </summary>
    [Fact]
    public async Task AConnectedExperianOffersTheCheckOnlyWhileTheHistoryIsEditable()
    {
        var store = new RecordingCaseDetailsStore();
        static void Connect(IServiceCollection services) =>
            services.AddSingleton<IVehicleHistoryCheckProvider>(new ScriptedHistoryCheck(VehicleHistoryCheckResult.Found([])));

        var readOnly = await ReadOnlyVehicleSectionAsync(store, Connect);
        Assert.DoesNotContain("handler=RunExperianCheck", readOnly, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.RunExperianCheck, readOnly, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.CaseWorkspace.ExperianSeamCondition, readOnly, StringComparison.Ordinal);

        using var workspace = await EnterEditModeAsync(store, Connect);
        var editing = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");
        var seam = ExperianSeam(editing);

        Assert.Contains("<button type=\"submit\" form=\"vehicle-experian-check\"", seam, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Vehicle.RunExperianCheck, seam, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.CaseWorkspace.ExperianSeamCondition, editing, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(editing, $"/Cases/{store.CaseId:D}/Vehicle?handler=RunExperianCheck"));
        var form = ExperianCheckForm(editing);
        Assert.Contains("id=\"vehicle-experian-check\"", form, StringComparison.Ordinal);
        Assert.Contains("name=\"registration\" value=\"AB12CDE\"", form, StringComparison.Ordinal);
        Assert.Contains($"name=\"editLeaseToken\" value=\"{store.LeaseToken}\"", form, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutARegistrationThereIsNoExperianCheck()
    {
        var store = new RecordingCaseDetailsStore { OmitVehicleValues = true };
        using var workspace = await EnterEditModeAsync(store, services =>
            services.AddSingleton<IVehicleHistoryCheckProvider>(new ScriptedHistoryCheck(VehicleHistoryCheckResult.Found([]))));

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.DoesNotContain("handler=RunExperianCheck", html, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.RunExperianCheck, html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Run Experian check replaces the Vehicle history text with Experian's
    /// wording through one assessment save under the editor's lease.
    /// </summary>
    [Fact]
    public async Task RunExperianCheckRecordsTheWordingAsTheVehicleHistory()
    {
        var store = new RecordingCaseDetailsStore();
        var assessments = new RecordingAssessmentSaves();
        using var workspace = await EnterEditModeAsync(store, services => ConnectExperian(
            services, store, assessments, new ScriptedHistoryCheck(VehicleHistoryCheckResult.Found(
                [new("CAT S STRUCTURAL DAMAGE", "NOT STOLEN", new DateOnly(2021, 3, 12))]))));

        using var checkedResponse = await workspace.PostAsync(
            "Vehicle?handler=RunExperianCheck",
            workspace.MutationForm("experian-check", "unused", ("registration", "AB12CDE")));

        AssertPrg(checkedResponse, store.CaseId, "?section=vehicle");
        var save = Assert.Single(assessments.Saves);
        AssertClaimant(workspace, save.Actor);
        Assert.Equal(store.CaseVersion, save.ExpectedVersion);
        Assert.Equal(store.LeaseToken, save.EditLeaseToken);
        Assert.Equal("experian-check", save.OperationKey);
        Assert.Equal(RunVehicleHistoryCheck.Reason, save.Reason);
        Assert.Equal(
            VehicleHistoryCheckNarrative.FoundLead
            + "\nAn entry exists on the MIAFTR register: Cat S Structural Damage - Not Stolen - loss dated 12/03/2021.",
            Assert.Single(save.Fields, field => field.Key == AssessmentVocabulary.HistoryCheck).Value);
    }

    /// <summary>A vehicle Experian does not hold says so as information and writes nothing.</summary>
    [Fact]
    public async Task AVehicleExperianDoesNotHoldIsStatedAndNothingIsWritten()
    {
        var store = new RecordingCaseDetailsStore();
        var assessments = new RecordingAssessmentSaves();
        using var workspace = await EnterEditModeAsync(store, services => ConnectExperian(
            services, store, assessments, new ScriptedHistoryCheck(VehicleHistoryCheckResult.NotFound)));

        using var checkedResponse = await workspace.PostAsync(
            "Vehicle?handler=RunExperianCheck",
            workspace.MutationForm("experian-not-found", "unused", ("registration", "AB12CDE")));

        AssertPrg(checkedResponse, store.CaseId, "?section=vehicle");
        Assert.Empty(assessments.Saves);
        var html = await workspace.GetWorkspaceAsync();
        Assert.Contains(
            System.Net.WebUtility.HtmlEncode(CaseWorkspaceLabels.Vehicle.ExperianNoVehicleData),
            html,
            StringComparison.Ordinal);
    }

    /// <summary>A check Experian could not answer says it is unavailable and writes nothing.</summary>
    [Fact]
    public async Task AnUnavailableCheckSaysSoAndNothingIsWritten()
    {
        var store = new RecordingCaseDetailsStore();
        var assessments = new RecordingAssessmentSaves();
        using var workspace = await EnterEditModeAsync(store, services => ConnectExperian(
            services, store, assessments, new ScriptedHistoryCheck(null)));

        using var checkedResponse = await workspace.PostAsync(
            "Vehicle?handler=RunExperianCheck",
            workspace.MutationForm("experian-unavailable", "unused", ("registration", "AB12CDE")));

        AssertPrg(checkedResponse, store.CaseId, "?section=vehicle");
        Assert.Empty(assessments.Saves);
        var html = await workspace.GetWorkspaceAsync();
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Contains(
            System.Net.WebUtility.HtmlEncode(CaseWorkspaceLabels.Vehicle.ExperianCheckUnavailable),
            html,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The lookup needs a registration to search on. Without one the control is
    /// absent (v26: never disabled with a tooltip), and the head's lookup line
    /// still says what the lookup has done — nothing yet.
    /// </summary>
    [Fact]
    public async Task RefreshControlsStateTheirConditionWhenNoRegistrationIsRecorded()
    {
        var store = new RecordingCaseDetailsStore { OmitVehicleValues = true };
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.DoesNotContain("handler=RequestVehicleLookup", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-vehicle-lookup>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-condition", html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.VehicleLookup.NotYetLookedUp, LookupLine(html), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LookupUsesAnAcceptedFactButNeverARegistrationSuggestion()
    {
        var acceptedStore = new RecordingCaseDetailsStore();
        var acceptedData = await acceptedStore.GetAsync(acceptedStore.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        var acceptedRegistration = acceptedData.Vehicle.Registration.Confirmed
            ?? throw new InvalidOperationException("The vehicle fixture has no confirmed registration.");
        acceptedStore.DataOverride = acceptedData with
        {
            Vehicle = acceptedData.Vehicle with
            {
                Registration = new(acceptedRegistration with
                {
                    Kind = CaseDataValueKind.Fact,
                    ConfirmedByActor = null,
                    ConfirmedAtUtc = null
                }, null, null)
            }
        };
        using var acceptedWorkspace = await EnterEditModeAsync(acceptedStore, _ => { });

        var acceptedHtml = await GetHtmlAsync(
            acceptedWorkspace.Client,
            $"/Cases/{acceptedStore.CaseId:D}?section=vehicle");
        var acceptedLookup = LookupForm(acceptedHtml);

        Assert.Contains("name=\"registration\" value=\"AB12CDE\"", acceptedLookup, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled", acceptedLookup, StringComparison.Ordinal);

        var suggestedStore = new RecordingCaseDetailsStore();
        var suggestedData = await suggestedStore.GetAsync(suggestedStore.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The vehicle fixture did not return case data.");
        suggestedStore.DataOverride = suggestedData with
        {
            Vehicle = suggestedData.Vehicle with
            {
                Registration = new(
                    null,
                    suggestedData.Vehicle.Registration.Confirmed! with
                    {
                        Kind = CaseDataValueKind.Suggestion,
                        ConfirmedByActor = null,
                        ConfirmedAtUtc = null
                    },
                    null)
            }
        };
        using var suggestedWorkspace = await EnterEditModeAsync(suggestedStore, _ => { });

        var suggestedHtml = await GetHtmlAsync(
            suggestedWorkspace.Client,
            $"/Cases/{suggestedStore.CaseId:D}?section=vehicle");
        // v26: a suggestion is not a registration to search on, and a lookup
        // that cannot run is absent rather than disabled.
        Assert.DoesNotContain("handler=RequestVehicleLookup", suggestedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"registration\" value=\"AB12CDE\"", suggestedHtml, StringComparison.Ordinal);
    }

    /// <summary>
    /// `.gated::after` renders `attr(data-condition)` with no
    /// `[data-condition]` guard, so a gate whose condition is absent paints an
    /// empty pill. No state of the workspace may render one — including the
    /// state where the gated control is enabled and there is no condition left
    /// to state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoWorkspaceGateEverRendersAnEmptyCondition(bool canOpenAssessment)
    {
        // The page takes the assessment's access from the Case's state; Held
        // is one it cannot open.
        var store = new RecordingCaseDetailsStore
        {
            State = canOpenAssessment ? CaseLifecycleState.NotReady : CaseLifecycleState.Held
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseVehicleSection>(services, store);
                Substitute<IGetCaseValuationSection>(services, store);
                Substitute<IGetCaseNotesSection>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        foreach (var section in new[] { string.Empty, "?section=vehicle", "?section=files", "?section=inspection", "?section=notes" })
        {
            var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}{section}");
            Assert.DoesNotContain("data-condition=\"\"", html, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// WP8: read mode says what the lookup did. A live Case recorded
    /// <c>not_found</c> for its registration and the section drew nothing at
    /// all — a failed, not-found or throttled outcome fills no field and
    /// rendered nowhere — so the operator concluded no lookup had ever run.
    /// The outcome line is what tells them otherwise.
    /// </summary>
    [Fact]
    public async Task ReadModeStatesTheLookupOutcome()
    {
        var recordedAtUtc = new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);
        var store = new RecordingCaseDetailsStore
        {
            VehicleLookupEvidence = NotFoundEvidence(recordedAtUtc)
        };

        var html = await ReadOnlyVehicleSectionAsync(store);

        // v26: the head's one lookup line, with no row title.
        Assert.Contains(
            $"Not found for AB12CDE ({OperatorLabels.OfficeTime(recordedAtUtc)})",
            LookupLine(html),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            OperatorLabels.VehicleLookup.NotYetLookedUp,
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain("handler=AcceptVehicleSuggestion", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A case with no recorded lookup at all says exactly that, rather than
    /// leaving the section silent.
    /// </summary>
    [Fact]
    public async Task ACaseWithNoRecordedLookupSaysSo()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=vehicle");

        Assert.Contains(
            OperatorLabels.VehicleLookup.NotYetLookedUp,
            html,
            StringComparison.Ordinal);
    }

    /// <summary>The case's vehicle section as an operator without the lease sees it.</summary>
    private static async Task<string> ReadOnlyVehicleSectionAsync(
        RecordingCaseDetailsStore store,
        Action<IServiceCollection>? substitutePorts = null)
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var readOnlyFactory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseVehicleSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
                substitutePorts?.Invoke(services);
            }));
        using var readOnlyClient = readOnlyFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        return await GetHtmlAsync(readOnlyClient, $"/Cases/{store.CaseId:D}?section=vehicle");
    }

    /// <summary>A field the DVLA and MOT lookup filled, as the fill records it.</summary>
    private static CaseField<T> LookedUp<T>(T value)
        where T : notnull =>
        new(
            new(
                value,
                CaseDataValueKind.Fact,
                new(
                    CaseDataSourceKind.VehicleLookup,
                    "latest-observation",
                    "DVLA lookup",
                    "vehicle-lookup",
                    1)),
            null,
            null);

    /// <summary>One recorded lookup that answered "no such vehicle".</summary>
    private static CaseVehicleEvidence NotFoundEvidence(DateTimeOffset recordedAtUtc)
    {
        var caseId = Guid.NewGuid();
        VehicleLookupObservation notFound = new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            caseId,
            1,
            VehicleLookupOutcome.NotFound,
            "AB12CDE",
            new("dvla-ves+dvsa-mot-history", "1", "response-1", recordedAtUtc, null, null),
            null,
            [],
            null,
            null,
            null,
            recordedAtUtc);
        return new(caseId, null, notFound, [notFound]);
    }

    /// <summary>DVSA's answer for a vehicle that has not had its first MOT.</summary>
    private static CaseVehicleEvidence NoMotHistoryEvidence()
    {
        var caseId = Guid.NewGuid();
        var recordedAtUtc = new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);
        VehicleLookupObservation answered = new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            caseId,
            1,
            VehicleLookupOutcome.Current,
            "AB12CDE",
            new("dvla-ves+dvsa-mot-history", "1", "response-1", recordedAtUtc, null, null),
            new("Ford", "Transit", 2030, null, "Diesel"),
            [],
            null,
            null,
            null,
            recordedAtUtc);
        return new(caseId, null, answered, [answered]);
    }

    /// <summary>
    /// DVSA's history for AB12CDE whose last reading is March 2021, looked up on
    /// 4 December 2026: an estimate carried more than 18 months past the reading
    /// it projects from (#2429).
    /// </summary>
    private static CaseVehicleEvidence OutdatedEstimateEvidence()
    {
        var caseId = Guid.NewGuid();
        var recordedAtUtc = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
        MotTestObservation[] history =
        [
            new(new DateOnly(2018, 3, 29), "PASSED", null, 22_000, VehicleMileageUnit.Miles),
            new(new DateOnly(2019, 3, 29), "PASSED", null, 28_000, VehicleMileageUnit.Miles),
            new(new DateOnly(2020, 3, 29), "PASSED", null, 34_000, VehicleMileageUnit.Miles),
            new(new DateOnly(2021, 3, 29), "PASSED", null, 40_393, VehicleMileageUnit.Miles)
        ];
        VehicleLookupObservation answered = new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            caseId,
            1,
            VehicleLookupOutcome.Current,
            "AB12CDE",
            new("dvla-ves+dvsa-mot-history", "1", "response-1", recordedAtUtc, null, null),
            new("Ford", "Transit", 2017, null, "Diesel"),
            history,
            null,
            MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 12, 4)),
            null,
            recordedAtUtc);
        return new(caseId, null, answered, [answered]);
    }

    /// <summary>The Experian seam: the Vehicle history sub-panel's `.rt` line and its text (v36 item K).</summary>
    private static string ExperianSeam(string html)
    {
        var panel = html.IndexOf("data-vehicle-history", StringComparison.Ordinal);
        Assert.True(panel >= 0, "The Vehicle history sub-panel is not rendered.");
        var marker = html.IndexOf("class=\"rt\"", panel, StringComparison.Ordinal);
        Assert.True(marker >= 0, "The Experian seam is not rendered.");
        var start = html.LastIndexOf('<', marker);
        var end = html.IndexOf("</span>", marker, StringComparison.Ordinal);
        Assert.True(end > start, "The Experian seam is not closed.");
        return html[start..end];
    }

    /// <summary>The head's one lookup line (v26): what the latest lookup did.</summary>
    private static string LookupLine(string html)
    {
        var marker = html.IndexOf("data-vehicle-lookup-line>", StringComparison.Ordinal);
        Assert.True(marker >= 0, "The lookup line is not rendered.");
        var end = html.IndexOf("</span>", marker, StringComparison.Ordinal);
        Assert.True(end > marker, "The lookup line is not closed.");
        return html[marker..end];
    }

    /// <summary>The v26 mileage read cell, with its provenance tag.</summary>
    private static string MileageCell(string html)
    {
        var marker = html.IndexOf("data-vehicle-mileage-read>", StringComparison.Ordinal);
        Assert.True(marker >= 0, "The mileage cell is not rendered.");
        var end = html.IndexOf("</div>", marker, StringComparison.Ordinal);
        Assert.True(end > marker, "The mileage cell is not closed.");
        return html[marker..end];
    }

    private static string LookupForm(string html)
    {
        const string handler = "handler=RequestVehicleLookup";
        var start = html.IndexOf(handler, StringComparison.Ordinal);
        Assert.True(start >= 0, "The vehicle lookup form must render in edit mode.");
        start = html.LastIndexOf("<form", start, StringComparison.Ordinal);
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The vehicle lookup form must close.");
        return html[start..(end + "</form>".Length)];
    }

    /// <summary>The Run Experian check form, which stands beside its heading button.</summary>
    private static string ExperianCheckForm(string html)
    {
        var start = html.IndexOf("data-vehicle-experian-check", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Experian check form must render.");
        start = html.LastIndexOf("<form", start, StringComparison.Ordinal);
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Experian check form must close.");
        return html[start..(end + "</form>".Length)];
    }

    /// <summary>
    /// Experian connected with a scripted answer, the check reading the
    /// fixture's registration and recording its one save.
    /// </summary>
    private static void ConnectExperian(
        IServiceCollection services,
        RecordingCaseDetailsStore store,
        RecordingAssessmentSaves assessments,
        ScriptedHistoryCheck provider)
    {
        services.AddSingleton<IVehicleHistoryCheckProvider>(provider);
        services.AddScoped(_ => new RunVehicleHistoryCheck([provider], store, new SaveAssessment(assessments)));
    }

    /// <summary>A scripted Experian answer; none is a check that could not answer.</summary>
    private sealed class ScriptedHistoryCheck(VehicleHistoryCheckResult? result) : IVehicleHistoryCheckProvider
    {
        public Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken) =>
            result is null
                ? throw new VehicleHistoryCheckUnavailableException()
                : Task.FromResult(result);
    }

    private sealed class RecordingAssessmentSaves : ICaseAssessmentStore
    {
        public List<SaveAssessmentRequest> Saves { get; } = [];

        public Task<CaseAssessmentProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseAssessmentProjection> SaveAsync(SaveAssessmentRequest request, CancellationToken cancellationToken)
        {
            Saves.Add(request);
            return Task.FromResult(new CaseAssessmentProjection(
                request.CaseId,
                "CASE-1",
                request.ExpectedVersion + 1,
                CaseLifecycleState.Review,
                null,
                [.. request.Fields.Select(item => new AssessmentFieldValue(
                    item.Key, item.Value!, request.Actor.Kind, request.Actor.SubjectId, DateTimeOffset.UnixEpoch))],
                [],
                new(null, null, null, null, null, null, "tbc", null, new DateOnly(2026, 9, 21), null, null, null, null)));
        }
    }

    private static int CountOccurrences(string html, string value)
    {
        var count = 0;
        var index = html.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = html.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }

    /// <summary>
    /// Two recorded lookups on the documented estate's registration: one that
    /// answered, and one the provider refused.
    /// </summary>
    private static CaseVehicleEvidence LookupEvidence()
    {
        var caseId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var recordedAtUtc = new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);
        VehicleLookupObservation answered = new(
            Guid.NewGuid(),
            workItemId,
            caseId,
            2,
            VehicleLookupOutcome.Current,
            "AB12CDE",
            new("dvla", "1", "response-1", recordedAtUtc, null, null),
            new("Ford", "Transit", 2018, 1998, "Diesel"),
            [],
            new(43_210, VehicleMileageUnit.Miles, new(2031, 2, 1), "latest-mot-observation", 2, 1),
            null,
            null,
            recordedAtUtc);
        VehicleLookupObservation refused = new(
            Guid.NewGuid(),
            workItemId,
            caseId,
            1,
            VehicleLookupOutcome.NotFound,
            "AB12CDE",
            new("dvla", "1", "response-0", recordedAtUtc.AddHours(-1), null, null),
            null,
            [],
            null,
            null,
            new("rate_limited", Retryable: true),
            recordedAtUtc.AddHours(-1));
        return new(caseId, null, answered, [answered, refused]);
    }


}
