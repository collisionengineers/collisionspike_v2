using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.CaseExport;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Custody page: logical removal and image tags.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseCustodyWebTests
{
    [Fact]
    public async Task CustodyPageBindsRemovalAndImageTags()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ILogicallyRemoveDocument>(services, store);
            Substitute<ITagCaseImage>(services, store);
            Substitute<IUntagCaseImage>(services, store);
        });
        var occurrenceId = Guid.NewGuid();
        var tagId = ImageTagVocabulary.ThirdPartyId;

        using var removed = await workspace.PostAsync(
            "Custody?handler=RemoveDocument",
            workspace.MutationForm("remove-document", "Duplicate scan", ("occurrenceId", occurrenceId.ToString("D"))));
        using var tagged = await workspace.PostAsync(
            "Custody?handler=TagImage",
            workspace.MutationForm(
                "tag-image",
                reason: string.Empty,
                ("occurrenceId", occurrenceId.ToString("D")),
                ("tagId", tagId.ToString("D"))));
        using var untagged = await workspace.PostAsync(
            "Custody?handler=UntagImage",
            workspace.MutationForm(
                "untag-image",
                reason: string.Empty,
                ("occurrenceId", occurrenceId.ToString("D")),
                ("tagId", tagId.ToString("D"))));
        // v26: the Custody page returns to the Files section.
        AssertPrg(removed, store.CaseId, "?section=files");

        // The tag and untag posts return to the Files section's Images tab —
        // not Overview — so the operator lands back on the tile they just
        // acted on (issue: the tab and the hash were dropped on every POST).
        AssertPrgToFilesImages(tagged, store.CaseId);
        AssertPrgToFilesImages(untagged, store.CaseId);

        var removal = Assert.Single(store.DocumentRemovals);
        AssertClaimant(workspace, removal.Actor);
        Assert.Equal(occurrenceId, removal.OccurrenceId);
        Assert.Equal(store.CaseVersion, removal.ExpectedCaseVersion);
        Assert.Equal(store.LeaseToken, removal.EditLeaseToken);
        Assert.Equal("remove-document", removal.OperationKey);
        Assert.Equal("Duplicate scan", removal.Reason);

        // A tag carries the same envelope the third-party confirmation it
        // replaced carried, and no reason: the tag is the statement.
        var applied = Assert.Single(store.ImageTagsApplied);
        AssertClaimant(workspace, applied.Actor);
        Assert.Equal(occurrenceId, applied.OccurrenceId);
        Assert.Equal(tagId, applied.TagId);
        Assert.Equal(store.CaseVersion, applied.ExpectedCaseVersion);
        Assert.Equal(store.LeaseToken, applied.EditLeaseToken);
        Assert.Equal($"tag-image:{tagId:N}", applied.OperationKey);

        var removedTag = Assert.Single(store.ImageTagsRemoved);
        AssertClaimant(workspace, removedTag.Actor);
        Assert.Equal(occurrenceId, removedTag.OccurrenceId);
        Assert.Equal(tagId, removedTag.TagId);
        Assert.Equal(store.CaseVersion, removedTag.ExpectedCaseVersion);
        Assert.Equal(store.LeaseToken, removedTag.EditLeaseToken);
        Assert.Equal($"untag-image:{tagId:N}", removedTag.OperationKey);

        await AssertRefusalKeepsEditModeAsync(
            workspace,
            "Custody?handler=RemoveDocument",
            workspace.MutationForm("remove-document-2", "Not this one", ("occurrenceId", occurrenceId.ToString("D"))));

        // The staff upload handler and its refusal path went with the "Retain
        // document" control: the file is already stored, so there was nothing
        // for a person to retain.
    }

    /// <summary>
    /// Tagging while editing keeps the edit session: the redirected page still
    /// renders in edit mode, with the Case's version and a lease in the edit
    /// form. The Case workspace script reads these from the response to move
    /// the unsaved draft's version and lease, so a later save is not stale.
    /// </summary>
    [Fact]
    public async Task TaggingAnImageWhileEditingLeavesTheEditSessionInTheRedirectedPage()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ITagCaseImage>(services, store);
        });

        using var tagged = await workspace.PostAsync(
            "Custody?handler=TagImage",
            workspace.MutationForm(
                "tag-image-editing",
                reason: string.Empty,
                ("occurrenceId", Guid.NewGuid().ToString("D")),
                ("tagId", ImageTagVocabulary.ThirdPartyId.ToString("D"))));
        AssertPrgToFilesImages(tagged, store.CaseId);
        var html = await GetHtmlAsync(workspace.Client, tagged.Headers.Location!.OriginalString);

        Assert.Contains("data-case-editing=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains(
            $"data-case-version=\"{store.CaseVersion.ToString(CultureInfo.InvariantCulture)}\"",
            html,
            StringComparison.Ordinal);
        var editForm = html[html.IndexOf("id=\"case-edit-form\"", StringComparison.Ordinal)..];
        editForm = editForm[..editForm.IndexOf("</form>", StringComparison.Ordinal)];
        Assert.Contains(
            $"name=\"editLeaseToken\" value=\"{store.LeaseToken}\"",
            editForm,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Change type on a Documents row: while editing, a row offers the button and its dialog, whose
    /// choices are Core's for that row and never Audit report; the dialog
    /// posts the type and a reason under the session's lease and comes back
    /// to Files with the session kept.
    /// </summary>
    [Fact]
    public async Task CustodyPageBindsADocumentTypeChangeFromTheRowsDialog()
    {
        var occurrenceId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            CaseDocuments =
            [
                Document(occurrenceId, versionId, "estimate.pdf", "application/pdf", DocumentSemanticRole.Other)
            ]
        };
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISetDocumentType>(services, store));

        var files = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=files");
        var row = DocumentRow(files, occurrenceId);
        Assert.Contains(CaseWorkspaceLabels.Files.ChangeType, row, StringComparison.Ordinal);
        Assert.Contains($"data-dialog-open=\"type-doc-{occurrenceId:D}\"", row, StringComparison.Ordinal);
        var dialog = Dialog(files, $"type-doc-{occurrenceId:D}");
        Assert.Contains(CaseWorkspaceLabels.Files.ChangeTypeTitle, dialog, StringComparison.Ordinal);
        Assert.Contains("name=\"semanticRole\"", dialog, StringComparison.Ordinal);
        Assert.Contains($"name=\"versionId\" value=\"{versionId:D}\"", dialog, StringComparison.Ordinal);
        Assert.Contains($"maxlength=\"{DocumentTypePolicy.MaximumReasonLength}\"", dialog, StringComparison.Ordinal);
        foreach (var role in DocumentTypePolicy.Choices(CaseFiles.Current(store.CaseDocuments).Single()))
        {
            Assert.Contains(
                $"<option value=\"{role}\">{OperatorLabels.DocumentRole(role)}</option>",
                dialog,
                StringComparison.Ordinal);
        }
        // Audit report is Mark as original report's alone; a PDF cannot
        // be an Image; the type the row has is not offered.
        foreach (var absent in new[] { DocumentSemanticRole.AuditReport, DocumentSemanticRole.Image, DocumentSemanticRole.Other, DocumentSemanticRole.OriginalSource })
        {
            Assert.DoesNotContain($"<option value=\"{absent}\">", dialog, StringComparison.Ordinal);
        }

        using var changed = await workspace.PostAsync(
            "Custody?handler=SetDocumentType",
            workspace.MutationForm(
                "set-document-type",
                "Filed as the wrong type.",
                ("occurrenceId", occurrenceId.ToString("D")),
                ("versionId", versionId.ToString("D")),
                ("semanticRole", DocumentSemanticRole.ExternalEstimate.ToString())));
        AssertPrg(changed, store.CaseId, "?section=files");

        var command = Assert.Single(store.DocumentTypeChanges);
        AssertClaimant(workspace, command.Actor);
        Assert.Equal(occurrenceId, command.OccurrenceId);
        Assert.Equal(versionId, command.VersionId);
        Assert.Equal(DocumentSemanticRole.ExternalEstimate, command.NewRole);
        Assert.Equal("Filed as the wrong type.", command.Reason);
        Assert.Equal(store.CaseVersion, command.ExpectedCaseVersion);
        Assert.Equal(store.LeaseToken, command.EditLeaseToken);
        Assert.Equal("set-document-type", command.OperationKey);
        var after = await workspace.GetWorkspaceAsync();
        Assert.Contains(CaseWorkspaceLabels.Files.TypeWasChanged, after, StringComparison.Ordinal);

        await AssertRefusalKeepsEditModeAsync(
            workspace,
            "Custody?handler=SetDocumentType",
            workspace.MutationForm(
                "set-document-type-2",
                "Not this one",
                ("occurrenceId", occurrenceId.ToString("D")),
                ("versionId", versionId.ToString("D")),
                ("semanticRole", DocumentSemanticRole.Correspondence.ToString())));
    }

    /// <summary>
    /// Case Files: each live file is a row carrying its name, its
    /// type, size and source, and the two things an operator does with it —
    /// View, which is the viewer's trigger, and Save as, which is the same
    /// authorised route asked to save instead of display. v26: the
    /// Case's custody is the head chip; a stored file wears no custody badge
    /// of its own.
    /// </summary>
    [Fact]
    public async Task CaseFilesSectionDrawsEachLiveFileWithItsCustodyPreviewAndSaveAs()
    {
        var occurrenceId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var estimateId = Guid.NewGuid();
        var researchId = Guid.NewGuid();
        var guideValuationId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            CaseDocuments =
            [
                Document(occurrenceId, versionId, "instruction.pdf", "application/pdf"),
                Document(estimateId, Guid.NewGuid(), "estimate.pdf", "application/pdf", DocumentSemanticRole.ExternalEstimate),
                Document(
                    researchId, Guid.NewGuid(), "research.pdf", "application/pdf",
                    DocumentSemanticRole.ValuationEvidence, source: DocumentSource.Automation),
                Document(
                    guideValuationId, Guid.NewGuid(), "valuation.pdf", "application/pdf",
                    DocumentSemanticRole.ValuationEvidence, source: DocumentSource.Generated)
            ]
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");
        var download =
            $"/Cases/{store.CaseId:D}/Documents/{occurrenceId:D}/Download?versionId={versionId:D}";

        var row = DocumentRow(html, occurrenceId);

        Assert.Contains("instruction.pdf", row, StringComparison.Ordinal);
        Assert.Contains("<span>" + CaseWorkspaceLabels.Files.View + "</span>", row, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.SaveAs, row, StringComparison.Ordinal);
        Assert.Contains($"data-download-href=\"{download}\"", row, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{download}&amp;inline=True", row, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-evidence-item", row, StringComparison.Ordinal);
        Assert.Contains("data-evidence-set", html, StringComparison.Ordinal);
        Assert.Contains("data-custody-chip", html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.CustodyState(DocumentCustodyStatus.Confirmed), row, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.AddEvidence, html, StringComparison.Ordinal);
        // Add evidence opens Upload for this Case: the destination is declared
        // before the upload.
        Assert.Contains($"href=\"/Upload?caseId={store.CaseId:D}\"", html, StringComparison.OrdinalIgnoreCase);
        // Estimate and Valuation Evidence are document types (operator, 22
        // October 2026); Valuation Evidence the Automation Actor filed wears
        // the AI tint, and a generated guide valuation report does not.
        var estimate = OperatorLabels.DocumentRole(DocumentSemanticRole.ExternalEstimate);
        var valuationEvidence = OperatorLabels.DocumentRole(DocumentSemanticRole.ValuationEvidence);
        Assert.Contains($"<span class=\"src-tag\">{estimate}</span>", DocumentRow(html, estimateId), StringComparison.Ordinal);
        Assert.Contains(
            $"<span class=\"src-tag src-tag--ai\">{valuationEvidence}</span>",
            DocumentRow(html, researchId),
            StringComparison.Ordinal);
        Assert.Contains(
            $"<span class=\"src-tag\">{valuationEvidence}</span>",
            DocumentRow(html, guideValuationId),
            StringComparison.Ordinal);
        // Change type is an edit-session action: read mode draws neither the
        // button nor its dialog.
        Assert.DoesNotContain(CaseWorkspaceLabels.Files.ChangeType, html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open=\"type-doc-", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stored Word document has View, which shows a PDF rendering of it:
    /// the button names the rendering, and the viewer's Download gives the
    /// row's own file. It is known by its media type, or by its name when it
    /// arrived as <c>application/octet-stream</c>. A file the viewer cannot
    /// show keeps Save as alone, and a Word document still being stored has
    /// no View until its custody is confirmed.
    /// </summary>
    [Fact]
    public async Task CaseFilesSectionGivesAStoredWordDocumentAViewOfItsPdfRendering()
    {
        var docxId = Guid.NewGuid();
        var docxVersionId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var docVersionId = Guid.NewGuid();
        var octetId = Guid.NewGuid();
        var octetVersionId = Guid.NewGuid();
        var textId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        var pdfId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            CaseDocuments =
            [
                Document(docxId, docxVersionId, "assessment.docx", WordDocxMediaType),
                Document(docId, docVersionId, "LETTER.DOC", "application/msword"),
                Document(octetId, octetVersionId, "report.docx", "application/octet-stream"),
                Document(textId, Guid.NewGuid(), "notes.txt", "text/plain"),
                Document(
                    pendingId, Guid.NewGuid(), "pending.docx", WordDocxMediaType,
                    custody: DocumentCustodyStatus.Pending),
                Document(pdfId, Guid.NewGuid(), "instruction.pdf", "application/pdf")
            ]
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");

        AssertWordView(DocumentRow(html, docxId), store.CaseId, docxId, docxVersionId, "assessment.docx");
        AssertWordView(DocumentRow(html, docId), store.CaseId, docId, docVersionId, "LETTER.DOC");
        AssertWordView(DocumentRow(html, octetId), store.CaseId, octetId, octetVersionId, "report.docx");

        // A text file is a download only.
        var text = DocumentRow(html, textId);
        Assert.Contains(OperatorLabels.CaseWorkspace.SaveAs, text, StringComparison.Ordinal);
        Assert.DoesNotContain("<span>" + CaseWorkspaceLabels.Files.View + "</span>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-document-preview", text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-evidence-item", text, StringComparison.Ordinal);
        Assert.DoesNotContain("&amp;inline=", text, StringComparison.OrdinalIgnoreCase);

        // A Word document still being stored has nothing to render yet.
        var pending = DocumentRow(html, pendingId);
        Assert.DoesNotContain("<span>" + CaseWorkspaceLabels.Files.View + "</span>", pending, StringComparison.Ordinal);
        Assert.DoesNotContain("data-document-preview", pending, StringComparison.Ordinal);
        Assert.DoesNotContain($"renderer={CaseDocumentPreviews.RenditionIdentity}", pending, StringComparison.Ordinal);

        // A PDF is still the viewer's own item, not a rendering.
        var pdf = DocumentRow(html, pdfId);
        Assert.Contains("data-evidence-item", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("data-document-preview", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain($"renderer={CaseDocumentPreviews.RenditionIdentity}", pdf, StringComparison.Ordinal);
    }

    private const string WordDocxMediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    /// <summary>
    /// One row's Word View: the rendering's address (the preview naming the
    /// current rendering), the viewer's fetch-first trigger with its busy
    /// state, the row's own file for Download, and not the viewer's direct
    /// item, which would show the Word bytes themselves.
    /// </summary>
    private static void AssertWordView(string row, Guid caseId, Guid occurrenceId, Guid versionId, string fileName)
    {
        var download = $"/Cases/{caseId:D}/Documents/{occurrenceId:D}/Download?versionId={versionId:D}";
        Assert.Contains("<span>" + CaseWorkspaceLabels.Files.View + "</span>", row, StringComparison.Ordinal);
        Assert.Contains(
            $"href=\"{download}&amp;inline=true&amp;renderer={CaseDocumentPreviews.RenditionIdentity}\"",
            row,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-document-preview", row, StringComparison.Ordinal);
        Assert.Contains("data-busy-label=", row, StringComparison.Ordinal);
        Assert.Contains($"data-download-href=\"{download}\"", row, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-file-name=\"{fileName}\"", row, StringComparison.Ordinal);
        Assert.DoesNotContain("data-evidence-item", row, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.SaveAs, row, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Files section is one panel with two tabs (issue 6). Documents lists
    /// every file as a row; Images lists the case's own image occurrences as
    /// tiles built from the case documents themselves — not from the intake
    /// receipts, which a manually created Case has none of, and which is why
    /// its photographs were invisible. The three galleries the section used to
    /// stack are gone, and so is the Third-party vehicle button the tags
    /// replaced (issue 5).
    /// </summary>
    [Fact]
    public async Task CaseFilesSectionDrawsOneDocumentsTabAndOneImagesTab()
    {
        var documentOccurrenceId = Guid.NewGuid();
        var documentVersionId = Guid.NewGuid();
        var imageOccurrenceId = Guid.NewGuid();
        var imageVersionId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            CaseDocuments =
            [
                Document(documentOccurrenceId, documentVersionId, "instruction.pdf", "application/pdf"),
                Document(
                    imageOccurrenceId,
                    imageVersionId,
                    "offside-front.jpg",
                    "image/jpeg",
                    DocumentSemanticRole.Image,
                    [
                        new(
                            ImageTagVocabulary.ThirdPartyId,
                            "Third party",
                            ImageTagColour.Amber,
                            IsBuiltIn: true,
                            new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero))
                    ])
            ]
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");

        Assert.Contains("data-file-tab=\"documents\"", html, StringComparison.Ordinal);
        Assert.Contains("data-file-tab=\"images\"", html, StringComparison.Ordinal);
        Assert.Contains("data-file-tab-panel=\"documents\"", html, StringComparison.Ordinal);
        Assert.Contains("data-file-tab-panel=\"images\"", html, StringComparison.Ordinal);
        // The image is a tile asking for the derived rendering, and it wears
        // its tag as a chip.
        Assert.Contains(
            $"/Cases/{store.CaseId:D}/Documents/{imageOccurrenceId:D}/Download?versionId={imageVersionId:D}&amp;inline=True&amp;size=thumb",
            html,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Third party", html, StringComparison.Ordinal);
        // One grid, not three: no instruction-photograph gallery, no report
        // cards and no per-intake gallery in this section.
        Assert.Equal(1, Occurrences(html, "data-image-grid>"));
        Assert.DoesNotContain("Instruction photographs", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-images=\"files\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Third-party vehicle", html, StringComparison.Ordinal);
        Assert.DoesNotContain("ConfirmThirdPartyVehicleEvidence", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// docs/design/README.md "No explanatory copy and page economy": a
    /// read-only visit renders no empty-state panel and no prose about how the
    /// page works. Both sentences this section used to carry are gone, and a
    /// case with no images draws no empty panel.
    /// </summary>
    [Fact]
    public async Task CaseFilesSectionCarriesNoExplanatoryCopyOrEmptyStatePanels()
    {
        var store = new RecordingCaseDetailsStore();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");

        Assert.DoesNotContain("Availability is not assumed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No vehicle images", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The vocabulary picker's own create-tag post also returns to the Files section's Images
    /// tab, both when it succeeds and when it is refused for a blank name — an operator adding a
    /// word to the vocabulary never loses their place on the tile they were tagging.
    /// </summary>
    [Fact]
    public async Task CreateImageTagRedirectsToFilesImagesOnSuccessAndOnRefusal()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<ICreateImageTag>(services, store);
        });

        using var blank = await workspace.PostAsync(
            "Custody?handler=CreateImageTag",
            workspace.MutationForm("create-image-tag", string.Empty, ("name", string.Empty), ("colour", "Blue")));
        AssertPrgToFilesImages(blank, store.CaseId);

        using var created = await workspace.PostAsync(
            "Custody?handler=CreateImageTag",
            workspace.MutationForm("create-image-tag-2", string.Empty, ("name", "Underside"), ("colour", "Grey")));
        AssertPrgToFilesImages(created, store.CaseId);

        var creation = Assert.Single(store.ImageTagsCreated);
        Assert.Equal("Underside", creation.Name);
        Assert.Equal(ImageTagColour.Grey, creation.Colour);
    }

    /// <summary>One Documents-tab row (v26 `.doc-row[data-document-row]`).</summary>
    private static string DocumentRow(string html, Guid occurrenceId)
    {
        var marker = html.IndexOf($"data-document-row=\"{occurrenceId:D}\"", StringComparison.Ordinal);
        Assert.True(marker >= 0, "The document row is not rendered.");
        var start = html.LastIndexOf("<div", marker, StringComparison.Ordinal);
        // Up to the next row, or the Images panel that follows the list.
        var end = html.IndexOf("data-document-row=", marker + 1, StringComparison.Ordinal);
        if (end < 0)
        {
            end = html.IndexOf("data-file-tab-panel=\"images\"", marker, StringComparison.Ordinal);
        }
        Assert.True(end > start, "The document row is not closed.");
        return html[start..end];
    }

    /// <summary>One row's dialog (the shared `_ReasonDialog`), from its backdrop to the end of its form.</summary>
    private static string Dialog(string html, string dialogId)
    {
        var start = html.IndexOf($"data-dialog=\"{dialogId}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The dialog is not rendered.");
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The dialog's form is not closed.");
        return html[start..end];
    }

    private static void AssertPrgToFilesImages(HttpResponseMessage response, Guid caseId)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location?.OriginalString ?? string.Empty;
        Assert.StartsWith($"/Cases/{caseId:D}", location, StringComparison.Ordinal);
        Assert.Contains("section=files", location, StringComparison.Ordinal);
        Assert.EndsWith("#case-files-images", location, StringComparison.Ordinal);
    }


    [Fact]
    public async Task CaseFilesRendersQueriesTableForLinkedQueryMailAndNoManualControls()
    {
        var forwardedId = Guid.NewGuid();
        var senderlessId = Guid.NewGuid();
        var receivedAtUtc = new DateTimeOffset(2031, 5, 6, 9, 15, 0, TimeSpan.Zero);
        var store = new RecordingCaseDetailsStore
        {
            CorrespondenceEmails =
            [
                new(
                    forwardedId,
                    receivedAtUtc,
                    "original@qdosassist.co.uk",
                    "Forwarding Desk",
                    "desk@collisionengineers.co.uk",
                    "Repair query",
                    null)
                {
                    Query = new(Guid.NewGuid(), true, null)
                },
                new(
                    senderlessId,
                    receivedAtUtc.AddMinutes(-1),
                    null,
                    null,
                    null,
                    "Sender unavailable",
                    MailCategory.Cancellation)
            ]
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

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");
        // v26: the Case's linked email is the Files section's Correspondence
        // tab, counted on its tab and listed as a plain table.
        Assert.Contains("data-file-tab=\"correspondence\">Correspondence · 2<", html, StringComparison.Ordinal);
        var queries = Correspondence(html);
        var visible = WebUtility.HtmlDecode(VisibleText(queries));

        foreach (var heading in new[] { OperatorLabels.CaseWorkspace.Received, OperatorLabels.CaseWorkspace.Sender, OperatorLabels.CaseWorkspace.Subject, OperatorLabels.CaseWorkspace.Type })
        {
            Assert.Contains(heading, visible, StringComparison.Ordinal);
        }
        Assert.Contains("06 May 2031 10:15", visible, StringComparison.Ordinal);
        Assert.Contains("original@qdosassist.co.uk", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("Forwarding Desk", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("desk@collisionengineers.co.uk", visible, StringComparison.Ordinal);
        Assert.Contains("Repair query", visible, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Inbox.Correspondence, visible, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Queries.Open, visible, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.MailClassification(MailCategory.Cancellation), visible, StringComparison.Ordinal);
        Assert.Contains("Sender unavailable", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("Sender not recorded", visible, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Inbox/{forwardedId:D}\"", queries, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"href=\"/Inbox/{senderlessId:D}\"", queries, StringComparison.OrdinalIgnoreCase);
        // The actions cell stays on one line. Each row is one the Inbox's own
        // e-mail dialog walks, and its subject opens it over the Case, in the
        // page's one mount; the Case draws no dialog of its own.
        Assert.Contains("<td class=\"row-actions nowrap\">", queries, StringComparison.Ordinal);
        Assert.Contains("data-mail-list=\"files\" data-correspondence>", html, StringComparison.Ordinal);
        foreach (var (id, subject) in new[] { (forwardedId, "Repair query"), (senderlessId, "Sender unavailable") })
        {
            Assert.Contains($"data-mail-row=\"{id:D}\"", queries, StringComparison.OrdinalIgnoreCase);
            var link = Regex.Match(queries, $"<a[^>]*href=\"/Inbox/{id:D}\"[^>]*>(?<subject>[^<]*)</a>", RegexOptions.IgnoreCase);
            Assert.True(link.Success, $"The row of {subject} does not link to its record.");
            Assert.Contains("data-mail-open", link.Value, StringComparison.Ordinal);
            Assert.Equal(subject, link.Groups["subject"].Value);
        }
        Assert.Equal(1, Regex.Count(html, "data-mail-dialog-root"));
        Assert.Contains($"data-mail-return-case=\"{store.CaseId:D}\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-case-message-dialog", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", queries, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<button", queries, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disabled", queries, StringComparison.OrdinalIgnoreCase);
        var pageText = WebUtility.HtmlDecode(VisibleText(html));
        foreach (var control in new[] { "Raise a query", "Reply", "Resolve", "Mark resolved" })
        {
            Assert.DoesNotContain(control, pageText, StringComparison.OrdinalIgnoreCase);
        }
    }


    [Fact]
    public async Task CaseFilesOmitsQueriesWhenNoLinkedQueryMailExists()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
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

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=files");

        Assert.Contains("data-file-tab=\"correspondence\">Correspondence · 0<", html, StringComparison.Ordinal);
        Assert.Contains("data-correspondence-empty", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-correspondence-row", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-mail-row", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Raise a query", html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The frame's fragment handler answers with one section body and nothing
    /// of the record around it, so a mounted section cannot replace the frame
    /// or another section.
    /// </summary>

    [Fact]
    public async Task TheLazyFilesFragmentDoesNotTouchCookieBackedEditState()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });

        using var response = await workspace.Client.GetAsync(
            $"/Cases/{store.CaseId:D}/Section?section=files");
        response.EnsureSuccessStatusCode();
        var fragment = await response.Content.ReadAsStringAsync();

        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        Assert.DoesNotContain("name=\"editLeaseToken\"", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=SaveAssetPreparation", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=CreateRequestUploadLink", fragment, StringComparison.Ordinal);
    }

    /// <summary>
    /// The browser repeats the token already rendered in its edit form only as
    /// section-rendering data. This retains supported Files controls without
    /// restoring or writing cookie-backed TempData from the async GET.
    /// </summary>

    [Fact]
    public async Task TheLazyFilesFragmentRendersEditLeaseFromItsHeaderWithoutSettingCookies()
    {
        var store = new RecordingCaseDetailsStore
        {
            CaseDocuments =
            [
                Document(Guid.NewGuid(), Guid.NewGuid(), "estimate.pdf", "application/pdf")
            ]
        };
        using var workspace = await EnterEditModeAsync(store, _ => { });
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Cases/{store.CaseId:D}/Section?section=files");
        request.Headers.Add("X-Pegasus-Edit-Lease", store.LeaseToken);

        using var response = await workspace.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var fragment = await response.Content.ReadAsStringAsync();

        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        Assert.Equal(store.LeaseToken, InputValue(fragment, "editLeaseToken"));
        Assert.DoesNotContain("handler=CreateRequestUploadLink", fragment, StringComparison.Ordinal);
    }


    [Fact]
    public async Task TheLazyFilesFragmentRejectsARenderHeaderWhenAnotherActorHoldsTheCase()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });
        store.LeaseHolder = Guid.NewGuid().ToString("D");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Cases/{store.CaseId:D}/Section?section=files");
        request.Headers.Add("X-Pegasus-Edit-Lease", store.LeaseToken);

        using var response = await workspace.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var fragment = await response.Content.ReadAsStringAsync();

        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        Assert.DoesNotContain("name=\"editLeaseToken\"", fragment, StringComparison.Ordinal);
    }


    [Fact]
    public async Task TheLazyFilesFragmentRejectsAWrongRenderLeaseTokenFromItsHolder()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, _ => { });
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Cases/{store.CaseId:D}/Section?section=files");
        request.Headers.Add("X-Pegasus-Edit-Lease", new string('b', CaseEditAuthority.LeaseTokenLength));

        using var response = await workspace.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var fragment = await response.Content.ReadAsStringAsync();

        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        Assert.DoesNotContain("name=\"editLeaseToken\"", fragment, StringComparison.Ordinal);
    }


    [Fact]
    public async Task TheLazyFilesFragmentRejectsAStaleRenderLeaseToken()
    {
        var store = new RecordingCaseDetailsStore { RenderLeaseIsCurrent = false };
        using var workspace = await EnterEditModeAsync(store, _ => { });
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Cases/{store.CaseId:D}/Section?section=files");
        request.Headers.Add("X-Pegasus-Edit-Lease", store.LeaseToken);

        using var response = await workspace.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var fragment = await response.Content.ReadAsStringAsync();

        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        Assert.DoesNotContain("name=\"editLeaseToken\"", fragment, StringComparison.Ordinal);
    }


    [Fact]
    public async Task ExportRouteBindsAntiforgeryHumanActorLeaseWorkflowVersionReasonAndKey()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        // Capture Review with an eligible native handoff. No external action
        // is required to assign the Engineer.
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.Review
        };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.AddSingleton<IGetCaseEditBasis>(store);
                SubstituteDetailsPageReaders(services, store);
                services.AddSingleton<ILeaseCaseForEdit>(store);
                Substitute<ICaseWorkflowQueries>(services, store);
                Substitute<IStaffAccountQueries>(services,
                    new StubStaffAccounts(Guid.NewGuid(), "Engineer", StaffRole.Engineer));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        var initial = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        using var claim = await client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(initial),
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", InputValue(initial, "operationKey"))));
        AssertPrg(claim, store.CaseId);

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}");
        Assert.Contains("name=\"expectedVersion\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"operationKey\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"editLeaseToken\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"reason\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(store.CaseId.ToString("D"), VisibleText(html), StringComparison.OrdinalIgnoreCase);

        // The export must post, because it records an action-history row and
        // a prefetched or refreshed GET must not be able to fire it. The
        // Actions menu carries the export as a posted form and no link to it
        // exists anywhere, and the export route answers a GET with a redirect
        // rather than a package (asserted below).
        Assert.Contains("Export case", VisibleText(html), StringComparison.Ordinal);
        Assert.DoesNotContain(
            $"href=\"/Cases/{store.CaseId:D}/Documents/Export",
            html,
            StringComparison.Ordinal);

        using var denied = await client.PostAsync(
            $"/Cases/{store.CaseId:D}/Documents/Export?handler=Bundle",
            new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);

        // A GET on the export route cannot produce the package: there is no GET
        // that exports, only one that returns a stale bookmark to the case.
        using var prefetched = await client.GetAsync(
            $"/Cases/{store.CaseId:D}/Documents/Export");
        AssertPrg(prefetched, store.CaseId);
        Assert.NotEqual(
            "application/zip",
            prefetched.Content.Headers.ContentType?.MediaType);
    }

    // The digest header is set from the archive's own SHA-256 before the body
    // is returned, so a client can check the file it received against it.
    [Fact]
    public async Task TheExportAnswersTheArchiveWithItsContentDigest()
    {
        var content = "synthetic archive bytes"u8.ToArray();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IExportCaseBundle>(
                services,
                new StubExportCaseBundle(new CaseExportBundle(content, sha256, [], sha256, "QDOS26001.zip"))));

        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Documents/Export?handler=Bundle",
            Form(workspace.AntiforgeryToken, ("operationKey", Guid.NewGuid().ToString("N"))));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsByteArrayAsync();
        var digest = Assert.Single(response.Headers.GetValues("Content-Digest"));
        Assert.Equal($"sha-256=:{Convert.ToBase64String(Convert.FromHexString(sha256))}:", digest);
        Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(body)));
    }

    [Fact]
    public async Task AnExportOfAVersionBoxNoLongerHoldsIsRefusedWithItsSentence()
    {
        var store = new RecordingCaseDetailsStore();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IExportCaseBundle>(services, new VersionNotHeldExport()));
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{store.CaseId:D}/Documents/Export?handler=Bundle")
        {
            Content = Form(workspace.AntiforgeryToken, ("operationKey", Guid.NewGuid().ToString("N")))
        };
        request.Headers.Add("X-Requested-With", "fetch");

        using var response = await workspace.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(
            "This generation can no longer be opened: Box no longer holds version 3 of this file.",
            await response.Content.ReadAsStringAsync());
    }

    private sealed class VersionNotHeldExport : IExportCaseBundle
    {
        public Task<ExportCaseBundleResult?> ExecuteAsync(
            ExportCaseBundleRequest request,
            CancellationToken cancellationToken = default) =>
            throw new Pegasus.Core.Documents.RetainedVersionUnavailableException(3);
    }

    private sealed class StubExportCaseBundle(CaseExportBundle bundle) : IExportCaseBundle
    {
        public Task<ExportCaseBundleResult?> ExecuteAsync(
            ExportCaseBundleRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ExportCaseBundleResult?>(new(bundle, [], []));
    }



    /// <summary>The Files section's Correspondence tab body (v26): the table of the Case's linked email.</summary>

    private static string Correspondence(string html)
    {
        var start = html.IndexOf("data-correspondence>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Correspondence tab is not rendered.");
        var end = html.IndexOf("</table>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Correspondence table is not rendered.");
        return html[start..end];
    }

}
