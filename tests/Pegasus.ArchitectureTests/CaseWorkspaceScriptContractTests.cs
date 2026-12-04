using System.Text.RegularExpressions;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// Issue 916: after a save, the retained sections' forms take the Case's new
/// version and edit lease together. The Glass's and report forms name the version
/// <c>expectedCaseVersion</c>, so the update must look for it as well as for
/// <c>expectedVersion</c>, or a retained form keeps a stale version beside a
/// fresh lease.
/// </summary>
public sealed class CaseWorkspaceScriptContractTests
{
    [Fact]
    public void ARetainedSectionsFormsAdvanceEitherNameOfTheCaseVersion()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains(
            "var version = form.querySelector('[name=\"expectedVersion\"], [name=\"expectedCaseVersion\"]');",
            script,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Glass's on a repair spec made outside Pegasus asks first (operator, 18
    /// November 2026). Its two answers are two Glass's window forms
    /// that differ only by their action, because the launch is submitted by
    /// script, which drops the pressed button: the form is found again by its
    /// action once a change not yet sent has landed. The question closes
    /// before the window opens, on the press itself.
    /// </summary>
    [Fact]
    public void AGlassWindowFormIsFoundAgainByItsActionAndTheQuestionClosesFirst()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains("return candidate.getAttribute('action') === action;", script, StringComparison.Ordinal);
        var asking = script.IndexOf("var asking = form.closest('[data-dialog]');", StringComparison.Ordinal);
        var opening = script.IndexOf("glassWindow = window.open(", StringComparison.Ordinal);
        Assert.True(asking > 0 && asking < opening, "The question closes before Glass's window opens.");
    }

    /// <summary>
    /// Tasks is the Actions menu's dialog (operator, 13 October 2026): its body is
    /// fetched from the section fragment route as it opens, and a page opened with
    /// <c>?dialog=tasks</c> does not open the dialog again at every catch up.
    /// </summary>
    [Fact]
    public void TheTasksDialogLoadsItsBodyAsItOpensAndACatchUpOpensNoDialog()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains("event.target.closest('[data-dialog-open=\"case-tasks-dialog\"]')", script, StringComparison.Ordinal);
        Assert.Contains("fetch(fragmentPath + '?section=tasks'", script, StringComparison.Ordinal);
        var catchUp = FunctionBody(script, "function catchUp(options) {", "    ");
        Assert.Contains("current.searchParams.delete('dialog');", catchUp, StringComparison.Ordinal);
        Assert.Contains("fetch(current.toString(), {", catchUp, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scheduled Case tasks (v57 C2): choosing a stage reveals the take-over checkbox;
    /// choosing Ordinary or Current stage hides it and clears any tick. Bound on load, on
    /// change and whenever the lazy Tasks body mounts.
    /// </summary>
    [Fact]
    public void TheTasksDialogRevealsTheStageTakeoverChoiceOnlyWhenAStageIsChosen()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var sync = FunctionBody(script, "function syncTaskWhen(select) {", "    ");
        Assert.Contains("[data-task-stage-takeover]", sync, StringComparison.Ordinal);
        Assert.Contains("indexOf('stage:') === 0", sync, StringComparison.Ordinal);
        Assert.Contains("wrap.hidden = !isStage;", sync, StringComparison.Ordinal);
        Assert.Contains("if (box && !isStage) { box.checked = false; }", sync, StringComparison.Ordinal);
        Assert.Contains("root.querySelectorAll('[data-task-when]').forEach(syncTaskWhen);", script, StringComparison.Ordinal);
        Assert.Contains("event.target.matches('[data-task-when]')", script, StringComparison.Ordinal);
        // A Complete/Cancel/Assign press that waited on a commit must never fall through
        // by action to a different task's form after the aside or dialog redraws.
        var drawnAgain = FunctionBody(script, "function drawnAgain(form) {", "    ");
        Assert.Contains("names(candidate, 'taskId')", drawnAgain, StringComparison.Ordinal);
    }

    /// <summary>
    /// Pinned notes (v60): every note's pin forms share one action, so a press that waited
    /// on a commit is found again by its note, and counts only on a form still asking what
    /// was pressed: an Unpin never becomes a Pin because the note changed meanwhile.
    /// </summary>
    [Fact]
    public void AWaitingPinPressIsFoundByItsNoteAndNeverBecomesItsReverse()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var drawnAgain = FunctionBody(script, "function drawnAgain(form) {", "    ");
        Assert.Contains("names(candidate, 'noteId')", drawnAgain, StringComparison.Ordinal);
        var refind = FunctionBody(script, "function refind(form) {", "    ");
        Assert.Contains("var next = drawnAgain(form);", refind, StringComparison.Ordinal);
        Assert.Contains(
            "next.elements.namedItem('pinned').value !== form.elements.namedItem('pinned').value) { return null; }",
            refind,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The viewer scrolls itself into view when it opens (operator, 30 September
    /// 2026). Every way in, a tile, a preview or a card's crop, shows the viewer
    /// through <c>show</c>, so that one place holds the scroll and nothing calls
    /// it twice.
    /// </summary>
    [Fact]
    public void TheViewerScrollsIntoViewInTheOnePlaceEveryOpenGoesThrough()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var show = FunctionBody(script, "function show(at) {");
        Assert.Contains("bringIntoView();", show, StringComparison.Ordinal);
        Assert.Contains("show(start < 0 ? 0 : start);", FunctionBody(script, "function open(trigger, extra) {"), StringComparison.Ordinal);
        Assert.Contains("show(0);", FunctionBody(script, "function openDocument(options) {"), StringComparison.Ordinal);

        var bring = FunctionBody(script, "function bringIntoView() {");
        Assert.Contains("host.scrollIntoView({ block: 'start', behavior:", bring, StringComparison.Ordinal);
        Assert.Contains("box.bottom <= window.innerHeight", bring, StringComparison.Ordinal);
        Assert.Equal(1, script.Split("host.scrollIntoView(", StringSplitOptions.None).Length - 1);
    }

    /// <summary>
    /// Editing never expires while the page is open (operator, 6 October 2026). The
    /// heartbeat's answer is the Case's version, and one system work moved starts a
    /// catch up; a 409 (a colleague holds the Case now) draws the Case as it stands;
    /// a 403 or a 404 (a Case that no longer exists, a stale tab after a wipe) stops
    /// the beat. Nothing offers to renew editing. It still beats in a hidden tab,
    /// because the edit lease relies on those beats to stay alive.
    /// </summary>
    [Fact]
    public void TheHeartbeatCatchesUpWithTheCaseAndNeverOffersToRenew()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var beat = FunctionBody(script, "function beat() {");
        Assert.Contains(
            "Number(answer.version) > Number(record.getAttribute('data-case-version'))",
            beat,
            StringComparison.Ordinal);
        Assert.Contains("response.status === 409", beat, StringComparison.Ordinal);
        var ok = beat.IndexOf("if (response.ok) {", StringComparison.Ordinal);
        var redirected = beat.IndexOf("if (response.type === 'opaqueredirect') {", StringComparison.Ordinal);
        Assert.True(redirected >= 0 && redirected < ok);
        Assert.Contains("stopHeartbeat();", beat[redirected..ok], StringComparison.Ordinal);
        Assert.Contains("redirect: 'manual'", beat, StringComparison.Ordinal);
        Assert.Contains("response.status === 403 || response.status === 404", beat, StringComparison.Ordinal);
        Assert.Equal(2, beat.Split("requestCatchUp();", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("document.hidden", beat, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-renew", script, StringComparison.Ordinal);
        Assert.DoesNotContain("is-expiring", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Image Intake edit heartbeat ends quietly when its post is redirected to
    /// sign-in: the timer stops and the named visibility listener is removed.
    /// </summary>
    [Fact]
    public void TheEditScopeHeartbeatStopsWhenSignInRedirectsIt()
    {
        var site = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "site.js"));

        var start = site.IndexOf("function bindEditScopeHeartbeats(root) {", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = site[start..];
        var ok = body.IndexOf("if (response.ok) {", StringComparison.Ordinal);
        var redirected = body.IndexOf("if (response.type === 'opaqueredirect') {", StringComparison.Ordinal);
        Assert.True(redirected >= 0 && redirected < ok);
        Assert.Contains("redirect: 'manual'", body[..redirected], StringComparison.Ordinal);
        var branch = body[redirected..ok];
        Assert.Contains("window.clearInterval(timer);", branch, StringComparison.Ordinal);
        Assert.Contains("document.removeEventListener('visibilitychange', onVisible);", branch, StringComparison.Ordinal);
        Assert.Contains("document.addEventListener('visibilitychange', onVisible);", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// Catching up never takes what the operator typed: a section holding a value not
    /// yet sent stays as they have it, and a landed commit makes what it sent each
    /// control's default, so only a later change counts as unsent.
    /// </summary>
    [Fact]
    public void CatchingUpKeepsEverySectionHoldingAValueNotYetSent()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains(
            "if (!current || !main.contains(current) || holdsUnsent(current)) { return; }",
            script,
            StringComparison.Ordinal);
        Assert.Contains("markSent(command.sent);", script, StringComparison.Ordinal);
        Assert.Contains("command.sent = sendingState(form).filter(function (state) {", script, StringComparison.Ordinal);
        Assert.Contains("if (catchUpWanted) { catchUp(); return; }", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A section showing another's value follows a save (operator, 7 October 2026):
    /// a landed commit asks for a catch up, which runs once nothing waits on the
    /// queue, so Done or a link away reads nothing extra first. Files and Notes stay
    /// as loaded, and the control the operator is in is the one they are in when the
    /// redraw lands, found again by its place when it has no id.
    /// </summary>
    [Fact]
    public void ALandedSaveRedrawsTheSectionsThatShowWhatItChanged()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var settle = FunctionBody(script, "function settleQueue() {", "    ");
        Assert.Contains(
            "if (redrawWanted && !commitWaiters.length) { catchUp({ afterSave: true }); return; }",
            settle,
            StringComparison.Ordinal);
        Assert.True(
            settle.IndexOf("if (catchUpWanted) { catchUp(); return; }", StringComparison.Ordinal)
                < settle.IndexOf("if (redrawWanted", StringComparison.Ordinal),
            "A catch up for system work runs before the redraw a save asked for.");

        var swap = FunctionBody(script, "function swap(html, command, preferred, options) {", "    ");
        Assert.Contains("redrawWanted = true;", swap, StringComparison.Ordinal);
        Assert.Contains("if (!keepSections) { redrawWanted = false; }", swap, StringComparison.Ordinal);
        Assert.Contains("if (afterSave && next.hasAttribute('data-lazy')) { return; }", swap, StringComparison.Ordinal);

        var catchUp = FunctionBody(script, "function catchUp(options) {", "    ");
        Assert.True(
            catchUp.IndexOf("var focused = focusedControl();", StringComparison.Ordinal)
                > catchUp.IndexOf("return response.text();", StringComparison.Ordinal),
            "The focused control is read when the redraw lands, not when the read begins.");
        Assert.Contains("index: host ? Array.prototype.indexOf.call(host.querySelectorAll(FOCUSABLE), control) : -1,", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A tag or In report can clear the last report blocker, so the Report's head
    /// offers Generate report with no reload (operator, 9 October 2026): a landed
    /// tile-changing document action asks for the same redraw a landed save does.
    /// </summary>
    [Fact]
    public void ALandedDocumentActionRedrawsTheSectionsAsASaveDoes()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var action = FunctionBody(script, "function submitDocumentAction(form, submitter) {", "    ");
        Assert.Contains(
            "if (changesTile && incoming.getAttribute('data-case-editing') === 'true') { redrawWanted = true; }",
            action,
            StringComparison.Ordinal);
        Assert.Contains("settleQueue();", action, StringComparison.Ordinal);
    }

    /// <summary>
    /// Choosing a repair spec keeps the page where it is (operator, 1 October 2026).
    /// A spec tab, New repair spec and Compare's From and To redraw only the Repair
    /// Spec section and the dialogs drawn after it, never navigating to the page top
    /// and jumping back, and the address keeps the chosen spec for a reload.
    /// </summary>
    [Fact]
    public void ChoosingARepairSpecRedrawsOnlyTheRepairSpecPart()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains(
            "if (link.matches('[data-estimate-tab], [data-estimate-new]')) {",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "showEstimate(link.href)",
            script,
            StringComparison.Ordinal);
        var compare = script.IndexOf("if (form.hasAttribute('data-estimate-compare-form')) {", StringComparison.Ordinal);
        Assert.True(compare >= 0, "Compare's form does not redraw the Repair Spec part.");
        Assert.Contains(
            "return showEstimate(action)",
            script.Substring(compare, 200),
            StringComparison.Ordinal);

        var start = script.IndexOf("function showEstimate(href) {", StringComparison.Ordinal);
        Assert.True(start >= 0, "function showEstimate(href) is missing from case-workspace.js.");
        var show = script[start..script.IndexOf("\n    }", start, StringComparison.Ordinal)];
        Assert.Contains("var section = sectionFor('estimate');", show, StringComparison.Ordinal);
        Assert.Contains("section.replaceWith.apply(section, incoming);", show, StringComparison.Ordinal);
        Assert.Contains("window.history.replaceState(null, '', href);", show, StringComparison.Ordinal);
        Assert.DoesNotContain("swap(", show, StringComparison.Ordinal);
        // The part is fetched from the fragment route with the lease header
        // (not by a full-page GET), and a choice that cannot be redrawn still
        // takes the navigation it replaced.
        Assert.Contains(
            "fetch(fragmentPath + new URL(href, window.location.href).search,",
            show,
            StringComparison.Ordinal);
        Assert.Contains("headers['X-Pegasus-Edit-Lease'] = lease;", show, StringComparison.Ordinal);
        Assert.Contains("window.location.assign(href);", show, StringComparison.Ordinal);
    }

    /// <summary>
    /// The five-minute Work Centre refresh waits for five minutes since the last
    /// applied refresh, and only an applied refresh sets that time (operator,
    /// 11 October 2026).
    /// </summary>
    [Fact]
    public void TheWorkCentreIntervalWaitsFiveMinutesFromTheLastAppliedRefresh()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "work-centre.js"));

        Assert.Contains(
            "if (document.hidden || Date.now() - lastRefresh < FIVE_MINUTES) { return; }",
            script,
            StringComparison.Ordinal);
        Assert.Equal(2, script.Split("lastRefresh = Date.now();", StringSplitOptions.None).Length - 1);
    }

    /// <summary>
    /// A saved Mine scope is carried on the brand and navigation links by the
    /// layout-wide script, read defensively and only for Mine (operator, 11 October
    /// 2026).
    /// </summary>
    [Fact]
    public void TheLayoutScriptCarriesASavedMineScopeOnTheWorkCentreLinks()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "site.js"));

        var start = script.IndexOf("window.localStorage.getItem('pegasus.workCentre.scope')", StringComparison.Ordinal);
        Assert.True(start >= 0, "The saved Work Centre scope is not read in site.js.");
        var block = script[start..];
        Assert.Contains("} catch (error) {", block, StringComparison.Ordinal);
        Assert.Contains("if (scope !== 'mine') { return; }", block, StringComparison.Ordinal);
        Assert.Contains("document.querySelectorAll('a.brand, a.nav-link')", block, StringComparison.Ordinal);
        Assert.Contains("link.pathname === '/' && !link.search", block, StringComparison.Ordinal);
        Assert.Contains("link.search = '?scope=mine';", block, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1800: the report's wording blocks travel with a commit only when the
    /// Engineer changed them. Rows drawn before the report stopped projecting would
    /// otherwise make the Save re-read a report that cannot be projected and refuse a
    /// commit that never touched the wording. A commit and the closing tab's beacon
    /// both drop unchanged rows, and a landed commit makes what it sent the panel's
    /// baseline. #1814: wording the Case refused because its report is not
    /// ready, known by the sentence the panel carries, does not travel again as it
    /// stands, so the saves after it land; and wording a commit left out is not
    /// marked sent when that commit lands, so its section keeps it on screen.
    /// </summary>
    [Fact]
    public void TheWordingBlocksTravelWithACommitOnlyWhenTheyChanged()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var helper = FunctionBody(script, "function withoutUnchangedWording(form, body) {", "    ");
        Assert.Matches(
            new Regex(@"if \(wording\.changed\(\)\) \{\s*asComposed\(panel, body\);\s*return \{ panel: panel, state: wording\.state\(\) \};"),
            helper);
        // #2042: a block still showing the sentence or heading it was drawn with travels
        // blank, which the Save stores as no change, so a section kept on screen while the
        // Case moved on stores nothing the Engineer did not write.
        var asComposed = FunctionBody(script, "function asComposed(panel, body) {", "    ");
        Assert.Contains(
            "if (text && same(text.value, row.getAttribute('data-wording-composed'))) { body.set(text.name, ''); }",
            asComposed,
            StringComparison.Ordinal);
        Assert.Contains(
            "if (title && same(title.value, row.getAttribute('data-wording-heading'))) { body.set(title.name, ''); }",
            asComposed,
            StringComparison.Ordinal);
        Assert.Contains("if (name.indexOf('wordingEdits[') === 0) { body.delete(name); }", helper, StringComparison.Ordinal);

        var submit = FunctionBody(script, "function submitInPlace(form, submitter) {", "    ");
        Assert.Contains("var wordingSent = withoutUnchangedWording(form, body);", submit, StringComparison.Ordinal);
        Assert.Contains("wording: wordingSent", submit, StringComparison.Ordinal);
        Assert.Matches(
            @"var body = new FormData\(form\);\r?\n\s*withoutUnchangedWording\(form, body\);\r?\n\s*navigator\.sendBeacon\(form\.getAttribute\('action'\) \|\| window\.location\.href, body\);",
            script);

        Assert.Contains("command.wording.panel.pegasusWording.landed(command.wording.state);", script, StringComparison.Ordinal);
        Assert.Contains(
            "changed: function () { var now = state(); return now !== landed && now !== refused; },",
            script,
            StringComparison.Ordinal);
        Assert.Contains("landed: function (sent) { landed = sent; refused = null; },", script, StringComparison.Ordinal);
        Assert.Contains("refused: function (sent) { refused = sent; }", script, StringComparison.Ordinal);
        // #2043: the page offers refused wording again itself, once for each refused
        // wording, when a catch up shows the Case drawing its wording blocks again.
        Assert.Contains(
            "if (refused === null || refused !== state() || refused === offered) { return false; }",
            script,
            StringComparison.Ordinal);

        var swap = FunctionBody(script, "function swap(html, command, preferred, options) {", "    ");
        Assert.Matches(
            new Regex(@"var wordingRefusal = command\.wording \? command\.wording\.panel\.getAttribute\('data-wording-refusal'\) : null;\s*if \(wordingRefusal && refusal && refusal\.textContent\.indexOf\(wordingRefusal\) >= 0\) \{\s*command\.wording\.panel\.pegasusWording\.refused\(command\.wording\.state\);"),
            swap);
        Assert.Matches(
            new Regex(@"command\.sent = sendingState\(form\)\.filter\(function \(state\) \{\s*return wordingSent \|\| \(state\.control\.name \|\| ''\)\.indexOf\('wordingEdits\['\) !== 0;"),
            submit);

        Assert.Matches(
            new Regex(@"if \(keptWording && keptWording\.pegasusWording\s*&& parsed\.querySelector\('\[data-report-wording\] \[data-wording-row\]'\)\s*&& keptWording\.pegasusWording\.offerAgain\(\)\) \{\s*commitPending = true;"),
            swap);

        var panel = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "Cases", "Shared", "_CaseReport.cshtml"));
        Assert.Contains(
            "data-report-wording data-wording-refusal=\"@ReportWordingEdits.UnavailableOnPage\"",
            panel,
            StringComparison.Ordinal);
        Assert.Contains("data-wording-composed=\"@composed\" data-wording-heading=\"@heading\">", panel, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Word document's View: the Case viewer and the Triage Case's
    /// Evidence viewer fetch the PDF rendering through the one shared fetch, which
    /// comes back for a rendering still being made, and each viewer's Download
    /// stays the row's own file.
    /// </summary>
    [Fact]
    public void BothViewersFetchAWordDocumentsRenderingThroughOneFetchAndDownloadStaysTheRowsFile()
    {
        var scripts = Path.Combine(RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js");
        var workspace = File.ReadAllText(Path.Combine(scripts, "case-workspace.js"));
        var site = File.ReadAllText(Path.Combine(scripts, "site.js"));

        var fetchPreview = FunctionBody(site, "function fetchPreview(url) {", "    ");
        Assert.Contains("headers: { 'X-Pegasus-Document-Preview': '1' }", fetchPreview, StringComparison.Ordinal);
        Assert.Contains("response.status === 503 && retries < 2 && seconds > 0", fetchPreview, StringComparison.Ordinal);
        Assert.Contains("fetchPreview: fetchPreview", site, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Pegasus-Document-Preview", workspace, StringComparison.Ordinal);

        var caseViewer = FunctionBody(workspace, "async function openInViewer(trigger, viewer) {", "    ");
        Assert.Contains("await window.pegasusUi.fetchPreview(trigger.href);", caseViewer, StringComparison.Ordinal);
        Assert.Contains("download: original || preview.url,", caseViewer, StringComparison.Ordinal);

        var evidenceViewer = FunctionBody(site, "function bindDocumentPreviews(root) {");
        Assert.Contains("window.pegasusUi.fetchPreview(trigger.href)", evidenceViewer, StringComparison.Ordinal);
        Assert.Contains(
            "item.setAttribute('data-download-href', trigger.getAttribute('data-download-href') || preview.url);",
            evidenceViewer,
            StringComparison.Ordinal);
        Assert.Contains("open(item, trigger);", evidenceViewer, StringComparison.Ordinal);
    }

    /// <summary>
    /// Case alerts are shown again before the report is generated or sent
    /// (operator, 4 December 2026). Generate asks once any change not yet sent
    /// has landed and before its own post holds the queue; Send takes the press
    /// before the composer's opener. The check never blocks: no alert, or a
    /// read that fails, goes straight on, and any close but the go-on is going
    /// back.
    /// </summary>
    [Fact]
    public void GenerateAndSendReportAskAboutTheCasesAlertsFirst()
    {
        var root = RepositoryRoot.Find();
        var script = File.ReadAllText(Path.Combine(
            root, "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var check = FunctionBody(script, "function checkAlerts(words, invoker, goOn, goBack, opening) {", "    ");
        Assert.Contains("fragmentPath + '?section=alert-check'", check, StringComparison.Ordinal);
        Assert.Contains("dialog.pegasusLoad().then(function () {", check, StringComparison.Ordinal);
        Assert.Contains("if (!go) { goOn(); return; }", check, StringComparison.Ordinal);
        Assert.Contains("if (going) { goOn(); } else { goBack(); }", check, StringComparison.Ordinal);
        Assert.Contains("dialog.addEventListener('pegasus:dialog-close', closed);", check, StringComparison.Ordinal);
        Assert.Contains("dialog.pegasusOpen(invoker);", check, StringComparison.Ordinal);
        // A read that fails or outlasts its limit goes straight on, and only the first answer counts.
        Assert.Contains("if (answered) { return false; }", check, StringComparison.Ordinal);
        Assert.Contains("var limit = window.setTimeout(function () {", check, StringComparison.Ordinal);
        Assert.Contains("dialog.pegasusAbandonLoad();\n            goOn();\n        }, ALERT_READ_LIMIT_MS);", check.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("if (!decides()) { return; }", check, StringComparison.Ordinal);
        Assert.Contains("if (decides()) { goOn(); }\n        });", check.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("var ALERT_READ_LIMIT_MS = 5000;", script, StringComparison.Ordinal);

        var proceed = FunctionBody(script, "function proceed() {");
        var queued = proceed.IndexOf("commitWaiters.push(", StringComparison.Ordinal);
        var asked = proceed.IndexOf("checkAlerts(next.getAttribute('data-alert-check'), button,", StringComparison.Ordinal);
        var held = proceed.IndexOf("submitting = true;", StringComparison.Ordinal);
        Assert.True(queued >= 0 && asked > queued && held > asked, "Generate asks after the unsent change and before its own post.");

        Assert.Contains("event.target.closest('[data-alert-check][data-dialog-open=\"case-send-report-dialog\"]')", script, StringComparison.Ordinal);
        Assert.Contains("event.stopPropagation();\n        if (checkingAlerts) { return; }", script.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("current.pegasusOpen(opener);", script, StringComparison.Ordinal);

        var site = File.ReadAllText(Path.Combine(root, "src", "Pegasus.Web", "wwwroot", "js", "site.js"));
        // An abandoned read is cancelled, so it draws nothing and is not handed to a later press.
        Assert.Contains("signal: abort.signal", site, StringComparison.Ordinal);
        Assert.Contains("loadingAbort.abort();", site, StringComparison.Ordinal);
        Assert.Contains("dialog.pegasusAbandonLoad = abandonLoad;", site, StringComparison.Ordinal);
        Assert.Contains(
            "dialog.dispatchEvent(new CustomEvent('pegasus:dialog-close', { bubbles: true }));",
            FunctionBody(site, "function close() {", "            "),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Every button that opens the Send report composer, and the Generate
    /// report form, carries the words the alert check's go-on button reads.
    /// </summary>
    [Fact]
    public void EverySendReportOpenerAndGenerateReportCarryTheCheckWords()
    {
        var shared = Path.Combine(RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "Cases", "Shared");
        string[] partials = ["_CaseReport.cshtml", "_CaseAside.cshtml"];
        var openers = partials
            .SelectMany(name => File.ReadAllLines(Path.Combine(shared, name)))
            .Where(line => line.Contains("data-dialog-open=\"case-send-report-dialog\"", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(3, openers.Length);
        Assert.All(openers, line => Assert.Contains("data-alert-check=\"@", line, StringComparison.Ordinal));
        Assert.Contains(
            "data-alert-check=\"@ReportLabels.Generate(Model.NextReportIsInitial)\">",
            File.ReadAllText(Path.Combine(shared, "_CaseReport.cshtml")),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Tab is held in a dialog from either end of its controls and from focus
    /// outside that list, such as the heading that took the initial focus. An
    /// unlisted element in the middle has controls on both sides, so the browser
    /// moves on from it as it would.
    /// </summary>
    [Fact]
    public void ADialogHoldsTabFromItsEndsAndItsHeadingAndLeavesTheMiddleAlone()
    {
        var site = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "site.js"));

        var keys = FunctionBody(site, "function onKeydown(event) {", "            ");
        Assert.Contains("if (active && items.indexOf(active) === -1) {", keys, StringComparison.Ordinal);
        Assert.Contains(
            "var side = event.shiftKey ? Node.DOCUMENT_POSITION_PRECEDING : Node.DOCUMENT_POSITION_FOLLOWING;",
            keys,
            StringComparison.Ordinal);
        // Only where no listed control lies that way, so the middle is untouched.
        Assert.Contains("if (!items.some(function (item) { return active.compareDocumentPosition(item) & side; })) {", keys, StringComparison.Ordinal);
        Assert.Contains("(event.shiftKey ? last : first).focus();", keys, StringComparison.Ordinal);
        Assert.Contains("} else if (event.shiftKey && document.activeElement === first) {", keys, StringComparison.Ordinal);
        Assert.Contains("} else if (!event.shiftKey && document.activeElement === last) {", keys, StringComparison.Ordinal);
    }

    private static string FunctionBody(string script, string signature, string indent = "        ")
    {
        var start = script.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} is missing from case-workspace.js.");
        var end = script.IndexOf("\n" + indent + "}", start, StringComparison.Ordinal);
        Assert.True(end > start, $"{signature} has no closing brace at the viewer's indent.");
        return script[start..end];
    }

    /// <summary>
    /// Roadmap Lane H: the server answers a commit with the parts the script
    /// redraws after one, so a root the script gains and the answer never draws would
    /// silently stop updating. The script keeps the sections and the viewer, and every
    /// other root it names must be drawn by the answer's partials. Every input it
    /// carries forward must be drawn there too, or the next commit sends a stale key,
    /// version, lease or valuation calculation.
    /// </summary>
    [Fact]
    public void TheCommitAnswerDrawsEveryPartTheScriptRedrawsAfterACommit()
    {
        var root = RepositoryRoot.Find();
        var script = File.ReadAllText(Path.Combine(
            root, "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));
        var cases = Path.Combine(root, "src", "Pegasus.Web", "Pages", "Cases");
        var shared = Path.Combine(cases, "Shared");

        Assert.Contains(
            "selector === '#case-main' || selector === '[data-case-viewer-host]'",
            script,
            StringComparison.Ordinal);
        var roots = Regex.Match(script, @"var swapRoots = \[(?<list>.*?)\];").Groups["list"].Value;
        var redrawn = Regex.Matches(roots, @"'\[(?<attribute>[a-z-]+)\]'")
            .Select(match => match.Groups["attribute"].Value)
            .Where(attribute => attribute != "data-case-viewer-host")
            .ToArray();
        Assert.Equal(5, redrawn.Length);

        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Queue<string>(["_CaseCommitResult"]);
        while (pending.TryDequeue(out var name))
        {
            if (parts.ContainsKey(name) || !File.Exists(Path.Combine(shared, name + ".cshtml")))
            {
                continue;
            }

            var markup = File.ReadAllText(Path.Combine(shared, name + ".cshtml"));
            parts[name] = markup;
            foreach (Match part in Regex.Matches(markup, "<partial name=\"Cases/Shared/(?<part>_[A-Za-z]+)\""))
            {
                pending.Enqueue(part.Groups["part"].Value);
            }
        }

        var drawn = string.Concat(parts.Values);
        foreach (var attribute in redrawn)
        {
            Assert.Contains(attribute, drawn, StringComparison.Ordinal);
        }

        var carriers = Directory.GetFiles(cases, "*.cshtml", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("data-carry-forward", StringComparison.Ordinal))
            .Select(file => Path.GetFileNameWithoutExtension(file)!)
            .ToArray();
        Assert.NotEmpty(carriers);
        Assert.All(carriers, carrier => Assert.Contains(carrier, parts.Keys));
    }

    /// <summary>
    /// A new repair spec's first commit creates it. The editor posts the
    /// written spec's id from then on and the address names it, so the catch
    /// up after the commit draws the saved spec, not a blank new one, and the
    /// next commit edits that spec rather than creating another.
    /// </summary>
    [Fact]
    public void ACommitThatWroteANewSpecMovesTheEditorAndAddressOntoIt()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var written = script.IndexOf("if (carrier.matches('[data-estimate-written]')) {", StringComparison.Ordinal);
        Assert.True(written >= 0);
        var handler = script[written..script.IndexOf(
            "if (!carrier.matches('[data-estimate-line-ids]')) {", written, StringComparison.Ordinal)];
        Assert.Contains("form.querySelector('input[name=\"estimateId\"]')", handler, StringComparison.Ordinal);
        Assert.Contains("posted.value = carrier.value;", handler, StringComparison.Ordinal);
        Assert.Contains("address.searchParams.set('estimate', carrier.value);", handler, StringComparison.Ordinal);
        Assert.Contains("window.history.replaceState(", handler, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issues 1463, 1496 and 1497: a jump lands in one scroll made at
    /// once, the section under the section row or its marked field centred when the
    /// field lies deeper, and never by <c>scrollIntoView</c>, which would glide and
    /// back the page up into the section before. It settles again as each section
    /// mounts, in one pass over the placeholders: those before the target are read and
    /// waited on, those after it only while the document is too short to land. A read
    /// the Case moved on under is made again, or settles the jump when its placeholder
    /// has gone. The clicked link stays current only while the jump is pending or the
    /// page stands at its bottom. What the page then does is
    /// <c>scripts/Test-CasePageBrowser.mjs</c>'s to show; this pins the shape.
    /// </summary>
    [Fact]
    public void JumpingToASectionSettlesAcrossLazyMountsAndKeepsTheClickedLinkCurrent()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var mount = FunctionBody(script, "function mount(placeholder, then) {", "    ");
        var mounted = mount[mount.IndexOf("placeholder.replaceWith(host);", StringComparison.Ordinal)..];
        var waiting = mounted.IndexOf("waiting.splice(0, waiting.length)", StringComparison.Ordinal);
        var settleInMount = mounted.IndexOf("settlePendingAnchor();", StringComparison.Ordinal);
        var spyInMount = mounted.IndexOf("spy();", StringComparison.Ordinal);
        Assert.True(waiting >= 0 && waiting < settleInMount && settleInMount < spyInMount);

        var thrownAway = FunctionBody(mount, "function thrownAway() {");
        var readAgain = thrownAway.IndexOf("mount(placeholder);", StringComparison.Ordinal);
        var settledInstead = thrownAway.IndexOf("settlePendingAnchor();", StringComparison.Ordinal);
        Assert.Contains("if (placeholder.isConnected && main.contains(placeholder)) {", thrownAway, StringComparison.Ordinal);
        Assert.True(
            readAgain >= 0 && settledInstead > readAgain,
            "A read thrown away is made again while its placeholder stands, and settles the jump otherwise.");
        Assert.Equal(2, Regex.Count(mount, @"if \(!stillCurrent\(\)\) \{\s*thrownAway\(\);\s*return;"));

        // Worked out from the reading line the block holds once stuck, or a jump from the
        // top of the page stops short by the page's padding.
        var land = FunctionBody(script, "function land(host) {", "    ");
        Assert.Contains("var line = stuckLine();", land, StringComparison.Ordinal);
        Assert.Contains(
            "return isNaN(top) ? readingLine() : Math.min(readingLine(), top + block.offsetHeight);",
            FunctionBody(script, "function stuckLine() {", "    "),
            StringComparison.Ordinal);
        Assert.Contains("top = Math.max(top, ", land, StringComparison.Ordinal);
        Assert.Contains("window.scrollTo({ top: top, behavior: 'instant' });", land, StringComparison.Ordinal);
        Assert.Contains("return window.scrollY < top - 1;", land, StringComparison.Ordinal);

        var settle = FunctionBody(script, "function settlePendingAnchor() {", "    ");
        Assert.Equal(1, Regex.Count(settle, @"querySelectorAll\('\[data-lazy\]'\)"));
        var beforeTarget = settle.IndexOf("Node.DOCUMENT_POSITION_FOLLOWING) !== 0) {", StringComparison.Ordinal);
        var readBefore = settle.IndexOf("mount(placeholder);", StringComparison.Ordinal);
        var keptAfter = settle.IndexOf("after.push(placeholder);", StringComparison.Ordinal);
        Assert.True(
            beforeTarget >= 0 && readBefore > beforeTarget && keptAfter > readBefore,
            "A placeholder the target follows is read; one after it is kept for the landing to weigh.");
        Assert.Matches(new Regex(@"if \(target\.hasAttribute\('data-lazy'\)\) \{\s*mount\(target\);\s*return;"), settle);
        Assert.Contains("var short = land(target);", settle, StringComparison.Ordinal);
        Assert.Contains("var reached = after.filter(approaching);", settle, StringComparison.Ordinal);
        Assert.Contains("if (!before && !(short && reached.length)) {", settle, StringComparison.Ordinal);

        var jumpTo = FunctionBody(script, "function jumpTo(key, focus, tab, field) {", "    ");
        Assert.Contains("jumpedKey = ownerKey(key);", jumpTo, StringComparison.Ordinal);
        Assert.Contains("pendingAnchor = { key: key };", jumpTo, StringComparison.Ordinal);
        Assert.Contains("mount(target, arrive);", jumpTo, StringComparison.Ordinal);
        Assert.EndsWith("settlePendingAnchor();\n        spy();", jumpTo.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        // The landing is the jump's one scroll.
        var markField = FunctionBody(script, "function markField(host, field) {", "    ");
        foreach (var body in new[] { settle, jumpTo, markField })
        {
            Assert.DoesNotContain("scrollIntoView", body, StringComparison.Ordinal);
            Assert.DoesNotContain("scrollTo(", body, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("function pendingLazyFor(", script, StringComparison.Ordinal);

        var spy = FunctionBody(script, "function spy() {", "    ");
        Assert.Contains(
            "var atBottom = window.innerHeight + window.scrollY >= document.documentElement.scrollHeight - 40;",
            spy,
            StringComparison.Ordinal);
        var heldJump = spy.IndexOf("if (jumpedKey && (pendingAnchor || atBottom)) {", StringComparison.Ordinal);
        var releasedJump = spy.IndexOf("jumpedKey = null;", StringComparison.Ordinal);
        Assert.True(
            heldJump >= 0 && releasedJump > heldJump,
            "The jumped link is held only while the jump is pending or the page is clamped at its bottom, and released otherwise.");

        Assert.Contains(
            "window.addEventListener(name, function () { pendingAnchor = null; jumpedKey = null; navigationVersion += 1; }, { passive: true });",
            script,
            StringComparison.Ordinal);
        // A resize lands a jump still settling again and lets go only a link held at the bottom.
        Assert.Matches(
            new Regex(@"window\.addEventListener\('resize', function \(\) \{\s*if \(!pendingAnchor\) \{\s*jumpedKey = null;\s*\}\s*measure\(\);\s*settlePendingAnchor\(\);\s*spy\(\);"),
            script);
    }

    /// <summary>
    /// Requests to edit: the asking page claims the Case only when
    /// the long poll says its request was accepted and the viewer now holds the lease, never
    /// because it saw the Case free; the holder's Accept waits for a change not yet sent to land;
    /// the asking page withdraws its request as it goes; and Escape does not close the popup.
    /// </summary>
    [Fact]
    public void TheEditRequestWatchClaimsOnlyAnAcceptedHandOverAndAcceptWaitsForTheCommit()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var watch = FunctionBody(script, "function onEditWatch(answer) {", "    ");
        var accepted = watch.IndexOf("if (state === 'accepted' && holder && holder.isViewer) {", StringComparison.Ordinal);
        Assert.True(accepted >= 0, "The asking page acts on an accepted request the viewer now holds.");
        var claimed = watch.IndexOf("enterHandedLease();", StringComparison.Ordinal);
        Assert.True(claimed > accepted, "The hand-over is taken up only inside the accepted branch.");
        Assert.DoesNotContain("requestSubmit", watch, StringComparison.Ordinal);
        Assert.DoesNotContain("requestSubmit", FunctionBody(script, "function bindEditWatch() {", "    "), StringComparison.Ordinal);
        // The hand-over is taken up from one place, and only the accepted branch reaches it.
        Assert.Equal(2, Regex.Count(script, @"enterHandedLease\("));
        var enter = FunctionBody(script, "function enterHandedLease() {", "    ");
        Assert.Contains("record.querySelector('[data-case-edit-form]')", enter, StringComparison.Ordinal);
        Assert.Contains("!claim.querySelector('[name=\"takeOver\"]')", enter, StringComparison.Ordinal);
        Assert.Contains("form.requestSubmit();", enter, StringComparison.Ordinal);
        Assert.Contains("afterCommit(function () {", enter, StringComparison.Ordinal);

        Assert.Contains("afterCommit(post, settled);", script, StringComparison.Ordinal);
        Assert.Matches(
            new Regex(@"window\.addEventListener\('pagehide', function \(\) \{\s*var withdraw = record\.querySelector\('\[data-case-edit-withdraw\]'\);\s*if \(withdraw && typeof navigator\.sendBeacon === 'function'\) \{"),
            script);
        Assert.Matches(
            new Regex(@"window\.addEventListener\('keydown', function \(event\) \{\s*var dialog = editRequestDialog\(\);\s*if \(event\.key === 'Escape' && dialog && !dialog\.hidden\) \{\s*event\.preventDefault\(\);\s*event\.stopPropagation\(\);\s*\}\s*\}, true\);"),
            script);
        // The watch follows every redraw as the heartbeat does.
        Assert.Equal(
            Regex.Count(script, @"\n\s*bindHeartbeat\(\);\r?\n\s*bindEditWatch\(\);"),
            Regex.Count(script, @"\n\s*bindHeartbeat\(\);"));
    }

    /// <summary>
    /// The valuation calculator keeps what the Save records nowhere (operator, 11 November
    /// 2026): an Other row ticked and still short of its name or amount and every control
    /// while no card is chosen are put back into a section drawn afresh, so a tick no
    /// longer disappears a second after it is made. Typing into a row ticks it, a row
    /// still being typed asks for no figure, and the Previous total loss tick box, which is no
    /// field of the Case form, never stands as a change not yet sent.
    /// </summary>
    [Fact]
    public void TheValuationCalculatorPutsBackWhatTheSaveRecordsNowhere()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var state = FunctionBody(script, "function otherState(row) {", "            ");
        Assert.Contains("counts: ticked && named && parseFloat(amount) > 0,", state, StringComparison.Ordinal);
        Assert.Contains("typing: ticked && !(named && parseFloat(amount) > 0),", state, StringComparison.Ordinal);

        var remember = FunctionBody(script, "function remember() {", "            ");
        Assert.Contains(".filter(function (row) { return otherState(row).typing; })", remember, StringComparison.Ordinal);
        Assert.Contains("unplaced: chosenCard() || !set ? null : {", remember, StringComparison.Ordinal);

        var putBack = FunctionBody(script, "function putBack() {", "            ");
        Assert.Contains("if (unplaced && unplaced.rows.length === all.length) {", putBack, StringComparison.Ordinal);
        Assert.Contains("filter(function (row) { return otherState(row).blank; });", putBack, StringComparison.Ordinal);
        // A card that arrived is worked out at once only into an empty Engineer's Value.
        Assert.Contains("if (chosenCard() && value && value.value === '') { schedule(); }", putBack, StringComparison.Ordinal);
        // What is put back was already sent, so it is the control's default.
        Assert.Contains("if (box) { box.checked = on; box.defaultChecked = on; }", script, StringComparison.Ordinal);
        Assert.Contains("if (box && value !== null) { box.value = value; box.defaultValue = value; }", script, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"\n\s*putBack\(\);\r?\n\s*paintAdditions\(\);\r?\n\s*paintPriorTotalLoss\(\);"), script);
        // Leaving the edit lets go of what was kept.
        Assert.Contains("if (!document.querySelector('[data-valuation-form]')) { kept = null; }", script, StringComparison.Ordinal);

        Assert.Contains(
            "if (toggle && typed !== toggle && event.isTrusted && typed.value !== '' && !toggle.checked) {",
            script,
            StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(script, @"remember\(\);\r?\n\s*if \(stillTyping\((control|typed)\)\) \{\r?\n\s*return;"));
        Assert.Contains("ptlToggle.defaultChecked = ptlToggle.checked;", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// Carrying forward saved PAV commentary binds on every mounted Report panel
    /// even when no wording list is drawn yet, and unticking Experian's
    /// pre-selected 20 % before a card exists is retained across redraws.
    /// </summary>
    [Fact]
    public void PavCommentaryCarryForwardBindsWithoutWordingListAndUntickingPreselectedPtlPersists()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var wordingBindAt = script.IndexOf("root.querySelectorAll('[data-report-wording]').forEach", StringComparison.Ordinal);
        var listenerAt = script.IndexOf("document.addEventListener('pegasus:carried-forward'", wordingBindAt, StringComparison.Ordinal);
        var missingListReturnAt = script.IndexOf("if (!list) {\n                return;\n            }", wordingBindAt, StringComparison.Ordinal);
        if (missingListReturnAt < 0)
        {
            missingListReturnAt = script.IndexOf("if (!list) {\r\n                return;\r\n            }", wordingBindAt, StringComparison.Ordinal);
        }

        Assert.True(wordingBindAt >= 0 && listenerAt > wordingBindAt && listenerAt < missingListReturnAt,
            "The PAV commentary carry-forward listener must bind before returning when [data-wording-list] is absent.");
        Assert.Contains(
            "if (box && box.checked === box.defaultChecked && (!area || area.value === area.defaultValue))",
            script,
            StringComparison.Ordinal);

        var remember = FunctionBody(script, "function remember() {", "            ");
        Assert.Contains("var ptlCleared = !!section.querySelector('[data-valuation-ptl-preselected=\"true\"]')", remember, StringComparison.Ordinal);
        Assert.Contains("var set = !!ptl || ptlCleared", remember, StringComparison.Ordinal);
    }

    /// <summary>
    /// Taking a snapshot of a Case video updates Files, notices, ribbon and Case
    /// version in place while keeping the video viewer open at its playback
    /// timestamp so several frames can be captured in one pass.
    /// </summary>
    [Fact]
    public void TakingAVideoSnapshotUpdatesFilesAndVersionWhileKeepingTheViewerOpen()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var applyStart = script.IndexOf("window.pegasusCaseWorkspaceApplySnapshot = function (html) {", StringComparison.Ordinal);
        Assert.True(applyStart >= 0, "window.pegasusCaseWorkspaceApplySnapshot is missing from case-workspace.js.");
        var applyEnd = script.IndexOf("\n    };", applyStart, StringComparison.Ordinal);
        var apply = script[applyStart..applyEnd];
        Assert.Contains("['[data-case-notices]', '[data-case-ribbon-facts]', '[data-case-ribbon-actions]', '[data-case-aside]']", apply, StringComparison.Ordinal);
        Assert.Contains("var nextFiles = parsed.getElementById('section-files');", apply, StringComparison.Ordinal);
        Assert.Contains("if (activeTab) { openSubTab(nextFiles, activeTab); }", apply, StringComparison.Ordinal);
        Assert.Contains("var version = form.querySelector('[name=\"expectedVersion\"], [name=\"expectedCaseVersion\"]');", apply, StringComparison.Ordinal);
        Assert.Contains("if (incoming.getAttribute('data-case-editing') === 'true') { redrawWanted = true; }", apply, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-viewer-host", apply, StringComparison.Ordinal);

        var snapshot = FunctionBody(script, "function snapshotVideo() {", "        ");
        Assert.Contains("video.pause();", snapshot, StringComparison.Ordinal);
        Assert.Contains("context2d.drawImage(video, 0, 0, canvas.width, canvas.height);", snapshot, StringComparison.Ordinal);
        Assert.Contains("canvas.toBlob(function (blob) {", snapshot, StringComparison.Ordinal);
        Assert.Contains("body.set('videoOccurrenceId', item.occurrenceId);", snapshot, StringComparison.Ordinal);
        Assert.Contains("body.set('timestampMs', String(timestampMs));", snapshot, StringComparison.Ordinal);
        Assert.Contains("body.set('operationKey', snapshotBaseKey + '-' + snapshotSequence);", snapshot, StringComparison.Ordinal);
        Assert.Contains("done = window.pegasusCaseWorkspaceApplySnapshot(html);", snapshot, StringComparison.Ordinal);
        Assert.Contains("[data-evidence-occurrence=\"' + item.occurrenceId + '\"]'", snapshot, StringComparison.Ordinal);
    }

    /// <summary>
    /// A choice that only says the value will be typed is not a value.
    /// Picking Manual entry at Inspect at,
    /// or a Custom labour rate, used to commit a save that changed nothing;
    /// the redraw after it drew the choice the record matched, so the pick
    /// jumped back. The commit passes a typed choice by, the choice left
    /// unsent holds its section, and Manual entry no longer empties the
    /// address: the box is selected to type over.
    /// </summary>
    [Fact]
    public void ATypedChoiceCommitsNothingUntilItsValueIsTyped()
    {
        var root = RepositoryRoot.Find();
        var script = File.ReadAllText(Path.Combine(root, "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var handler = FunctionBody(script, "    document.addEventListener('change', function (event) {", "    ");
        var passedBy = handler.IndexOf("if (typedChoice(control)) { return; }", StringComparison.Ordinal);
        Assert.True(passedBy >= 0, "The commit must pass a typed choice by.");
        Assert.True(passedBy < handler.IndexOf("if (compositeOf(control)) { scheduleCommit(); return; }", StringComparison.Ordinal));
        Assert.True(passedBy < handler.IndexOf("commitNow();", StringComparison.Ordinal));
        // A press on a radio is an input as well as a change, and a
        // composite's input waits out the idle and saves.
        var typing = FunctionBody(script, "    document.addEventListener('input', function (event) {", "    ");
        Assert.True(
            typing.IndexOf("if (typedChoice(control)) { return; }", StringComparison.Ordinal)
                < typing.IndexOf("scheduleCommit();", StringComparison.Ordinal),
            "A typed choice's input must schedule no commit.");
        Assert.Contains("if (typedChoice(control)) { return; }", typing, StringComparison.Ordinal);
        Assert.Contains("return !!chosen && chosen.hasAttribute('data-typed-choice');", script, StringComparison.Ordinal);

        var shared = Path.Combine(root, "src", "Pegasus.Web", "Pages", "Cases", "Shared");
        Assert.Contains(
            "data-typed-choice=\"@(choice.Kind == InspectionAddressChoiceKind.ManualEntry ? string.Empty : null)\"",
            File.ReadAllText(Path.Combine(shared, "_CaseInspectionAddress.cshtml")),
            StringComparison.Ordinal);
        Assert.Contains(
            "data-rate-custom data-typed-choice />",
            File.ReadAllText(Path.Combine(shared, "_CaseEstimate.cshtml")),
            StringComparison.Ordinal);

        // Custom with the card's own figure is still the card: only a figure
        // that moved is sent.
        var rate = FunctionBody(script, "    function bindRate(form) {", "    ");
        Assert.Contains("var moved = Number(hidden.value) !== Number(display.value);", rate, StringComparison.Ordinal);
        Assert.Contains("if (moved) { post(); }", rate, StringComparison.Ordinal);

        var site = File.ReadAllText(Path.Combine(root, "src", "Pegasus.Web", "wwwroot", "js", "site.js"));
        var manualStart = site.IndexOf("if (option.value === 'ManualEntry') {", StringComparison.Ordinal);
        Assert.True(manualStart >= 0, "site.js must keep its Manual entry branch.");
        var manual = site[manualStart..site.IndexOf("input.value = option.dataset.address || '';", manualStart, StringComparison.Ordinal)];
        Assert.Contains("input.select();", manual, StringComparison.Ordinal);
        Assert.DoesNotContain("input.value =", manual, StringComparison.Ordinal);
    }

    /// <summary>
    /// A save redraws the Report section, and the binder used to open every
    /// redrawn section on the Report tab: a fee typed on the Fee tab was
    /// answered by the Report pane. The section drawn again opens on the tab
    /// the operator was on.
    /// </summary>
    [Fact]
    public void TheReportSectionDrawnAgainOpensOnTheTabTheOperatorWasOn()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains("    var shown = 'report';", script, StringComparison.Ordinal);
        Assert.Contains("                shown = name;", script, StringComparison.Ordinal);
        Assert.Contains(
            "show(panes.some(function (pane) { return pane.getAttribute('data-report-pane') === shown; }) ? shown : 'report');",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain("            show('report');", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A section is drawn again after a save only while it holds nothing
    /// unsent, and a landed commit made only the Case form's own controls
    /// sent. A helper control with no form (an impact row, the salvage
    /// slider, the rate box, the Contract tick) sends its value through a
    /// hidden field, so once touched it read as unsent for the rest of the
    /// session and its section never followed a save again: Settlement kept
    /// an Engineer's Value the Case had moved on from. The commit samples the
    /// helpers with the form. The scale preview's slider is applied by its
    /// own form and keeps holding.
    /// </summary>
    [Fact]
    public void ALandedCommitMakesTheHelperControlsSentWithTheForm()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var helpers = FunctionBody(script, "    function helperControls() {", "    ");
        Assert.Contains("main.querySelectorAll('input, select, textarea')", helpers, StringComparison.Ordinal);
        Assert.Contains("return !control.form && !control.closest('[data-estimate-scale]');", helpers, StringComparison.Ordinal);
        Assert.Contains(
            "return Array.prototype.slice.call(form.elements).concat(helperControls()).map(function (control) {",
            script,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A hidden field a script fills (a damage marker, a rotation, a removed
    /// line) does not hold its section. A catch up answered while such a
    /// change waited to be sent drew the section as the server had it, and
    /// the commit then sent the page without the change. The answer is let
    /// go and the page catches up after the commit.
    /// </summary>
    [Fact]
    public void ACatchUpNeverDrawsOverAChangeWaitingToBeSent()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var catchUp = FunctionBody(script, "function catchUp(options) {", "    ");
        var waits = catchUp.IndexOf("if (commitTimer !== null || commitPending) {", StringComparison.Ordinal);
        Assert.True(waits >= 0, "A catch up must look for a change waiting to be sent.");
        Assert.True(waits < catchUp.IndexOf("swap(html, null, null, { catchUp: true, afterSave: afterSave })", StringComparison.Ordinal));
        Assert.Contains("if (afterSave) { redrawWanted = true; } else { catchUpWanted = true; }", catchUp, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Estimate's Contract repair bar writes Decisions' outcome and agreed
    /// sum, which live in another section. It held both from when it was
    /// bound; after a save drew Decisions again while the Estimate stayed, the
    /// bar wrote the sum into a control no longer on the page and nothing was
    /// saved. The partners are found as they are used and heard through one
    /// capturing listener on the document.
    /// </summary>
    [Fact]
    public void TheContractBarFindsDecisionsControlsAsItUsesThem()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        var bar = FunctionBody(script, "    function bindContract(form) {", "    ");
        Assert.Contains("function sum() { return sumId ? document.getElementById(sumId) : null; }", bar, StringComparison.Ordinal);
        Assert.Contains("function outcome() { return outcomeId ? document.getElementById(outcomeId) : null; }", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("var sum = document.getElementById(", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("var outcome = document.getElementById(", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("sum.addEventListener(", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("outcome.addEventListener(", bar, StringComparison.Ordinal);
        Assert.Contains("if (!bar || !bar.host.isConnected || !event.target || !event.target.id) { return; }", script, StringComparison.Ordinal);
        Assert.Contains("if (name === 'input' && event.target.id === bar.sumId) { bar.sumTyped(); }", script, StringComparison.Ordinal);
        Assert.Contains("if (name === 'change' && event.target.id === bar.outcomeId) { bar.outcomeChosen(); }", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// Answered estimate line ids must be applied to the rows that were
    /// actually posted (not by current DOM index), and any row in the grid that
    /// was not in that posted commit — including rows restored by Undo during a
    /// removal or Delete-all save — must have its retired lineId cleared.
    /// </summary>
    [Fact]
    public void CarriedForwardEstimateLineIdsMatchPostedRowsAndClearUnpostedRows()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-workspace.js"));

        Assert.Contains("command.estimateRows = estimateGrid", script, StringComparison.Ordinal);
        Assert.Contains("carryForward(parsed, command);", script, StringComparison.Ordinal);
        Assert.Contains("written: written ? written.value : ''", script, StringComparison.Ordinal);

        var grid = FunctionBody(script, "    function bindGrid(form) {", "    ");
        Assert.Contains("var postedRows = event.detail && event.detail.estimateRows ? event.detail.estimateRows : null;", grid, StringComparison.Ordinal);
        Assert.Contains("var emptied = !carrier.value && event.detail && event.detail.written && postedRows && !postedRows.length;", grid, StringComparison.Ordinal);
        Assert.Contains("if (!carrier.value && !emptied) {", grid, StringComparison.Ordinal);
        Assert.Contains("if (assigned.indexOf(row) < 0) {", grid, StringComparison.Ordinal);
        Assert.Contains("if (identity) { identity.value = ''; }", grid, StringComparison.Ordinal);
    }
}
