using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace MotorSurvey.Web.Licensing;

public static class Roles
{
    public const string Ubg = "UbgAdmin";            // UBG: manages companies, users and licenses at /admin
    public const string CompanyAdmin = "CompanyAdmin"; // company: claims + ERP connection
    public const string Staff = "Staff";             // company: claims
}

public sealed class StaffUser
{
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = Roles.Staff;
    public string? CompanyId { get; set; }            // null for UBG admins
    public string PasswordHash { get; set; } = "";
    public bool MustChangePassword { get; set; }
    public bool Active { get; set; } = true;
    public int FailedLogins { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLogin { get; set; }
    // "Forgot password": a temporary password sent by email. The old password keeps working until the temporary one is used.
    public string? TempPasswordHash { get; set; }
    public DateTimeOffset? TempPasswordExpires { get; set; }
    public DateTimeOffset? LastResetRequest { get; set; }
    public bool HasPhoto { get; set; }
    public bool IsUbg => Role == Roles.Ubg;
}

/// <summary>PBKDF2 password hashes: "pbkdf2$iterations$salt$hash".</summary>
public static class Passwords
{
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2$100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }
    public static bool Verify(string password, string stored)
    {
        var p = stored.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2" || !int.TryParse(p[1], out var it)) return false;
        var salt = Convert.FromBase64String(p[2]); var want = Convert.FromBase64String(p[3]);
        var got = Rfc2898DeriveBytes.Pbkdf2(password, salt, it, HashAlgorithmName.SHA256, want.Length);
        return CryptographicOperations.FixedTimeEquals(got, want);
    }
    /// <summary>Readable random password, e.g. "Kq7m-Tz4p-Wd9x".</summary>
    public static string Generate()
    {
        const string a = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var s = new string(Enumerable.Range(0, 12).Select(_ => a[RandomNumberGenerator.GetInt32(a.Length)]).ToArray());
        return $"{s[..4]}-{s[4..8]}-{s[8..]}";
    }
}

/// <summary>All accounts (UBG admins and every company's users) in data/users.json.</summary>
public sealed class UserStore(string dataDir)
{
    private readonly string _file = Path.Combine(dataDir, "users.json");
    private readonly Lock _gate = new();
    private static readonly JsonSerializerOptions J = new() { WriteIndented = true };

    public List<StaffUser> All() { lock (_gate) return Load(); }
    private List<StaffUser> Load() => File.Exists(_file) ? JsonSerializer.Deserialize<List<StaffUser>>(File.ReadAllText(_file)) ?? [] : [];
    public StaffUser? Find(string username) => All().FirstOrDefault(u => u.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase));
    /// <summary>Sign-in name: the username or the email ID.</summary>
    public StaffUser? FindByLogin(string login)
    {
        var l = login.Trim();
        if (l.Length == 0) return null;
        return All().FirstOrDefault(u => u.Username.Equals(l, StringComparison.OrdinalIgnoreCase) || (u.Email.Length > 0 && u.Email.Equals(l, StringComparison.OrdinalIgnoreCase)));
    }
    public List<StaffUser> OfCompany(string companyId) => All().Where(u => u.CompanyId == companyId).ToList();
    public void Upsert(StaffUser u)
    {
        lock (_gate)
        {
            var list = Load(); list.RemoveAll(x => x.Username.Equals(u.Username, StringComparison.OrdinalIgnoreCase)); list.Add(u);
            Save(list);
        }
    }
    public void Delete(string username) { lock (_gate) { var list = Load(); list.RemoveAll(x => x.Username.Equals(username, StringComparison.OrdinalIgnoreCase)); Save(list); } }
    private void Save(List<StaffUser> list)
    {
        var tmp = _file + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(list.OrderBy(x => x.CompanyId).ThenBy(x => x.Username), J)); File.Move(tmp, _file, true);
    }
}

public sealed record Session(string Username, string DisplayName, string Role, string? CompanyId)
{
    public bool IsUbg => Role == Roles.Ubg;
    public bool IsAdmin => Role == Roles.CompanyAdmin;
}

public sealed record LoginResult(string? Token, Session? Session, StaffUser? User, Company? Company, string? Error, string? Code);

/// <summary>Sign-in by username or email ID, 12-hour session tokens (sent as X-Staff-Key / ?k=), lockout after 5 wrong passwords.</summary>
public sealed class AuthService(UserStore users, CompanyStore companies, IDataProtectionProvider dp)
{
    private readonly ITimeLimitedDataProtector _p = dp.CreateProtector("UniClaims.Session.v2").ToTimeLimitedDataProtector();
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    public const int MaxTries = 5;
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);

    /// <summary>portal: "ubg" for the UBG admin portal, "staff" for a company's claims screens.</summary>
    public LoginResult Login(string login, string password, string portal)
    {
        var u = users.FindByLogin(login);
        if (u is null) return Fail("Username or email ID is wrong.", "user");
        if (!u.Active) return Fail("This account is disabled. Please contact UBG.", "disabled");
        var now = DateTimeOffset.UtcNow;
        if (u.LockedUntil is { } lk && lk > now)
            return Fail($"Too many wrong passwords. Try again in {Math.Max(1, (int)Math.Ceiling((lk - now).TotalMinutes))} minutes.", "locked");
        var usedTemp = false;
        if (!Passwords.Verify(password, u.PasswordHash))
        {
            if (u.TempPasswordHash is { } th && u.TempPasswordExpires > now && Passwords.Verify(password, th)) usedTemp = true;
        }
        if (usedTemp)
        {
            u.PasswordHash = u.TempPasswordHash!; u.TempPasswordHash = null; u.TempPasswordExpires = null; u.MustChangePassword = true;
        }
        else if (!Passwords.Verify(password, u.PasswordHash))
        {
            u.FailedLogins++;
            var left = MaxTries - u.FailedLogins;
            if (left <= 0) { u.LockedUntil = now + LockFor; u.FailedLogins = 0; users.Upsert(u); return Fail($"Password is wrong. The account is locked for {(int)LockFor.TotalMinutes} minutes.", "locked"); }
            users.Upsert(u);
            return Fail($"Password is wrong. {left} {(left == 1 ? "try" : "tries")} left.", "password");
        }
        if (portal == "ubg" && !u.IsUbg) return Fail("This is a company user account. Choose \"Company user\" to sign in.", "portal");
        if (portal == "staff" && u.IsUbg) return Fail("This is a UBG admin account. Choose \"UBG admin\" to sign in.", "portal");
        Company? co = null;
        if (!u.IsUbg)
        {
            co = companies.Get(u.CompanyId);
            if (co is null || co.Deleted) return Fail("Your company account is not active. Please contact UBG.", "company");
            if (!co.LicenseValid) return Fail($"Your company's license expired on {co.LicenseExpires:dd MMM yyyy}. Please contact UBG to renew.", "expired");
        }
        u.FailedLogins = 0; u.LockedUntil = null; u.LastLogin = now; users.Upsert(u);
        var s = new Session(u.Username, u.DisplayName, u.Role, u.CompanyId);
        return new LoginResult(_p.Protect(JsonSerializer.Serialize(s), Lifetime), s, u, co, null, null);
        static LoginResult Fail(string e, string code) => new(null, null, null, null, e, code);
    }

    public static readonly TimeSpan ResetEvery = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan TempValid = TimeSpan.FromHours(24);

    /// <summary>A new session token (e.g. after the user changes their username).</summary>
    public string Issue(Session s) => _p.Protect(JsonSerializer.Serialize(s), Lifetime);

    public Session? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<Session>(_p.Unprotect(token));
            if (s is null) return null;
            return users.Find(s.Username) is { Active: true } u ? s with { Role = u.Role, DisplayName = u.DisplayName, CompanyId = u.CompanyId } : null;
        }
        catch { return null; }
    }
}
