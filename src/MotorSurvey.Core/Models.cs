namespace MotorSurvey.Core;

/// <summary>A motor policy as held in the ERP (Excel mock or Odoo).</summary>
public sealed record Policy(
    string PolicyNo, string CustomerName, string Mobile, string Email,
    string Make, string Model, int Year, string Colour, string PlateNo, string Vin,
    string CoverType, DateOnly? PolicyStart, DateOnly? PolicyEnd, decimal? SumInsured, string UwHandler);

public enum ClaimStatus { LinkSent, InSurvey, Analysing, ReadyToSign, Filed, ErpFailed }

public sealed class Claim
{
    public string ClaimNo { get; set; } = "";
    public string PolicyNo { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Mobile { get; set; } = "";
    public string Email { get; set; } = "";
    /// <summary>Kuwait civil ID number: typed by staff at registration, or read by the AI from the civil ID photo.</summary>
    public string? CivilId { get; set; }
    public string? CivilIdRead { get; set; }
    /// <summary>Server folder the photos and report were saved to (company storage folder), and what happened.</summary>
    public string? ExportFolder { get; set; }
    public string? ExportNote { get; set; }
    public VehicleInfo Vehicle { get; set; } = new();
    public DateOnly? IncidentDate { get; set; }
    public string Handler { get; set; } = "";
    public string Channel { get; set; } = "WhatsApp";
    public string? LastDelivery { get; set; }
    public string Token { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public ClaimStatus Status { get; set; } = ClaimStatus.LinkSent;
    public string Language { get; set; } = "en";
    public DateTimeOffset? ConsentAt { get; set; }
    public GeoPoint? ConsentLocation { get; set; }
    public List<Photo> Photos { get; set; } = [];
    public List<Finding> Findings { get; set; } = [];
    public List<EvidenceCheck> Checks { get; set; } = [];
    public bool Flagged { get; set; }
    public string AiStatus { get; set; } = "pending";   // pending | ok | no-model | error
    public string? AiMessage { get; set; }
    public string? DetectorName { get; set; }
    /// <summary>AI recommendation for the underwriter (never shown to the customer).</summary>
    public AiReview? AiReview { get; set; }
    public string? SignaturePath { get; set; }
    public DateTimeOffset? SignedAt { get; set; }
    public string? ReportHash { get; set; }
    public string? ReportPath { get; set; }
    public string? ErpRef { get; set; }
    public string? ErpError { get; set; }
    public DateTimeOffset? FiledAt { get; set; }
    public bool Reviewed { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewNote { get; set; }
    /// <summary>Company (UBG client) that owns this claim, and its names at the time the claim was made (used on the survey, messages and report).</summary>
    public string CompanyId { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string CompanyNameAr { get; set; } = "";
    /// <summary>Set when the customer asks for a manual review before signing.</summary>
    public CustomerDispute? Dispute { get; set; }
    /// <summary>Delivery note of the manual-review email to UW.</summary>
    public string? UwNotice { get; set; }
    /// <summary>Delivery note of the confirmation email to the customer.</summary>
    public string? CustomerNotice { get; set; }
    /// <summary>PDF of the signed report (made after signing; null if PDF isn't available).</summary>
    public string? ReportPdfPath { get; set; }
    /// <summary>Comparison with photos from an earlier claim on the same vehicle (internal).</summary>
    public Comparison? Comparison { get; set; }

    public bool LinkUsable(DateTimeOffset now) =>
        now < ExpiresAt && Status is ClaimStatus.LinkSent or ClaimStatus.InSurvey or ClaimStatus.Analysing or ClaimStatus.ReadyToSign;
}

public sealed class VehicleInfo
{
    public string Make { get; set; } = "";
    public string Model { get; set; } = "";
    public int Year { get; set; }
    public string Colour { get; set; } = "";
    public string PlateNo { get; set; } = "";
    public string Vin { get; set; } = "";
    public string? Odometer { get; set; }
    public string? PlateRead { get; set; }
    public string? VinRead { get; set; }
}

public sealed record GeoPoint(double Lat, double Lng, double? AccuracyM);

public sealed class Photo
{
    public string Id { get; set; } = "";
    public string Slot { get; set; } = "";
    public string Label { get; set; } = "";
    public string Path { get; set; } = "";
    public string ContentType { get; set; } = "image/jpeg";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    /// <summary>Server receive time: the authoritative timestamp (phone clocks can be changed).</summary>
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? CapturedAtClient { get; set; }
    public GeoPoint? Location { get; set; }
    public bool LiveCamera { get; set; }
    public string Quality { get; set; } = "ok";
    public bool QualityOverride { get; set; }
    /// <summary>Street address the phone looked up for the stamp (may be empty).</summary>
    public string? Place { get; set; }
    /// <summary>Metres from the first photo with GPS (the car's spot); null for the first photo or without GPS.</summary>
    public double? FromFirstM { get; set; }
    /// <summary>The customer saw the "away from the car" pop-up and chose to continue.</summary>
    public bool FarWarned { get; set; }
    /// <summary>AI estimate: how much of the vehicle seen in this photo is damaged, 0-100 (null = not checked).</summary>
    public int? DamagePct { get; set; }
    /// <summary>Phone GPS error allowance (metres) for the distance check: both readings' accuracy added, capped at 20 m.</summary>
    public double? GpsSlackM { get; set; }
    /// <summary>True when this photo is clearly further than the limit from photo 1, after allowing for GPS error.</summary>
    public bool IsFar(double limitM) => FromFirstM is { } d && d - (GpsSlackM ?? 0) > limitM;
}

public sealed class Finding
{
    public string Type { get; set; } = "";        // Scratch | Minor dent | Dent | Other
    public string Part { get; set; } = "";
    public string Severity { get; set; } = "";    // Low | Medium | High
    public double Confidence { get; set; }
    public string PhotoId { get; set; } = "";
    public string PhotoLabel { get; set; } = "";
    public float[]? Box { get; set; }             // x, y, w, h as fractions of the image
    public bool NeedsReview { get; set; }
    public string? Note { get; set; }
    /// <summary>Arabic part name and note from the AI, for the Arabic report.</summary>
    public string? PartAr { get; set; }
    public string? NoteAr { get; set; }
}

public sealed record EvidenceCheck(bool? Ok, string Text);

/// <summary>Customer disagrees with the report: what is wrong and their note.</summary>
public sealed record CustomerDispute(List<string> Reasons, string Note, DateTimeOffset At);

/// <summary>Before/after comparison with the latest earlier claim on the same policy, plate or VIN.</summary>
public sealed class Comparison
{
    public string Status { get; set; } = "none";      // none | ok | no-ai | error
    public string Message { get; set; } = "";
    public string? PreviousClaimNo { get; set; }
    public DateTimeOffset? PreviousDate { get; set; }
    public string? Summary { get; set; }
    public List<ComparisonItem> Items { get; set; } = [];
}

public sealed class ComparisonItem
{
    public string Slot { get; set; } = "";
    public string Label { get; set; } = "";
    public string PreviousPhotoId { get; set; } = "";
    /// <summary>Stored path of the earlier photo (for the report).</summary>
    public string PreviousPath { get; set; } = "";
    public string CurrentPhotoId { get; set; } = "";
    /// <summary>New damage | Pre-existing | Repaired | No change | Different vehicle | Cannot compare | Not compared</summary>
    public string Verdict { get; set; } = "Not compared";
    public string? Note { get; set; }
}

/// <summary>AI review for UW. Recommendation: Approve | Inspect | Refer.</summary>
public sealed record AiReview(string Recommendation, string Summary, List<string> Reasons, double Confidence);

/// <summary>The photo positions a client must (or may) capture. BR-05: at least the 8 around the car; here 12 are required.</summary>
public static class Slots
{
    public sealed record Slot(string Key, string Label, bool Required);
    public static readonly IReadOnlyList<Slot> All =
    [
        new("front", "Front", true), new("fr", "Front-right corner", true), new("right", "Right side", true),
        new("rr", "Rear-right corner", true), new("rear", "Rear", true), new("rl", "Rear-left corner", true),
        new("left", "Left side", true), new("fl", "Front-left corner", true),
        new("top", "Top view", true),
        new("plate", "Number plate", true), new("vin", "Chassis number (VIN)", true), new("odo", "Odometer", true),
        new("civil", "Civil ID (front)", true), new("civilb", "Civil ID (back)", false),
        new("close1", "Damage close-up 1", true), new("close2", "Damage close-up 2", false), new("close3", "Damage close-up 3", false),
    ];
    /// <summary>Document photos (not the car): no damage check, no car-shape check.</summary>
    public static bool IsDocument(string key) => key is "civil" or "civilb";
    public static Slot? Find(string key) => All.FirstOrDefault(s => s.Key == key);
    public static int RequiredCount => All.Count(s => s.Required);
}
