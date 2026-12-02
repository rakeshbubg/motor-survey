using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MotorSurvey.Web.Licensing;

namespace MotorSurvey.Web.Erp;

/// <summary>One ERP connection per company, kept in data/companies/{id}/ (settings, Excel file, outbox).</summary>
public sealed class ErpRegistry(IConfiguration cfg, IWebHostEnvironment env, CompanyStore companies, IHttpClientFactory http,
                                ILoggerFactory logs, IDataProtectionProvider dp, JsonSerializerOptions json)
{
    private readonly ConcurrentDictionary<string, ErpManager> _all = new();

    public ErpManager Get(string companyId) => _all.GetOrAdd(companyId, id =>
    {
        var dir = companies.Dir(id);
        var settings = Path.Combine(dir, "erp_settings.json");
        if (!File.Exists(settings))
        {
            // the first company takes over the ERP set up before companies existed; new companies start with the sample Excel file
            var legacy = Path.Combine(companies.DataDir, "erp_settings.json");
            if (id == Tenancy.DefaultCompanyId && File.Exists(legacy)) File.Copy(legacy, settings);
            else
            {
                var xlsx = Path.Combine(dir, "erp_customers.xlsx");
                var sample = new[] { Path.Combine(companies.DataDir, "erp_customers.xlsx"), Path.Combine(env.ContentRootPath, "data", "erp_customers.xlsx") }.FirstOrDefault(File.Exists);
                if (!File.Exists(xlsx) && sample != null) File.Copy(sample, xlsx);
                File.WriteAllText(settings, JsonSerializer.Serialize(new ErpSettings { Provider = "Excel", ExcelPath = xlsx }, json));
            }
        }
        return new ErpManager(cfg, env.ContentRootPath, dir, http, logs, dp, json);
    });
}
