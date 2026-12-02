using MotorSurvey.Core;

namespace MotorSurvey.Web.Licensing;

/// <summary>One-time setup when the app starts: first company, moving older claims and users into it, and the first UBG admin.</summary>
public static class Tenancy
{
    public const string DefaultCompanyId = "ilaf";

    public static async Task BootstrapAsync(IServiceProvider sp)
    {
        var companies = sp.GetRequiredService<CompanyStore>();
        var users = sp.GetRequiredService<UserStore>();
        var store = sp.GetRequiredService<IClaimStore>();
        var cfg = sp.GetRequiredService<IConfiguration>();
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Tenancy");

        // 1. First company: the client the app was used for before companies existed
        if (companies.All().Count == 0)
        {
            var c = new Company { Id = DefaultCompanyId, Name = "ILAF Takaful", NameAr = "إيلاف للتأمين التكافلي" };
            companies.IssueLicense(c); companies.Upsert(c);
            log.LogInformation("Created company {Name} with license {Key} until {Until}", c.Name, c.LicenseKey, c.LicenseExpires);
        }
        var first = companies.Get(DefaultCompanyId);

        // 2. Older claims and users belong to that company
        if (first != null)
        {
            foreach (var claim in (await store.ListAsync(default)).Where(x => string.IsNullOrEmpty(x.CompanyId)))
            {
                claim.CompanyId = first.Id; claim.CompanyName = first.Name; claim.CompanyNameAr = first.NameAr;
                await store.SaveAsync(claim, default);
            }
            foreach (var u in users.All().Where(x => x.CompanyId is null && !x.IsUbg))
            {
                u.CompanyId = first.Id;
                u.Role = u.Role is "SuperAdmin" or Roles.CompanyAdmin ? Roles.CompanyAdmin : Roles.Staff;
                users.Upsert(u);
            }
        }

        // 3. At least one UBG admin
        if (!users.All().Any(u => u.IsUbg && u.Active))
        {
            var name = cfg["Ubg:AdminUser"] is { Length: > 0 } n ? n : "ubgadmin";
            var pw = cfg["Ubg:AdminPassword"] is { Length: >= 8 } p ? p : cfg["Survey:StaffKey"] is { Length: >= 8 } k ? k : Passwords.Generate();
            users.Upsert(new StaffUser
            {
                Username = name, DisplayName = "UBG Admin", Email = cfg["Ubg:AdminEmail"] ?? "", Role = Roles.Ubg,
                PasswordHash = Passwords.Hash(pw), MustChangePassword = true,
            });
            log.LogWarning("UBG admin created: sign in at /admin as '{User}'{Hint}", name,
                cfg["Ubg:AdminPassword"] is { Length: >= 8 } || cfg["Survey:StaffKey"] is { Length: >= 8 } ? " with UBG_ADMIN_PASSWORD (or STAFF_KEY)" : $" with password {pw}");
        }
    }
}
