using System.Security.Cryptography;
using System.Text.Json;

namespace MotorSurvey.Web.Licensing;

/// <summary>A client company that UBG has given Uni claims to. Its license key and expiry are managed by UBG only.</summary>
public sealed class Company
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string ContactEmail { get; set; } = "";
    public bool HasLogo { get; set; }
    /// <summary>Footer printed at the bottom of every report page (up to 3 lines each).</summary>
    public string FooterEn { get; set; } = "";
    public string FooterAr { get; set; } = "";
    public bool FooterShowClaim { get; set; } = true;
    /// <summary>Pop-up in the survey when a photo is taken further than this from the first photo (metres).</summary>
    public double PhotoDistanceM { get; set; } = 5;
    /// <summary>True once an admin has saved the distance (older records with the old 3 m default move to 5 m).</summary>
    public bool DistanceChosen { get; set; }
    /// <summary>Server folder where each signed claim's photos and reports are also saved, in a sub-folder mobile_civilID. Empty = off.</summary>
    public string StorageFolder { get; set; } = "";
    public string LicenseKey { get; set; } = "";
    public DateOnly LicenseIssued { get; set; }
    public DateOnly LicenseExpires { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }

    public static DateOnly KuwaitToday => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
    /// <summary>Days until the license ends (0 = ends today, negative = expired).</summary>
    public int DaysLeft => LicenseExpires.DayNumber - KuwaitToday.DayNumber;
    public bool LicenseValid => !Deleted && DaysLeft >= 0;
    public string Status => Deleted ? "Deleted" : DaysLeft < 0 ? "Expired" : DaysLeft <= 3 ? "Expiring soon" : "Active";
    public string DisplayName(string lang) => lang == "ar" && !string.IsNullOrWhiteSpace(NameAr) ? NameAr : Name;
}

/// <summary>Companies in data/companies.json; each company's own files live in data/companies/{id}/.</summary>
public sealed class CompanyStore(string dataDir)
{
    public const int MaxUsers = 100;
    private readonly string _file = Path.Combine(dataDir, "companies.json");
    private readonly Lock _gate = new();
    private static readonly JsonSerializerOptions J = new() { WriteIndented = true };
    public string DataDir => dataDir;

    public string Dir(string id) { var d = Path.Combine(dataDir, "companies", id); Directory.CreateDirectory(d); return d; }
    public string LogoPath(string id) => Path.Combine(Dir(id), "logo.png");

    public List<Company> All() { lock (_gate) return Load(); }
    public Company? Get(string? id) => string.IsNullOrEmpty(id) ? null : All().FirstOrDefault(c => c.Id == id);
    private List<Company> Load()
    {
        var list = File.Exists(_file) ? JsonSerializer.Deserialize<List<Company>>(File.ReadAllText(_file)) ?? [] : [];
        foreach (var c in list) if (!c.DistanceChosen && c.PhotoDistanceM == 3) c.PhotoDistanceM = 5;
        return list;
    }

    public void Upsert(Company c)
    {
        lock (_gate)
        {
            var list = Load(); list.RemoveAll(x => x.Id == c.Id); list.Add(c);
            var tmp = _file + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(list.OrderBy(x => x.CreatedAt), J)); File.Move(tmp, _file, true);
        }
    }

    /// <summary>8 random letters and numbers, no look-alikes (0/O, 1/I/L), unique across companies.</summary>
    public string NewLicenseKey()
    {
        const string a = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        var used = All().Select(c => c.LicenseKey).ToHashSet();
        while (true)
        {
            var k = new string(Enumerable.Range(0, 8).Select(_ => a[RandomNumberGenerator.GetInt32(a.Length)]).ToArray());
            if (!used.Contains(k)) return k;
        }
    }

    public string NewId()
    {
        const string a = "abcdefghjkmnpqrstuvwxyz23456789";
        while (true)
        {
            var id = "co" + new string(Enumerable.Range(0, 6).Select(_ => a[RandomNumberGenerator.GetInt32(a.Length)]).ToArray());
            if (Get(id) is null) return id;
        }
    }

    /// <summary>New key, valid one year from today.</summary>
    public void IssueLicense(Company c)
    {
        c.LicenseKey = NewLicenseKey(); c.LicenseIssued = Company.KuwaitToday; c.LicenseExpires = c.LicenseIssued.AddYears(1);
    }
}
