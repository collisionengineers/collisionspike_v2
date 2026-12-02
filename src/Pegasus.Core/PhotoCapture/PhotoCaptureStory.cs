using System.Globalization;
using Pegasus.Core.Documents;

namespace Pegasus.Core.PhotoCapture;

/// <summary>
/// The one owner of a capture's story: the order its items are shown and
/// named in, the words the names use, and what each kind arrives as on the
/// Case. The order is the app's own: the overview all the
/// way round, each damaged area in marking order through its four stages,
/// the number plate, the VIN, the dashboard, then the additional information
/// that never goes into the report by itself.
/// </summary>
public static class PhotoCaptureStory
{
    /// <summary>The twelve damage zones the app's car diagram offers, in clockwise order from the front, keyed as the app keys them.</summary>
    public static IReadOnlyList<(string Key, string Label)> Zones { get; } =
    [
        ("front", "Front"),
        ("fd", "Front driver corner"),
        ("ds-f", "Driver side front"),
        ("ds-m", "Driver side middle"),
        ("ds-r", "Driver side rear"),
        ("rd", "Rear driver corner"),
        ("rear", "Rear"),
        ("rp", "Rear passenger corner"),
        ("ps-r", "Passenger side rear"),
        ("ps-m", "Passenger side middle"),
        ("ps-f", "Passenger side front"),
        ("fp", "Front passenger corner")
    ];

    /// <summary>The eight overview angles, clockwise from the front, by position 1 to 8.</summary>
    public static IReadOnlyList<string> OverviewAngles { get; } =
    [
        "Front",
        "Front driver corner",
        "Driver side",
        "Rear driver corner",
        "Rear",
        "Rear passenger corner",
        "Passenger side",
        "Front passenger corner"
    ];

    public const int OverviewCount = 8;

    /// <summary>The story groups that are not a damaged area; areas take the numbers between Overview and Number plate.</summary>
    public const int OverviewGroup = 1;
    private const int FirstAreaGroup = 2;
    public const int MaximumAreas = 12;
    public const int NumberPlateGroup = FirstAreaGroup + MaximumAreas;
    public const int VinGroup = NumberPlateGroup + 1;
    public const int DashboardGroup = VinGroup + 1;
    public const int SceneGroup = DashboardGroup + 1;
    public const int OtherVehicleGroup = SceneGroup + 1;
    public const int PaperworkGroup = OtherVehicleGroup + 1;
    public const int VideoGroup = PaperworkGroup + 1;

    /// <summary>
    /// The Damage group a loose damage photo files in, one taken outside any
    /// marked area: after every area the app can mark, so marking another
    /// area never renames it.
    /// </summary>
    public const int LooseDamageGroup = FirstAreaGroup + PhotoCaptureAreas.MaximumAreas;

    public static bool IsZone(string? key) =>
        key is not null && Zones.Any(zone => string.Equals(zone.Key, key, StringComparison.Ordinal));

    /// <summary>
    /// The area an item keeps: a damage photo's zone, or none, which makes it
    /// a loose damage photo. No other kind has an area.
    /// </summary>
    public static string? ItemArea(PhotoCaptureItemKind kind, string? area) =>
        kind == PhotoCaptureItemKind.Damage && IsZone(area) ? area : null;

    public static string ZoneLabel(string key) =>
        Zones.FirstOrDefault(zone => string.Equals(zone.Key, key, StringComparison.Ordinal)).Label
        ?? throw new ArgumentException($"'{key}' is not a damage zone.", nameof(key));

    /// <summary>
    /// The story group an item sits in; a damaged area's group follows the
    /// app's own area order (<see cref="PhotoCaptureAreas.Derive"/>), the
    /// item's area being the key zone the app tagged it with. A damage photo
    /// in no marked area is in <see cref="LooseDamageGroup"/>.
    /// </summary>
    public static int Group(PhotoCaptureItemKind kind, string? area, IReadOnlyList<string> markedZones)
    {
        ArgumentNullException.ThrowIfNull(markedZones);
        switch (kind)
        {
            case PhotoCaptureItemKind.Overview:
                return OverviewGroup;
            case PhotoCaptureItemKind.Damage:
                var areas = PhotoCaptureAreas.Derive(markedZones);
                var found = PhotoCaptureAreas.Find(areas, area);
                var index = found is null ? -1 : areas.ToList().IndexOf(found);
                return index < 0 ? LooseDamageGroup : FirstAreaGroup + Math.Min(index, MaximumAreas - 1);
            case PhotoCaptureItemKind.NumberPlate:
                return NumberPlateGroup;
            case PhotoCaptureItemKind.Vin:
                return VinGroup;
            case PhotoCaptureItemKind.Dashboard:
                return DashboardGroup;
            case PhotoCaptureItemKind.Scene:
                return SceneGroup;
            case PhotoCaptureItemKind.OtherVehicle:
                return OtherVehicleGroup;
            case PhotoCaptureItemKind.Paperwork:
                return PaperworkGroup;
            case PhotoCaptureItemKind.Video:
                return VideoGroup;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    /// <summary>
    /// The order inside a group: an overview by its angle, a damage photo by
    /// stage then by the order it was taken, everything else by the order it
    /// was taken.
    /// </summary>
    public static int Sequence(PhotoCaptureItemKind kind, PhotoCaptureStage? stage, int position) => kind switch
    {
        PhotoCaptureItemKind.Overview => position,
        PhotoCaptureItemKind.Damage => (int)(stage ?? PhotoCaptureStage.Extra) * 100 + position,
        _ => position
    };

    /// <summary>The operator-facing heading of one group, for the Case's Files → Images story and the Box name.</summary>
    public static string GroupLabel(int group, IReadOnlyList<string> markedZones)
    {
        ArgumentNullException.ThrowIfNull(markedZones);
        if (group == OverviewGroup)
        {
            return "Overview all the way round";
        }

        if (group >= FirstAreaGroup && group < NumberPlateGroup)
        {
            var index = group - FirstAreaGroup;
            var areas = PhotoCaptureAreas.Derive(markedZones);
            return index < areas.Count
                ? $"Damage – {areas[index].Label}"
                : "Damage";
        }

        return group switch
        {
            NumberPlateGroup => "Number plate",
            VinGroup => "VIN",
            DashboardGroup => "Dashboard",
            SceneGroup => "Accident scene",
            OtherVehicleGroup => "Other vehicle",
            PaperworkGroup => "Paperwork",
            VideoGroup => "Video",
            _ => "Photos"
        };
    }

    public static string StageLabel(PhotoCaptureStage stage) => stage switch
    {
        PhotoCaptureStage.Overview => "overview",
        PhotoCaptureStage.Closer => "closer",
        PhotoCaptureStage.CloseUp => "close-up",
        PhotoCaptureStage.Extra => "extra",
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    /// <summary>
    /// The digit a damage photo's stage shows as in its file name, in the
    /// order the app takes the stages.
    /// Its own list, so the name never follows the enum's numbering.
    /// </summary>
    private static int StageDigit(PhotoCaptureStage stage) => stage switch
    {
        PhotoCaptureStage.Overview => 1,
        PhotoCaptureStage.Closer => 2,
        PhotoCaptureStage.CloseUp => 3,
        PhotoCaptureStage.Extra => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    /// <summary>
    /// The item's file name: <c>GG-SS label.ext</c>, so the Case folder's own
    /// numbering (<c>NNN name</c>) is followed by the story position and a
    /// plain label. The Case folder stays flat (operator direction,
    /// 21 August 2026; 9 November 2026). The label uses only the app's own
    /// words: the zone and angle names and the stage. A damage photo taken at
    /// a stage carries the stage's digit before its two-digit position
    /// (<c>GG-SPP</c>: 1 overview, 2 closer, 3 close-up, 4 extra), so one
    /// area's names sort in story order; every other photo, a damage photo
    /// with no stage among them, keeps two digits. <see cref="Label"/> reads
    /// the name back.
    /// </summary>
    public static string FileName(
        PhotoCaptureItemKind kind,
        string? area,
        PhotoCaptureStage? stage,
        int position,
        int group,
        int sequence,
        string mediaType,
        string? originalFileName = null)
    {
        var label = kind switch
        {
            PhotoCaptureItemKind.Overview => position is >= 1 and <= OverviewCount
                ? OverviewAngles[position - 1]
                : "Overview",
            PhotoCaptureItemKind.Damage => (area is not null && IsZone(area) ? ZoneLabel(area) : "Damage")
                + (stage is { } s ? " " + StageLabel(s) : string.Empty),
            PhotoCaptureItemKind.NumberPlate => "Number plate",
            PhotoCaptureItemKind.Vin => "VIN",
            PhotoCaptureItemKind.Dashboard => "Dashboard",
            PhotoCaptureItemKind.Scene => "Accident scene",
            PhotoCaptureItemKind.OtherVehicle => "Other vehicle",
            PhotoCaptureItemKind.Paperwork => Path.GetFileNameWithoutExtension(originalFileName) is { Length: > 0 } paperwork
                ? "Paperwork " + paperwork
                : "Paperwork",
            PhotoCaptureItemKind.Video => "Walk-around video",
            _ => "Photo"
        };
        var place = sequence % 100;
        var number = kind == PhotoCaptureItemKind.Damage && stage is { } taken
            ? (StageDigit(taken) * 100 + place).ToString("000", CultureInfo.InvariantCulture)
            : place.ToString("00", CultureInfo.InvariantCulture);
        var name = string.Create(
            CultureInfo.InvariantCulture,
            $"{group:00}-{number} {label}{ExtensionFor(mediaType, originalFileName)}");
        return name.Length <= 120 ? name : name[..120];
    }

    /// <summary>
    /// A story file name's own words: the name without its story position
    /// (<c>GG-SS </c>, or <c>GG-SPP </c> for a damage photo taken at a stage)
    /// and its extension, so "02-201 Front driver corner closer.jpg" reads
    /// "Front driver corner closer". A name that is not a story name is
    /// answered without its extension.
    /// </summary>
    public static string Label(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (name.Length < 6 || !char.IsAsciiDigit(name[0]) || !char.IsAsciiDigit(name[1]) || name[2] != '-')
        {
            return name;
        }

        var digits = 0;
        while (3 + digits < name.Length && char.IsAsciiDigit(name[3 + digits]))
        {
            digits++;
        }

        var labelStart = 3 + digits + 1;
        return digits is 2 or 3 && labelStart < name.Length && name[labelStart - 1] == ' '
            ? name[labelStart..]
            : name;
    }

    /// <summary>Inspection images arrive In report; additional information does not (operator, 9 November 2026).</summary>
    public static bool StartsInReport(PhotoCaptureItemKind kind) => kind is
        PhotoCaptureItemKind.Overview
        or PhotoCaptureItemKind.Damage
        or PhotoCaptureItemKind.NumberPlate
        or PhotoCaptureItemKind.Vin
        or PhotoCaptureItemKind.Dashboard;

    /// <summary>Whether the kind is one of the inspection images, as against additional information.</summary>
    public static bool IsInspectionImage(PhotoCaptureItemKind kind) => StartsInReport(kind);

    /// <summary>The tag an item carries on arrival: another vehicle's photo is Third party (CONTEXT: Third-party vehicle evidence).</summary>
    public static IReadOnlyList<Guid> ArrivalTags(PhotoCaptureItemKind kind) =>
        kind == PhotoCaptureItemKind.OtherVehicle ? [ImageTagVocabulary.ThirdPartyId] : [];

    /// <summary>
    /// What an item files as on the Case, by its kind: paperwork and video are
    /// documents of type Other, paperwork sent as a JPEG or PNG included; a
    /// photograph declares none and files as an image.
    /// </summary>
    public static DocumentSemanticRole? DeclaredDocumentType(PhotoCaptureItemKind kind) =>
        IsPhotographKind(kind) ? null : DocumentSemanticRole.Other;

    public static bool IsPhotographKind(PhotoCaptureItemKind kind) => kind is not (PhotoCaptureItemKind.Paperwork or PhotoCaptureItemKind.Video);

    /// <summary>
    /// The order a Case's photo links stand in on its Files → Images:
    /// (v51 J): first the primary link, the
    /// latest that holds a photograph and is not cancelled, or else the
    /// latest; then the others, latest first. The Images bar shows the first
    /// and folds the rest under it, and the Case's images stand in the links'
    /// stories in this order.
    /// </summary>
    public static IReadOnlyList<CasePhotoCaptureStory> CaseOrder(IReadOnlyList<CasePhotoCaptureStory> stories)
    {
        ArgumentNullException.ThrowIfNull(stories);
        var latestFirst = stories
            .OrderByDescending(story => story.Capture.CreatedAtUtc)
            .ThenByDescending(story => story.Capture.Id)
            .ToArray();
        if (latestFirst.Length == 0)
        {
            return [];
        }

        var primary = Array.Find(latestFirst, story =>
                !story.Capture.IsRevoked && story.Items.Any(item => IsPhotographKind(item.Kind)))
            ?? latestFirst[0];
        return [primary, .. latestFirst.Where(story => !ReferenceEquals(story, primary))];
    }

    /// <summary>
    /// The name a photo's full-size original takes as the next version of the
    /// same Case image: the photo's own name, with
    /// the original's extension when its type differs.
    /// </summary>
    public static string OriginalFileName(string photoFileName, string mediaType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(photoFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        return Path.GetFileNameWithoutExtension(photoFileName) + ExtensionFor(mediaType, photoFileName);
    }

    public static bool AcceptsMediaType(PhotoCaptureItemKind kind, string mediaType) => kind switch
    {
        PhotoCaptureItemKind.Video => mediaType is Intake.IntakeUploadFilePolicy.Mp4MediaType
            or Intake.IntakeUploadFilePolicy.MovMediaType,
        PhotoCaptureItemKind.Paperwork => mediaType is "application/pdf" or "image/jpeg" or "image/png",
        _ => mediaType is "image/jpeg" or "image/png"
    };

    private static string ExtensionFor(string mediaType, string? originalFileName)
    {
        var extension = Intake.IntakeUploadFilePolicy.ExtensionFor(mediaType);
        if (extension.Length > 0)
        {
            return extension == ".jpeg" ? ".jpg" : extension;
        }

        var original = Path.GetExtension(originalFileName ?? string.Empty);
        return original.Length is > 0 and <= 5 ? original.ToLowerInvariant() : string.Empty;
    }
}
