using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Phase 5b, the five Case record gaps and the first-paint preferences:
/// Notes from client, the claim source chosen in Overview, the Settlement
/// decisions, the valuation commentary text, the vehicle's VIN / type / body, and the rail, layout and
/// folded panels painted by the server from their cookies. Issue #834 adds
/// the editors for report facts that had no writer (the transmission in the
/// Vehicle section, the airbags beside the belts and an unroadworthy
/// vehicle's temporary repairs in the Decisions) and the facts only the
/// DVLA/DVSA lookup records, which read Lookup and never edit.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseRecordFieldsWebTests
{
    // v43 (operator, 2 November 2026): the Case and Claim source cards, then the
    // Principal's notes in their own panel; no Case contact and no Notes from client.
    [Fact]
    public async Task CaseDetailsHoldTheCaseAndClaimSourceCardsThenThePrincipalNotes()
    {
        var store = new RecordingCaseDetailsStore
        {
            RecordNotes = new("Report by e-mail only.", "Call before attendance.")
        };
        var reading = OverviewPanel(await ReadCaseAsync(store));
        Assert.Equal(
            ["Case", CaseWorkspaceLabels.Frame.ClaimSource, "Principal"],
            Regex.Matches(reading, "<h3>(?<name>[^<]+)<").Select(match => match.Groups["name"].Value.Trim()).ToArray());
        var claimSource = Between(reading, "data-collapse=\"case.overview.claim-source\"", "data-collapse=\"case.overview.principal-notes\"");
        var principal = Between(reading, "data-collapse=\"case.overview.principal-notes\"", "data-accident-band");
        var accident = reading[reading.IndexOf("data-accident-band", StringComparison.Ordinal)..];
        Assert.Contains("Call before attendance.", claimSource, StringComparison.Ordinal);
        Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(CaseWorkspaceLabels.Frame.ClaimSourceNotesThisCase), claimSource, StringComparison.Ordinal);
        Assert.Contains("Report by e-mail only.", principal, StringComparison.Ordinal);
        Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(CaseWorkspaceLabels.Frame.PrincipalNotesThisCase), principal, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Frame.ClaimSourceNotes, principal, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(accident, "class=\"fc[ \"]"));
        foreach (var gone in new[] { "Case contact", "case.overview.contact", "Notes from client", "data-client-notes", "data-notes-band" })
        {
            Assert.DoesNotContain(gone, reading, StringComparison.Ordinal);
        }

        var ports = new RecordGapPorts(store);
        using var workspace = await EnterEditModeAsync(store, ports.Register);
        var editing = OverviewPanel(await workspace.GetWorkspaceAsync());
        Assert.Contains("name=\"claimSourceNotes\"", Between(editing, "data-collapse=\"case.overview.claim-source\"", "data-collapse=\"case.overview.principal-notes\""), StringComparison.Ordinal);
        Assert.Contains("name=\"principalNotes\"", Between(editing, "data-collapse=\"case.overview.principal-notes\"", "data-accident-band"), StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"contactName\"", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"clientNotes\"", editing, StringComparison.Ordinal);

        using var response = await SaveAsync(
            workspace, ("principalNotes", "Copy the handler."), ("claimSourceNotes", "Prefers mornings."));

        AssertPrg(response, store.CaseId);
        var overview = Assert.Single(store.Saves).Overview!;
        Assert.Equal("Copy the handler.", overview.PrincipalNotes);
        Assert.Equal("Prefers mornings.", overview.ClaimSourceNotes);
    }

    /// <summary>
    /// In hire sits in Claim beside the VAT fields: Not told, Yes or No, read
    /// without a source tag, a select in the edit session, and one value in the
    /// Case save.
    /// </summary>
    [Fact]
    public async Task InHireIsSetInTheClaimSectionAndSavedWithTheCase()
    {
        var store = new RecordingCaseDetailsStore();
        store.DataOverride = (await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None))! with
        {
            Workspace = new CaseWorkspaceData(null, null, null, null, null, null, null, InHire: true)
        };
        var ports = new RecordGapPorts(store);
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var html = await workspace.GetWorkspaceAsync();
        var claim = Between(html, "id=\"section-claim\"", "id=\"section-settlement\"");
        Assert.Contains($"data-field=\"{CaseDataFieldNames.InHire}\"", claim, StringComparison.Ordinal);
        Assert.Contains("<label for=\"f-in-hire\">In hire</label>", claim, StringComparison.Ordinal);
        Assert.Contains("<div class=\"fv\">Yes</div>", claim, StringComparison.Ordinal);
        var select = Regex.Match(claim, "<select id=\"f-in-hire\"[^>]*name=\"inHire\"[^>]*form=\"case-edit-form\">.*?</select>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(select);
        Assert.Matches("<option value=\"true\" selected=\"selected\">Yes</option>", select);
        Assert.Contains("<option value=\"\">Not told</option>", select, StringComparison.Ordinal);
        Assert.Contains("<option value=\"false\">No</option>", select, StringComparison.Ordinal);
        var vatName = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.SettlementClaimantVatRegistered);
        Assert.InRange(claim.IndexOf("id=\"f-in-hire\"", StringComparison.Ordinal), claim.IndexOf($"name=\"{vatName}\"", StringComparison.Ordinal), claim.Length);

        using var response = await SaveAsync(workspace, ("inHire", "false"));

        AssertPrg(response, store.CaseId);
        Assert.False(Assert.Single(store.Saves).Overview!.InHire);
    }

    /// <summary>
    /// The third party insurer is filled by intake alone (operator, 4 December
    /// 2026): a value in the Claim section in and out of edit mode, tagged as
    /// extracted, with no control a save could post.
    /// </summary>
    [Fact]
    public async Task ThirdPartyInsurerIsShownInClaimWithoutAControl()
    {
        var store = new RecordingCaseDetailsStore();
        var data = (await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None))!;
        store.DataOverride = data with
        {
            Claim = data.Claim with
            {
                ThirdPartyInsurer = new(
                    new(
                        ThirdPartyInsurers.Hastings,
                        CaseDataValueKind.Fact,
                        new(CaseDataSourceKind.IntakeEvidence, "receipt", "instruction", "policy", 1)),
                    null,
                    null)
            }
        };
        var ports = new RecordGapPorts(store);
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var claim = Between(await workspace.GetWorkspaceAsync(), "id=\"section-claim\"", "id=\"section-settlement\"");

        var cell = Regex.Match(
            claim,
            $"<div class=\"fc ro\" data-field=\"{CaseDataFieldNames.ThirdPartyInsurer}\">.*?</div></div>",
            RegexOptions.Singleline).Value;
        Assert.Contains(CaseWorkspaceLabels.Frame.ThirdPartyInsurer, cell, StringComparison.Ordinal);
        Assert.Contains($"<div class=\"fv\">{ThirdPartyInsurers.Hastings}</div>", cell, StringComparison.Ordinal);
        Assert.Contains("src-tag", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("<input", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("<select", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"thirdPartyInsurer\"", claim, StringComparison.OrdinalIgnoreCase);
    }

    private static string Between(string html, string from, string to)
    {
        var start = html.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{from} must render.");
        var end = html.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(end > start, $"{to} must follow {from}.");
        return html[start..end];
    }

    [Fact]
    public async Task TheClaimSourceIsChosenFromActiveRecordsAndCopiedOntoTheCase()
    {
        var store = new RecordingCaseDetailsStore();
        var ports = new RecordGapPorts(store);
        var source = new ContactChoice(
            Guid.NewGuid(), "Acme Claims", ContactRole.ClaimSource, 4, "claims@acme.example",
            "0113 000 0000", null, null, "Quote the Acme reference.");
        ports.ClaimSources.Add(source);
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var editing = WebUtility.HtmlDecode(OverviewPanel(await workspace.GetWorkspaceAsync()));
        Assert.Contains("name=\"claimSourceId\" form=\"case-edit-form\" data-claim-source-select", editing, StringComparison.Ordinal);
        Assert.Matches(
            $"<option value=\"{source.OrganizationId:D}\" data-notes=\"Quote the Acme reference.\" data-contact-phone=\"0113 000 0000\" data-contact-email=\"claims@acme.example\">Acme Claims</option>",
            editing);
        Assert.Contains("data-record-notes-slot=\"claim-source\" hidden", editing, StringComparison.Ordinal);

        using (var chosen = await SaveAsync(workspace, ("claimSourceId", source.OrganizationId.ToString("D"))))
        {
            AssertPrg(chosen, store.CaseId);
        }
        var snapshot = Assert.Single(store.Saves).Overview!.ClaimSource;
        Assert.Equal(new CaseWorkspaceClaimSource(
            source.OrganizationId, 4, "Acme Claims", null, "0113 000 0000", "claims@acme.example"), snapshot);

        using (var none = await SaveAsync(workspace, ("claimSourceId", string.Empty)))
        {
            AssertPrg(none, store.CaseId);
        }
        Assert.Null(store.Saves[^1].Overview!.ClaimSource);

        using var refused = await SaveAsync(workspace, ("claimSourceId", Guid.NewGuid().ToString("D")));
        Assert.Equal(2, store.Saves.Count);
    }

    /// <summary>
    /// Every save carries the Repairer select back. The link the Case already
    /// holds is not linked again: the copy the Case took keeps its version
    /// whatever the directory record says now, and the name and
    /// address typed are saved as the Case's own.
    /// </summary>
    [Fact]
    public async Task TheRepairerLinkTheCaseHoldsIsCarriedBackAndNotCopiedAgain()
    {
        var linkId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            Repairer = new(linkId, 3, "Kingsway Accident Repair"),
            RepairerName = "Kingsway Accident Repair",
            RepairerAddress = "12 Kingsway, Leeds LS1 1AA"
        };
        var ports = new RecordGapPorts(store);
        // The directory record has moved on since the Case copied it.
        ports.Repairers.Add(new ContactChoice(
            linkId, "Kingsway Bodyshop Ltd", ContactRole.Repairer, 7, null, null, "1 New Road, Leeds LS2 2BB", "LS2 2BB", null));
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            ports.Register(services);
            Substitute<Pegasus.Core.Address.IInspectionAddressChoicesQueries>(services, store);
        });

        using (var kept = await SaveAsync(
            workspace,
            ("repairerDirectoryId", linkId.ToString("D")),
            ("repairerName", "Kingsway Accident Repair (Leeds)"),
            ("repairerAddress", "14 Kingsway, Leeds LS1 1AA")))
        {
            AssertPrg(kept, store.CaseId);
        }

        var overview = Assert.Single(store.Saves).Overview!;
        Assert.Equal(new CaseWorkspaceRepairer(linkId, 3, "Kingsway Accident Repair (Leeds)"), overview.Repairer);
        Assert.Equal("14 Kingsway, Leeds LS1 1AA", overview.RepairerAddress);

        using (var unlinked = await SaveAsync(
            workspace, ("repairerDirectoryId", string.Empty), ("repairerName", "Kingsway Accident Repair")))
        {
            AssertPrg(unlinked, store.CaseId);
        }
        Assert.Null(store.Saves[^1].Overview!.Repairer!.DirectoryOrganizationId);
    }

    /// <summary>
    /// A linked Repairer whose directory record is no longer active is still
    /// this Case's link. The select draws it as its own option, so a save
    /// carries it back; it used to draw Not linked, and any save unlinked it.
    /// </summary>
    [Fact]
    public async Task ARepairerLinkNoLongerActiveKeepsItsOptionAndSurvivesASave()
    {
        var linkId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            Repairer = new(linkId, 3, "Kingsway Accident Repair"),
            RepairerName = "Kingsway Accident Repair",
            RepairerAddress = "12 Kingsway, Leeds LS1 1AA"
        };
        var ports = new RecordGapPorts(store);
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            ports.Register(services);
            Substitute<Pegasus.Core.Address.IInspectionAddressChoicesQueries>(services, store);
        });

        var editing = WebUtility.HtmlDecode(InspectionPanel(await workspace.GetWorkspaceAsync()));
        Assert.Contains(
            $"<option value=\"{linkId:D}\" selected=\"selected\">Kingsway Accident Repair</option>",
            editing,
            StringComparison.Ordinal);

        using (var kept = await SaveAsync(
            workspace,
            ("repairerDirectoryId", linkId.ToString("D")),
            ("repairerName", "Kingsway Accident Repair"),
            ("repairerAddress", "12 Kingsway, Leeds LS1 1AA")))
        {
            AssertPrg(kept, store.CaseId);
        }

        Assert.Equal(
            new CaseWorkspaceRepairer(linkId, 3, "Kingsway Accident Repair"),
            Assert.Single(store.Saves).Overview!.Repairer);
    }

    /// <summary>
    /// The Due cell carries Overdue by the Work Centre's one rule: the persisted due instant at or before now, on an open
    /// Case only. The host clock is fixed at the instant the rows are
    /// measured from, so "at" is exact.
    /// </summary>
    [Theory]
    [InlineData("before", CaseLifecycleState.NotReady, -60, true)]
    [InlineData("at", CaseLifecycleState.NotReady, 0, true)]
    [InlineData("after", CaseLifecycleState.NotReady, 60, false)]
    [InlineData("none", CaseLifecycleState.NotReady, null, false)]
    [InlineData("held", CaseLifecycleState.Held, -60, true)]
    [InlineData("review", CaseLifecycleState.Review, -60, true)]
    [InlineData("engineer", CaseLifecycleState.ReportPreparation, -60, true)]
    [InlineData("sent", CaseLifecycleState.ReportSent, -60, false)]
    [InlineData("closed", CaseLifecycleState.PrincipalCancelled, -60, false)]
    public async Task TheDueCellCarriesOverdueByTheWorkCentresRule(
        string row, CaseLifecycleState state, int? minutesFromNow, bool overdue)
    {
        Assert.NotEmpty(row);
        var store = new RecordingCaseDetailsStore
        {
            State = state,
            SummaryDueAtUtc = minutesFromNow is { } minutes ? DueClock.AddMinutes(minutes) : null
        };

        var cell = DueCell(OverviewPanel(await ReadCaseAsync(
            store, services => Substitute<TimeProvider>(services, new FixedClock(DueClock)))));

        Assert.Contains("10 May 2031", cell, StringComparison.Ordinal);
        Assert.Equal(overdue, cell.Contains(OverdueChip, StringComparison.Ordinal));
        Assert.Equal(overdue, cell.Contains("fc--flag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheDueCellKeepsOverdueBesideItsControlWhileEditing()
    {
        var store = new RecordingCaseDetailsStore { SummaryDueAtUtc = DueClock.AddMinutes(-60) };
        var ports = new RecordGapPorts(store);
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            ports.Register(services);
            Substitute<TimeProvider>(services, new FixedClock(DueClock));
        });

        var cell = DueCell(OverviewPanel(await workspace.GetWorkspaceAsync()));

        var control = cell.IndexOf("id=\"f-due-by\"", StringComparison.Ordinal);
        Assert.True(control >= 0, "The Due control must render while editing.");
        Assert.True(cell.IndexOf(OverdueChip, StringComparison.Ordinal) > control);
    }

    [Fact]
    public async Task TheReportSectionEditsTheValuationCommentaryTextBesideItsSwitch()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            CaseState = CaseLifecycleState.ReportPreparation
        };
        var ports = new RecordGapPorts(store);
        ports.Staff(AssessmentVocabulary.ReportValuationCommentaryText, "Guide adjusted up for low mileage.");
        // The commentary's box is its Report wording row, drawn while the
        // report projects (v45 B, E).
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            ports.Register(services);
            Substitute<ICaseReportSnapshotSource>(
                services, new CaseReportWordingWebTests.ReadyReportSnapshots(store, currentEstimate: true));
        });

        var report = SectionHtml(await workspace.GetWorkspaceAsync(), "report");
        var name = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportValuationCommentaryText);
        Assert.Contains($"data-field=\"{AssessmentVocabulary.ReportValuationCommentaryText}\"", report, StringComparison.Ordinal);
        Assert.Matches(
            $"name=\"{Regex.Escape(name)}\" form=\"case-edit-form\"\\s+maxlength=\"4000\">Guide adjusted up for low mileage\\.</textarea>",
            report);

        using var response = await SaveAsync(workspace, (name, "Guide adjusted down for prior damage."));

        AssertPrg(response, store.CaseId);
        Assert.Equal(
            "Guide adjusted down for prior damage.",
            Assert.Single(store.Saves).Report!.AssessmentFields![AssessmentVocabulary.ReportValuationCommentaryText]);
    }

    [Fact]
    public async Task AuditOriginalReportFieldsPassTheCaseEditorAllowListAndPersist()
    {
        var store = new RecordingCaseDetailsStore
        {
            SummaryCaseType = CaseType.Audit,
            State = CaseLifecycleState.NotReady,
            CaseState = CaseLifecycleState.NotReady
        };
        var ports = new RecordGapPorts(store);
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var originalReport = SectionHtml(await workspace.GetWorkspaceAsync(), "original-report");
        var values = new[]
        {
            (AssessmentVocabulary.OriginalReportAssessor, "Northside Assessors"),
            (AssessmentVocabulary.OriginalReportDate, "2031-05-06"),
            (AssessmentVocabulary.OriginalReportRoadworthiness, "roadworthy"),
            (AssessmentVocabulary.OriginalReportOutcome, "repairable")
        };
        foreach (var (path, _) in values)
        {
            Assert.Contains(
                $"name=\"{CaseWorkspaceLabels.Editors.FormName(path)}\" form=\"case-edit-form\"",
                originalReport,
                StringComparison.Ordinal);
        }

        using var response = await SaveAsync(
            workspace,
            values.Select(item => (CaseWorkspaceLabels.Editors.FormName(item.Item1), item.Item2)).ToArray());

        AssertPrg(response, store.CaseId);
        var fields = Assert.Single(store.Saves).Settlement!.AssessmentFields!;
        Assert.Equal(4, fields.Count);
        foreach (var (path, value) in values)
        {
            Assert.Equal(value, fields[path]);
        }
    }

    [Fact]
    public async Task AnOriginalReportCellFilledFromTheFiledReportIsTaggedExtracted()
    {
        var store = new RecordingCaseDetailsStore
        {
            SummaryCaseType = CaseType.Audit,
            State = CaseLifecycleState.NotReady,
            CaseState = CaseLifecycleState.NotReady
        };
        var ports = new RecordGapPorts(store);
        ports.Fields.Add(new(
            AssessmentVocabulary.OriginalReportAssessor, "Laird Assessors", ActorKind.Automation,
            OriginalReportPrefillPolicy.RecorderId, DateTimeOffset.UnixEpoch));
        ports.Staff(AssessmentVocabulary.OriginalReportRoadworthiness, "roadworthy");
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var originalReport = SectionHtml(await workspace.GetWorkspaceAsync(), "original-report");

        string Cell(string path)
        {
            var start = originalReport.IndexOf($"data-field=\"{path}\"", StringComparison.Ordinal);
            Assert.True(start >= 0, path);
            var end = originalReport.IndexOf("data-field=\"", start + 1, StringComparison.Ordinal);
            return end < 0 ? originalReport[start..] : originalReport[start..end];
        }

        Assert.Contains("data-provenance-word=\"Extracted\"", Cell(AssessmentVocabulary.OriginalReportAssessor), StringComparison.Ordinal);
        Assert.Contains("Laird Assessors", Cell(AssessmentVocabulary.OriginalReportAssessor), StringComparison.Ordinal);
        Assert.DoesNotContain("data-provenance-word", Cell(AssessmentVocabulary.OriginalReportRoadworthiness), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForgedOriginalReportFieldIsRefusedOnANonAuditCase()
    {
        var store = new RecordingCaseDetailsStore
        {
            SummaryCaseType = CaseType.Inspection,
            State = CaseLifecycleState.NotReady,
            CaseState = CaseLifecycleState.NotReady
        };
        using var workspace = await EnterEditModeAsync(store, new RecordGapPorts(store).Register);

        using var response = await SaveAsync(
            workspace,
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.OriginalReportAssessor), "Forged"));

        AssertPrg(response, store.CaseId);
        Assert.Empty(store.Saves);
    }

    /// <summary>
    /// Report wording's settings hold all five report switches, and Valuation
    /// none (operator, 2 November 2026; v45). FAO The Court and Include
    /// statement of truth are ticked on a Case that never recorded them.
    /// Unticking them posts their hidden "false" alone, which
    /// the save records.
    /// </summary>
    [Fact]
    public async Task ReportWordingSettingsOwnAllFiveReportSwitches()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            CaseState = CaseLifecycleState.ReportPreparation
        };
        var ports = new RecordGapPorts(store);
        ports.Staff(AssessmentVocabulary.ReportDiscloseGuideSource, "true");
        ports.Staff(AssessmentVocabulary.ReportValuationCommentary, "true");
        ports.Staff(AssessmentVocabulary.ReportIncludeUnrelatedDamage, "true");
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var html = await workspace.GetWorkspaceAsync();
        var valuation = SectionHtml(html, "valuation");
        var report = SectionHtml(html, "report");

        Assert.DoesNotContain("data-report-switch", valuation, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-content", html, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(report, "data-wording-settings"));
        foreach (var path in new[]
        {
            AssessmentVocabulary.ReportDiscloseGuideSource,
            AssessmentVocabulary.ReportValuationCommentary,
            AssessmentVocabulary.ReportIncludeUnrelatedDamage,
            AssessmentVocabulary.ReportFaoTheCourt,
            AssessmentVocabulary.ReportIncludeStatementOfTruth
        })
        {
            Assert.Equal(1, Occurrences(report, $"data-report-switch=\"{path}\""));
            // The three recorded on, and the two that are on until recorded off.
            Assert.Contains("checked=\"checked\"", ReportSwitch(report, path), StringComparison.Ordinal);
        }

        using var response = await SaveAsync(
            workspace,
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportFaoTheCourt), "false"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.ReportIncludeStatementOfTruth), "false"));

        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves).Report!.AssessmentFields!;
        Assert.Equal("false", saved[AssessmentVocabulary.ReportFaoTheCourt]);
        Assert.Equal("false", saved[AssessmentVocabulary.ReportIncludeStatementOfTruth]);
    }

    /// <summary>
    /// Once a Case records FAO The Court and Include statement of truth as
    /// "false" their ticks in Report wording's settings open unticked.
    /// </summary>
    [Fact]
    public async Task TheCourtAndStatementSwitchesOpenUntickedOnceRecordedOff()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            CaseState = CaseLifecycleState.ReportPreparation
        };
        var ports = new RecordGapPorts(store);
        ports.Staff(AssessmentVocabulary.ReportFaoTheCourt, "false");
        ports.Staff(AssessmentVocabulary.ReportIncludeStatementOfTruth, "false");
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var report = SectionHtml(await workspace.GetWorkspaceAsync(), "report");

        foreach (var path in new[]
        {
            AssessmentVocabulary.ReportFaoTheCourt,
            AssessmentVocabulary.ReportIncludeStatementOfTruth
        })
        {
            var input = ReportSwitch(report, path);
            Assert.NotEmpty(input);
            Assert.DoesNotContain(" checked=", input, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheVehicleSectionEditsVinTypeAndBodyOutsideTheEngineerSections()
    {
        var store = new RecordingCaseDetailsStore();
        var ports = new RecordGapPorts(store);
        ports.Lookup(AssessmentVocabulary.VehicleVin, "WVWZZZ1JZXW000001");
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var vehicle = SectionHtml(await workspace.GetWorkspaceAsync(), "vehicle");
        // The lookup's tag sits in the cell's label line; the box holds the value.
        Assert.Matches(
            new Regex(
                $"data-vehicle-identity=\"{Regex.Escape(AssessmentVocabulary.VehicleVin)}\" data-field=\"{Regex.Escape(AssessmentVocabulary.VehicleVin)}\">\\s*<label[^>]*>[^<]*<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"Lookup\">Lookup</span></label>\\s*<div class=\"fv mono\">WVWZZZ1JZXW000001</div>",
                RegexOptions.Singleline),
            vehicle);
        // The input's later attributes sit on the next source line, so the
        // markup carries a line break between them.
        Assert.Matches(
            $"name=\"{Regex.Escape(CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleVin))}\" form=\"case-edit-form\"\\s+maxlength=\"17\"\\s+pattern=",
            vehicle);
        Assert.Matches(
            $"<select id=\"edit-vehicle-vehicle-type\" class=\"fi\" name=\"{Regex.Escape(CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleType))}\"",
            vehicle);
        Assert.Matches(
            $"name=\"{Regex.Escape(CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleBody))}\" form=\"case-edit-form\"\\s+maxlength=\"100\"",
            vehicle);
        Assert.DoesNotContain($"data-vehicle-provenance-row=\"{AssessmentVocabulary.VehicleVin}\"", vehicle, StringComparison.Ordinal);

        using var response = await SaveAsync(
            workspace,
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleVin), "1HGCM82633A004352"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleType), "van"),
            (CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleBody), "Panel van"));

        AssertPrg(response, store.CaseId);
        var fields = Assert.Single(store.Saves).Vehicle!.AssessmentFields!;
        Assert.Equal("1HGCM82633A004352", fields[AssessmentVocabulary.VehicleVin]);
        Assert.Equal("van", fields[AssessmentVocabulary.VehicleType]);
        Assert.Equal("Panel van", fields[AssessmentVocabulary.VehicleBody]);
    }

    [Fact]
    public async Task TheVehicleSectionShowsTheLookupsOwnFactsReadOnly()
    {
        var store = new RecordingCaseDetailsStore();
        var ports = new RecordGapPorts(store);
        (string Path, string Label, string Recorded, string Read)[] facts =
        [
            (AssessmentVocabulary.VehicleEngineCc, CaseWorkspaceLabels.Vehicle.EngineCc, "1461", "1461 cc"),
            (AssessmentVocabulary.VehicleFuel, CaseWorkspaceLabels.Vehicle.Fuel, "DIESEL", "DIESEL"),
            (AssessmentVocabulary.VehicleColour, CaseWorkspaceLabels.Vehicle.Colour, "BLUE", "BLUE"),
            (AssessmentVocabulary.VehicleTaxExpiry, CaseWorkspaceLabels.Vehicle.TaxExpiry, "2027-03-01", "1 Mar 2027"),
            (AssessmentVocabulary.VehicleMotExpiry, CaseWorkspaceLabels.Vehicle.MotExpiry, "2026-09-24", "24 Sep 2026")
        ];
        foreach (var fact in facts)
        {
            ports.Lookup(fact.Path, fact.Recorded);
        }
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var vehicle = SectionHtml(await workspace.GetWorkspaceAsync(), "vehicle");
        foreach (var (path, label, _, read) in facts)
        {
            // Read-only while the record edits: the lookup's tag in the label
            // line, the value in the box and no control.
            Assert.Matches(
                new Regex(
                    $"<div class=\"fc ro\" data-vehicle-provenance-row=\"{Regex.Escape(path)}\" data-field=\"{Regex.Escape(path)}\">\\s*<span class=\"lbl\">{Regex.Escape(label)}<span class=\"src-tag src-tag--lookup\" data-provenance-word=\"Lookup\">Lookup</span></span>\\s*<div class=\"fv\">{Regex.Escape(read)}</div>",
                    RegexOptions.Singleline),
                vehicle);
            Assert.DoesNotContain(
                $"name=\"{CaseWorkspaceLabels.Editors.FormName(path)}\"", vehicle, StringComparison.Ordinal);
        }
        var rows = Regex.Matches(vehicle, "data-vehicle-provenance-row=\"(?<path>[^\"]+)\"")
            .Select(match => match.Groups["path"].Value)
            .Order(StringComparer.Ordinal);
        Assert.Equal([.. AssessmentVocabulary.LookupDerivedPaths.Order(StringComparer.Ordinal)], rows);
    }

    [Fact]
    public async Task TheVehicleSectionEditsTransmissionInItsOwnPlace()
    {
        var store = new RecordingCaseDetailsStore();
        var ports = new RecordGapPorts(store);
        ports.Staff(AssessmentVocabulary.VehicleTransmission, "cvt");
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var vehicle = SectionHtml(await workspace.GetWorkspaceAsync(), "vehicle");
        var name = CaseWorkspaceLabels.Editors.FormName(AssessmentVocabulary.VehicleTransmission);
        Assert.Contains(
            $"<select id=\"edit-vehicle-transmission\" class=\"fi\" name=\"{name}\" form=\"case-edit-form\">",
            vehicle,
            StringComparison.Ordinal);
        // The codes read in the words the report prints.
        Assert.Contains("<option value=\"cvt\" selected=\"selected\">CVT</option>", vehicle, StringComparison.Ordinal);
        Assert.Contains(">Semi-automatic<", vehicle, StringComparison.Ordinal);
        Assert.DoesNotContain(
            $"data-vehicle-provenance-row=\"{AssessmentVocabulary.VehicleTransmission}\"", vehicle, StringComparison.Ordinal);
        // The v36 slot (f19, 9 October 2026): the editable facts first, so the
        // transmission follows the body type and the lookup-only engine size
        // follows it.
        var body = vehicle.IndexOf(
            $"data-vehicle-identity=\"{AssessmentVocabulary.VehicleBody}\"", StringComparison.Ordinal);
        var transmission = vehicle.IndexOf(
            $"data-vehicle-identity=\"{AssessmentVocabulary.VehicleTransmission}\"", StringComparison.Ordinal);
        var engine = vehicle.IndexOf(
            $"data-vehicle-provenance-row=\"{AssessmentVocabulary.VehicleEngineCc}\"", StringComparison.Ordinal);
        Assert.True(
            body >= 0 && body < transmission && transmission < engine,
            "The transmission must sit between the body type and the engine size.");

        using var response = await SaveAsync(workspace, (name, "automatic"));

        AssertPrg(response, store.CaseId);
        var saved = Assert.Single(store.Saves);
        Assert.Equal("automatic", saved.Vehicle!.AssessmentFields![AssessmentVocabulary.VehicleTransmission]);
        Assert.Null(saved.Damage);
        Assert.Null(saved.Settlement);

        var reading = SectionHtml(await ReadCaseAsync(store, ports.Register, section: "vehicle"), "vehicle");
        Assert.Matches(
            new Regex(
                $"class=\"fc ro\" data-vehicle-identity=\"{Regex.Escape(AssessmentVocabulary.VehicleTransmission)}\" data-field=\"{Regex.Escape(AssessmentVocabulary.VehicleTransmission)}\">\\s*<span class=\"lbl\">{CaseWorkspaceLabels.Vehicle.Transmission}</span>\\s*<div class=\"fv\">CVT</div>",
                RegexOptions.Singleline),
            reading);
        Assert.DoesNotContain($"name=\"{name}\"", reading, StringComparison.Ordinal);
    }

    /// <summary>
    /// A value the Automation actor recorded is the Case's value (operator,
    /// 25 September 2026): it shows in its own control with its source tag.
    /// </summary>
    [Fact]
    public async Task AnAutomationValueShowsInItsControlWithItsSourceTag()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            CaseState = CaseLifecycleState.ReportPreparation
        };
        var ports = new RecordGapPorts(store);
        ports.Automation(AssessmentVocabulary.Outcome, "repairable");
        ports.Staff(AssessmentVocabulary.LegalStatus, "unroadworthy");
        ports.Staff(AssessmentVocabulary.UnroadworthyReason, "Brake line severed");
        using var workspace = await EnterEditModeAsync(store, ports.Register);

        var settlement = SectionHtml(await workspace.GetWorkspaceAsync(), "settlement");

        Assert.DoesNotContain("awaiting review", settlement, StringComparison.Ordinal);
        var outcome = Regex.Match(
            settlement,
            "<select id=\"f-assessment-outcome\"[^>]*>(?<options>.*?)</select>",
            RegexOptions.Singleline);
        Assert.True(outcome.Success, "The outcome select must render.");
        Assert.Contains("value=\"repairable\" selected=\"selected\"", outcome.Groups["options"].Value, StringComparison.Ordinal);
        // The strip hides the cell's own label, so the AI value's source tag
        // is in the row's visible label column.
        Assert.Matches(
            new Regex(
                $"<div class=\"dec\" data-decision=\"{Regex.Escape(AssessmentVocabulary.Outcome)}\"[^>]*>\\s*"
                    + "<span class=\"dl\">[^<]*<span class=\"src-tag src-tag--ai\" data-provenance-word=\"AI\">AI</span></span>",
                RegexOptions.Singleline),
            settlement);
    }

    private static readonly DateTimeOffset DueClock = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static readonly string OverdueChip =
        $"<span class=\"status status--red\">{OperatorLabels.NeedsAttentionPriority(Pegasus.Core.Operations.NeedsAttentionPriority.Overdue)}</span>";

    /// <summary>The Overview's Due cell: from its opening tag to the next cell's.</summary>
    private static string DueCell(string overview)
    {
        var label = overview.IndexOf($">{CaseWorkspaceLabels.Frame.Due}<", StringComparison.Ordinal);
        Assert.True(label >= 0, "The Due cell must render.");
        var start = overview.LastIndexOf("<div class=\"fc", label, StringComparison.Ordinal);
        var next = overview.IndexOf("<div class=\"fc", label, StringComparison.Ordinal);
        Assert.True(start >= 0 && next > start, "The Due cell must sit between two cells.");
        return overview[start..next];
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Theory]
    [InlineData("pegasus-rail=collapsed; pegasus-collapsed=case.report|case.notes", true)]
    [InlineData("pegasus-rail=sideways; pegasus-collapsed=CASE.REPORT|case report|case.report-with-a-key-far-longer-than-forty-chars", false)]
    [InlineData(null, false)]
    public async Task TheRailAndFoldedPanelsArePaintedFromTheirCookies(string? cookie, bool remembered)
    {
        var store = new RecordingCaseDetailsStore();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        if (cookie is not null)
        {
            client.DefaultRequestHeaders.Add("Cookie", cookie);
        }

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        var shell = Regex.Match(html, "<div class=\"(?<classes>app-shell[^\"]*)\" data-app-shell>").Groups["classes"].Value;
        var toggle = Regex.Match(html, "<button[^>]*data-rail-toggle[^>]*>").Value;
        var overviewTag = Regex.Match(html, "<section class=\"[^\"]*\" id=\"section-overview\"").Value;
        // The Report section is never deferred, so its own markup (not a lazy
        // placeholder) carries the fold on a read-only visit.
        var vehicleTag = Regex.Match(html, "<section class=\"[^\"]*\" id=\"section-report\"").Value;
        var vehicleChevron = Regex.Match(SectionHtml(html, "report"), "<button[^>]*data-collapse-toggle[^>]*>", RegexOptions.Singleline).Value;
        if (remembered)
        {
            Assert.Contains("rail-collapsed", shell, StringComparison.Ordinal);
            Assert.Contains("aria-expanded=\"false\"", toggle, StringComparison.Ordinal);
            Assert.Contains("is-collapsed", vehicleTag, StringComparison.Ordinal);
            Assert.Contains("aria-expanded=\"false\"", vehicleChevron, StringComparison.Ordinal);
            Assert.DoesNotContain("is-collapsed", overviewTag, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("rail-collapsed", shell, StringComparison.Ordinal);
            Assert.Contains("aria-expanded=\"true\"", toggle, StringComparison.Ordinal);
            Assert.DoesNotContain("is-collapsed", vehicleTag, StringComparison.Ordinal);
            Assert.Contains("aria-expanded=\"true\"", vehicleChevron, StringComparison.Ordinal);
        }
    }

    private static Task<HttpResponseMessage> SaveAsync(LeasedWorkspace workspace, params (string Name, string Value)[] fields) =>
        workspace.Client.PostAsync(
            $"/Cases/{workspace.Store.CaseId:D}?handler=Save",
            Form(
                workspace.AntiforgeryToken,
                [
                    ("id", workspace.Store.CaseId.ToString("D")),
                    ("expectedVersion", workspace.Store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                    ("operationKey", Guid.NewGuid().ToString("N")),
                    ("editLeaseToken", workspace.Store.LeaseToken),
                    .. fields
                ]));

    /// <summary>One section element's markup, from its opening tag to the next section's.</summary>
    private static string SectionHtml(string html, string key)
    {
        var start = html.IndexOf($"id=\"section-{key}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The {key} section must render.");
        var next = html.IndexOf("<section class=\"record-section", start, StringComparison.Ordinal);
        return next < 0 ? html[start..] : html[start..next];
    }

    /// <summary>One report switch's checkbox in Report wording's settings, as one tag.</summary>
    private static string ReportSwitch(string html, string path) =>
        Regex.Match(html, $"<input type=\"checkbox\"[^>]*data-report-switch=\"{Regex.Escape(path)}\"[^>]*>").Value;

    /// <summary>
    /// The reads the five gaps add, substituted together: the assessment
    /// workspace and access and the Claim source records.
    /// </summary>
    private sealed class RecordGapPorts(RecordingCaseDetailsStore store) :
        IGetAssessmentWorkspace,
        IGetAssessmentAccess,
        IContactDirectoryQueries
    {
        private static readonly DateTimeOffset At = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);

        public List<AssessmentFieldValue> Fields { get; } = [];

        public List<ContactChoice> ClaimSources { get; } = [];

        public List<ContactChoice> Repairers { get; } = [];

        public void Register(IServiceCollection services)
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ICaseReportSnapshotSource>(services, store);
            Substitute<IGetAssessmentWorkspace>(services, this);
            Substitute<IGetAssessmentAccess>(services, this);
            Substitute<IContactDirectoryQueries>(services, this);
        }

        public void Automation(string path, string value) =>
            Fields.Add(new(path, value, ActorKind.Automation, "pegasus-automation", At));

        public void Lookup(string path, string value) =>
            Fields.Add(new(path, value, ActorKind.Automation, Pegasus.Core.Vehicle.VehicleLookupFillPolicy.RecorderId, At));

        public void Staff(string path, string value) =>
            Fields.Add(new(path, value, ActorKind.Staff, "recorded-engineer", At));

        Task<AssessmentWorkspace?> IGetAssessmentWorkspace.ExecuteAsync(
            GetAssessmentWorkspaceQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<AssessmentWorkspace?>(AssessmentWorkspaceTestData.Create(new CaseAssessmentProjection(
                store.CaseId, "QDOS3100042", store.CaseVersion, store.State, null, [.. Fields], [],
                new("AB12CDE", null, null, null, null, null, "tbc", null, new DateOnly(2026, 8, 2), null, null, null, null))));

        Task<AssessmentAccessState?> IGetAssessmentAccess.ExecuteAsync(
            GetAssessmentAccessQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<AssessmentAccessState?>(new(store.State));

        Task<ContactDirectoryRecord?> IContactDirectoryQueries.GetAsync(
            ActionActor actor, Guid organizationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The Case page links a Claim source from the choices alone.");

        Task<ContactDirectoryPage> IContactDirectoryQueries.ListAsync(
            ContactDirectoryQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The Case page links a Claim source from the choices alone.");

        Task<IReadOnlyList<ContactChoice>> IContactDirectoryQueries.ListByRoleAsync(
            ActionActor actor, ContactRole role, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ContactChoice>>(
                role == ContactRole.ClaimSource ? [.. ClaimSources] : role == ContactRole.Repairer ? [.. Repairers] : []);

        Task<IReadOnlyList<ContactChoice>> IContactDirectoryQueries.FindPossibleMatchesAsync(
            ActionActor actor, string name, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ContactChoice>>([]);

        Task<IReadOnlyList<PrincipalAdministrationDetails>> IContactDirectoryQueries.ListPrincipalChoicesAsync(
            ActionActor actor, Guid? contactId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PrincipalAdministrationDetails>>([]);
    }

    [Fact]
    public async Task TheInspectionPanelPrintsEachFactOnceAndNamesTheDefaultOnlyWhenItDiffers()
    {
        var store = new RecordingCaseDetailsStore();
        var panel = InspectionPanel(await ReadCaseAsync(store));

        // v26: one geometry of labelled cells — the address, then the Repairer
        // and Storage sub-panels. The storage money is Decisions' (v36 item G,
        // 9 October 2026): Storage keeps the location alone.
        Assert.Contains("1 Depot Road", panel, StringComparison.Ordinal);
        Assert.Contains(">Storage location<", panel, StringComparison.Ordinal);
        Assert.Contains("14 Storage Lane", panel, StringComparison.Ordinal);
        Assert.Contains("data-inspection-repairer", panel, StringComparison.Ordinal);
        Assert.Contains(">Repairer<", panel, StringComparison.Ordinal);
        Assert.Contains("data-inspection-storage", panel, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Inspection.StoragePerDay, panel, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"storagePerDay\"", panel, StringComparison.Ordinal);
        Assert.DoesNotContain(">Source<", panel, StringComparison.Ordinal);
        // The Principal's default is its own cell only where the Case holds
        // something else; here the Case holds a physical address of its own.
        Assert.Contains("data-inspection-principal-default hidden", panel, StringComparison.Ordinal);
        // Every Case's Inspection type is Image Based Assessment, a place at
        // Inspect at included.
        Assert.Contains("Image Based Assessment", InspectionTypeCell(panel), StringComparison.Ordinal);
        Assert.DoesNotContain("Physical address", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("status--navy", AddressCell(panel), StringComparison.Ordinal);

        // The Principal's own setting, recorded on the Case unchanged: the
        // cell's label line carries its source tag, no default cell is shown,
        // and no mode chip repeats the value.
        var imageBased = new RecordingCaseDetailsStore();
        imageBased.DataOverride = await InspectionOverrideAsync(imageBased, null);
        var imagePanel = InspectionPanel(await ReadCaseAsync(imageBased));
        var addressCell = AddressCell(imagePanel);
        Assert.Contains("Image Based Assessment", InspectionTypeCell(imagePanel), StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(addressCell, "Image Based Assessment"));
        Assert.Contains("data-provenance-word=\"Principal\"", addressCell, StringComparison.Ordinal);
        Assert.DoesNotContain("status--navy", addressCell, StringComparison.Ordinal);
        Assert.Contains("data-inspection-principal-default hidden", imagePanel, StringComparison.Ordinal);

        // The same Principal setting where staff recorded somewhere else: the
        // default is a fact the operator cannot read off the value.
        var corrected = new RecordingCaseDetailsStore();
        corrected.DataOverride = await InspectionOverrideAsync(corrected, "9 Other Road");
        var correctedPanel = InspectionPanel(await ReadCaseAsync(corrected));
        Assert.DoesNotContain("data-inspection-principal-default hidden", correctedPanel, StringComparison.Ordinal);
        Assert.Contains("data-inspection-principal-default", correctedPanel, StringComparison.Ordinal);
        Assert.Contains("Principal default", correctedPanel, StringComparison.Ordinal);
        Assert.Contains("9 Other Road", AddressCell(correctedPanel), StringComparison.Ordinal);
        Assert.Contains("Image Based Assessment", correctedPanel, StringComparison.Ordinal);
    }

    /// <summary>The Inspection section's read-only Inspection type cell, up to the cell after it.</summary>
    private static string InspectionTypeCell(string panel)
    {
        var start = panel.IndexOf("data-inspection-type", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Inspection section must show the Inspection type.");
        return panel[start..panel.IndexOf("data-field=", start, StringComparison.Ordinal)];
    }

    /// <summary>The Inspection section's recorded-address cell (v26 `[data-inspection-address]`).</summary>

    [Fact]
    public async Task ASaveCarriesTheClaimantContactNumberAndAddressThroughToTheCommand()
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
                ("reason", "Corrected the registration"),
                ("claimantName", "Rebecca Claimant"),
                ("claimantContactNumber", "07700 900123"),
                ("claimantAddress", "12 Example Street, Leeds, LS1 1AA"),
                ("inspectionAddress", "7 No Script Road"),
                ("storageLocation", "14 Storage Lane")));
        AssertPrg(saveResponse, store.CaseId);

        var saved = Assert.Single(store.Saves);
        Assert.Equal("07700 900123", saved.Overview!.ClaimantContactNumber);
        Assert.Equal("12 Example Street, Leeds, LS1 1AA", saved.Overview!.ClaimantAddress);
        Assert.Equal("14 Storage Lane", saved.Inspection!.StorageLocation);
        Assert.Equal("7 No Script Road", saved.Inspection!.Address);
        Assert.Equal(CaseReportAddressTreatment.PhysicalVehicleLocation, saved.Inspection!.AddressTreatment);

        // A submitted section still contains the other accepted members.
        Assert.Equal("Rebecca Claimant", saved.Overview!.ClaimantName);
        Assert.Equal("CLM-42", saved.Overview.ClaimNumber);
        Assert.Null(saved.Vehicle);
    }


    [Fact]
    public async Task AutomaticReadinessRendersWithoutManualCompletenessControls()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.Review,
            CaseState = CaseLifecycleState.Review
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

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");

        // The workflow strip is gone (v28 P4): the ribbon's state chip says where the Case is.
        Assert.DoesNotContain("Case workflow", html, StringComparison.Ordinal);
        Assert.Contains("Review", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ConfirmCompleteness", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Confirm completeness", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("name=\"instructionComplete\"", html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A stale-version refusal is not lease loss, but the requirement still makes the rejected editor
    /// "reload and reacquire rather than merge or force the save", so the edit forms must not come
    /// back under the same edit authority.
    /// </summary>

    private static string AddressCell(string panel)
    {
        var start = panel.IndexOf("data-inspection-address>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The inspection address cell must render.");
        var end = panel.IndexOf("data-inspection-principal-default", start, StringComparison.Ordinal);
        Assert.True(end > start, "The inspection address cell must end before the default cell.");
        return panel[start..end];
    }

    /// <summary>The Case as an operator who holds no edit lease reads it.</summary>

    private static async Task<CaseDataProjection> InspectionOverrideAsync(
        RecordingCaseDetailsStore store,
        string? recordedAddress)
    {
        var data = await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None)
            ?? throw new InvalidOperationException("The case fixture returned no data.");
        var setting = new CaseDataSource(
            CaseDataSourceKind.PrincipalSetting, "QDOS", "Principal setting", "principal-inspection", 1);
        var staff = new CaseDataSource(
            CaseDataSourceKind.StaffCorrection, "staff", "Staff correction", "case-edit", 1);
        return data with
        {
            Inspection = data.Inspection with
            {
                Address = new(
                    new("Image Based Assessment", CaseDataValueKind.Fact, setting),
                    null,
                    recordedAddress is null
                        ? null
                        : new(recordedAddress, CaseDataValueKind.Confirmed, staff)),
                Mode = new(
                    new(CaseInspectionMode.ImageBasedAssessment, CaseDataValueKind.Fact, setting),
                    null,
                    null)
            }
        };
    }

    /// <summary>The Inspection section's body, between its host and the next.</summary>

    private static string InspectionPanel(string html)
    {
        var start = html.IndexOf("id=\"section-inspection\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Inspection section must render.");
        var end = html.IndexOf("id=\"section-vehicle\"", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Inspection section must end before the Vehicle section.");
        return html[start..end];
    }

    /// <summary>The ribbon's actions cluster (v26), before the section row.</summary>
}
