using Pegasus.Core.Documents;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class CaseDocumentEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public int Ordinal { get; set; }
    public string SourceOccurrenceIdentity { get; set; } = string.Empty;

    // The Box folder the document is filed in (CaseCustodyFolders).
    public string CustodyFolder { get; set; } = CaseCustodyFolders.Case;

    // The subfolder of that folder the document is kept in, for a document
    // that is not one of the Case's own documents: null, or the one subfolder
    // a Case's folder has (CaseCustodyFolders.MarketResearch).
    public string? CustodySubfolder { get; set; }

    // The series a regenerated document belongs to: a later document of the
    // same series in the same folder is filed as a new version of its Box file
    // (CaseArtifactCustodyRequest.SeriesIdentity). Null outside any series.
    public string? SeriesIdentity { get; set; }
}

internal sealed class DocumentVersionEntity
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public int Version { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long ContentLength { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string? BoxFileId { get; set; }
    public string? BoxVersionId { get; set; }
    public string? PendingContentStorageKey { get; set; }
    public DocumentCustodyStatus CustodyStatus { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public bool IsCurrent { get; set; }
    public bool IsLogicallyRemoved { get; set; }
    public string? RemovalReason { get; set; }
    public string? RemovalOperationKey { get; set; }

    /// <summary>Whether the Worker read this version as an estimate; null until it has.</summary>
    public bool? IsRecognisedEstimate { get; set; }

    /// <summary>
    /// The format a recognised estimate was read in; null until it has been
    /// read or for a version that is not one, empty when a recognised
    /// version's format could not be determined.
    /// </summary>
    public string? RecognisedEstimateProvider { get; set; }
}

internal sealed class DocumentOccurrenceEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid VersionId { get; set; }
    public int Ordinal { get; set; }
    public DocumentSemanticRole SemanticRole { get; set; }
    public DocumentSource Source { get; set; }
    public string SourceOccurrenceIdentity { get; set; } = string.Empty;
    public DateTimeOffset RecordedAtUtc { get; set; }
    public string OperationKey { get; set; } = string.Empty;

    /// <summary>Whether the report uses this image; a new image is in it (operator, 26 September 2026).</summary>
    public bool InReport { get; set; } = true;

    /// <summary>The image's place among the images in the report.</summary>
    public int? SupportingOrder { get; set; }
    public short RotationDegrees { get; set; }
    public decimal? CropLeft { get; set; }
    public decimal? CropTop { get; set; }
    public decimal? CropWidth { get; set; }
    public decimal? CropHeight { get; set; }
    public long PreparationVersion { get; set; }
    public string? PreparedBy { get; set; }
    public DateTimeOffset? PreparedAtUtc { get; set; }

    /// <summary>Whether this image prints on a page of its own (v28 P41).</summary>
    public bool PreparationFullPage { get; set; }
}

/// <summary>
/// One entry of the shared image-tag vocabulary (Overview, Close-up, Third
/// party, Reflection and whatever staff add). Global, not case-scoped: the
/// same word means the same thing on every case.
/// </summary>
internal sealed class ImageTagEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string Colour { get; set; } = string.Empty;
    public bool IsBuiltIn { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public string CreateOperationKey { get; set; } = string.Empty;
    public long Version { get; set; }
}

/// <summary>One tag on one image occurrence, with who put it there and when.</summary>
internal sealed class DocumentOccurrenceTagEntity
{
    public Guid OccurrenceId { get; set; }
    public Guid TagId { get; set; }
    public string AppliedByKind { get; set; } = string.Empty;
    public string AppliedBySubjectId { get; set; } = string.Empty;
    public DateTimeOffset AppliedAtUtc { get; set; }
    public string OperationKey { get; set; } = string.Empty;
}
