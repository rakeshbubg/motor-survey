namespace MotorSurvey.Web.Services;

public sealed class SurveyOptions
{
    /// <summary>Public https address customers open, e.g. https://survey.ilaf.com.kw. Empty = taken from the request.</summary>
    public string PublicBaseUrl { get; set; } = "";
    public int LinkValidHours { get; set; } = 48;
    /// <summary>Minutes the customer has to OPEN the link and start (consent). 0 = use LinkValidHours.</summary>
    public int LinkValidMinutes { get; set; } = 20;
    /// <summary>Once the customer has started, minutes they get to finish the photos and sign.</summary>
    public int FinishMinutes { get; set; } = 30;
    public TimeSpan LinkValid => LinkValidMinutes > 0 ? TimeSpan.FromMinutes(LinkValidMinutes) : TimeSpan.FromHours(LinkValidHours);
    /// <summary>Findings below this confidence are flagged for UW review (BR-12).</summary>
    public double ReviewConfidence { get; set; } = 0.70;
    /// <summary>Allow the phone's photo picker when the live camera is unavailable. Set false in production (BR-02).</summary>
    public bool AllowFileFallback { get; set; } = false;
    /// <summary>Let customers pick "Upload from gallery" as well as the live camera. Gallery photos are flagged for UW.</summary>
    public bool AllowGallery { get; set; } = false;
    /// <summary>Refuse consent and photos without a GPS location.</summary>
    public bool RequireGps { get; set; } = true;
    /// <summary>Compare new photos with an earlier claim on the same vehicle (AI before/after). Off for now.</summary>
    public bool ComparePrevious { get; set; } = false;
    public int MaxPhotoMb { get; set; } = 15;
    /// <summary>Key staff screens must send (header X-Staff-Key). Replace with Azure AD / Odoo login before go-live.</summary>
    public string StaffKey { get; set; } = "";
    public string DataFolder { get; set; } = "data";
}
