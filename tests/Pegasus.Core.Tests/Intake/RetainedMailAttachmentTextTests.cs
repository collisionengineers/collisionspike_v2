using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Forwarder = Pegasus.Core.Tests.ImageIntake.AutomaticImageIntakeTests.Forwarder;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// One attachment's text for a caseworker or the Automation actor: the
/// reader's text when it has some, else, for a scanned PDF, the text intake's
/// OCR already read from the same bytes, found by their hash (operator,
/// 1 December 2026, R1423).
/// </summary>
public sealed class RetainedMailAttachmentTextTests
{
    private const string PdfMediaType = "application/pdf";
    private const string ScanSha256 = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";
    private static readonly int[] TwoPages = [1, 2];
    private static readonly ActionActor Automation = ActionActor.Automation("pegasus-automation");

    [Fact]
    public async Task TheReadersTextIsReturnedAndNoOcrIsAskedFor()
    {
        var (useCase, ocr) = Arrange(new(1, "letter.pdf", PdfMediaType, "Our Ref: RA6459011", ScanSha256), Completed());

        var result = await useCase.ExecuteAsync(Automation, Guid.NewGuid(), 0);

        Assert.Equal("Our Ref: RA6459011", result?.Text);
        Assert.DoesNotContain(nameof(IIntakeOcrOperationStore.FindCompletedBySourceAsync), ocr.Calls);
    }

    [Fact]
    public async Task AScanWithNoTextLayerReturnsItsOcrPagesInPageOrder()
    {
        var (useCase, ocr) = Arrange(new(1, "scan.pdf", PdfMediaType, null, ScanSha256), Completed());

        var result = await useCase.ExecuteAsync(Automation, Guid.NewGuid(), 0);

        Assert.Equal(
            new RetainedMailAttachmentText(0, "scan.pdf", PdfMediaType, "Vehicle Reg: XX07 FOZ\n\nOur Ref: RA6459011", false),
            result);
        Assert.Contains(nameof(IIntakeOcrOperationStore.FindCompletedBySourceAsync), ocr.Calls);
    }

    [Fact]
    public async Task OcrTextIsCutAtTheCallersCap()
    {
        var (useCase, _) = Arrange(new(1, "scan.pdf", PdfMediaType, null, ScanSha256), Completed());

        var result = await useCase.ExecuteAsync(Automation, Guid.NewGuid(), 0, maximumCharacters: 7);

        Assert.Equal("Vehicle", result?.Text);
        Assert.True(result?.IsTruncated);
    }

    [Fact]
    public async Task AScanNotYetReadByOcrHasNoText()
    {
        var (useCase, _) = Arrange(new(1, "scan.pdf", PdfMediaType, null, ScanSha256), completed: null);

        var result = await useCase.ExecuteAsync(Automation, Guid.NewGuid(), 0);

        Assert.Null(result?.Text);
        Assert.False(result?.IsTruncated);
    }

    [Fact]
    public async Task AnAttachmentIntakeHoldsNoCopyOfIsNotLookedUp()
    {
        var (useCase, ocr) = Arrange(new(1, "photo.jpg", "image/jpeg", null), Completed());

        var result = await useCase.ExecuteAsync(Automation, Guid.NewGuid(), 0);

        Assert.Null(result?.Text);
        Assert.DoesNotContain(nameof(IIntakeOcrOperationStore.FindCompletedBySourceAsync), ocr.Calls);
    }

    private static (GetRetainedMailAttachmentText UseCase, Forwarder Ocr) Arrange(
        RetainedMailAttachmentTextRead read,
        IntakeOcrOperation? completed)
    {
        var queries = Forwarder.For<IRetainedMailQueries>(null);
        queries.Overrides[nameof(IRetainedMailQueries.ReadAttachmentTextAsync)] =
            _ => Task.FromResult<RetainedMailAttachmentTextRead?>(read);
        var ocr = Forwarder.For<IIntakeOcrOperationStore>(null);
        ocr.Overrides[nameof(IIntakeOcrOperationStore.FindCompletedBySourceAsync)] =
            args => Task.FromResult(
                completed is not null
                    && string.Equals((string?)args[0], completed.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    ? completed
                    : null);
        return (new GetRetainedMailAttachmentText((IRetainedMailQueries)queries.Proxy, (IIntakeOcrOperationStore)ocr.Proxy), ocr);
    }

    // Page 2 is listed first and page 1 carries the registration, so the
    // order the pages come back in proves they are put in page order.
    private static IntakeOcrOperation Completed() =>
        new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ScanSha256, 1_000, TwoPages, "ocr-key",
            IntakeOcrState.Completed, 1, "op-1", new string('e', 64),
            Result: new IntakeOcrResult(
                IntakeOcrState.Completed, "azure-document-intelligence", "prebuilt-layout", "2024-11-30", "op-1", new string('e', 64),
                [new IntakeOcrPage(2, " Our Ref: RA6459011 ", [], []), new IntakeOcrPage(1, "Vehicle Reg: XX07 FOZ", [], [])]),
            AnalysisCompleted: true);
}
