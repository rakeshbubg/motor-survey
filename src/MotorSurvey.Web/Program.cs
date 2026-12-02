using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using MotorSurvey.Web.Licensing;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using MotorSurvey.Core;
using MotorSurvey.Web.Erp;
using MotorSurvey.Web.Services;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

builder.Services.Configure<SurveyOptions>(cfg.GetSection("Survey"));
var survey = cfg.GetSection("Survey").Get<SurveyOptions>() ?? new();
var dataDir = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, survey.DataFolder));
Directory.CreateDirectory(dataDir);

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(json);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IClaimStore>(new JsonClaimStore(dataDir, json));
builder.Services.AddSingleton<IFileStore>(new LocalFileStore(dataDir));
builder.Services.Configure<MessagingOptions>(cfg.GetSection("Messaging"));
builder.Services.AddHttpClient("twilio", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<PdfService>();
builder.Services.AddSingleton<MapTiles>();
builder.Services.AddSingleton<ReportBuilder>();
builder.Services.AddHttpClient("osm", h => { h.DefaultRequestHeaders.UserAgent.ParseAdd("UniClaims/1.0 (motor claim survey reports)"); h.Timeout = TimeSpan.FromSeconds(8); });
builder.Services.AddSingleton<LinkSender>();
builder.Services.AddSingleton<ILinkSender>(sp => sp.GetRequiredService<LinkSender>());
builder.Services.AddSingleton<IUwNotifier>(sp => sp.GetRequiredService<LinkSender>());
builder.Services.AddSingleton<IAccountMailer>(sp => sp.GetRequiredService<LinkSender>());
builder.Services.AddSingleton<ReportRenderer>();
builder.Services.AddSingleton<AnalysisQueue>();
builder.Services.AddHostedService<AnalysisWorker>();
builder.Services.AddScoped<ClaimService>();

// ---- ERP: chosen and configured in the staff console's "ERP connection" tab (Excel or Odoo) ----
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys"))).SetApplicationName("MotorSurvey");
// ---- companies (UBG clients), their licenses and users; each company has its own ERP connection ----
builder.Services.AddSingleton(new CompanyStore(dataDir));
builder.Services.AddSingleton(new UserStore(dataDir));
builder.Services.AddSingleton<AuthService>();
builder.Services.AddHttpClient("odoo", c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<ErpRegistry>();

// ---- AI engine: ONNX model if built with -p:UseOnnx=true and the model file exists ----
// ---- AI engine: Gemini (if a key is set), else the ONNX model, else manual review ----
var gemini = cfg.GetSection("Ai:Gemini").Get<GeminiOptions>() ?? new();
if (!string.IsNullOrWhiteSpace(gemini.ApiKey))
{
    builder.Services.AddHttpClient("gemini", c => c.Timeout = TimeSpan.FromSeconds(gemini.TimeoutSeconds + 10));
    builder.Services.AddSingleton<IDamageDetector>(sp => new GeminiDamageDetector(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("gemini"), gemini, sp.GetRequiredService<ILogger<GeminiDamageDetector>>()));
}
else
{
#if USE_ONNX
var ai = cfg.GetSection("Ai").Get<MotorSurvey.Ai.Onnx.OnnxDetectorOptions>() ?? new();
ai.ModelPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, ai.ModelPath));
if (File.Exists(ai.ModelPath)) builder.Services.AddSingleton<IDamageDetector>(new MotorSurvey.Ai.Onnx.OnnxDamageDetector(ai));
else builder.Services.AddSingleton<IDamageDetector, NoModelDetector>();
#else
builder.Services.AddSingleton<IDamageDetector, NoModelDetector>();
#endif
}

// ---- limits ----
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = (survey.MaxPhotoMb + 2) * 1024L * 1024);
builder.Services.Configure<FormOptions>(f => f.MultipartBodyLengthLimit = (survey.MaxPhotoMb + 1) * 1024L * 1024);
builder.Services.AddRateLimiter(r =>
{
    r.RejectionStatusCode = 429;
    r.AddPolicy("survey", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "x",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseRateLimiter();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Permissions-Policy"] = "camera=(self), geolocation=(self)";
    try { await next(); }
    catch (AppError e) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = e.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = e.Message });
    }
});
// Pages are sent with "?v=<start time>" on every script and style link, so after each update every browser
// (including customers' phones) loads the new scripts instead of an old copy it kept.
var assetVersion = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
string Page(string file) => System.Text.RegularExpressions.Regex.Replace(
    File.ReadAllText(Path.Combine(app.Environment.WebRootPath, file)), "(href|src)=\"(/(?:css|js)/[^\"?]+)\"", "$1=\"$2?v=" + assetVersion + "\"");
IResult PageResult(HttpContext ctx, string file)
{
    ctx.Response.Headers.CacheControl = "no-store";
    return Results.Content(Page(file), "text/html; charset=utf-8");
}
app.MapGet("/", (HttpContext ctx) => PageResult(ctx, "index.html"));
app.MapGet("/index.html", (HttpContext ctx) => PageResult(ctx, "index.html"));
app.UseDefaultFiles();
// Pages, styles and scripts: browsers must re-check on every load (cheap 304 when unchanged), so an update shows at once.
// The big TensorFlow/COCO libraries in /lib rarely change and stay cached for a week.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl =
        c.Context.Request.Path.StartsWithSegments("/lib") ? "public,max-age=604800" : "no-cache",
});
// The car-check model's weight files have no extension ("group1-shard1of2"): serve them from this one folder only.
var modelDir = Path.Combine(app.Environment.WebRootPath, "lib", "coco-ssd-lite");
if (Directory.Exists(modelDir))
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(modelDir),
        RequestPath = "/lib/coco-ssd-lite", ServeUnknownFileTypes = true, DefaultContentType = "application/octet-stream",
        OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "public,max-age=604800",
    });

string BaseUrl(HttpRequest r) => $"{r.Scheme}://{r.Host}";
string? Url(string? path, string key, string claimNo, string id) => path == null ? null : $"/api/staff/claims/{Uri.EscapeDataString(claimNo)}/files/{id}?k={Uri.EscapeDataString(key)}";

// ---------- client survey (link holder) ----------
app.MapGet("/s/{token}", (HttpContext ctx) => PageResult(ctx, "survey.html"));

// ---------- sign-in: company users at /, UBG admins at /admin ----------
app.MapGet("/admin", (HttpContext ctx) => PageResult(ctx, "admin.html"));
static string? SniffImage(byte[] b) =>
    b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? "image/png"
    : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg"
    : b.Length > 12 && System.Text.Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && System.Text.Encoding.ASCII.GetString(b, 8, 4) == "WEBP" ? "image/webp" : null;
object LicenseInfo(Company c) => new { expires = c.LicenseExpires, daysLeft = c.DaysLeft, warn = c.DaysLeft <= 3, status = c.Status };
object CompanyInfo(Company c) => new { c.Id, c.Name, c.NameAr, logo = c.HasLogo ? $"/api/brand/{c.Id}/logo" : null };
app.MapPost("/api/auth/login", (LoginRequest r, string? portal, AuthService auth) =>
{
    var res = auth.Login(r.Login ?? "", r.Password ?? "", portal == "ubg" ? "ubg" : "staff");
    if (res.Token is null) return Results.Json(new { error = res.Error, code = res.Code }, statusCode: 401);
    var u = res.User!;
    return Results.Ok(new
    {
        token = res.Token, user = new { u.Username, u.DisplayName, u.Email, u.Role, admin = u.Role == Roles.CompanyAdmin, mustChange = u.MustChangePassword },
        company = res.Company is { } c ? CompanyInfo(c) : null, license = res.Company is { } c2 ? LicenseInfo(c2) : null,
    });
}).RequireRateLimiting("survey");
// change your own password (also the forced change at first sign-in)
app.MapPost("/api/auth/password", (PasswordChange r, HttpRequest http, AuthService auth, UserStore users) =>
{
    var me = auth.Validate(http.Headers["X-Staff-Key"].FirstOrDefault());
    if (me is null || users.Find(me.Username) is not { } u) return Results.Json(new { error = "login" }, statusCode: 401);
    if (!Passwords.Verify(r.Current ?? "", u.PasswordHash)) return Results.Json(new { error = "Your current password is wrong." }, statusCode: 400);
    var n = r.New ?? "";
    if (n.Length < 8 || !n.Any(char.IsLetter) || !n.Any(char.IsDigit)) return Results.Json(new { error = "Use at least 8 characters, with letters and numbers." }, statusCode: 400);
    if (n == r.Current) return Results.Json(new { error = "Choose a password different from the current one." }, statusCode: 400);
    u.PasswordHash = Passwords.Hash(n); u.MustChangePassword = false; users.Upsert(u);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("survey");
// forgot password / new user: email a temporary password (at most once per 15 minutes per account)
app.MapPost("/api/auth/forgot", async (LoginRequest r, string? portal, HttpRequest http, UserStore users, CompanyStore companies, IAccountMailer mail, IOptions<SurveyOptions> o, CancellationToken ct) =>
{
    var u = users.FindByLogin(r.Login ?? "");
    if (u is null) return Results.Json(new { error = "Username or email ID is wrong.", code = "user" }, statusCode: 400);
    if ((portal == "ubg") != u.IsUbg) return Results.Json(new { error = u.IsUbg ? "This is a UBG admin account. Choose \"UBG admin\" first." : "This is a company user account. Choose \"Company user\" first.", code = "portal" }, statusCode: 400);
    if (!u.Active) return Results.Json(new { error = "This account is disabled. Please ask your admin.", code = "disabled" }, statusCode: 400);
    var co = u.IsUbg ? null : companies.Get(u.CompanyId);
    if (!u.IsUbg && co is not { LicenseValid: true }) return Results.Json(new { error = "Your company's license is not active. Please contact UBG.", code = "expired" }, statusCode: 400);
    if (string.IsNullOrWhiteSpace(u.Email)) return Results.Json(new { error = "No email ID is set for this account. Please ask your admin to reset your password.", code = "noemail" }, statusCode: 400);
    var now = DateTimeOffset.UtcNow;
    if (u.LastResetRequest is { } last && now - last < AuthService.ResetEvery)
    {
        var wait = Math.Max(1, (int)Math.Ceiling((AuthService.ResetEvery - (now - last)).TotalMinutes));
        return Results.Json(new { error = $"A password was already sent to {MaskEmail(u.Email)}. Check your inbox and spam folder. You can ask again in {wait} minute{(wait == 1 ? "" : "s")}; if it doesn't arrive, ask your admin.", code = "wait" }, statusCode: 429);
    }
    var pw = Passwords.Generate();
    u.TempPasswordHash = Passwords.Hash(pw); u.TempPasswordExpires = now + AuthService.TempValid; u.LastResetRequest = now; users.Upsert(u);
    var url = (string.IsNullOrWhiteSpace(o.Value.PublicBaseUrl) ? BaseUrl(http) : o.Value.PublicBaseUrl).TrimEnd('/') + "/login" + (u.IsUbg ? "?as=ubg" : "");
    var problem = await mail.SendAccountEmailAsync(u.Email, u.DisplayName, u.Username, co?.Name ?? "UBG", pw, url, true, ct);
    if (problem is not null)
    {
        u.TempPasswordHash = null; u.TempPasswordExpires = null; u.LastResetRequest = null; users.Upsert(u);
        return Results.Json(new { error = "The email could not be sent right now. Please ask your admin to reset your password.", code = "mail" }, statusCode: 502);
    }
    return Results.Ok(new { sentTo = MaskEmail(u.Email) });
}).RequireRateLimiting("survey");
static string MaskEmail(string e) { var at = e.IndexOf('@'); return at <= 1 ? e : e[0] + new string('•', Math.Min(6, at - 1)) + e[at..]; }
app.MapGet("/login", (HttpContext ctx) => PageResult(ctx, "login.html"));
// a company's logo (public: shown on the customer's survey page)
app.MapGet("/api/brand/{id}/logo", (string id, CompanyStore companies) =>
{
    if (companies.Get(id) is not { HasLogo: true } c || !File.Exists(companies.LogoPath(c.Id))) return Results.NotFound();
    var bytes = File.ReadAllBytes(companies.LogoPath(c.Id));
    return Results.File(bytes, SniffImage(bytes) ?? "application/octet-stream");
});

var s = app.MapGroup("/api/survey/{token}").RequireRateLimiting("survey");
object ClientView(Claim c, SurveyOptions o) => new
{
    c.ClaimNo, c.CustomerName, c.Status, c.ExpiresAt, c.Language, consent = c.ConsentAt != null,
    vehicle = new { c.Vehicle.Make, c.Vehicle.Model, c.Vehicle.Year, c.Vehicle.Colour, c.Vehicle.PlateNo, c.Vehicle.Vin, c.Vehicle.Odometer },
    slots = Slots.All, photos = c.Photos.Select(p => new { p.Slot, p.ReceivedAt, p.Quality, gps = p.Location != null, lat = p.Location?.Lat, lng = p.Location?.Lng, p.Place }),
    map = ReportRenderer.Map(c.Photos.Where(p => p.Location != null).Select(p => p.Location!)) is { } m ? new { m.Embed, m.Link, spread = Math.Round(m.SpreadM) } : null,
    c.AiStatus, c.AiMessage, c.Flagged, c.Findings, c.Checks, o.AllowFileFallback, o.AllowGallery, o.RequireGps, o.MaxPhotoMb,
    company = new { name = c.CompanyName, nameAr = c.CompanyNameAr, logo = $"/api/brand/{c.CompanyId}/logo" },
};
s.MapGet("", async (string token, ClaimService svc, IOptions<SurveyOptions> o, CancellationToken ct) => Results.Ok(ClientView(await svc.OpenAsync(token, ct), o.Value)));
s.MapPost("/consent", async (string token, ConsentRequest req, ClaimService svc, IOptions<SurveyOptions> o, CancellationToken ct) => Results.Ok(ClientView(await svc.ConsentAsync(token, req, ct), o.Value)));
s.MapPost("/photos", async (string token, HttpRequest http, ClaimService svc, CancellationToken ct) =>
{
    var form = await http.ReadFormAsync(ct);
    var file = form.Files.GetFile("photo") ?? throw new AppError(400, "photo missing");
    static double? D(string? v) => double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    await using var stream = file.OpenReadStream();
    var p = await svc.AddPhotoAsync(token, new PhotoUpload(form["slot"].ToString(), stream, file.Length, D(form["lat"]), D(form["lng"]), D(form["acc"]),
        DateTimeOffset.TryParse(form["capturedAt"], out var t) ? t : null, form["live"] == "true", form["quality"], form["qualityOverride"] == "true", form["place"]), ct);
    return Results.Ok(new { p.Slot, p.ReceivedAt, p.Quality, gps = p.Location != null });
}).DisableAntiforgery();
s.MapGet("/photos/{slot}", async (string token, string slot, ClaimService svc, IFileStore files, CancellationToken ct) =>
{
    var c = await svc.OpenAsync(token, ct);
    var p = c.Photos.FirstOrDefault(x => x.Slot == slot);
    return p == null ? Results.NotFound() : Results.File(files.FullPath(p.Path), p.ContentType);
});
s.MapPost("/analyze", async (string token, ClaimService svc, IOptions<SurveyOptions> o, CancellationToken ct) => Results.Ok(ClientView(await svc.RequestAnalysisAsync(token, ct), o.Value)));
s.MapPost("/sign", async (string token, SignRequest req, HttpRequest http, ClaimService svc, CancellationToken ct) =>
{
    var c = await svc.SignAsync(token, req, BaseUrl(http), ct);
    return Results.Ok(new { c.ClaimNo, c.Status, c.ReportHash, c.Handler, c.Flagged, filed = c.Status == ClaimStatus.Filed, disputed = c.Dispute != null });
});
// customer's copy of the report: draft before signing, signed copy for 7 days after
s.MapGet("/report", async (string token, bool? download, string? lang, ClaimService svc, ReportBuilder reports, CancellationToken ct) =>
{
    var c = await svc.CustomerReportClaimAsync(token, ct);
    var l = lang is "ar" or "en" ? lang : c.Language;
    var name = $"survey-report-{c.ClaimNo}{(l == "ar" ? "-ar" : "")}";
    if (download == true)   // PDF (falls back to the HTML page if PDF isn't available on this server)
    {
        var (bytes, isPdf) = await reports.PdfOrHtmlAsync(c, forCustomer: true, lang: l, ct);
        return Results.File(bytes, isPdf ? "application/pdf" : "text/html; charset=utf-8", name + (isPdf ? ".pdf" : ".html"));
    }
    return Results.Content(await reports.HtmlAsync(c, forCustomer: true, lang: l, forPdf: false, ct), "text/html; charset=utf-8");
});

// ---------- staff: claims desk + UW (session token in header X-Staff-Key or ?k=) ----------
var staff = app.MapGroup("/api/staff").AddEndpointFilter(async (ctx, next) =>
{
    var http = ctx.HttpContext; var sp = http.RequestServices;
    var token = http.Request.Headers["X-Staff-Key"].FirstOrDefault() ?? http.Request.Query["k"].FirstOrDefault();
    var session = sp.GetRequiredService<AuthService>().Validate(token);
    if (session is null || session.IsUbg) return Results.Json(new { error = "login" }, statusCode: 401);
    http.Items["session"] = session;
    var path = http.Request.Path.Value ?? "";
    if (path.StartsWith("/api/staff/me", StringComparison.OrdinalIgnoreCase)) return await next(ctx);
    if (sp.GetRequiredService<UserStore>().Find(session.Username) is { MustChangePassword: true }) return Results.Json(new { error = "password-change" }, statusCode: 403);
    if (sp.GetRequiredService<CompanyStore>().Get(session.CompanyId) is not { LicenseValid: true } co)
        return Results.Json(new { error = "license-expired" }, statusCode: 402);
    if (path.StartsWith("/api/staff/erp", StringComparison.OrdinalIgnoreCase) && !session.IsAdmin)
        return Results.Json(new { error = "Only your company admin can change the ERP connection." }, statusCode: 403);
    return await next(ctx);
});
Session Me(HttpContext h) => (Session)h.Items["session"]!;
ErpManager Erp(HttpContext h, ErpRegistry erps) => erps.Get(Me(h).CompanyId!);
staff.MapGet("/me", (HttpContext h, UserStore users, CompanyStore companies) =>
{
    var m = Me(h); var u = users.Find(m.Username); var c = companies.Get(m.CompanyId);
    return Results.Ok(new { m.Username, m.DisplayName, u?.Email, m.Role, admin = m.IsAdmin, mustChange = u?.MustChangePassword == true,
        company = c is null ? null : CompanyInfo(c), license = c is null ? null : LicenseInfo(c) });
});
staff.MapGet("/info", (HttpContext h, ErpRegistry erps, IDamageDetector det, IOptions<SurveyOptions> o, IOptions<MessagingOptions> m) =>
    Results.Ok(new { erp = Erp(h, erps).Name, ai = det.Name, aiReady = det.IsReady, o.Value.LinkValidHours, o.Value.ReviewConfidence,
        email = m.Value.Email.IsConfigured, sms = m.Value.Twilio.IsConfigured }));
staff.MapGet("/policies", async (HttpContext h, ErpRegistry erps, CancellationToken ct) => Results.Ok(await Erp(h, erps).GetPoliciesAsync(ct)));
staff.MapPost("/claims", async (NewClaimRequest req, HttpRequest http, ClaimService svc, CancellationToken ct) =>
{
    var (c, link, msg) = await svc.RegisterAsync(req, BaseUrl(http), Me(http.HttpContext), ct);
    return Results.Ok(new { claim = Summary(c), link, message = msg });
});
staff.MapPost("/claims/{no}/resend", async (string no, HttpRequest http, ClaimService svc, CancellationToken ct) =>
{
    var (c, link, msg) = await svc.ResendAsync(no, BaseUrl(http), Me(http.HttpContext), ct);
    return Results.Ok(new { claim = Summary(c), link, message = msg });
});
staff.MapGet("/claims", async (string? q, DateOnly? from, DateOnly? to, string? status, IClaimStore store, HttpContext h, CancellationToken ct) =>
{
    var me = Me(h);
    static string N(string? x) => new((x ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
    var nq = N(q);
    var list = (await store.ListAsync(ct)).Where(c => c.CompanyId == me.CompanyId &&
        (nq == "" || new[] { c.ClaimNo, c.PolicyNo, c.CustomerName, c.Vehicle.PlateNo, c.Vehicle.Vin }.Any(x => N(x).Contains(nq))) &&
        (from == null || DateOnly.FromDateTime(c.CreatedAt.UtcDateTime) >= from) && (to == null || DateOnly.FromDateTime(c.CreatedAt.UtcDateTime) <= to) &&
        (status switch { "flag" => c.Flagged && !c.Reviewed && c.Status == ClaimStatus.Filed, "filed" => c.Status == ClaimStatus.Filed,
                         "open" => c.Status < ClaimStatus.Filed, "erp" => c.Status == ClaimStatus.ErpFailed, _ => true }));
    return Results.Ok(list.Take(500).Select(Summary));
});
staff.MapGet("/claims/{no}", async (string no, HttpRequest http, ClaimService svc, CancellationToken ct) =>
{
    var c = await svc.RequiredFor(no, Me(http.HttpContext), ct);
    var key = http.Headers["X-Staff-Key"].FirstOrDefault() ?? http.Query["k"].FirstOrDefault() ?? "";
    return Results.Ok(new
    {
        summary = Summary(c), c.Vehicle, c.IncidentDate, c.Findings, c.Checks, c.AiMessage, c.AiReview, c.DetectorName, c.ConsentAt, c.SignedAt, c.ReportHash, c.ErpError, c.ReviewNote,
        c.Dispute, c.UwNotice, c.CustomerNotice,
        photos = c.Photos.Select(p => new { p.Id, p.Label, p.ReceivedAt, p.Location, p.Place, p.LiveCamera, p.Quality, p.QualityOverride, url = Url(p.Path, key, c.ClaimNo, p.Id),
            mapLink = p.Location is { } g ? ReportRenderer.MapLink(g) : null }),
        map = ReportRenderer.Map(c.Photos.Where(p => p.Location != null).Select(p => p.Location!)) is { } m ? new { m.Embed, m.Link, spread = Math.Round(m.SpreadM) } : null,
        comparison = c.Comparison is not { } cm ? null : new
        {
            cm.Status, cm.Message, cm.Summary, cm.PreviousClaimNo, cm.PreviousDate,
            items = cm.Items.Select(i => new { i.Label, i.Verdict, i.Note,
                previousUrl = Url(i.PreviousPhotoId, key, cm.PreviousClaimNo ?? "", i.PreviousPhotoId),
                currentUrl = Url(i.CurrentPhotoId, key, c.ClaimNo, i.CurrentPhotoId) }),
        },
        signatureUrl = Url(c.SignaturePath, key, c.ClaimNo, "signature"),
        reportUrl = c.ReportPath == null ? null : $"/api/staff/claims/{Uri.EscapeDataString(c.ClaimNo)}/report?k={Uri.EscapeDataString(key)}",
    });
});
staff.MapGet("/claims/{no}/files/{id}", async (string no, string id, ClaimService svc, IFileStore files, HttpContext h, CancellationToken ct) =>
{
    var c = await svc.RequiredFor(no, Me(h), ct);
    if (id == "signature" && c.SignaturePath != null) return Results.File(files.FullPath(c.SignaturePath), "image/png");
    var p = c.Photos.FirstOrDefault(x => x.Id == id);
    return p == null ? Results.NotFound() : Results.File(files.FullPath(p.Path), p.ContentType);
});
staff.MapGet("/claims/{no}/report", async (string no, bool? download, string? lang, ClaimService svc, IFileStore files, IClaimStore store, ReportBuilder reports, HttpContext h, CancellationToken ct) =>
{
    var c = await svc.RequiredFor(no, Me(h), ct);
    if (c.ReportPath == null) return Results.NotFound();
    if (lang == "ar")   // Arabic customer copy, e.g. to print or send to the customer
    {
        if (download != true) return Results.Content(await reports.HtmlAsync(c, forCustomer: true, lang: "ar", forPdf: false, ct), "text/html; charset=utf-8");
        var (ab, apdf) = await reports.PdfOrHtmlAsync(c, forCustomer: true, lang: "ar", ct);
        return Results.File(ab, apdf ? "application/pdf" : "text/html; charset=utf-8", $"survey-{c.ClaimNo}-ar.{(apdf ? "pdf" : "html")}");
    }
    if (download == true)   // the signed record as PDF (made from the stored, fingerprinted report)
    {
        if (c.ReportPdfPath == null || !File.Exists(files.FullPath(c.ReportPdfPath)))
        {
            var pdf = await reports.PdfFromHtmlAsync(await File.ReadAllTextAsync(files.FullPath(c.ReportPath), ct), ct);
            if (pdf != null) { c.ReportPdfPath = await files.SaveAsync(c.ClaimNo, "report.pdf", new MemoryStream(pdf), ct); await store.SaveAsync(c, ct); }
        }
        if (c.ReportPdfPath != null) return Results.File(files.FullPath(c.ReportPdfPath), "application/pdf", $"survey-{c.ClaimNo}.pdf");
        return Results.File(files.FullPath(c.ReportPath), "text/html; charset=utf-8", $"survey-{c.ClaimNo}.html");
    }
    return Results.File(files.FullPath(c.ReportPath), "text/html; charset=utf-8");
});
staff.MapGet("/claims/{no}/payload", async (string no, ClaimService svc, HttpContext h, CancellationToken ct) => Results.Ok(svc.Payload(await svc.RequiredFor(no, Me(h), ct))));
staff.MapPost("/claims/{no}/review", async (string no, ReviewRequest req, ClaimService svc, HttpContext h, CancellationToken ct) => { await svc.ReviewAsync(no, req.Note, Me(h), ct); return Results.Ok(); });
staff.MapPost("/claims/{no}/retry-erp", async (string no, ClaimService svc, HttpContext h, CancellationToken ct) => Results.Ok(Summary(await svc.RetryErpAsync(no, Me(h), ct))));

// ---------- staff: ERP connection tab ----------
object ErpView(ErpManager m) => new
{
    active = m.Settings.Provider, name = m.Name, m.Settings.UpdatedAt,
    providers = new object[]
    {
        new { id = "Excel", title = "Excel file (demo ERP)", description = "Policies from an .xlsx file; signed surveys saved to the outbox folder.", available = true },
        new { id = "Odoo", title = "Odoo", description = "Policies from your Odoo model; report and photos attached to the policy with a chatter note.", available = true },
        new { id = "Dynamics", title = "Microsoft Dynamics 365", description = "Planned connector.", available = false },
        new { id = "SAP", title = "SAP Business One", description = "Planned connector.", available = false },
    },
    excel = new { path = m.Settings.ExcelPath, fileName = Path.GetFileName(m.Settings.ExcelPath), exists = File.Exists(m.Settings.ExcelPath) },
    odoo = new { m.Settings.Odoo.Url, m.Settings.Odoo.Database, m.Settings.Odoo.Username, m.Settings.Odoo.Api, m.Settings.Odoo.PolicyModel,
                 m.Settings.Odoo.PostChatterNote, fields = OdooErpClient.AppFields.ToDictionary(f => f, f => m.Settings.Odoo.Fields.GetValueOrDefault(f, "")), hasKey = m.HasOdooKey },
};
ErpSettings FromRequest(ErpManager m, ErpConfigRequest r)
{
    var provider = ErpManager.Providers.FirstOrDefault(p => string.Equals(p, r.Provider, StringComparison.OrdinalIgnoreCase)) ?? throw new AppError(400, "This ERP is not available yet");
    var o = r.Odoo ?? new OdooOptions();
    if (provider == "Odoo")
    {
        if (!Uri.TryCreate(o.Url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) throw new AppError(400, "Enter the Odoo address, e.g. https://yourcompany.odoo.com");
        if (string.IsNullOrWhiteSpace(o.PolicyModel)) throw new AppError(400, "Enter the Odoo model that holds motor policies");
        if (string.IsNullOrWhiteSpace(r.ApiKey) && !m.HasOdooKey) throw new AppError(400, "Enter the Odoo API key");
        o.Fields = o.Fields.Where(kv => OdooErpClient.AppFields.Contains(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        o.Url = o.Url.TrimEnd('/'); o.ApiKey = "";
    }
    return new ErpSettings { Provider = provider, ExcelPath = m.Settings.ExcelPath, Odoo = provider == "Odoo" ? o : m.Settings.Odoo, OdooKeyProtected = m.Settings.OdooKeyProtected };
}
staff.MapGet("/erp", (HttpContext h, ErpRegistry erps) => Results.Ok(ErpView(Erp(h, erps))));
staff.MapPost("/erp/test", async (ErpConfigRequest r, HttpContext h, ErpRegistry erps, CancellationToken ct) =>
{
    var m = Erp(h, erps);
    var client = m.Build(FromRequest(m, r), r.ApiKey);
    try
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var list = await client.GetPoliciesAsync(ct);
        return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds, count = list.Count, sample = list.Take(3) });
    }
    catch (Exception ex) { return Results.Ok(new { ok = false, error = ex.GetBaseException().Message }); }
});
staff.MapPost("/erp/fields", async (ErpConfigRequest r, HttpContext h, ErpRegistry erps, CancellationToken ct) =>
{
    var m = Erp(h, erps);
    if (m.Build(FromRequest(m, r), r.ApiKey) is not OdooErpClient odoo) throw new AppError(400, "Field list is for Odoo only");
    try { return Results.Ok(new { ok = true, fields = (await odoo.GetModelFieldsAsync(ct)).Select(f => new { f.Name, f.Label, f.Type }) }); }
    catch (Exception ex) { return Results.Ok(new { ok = false, error = ex.GetBaseException().Message }); }
});
staff.MapPost("/erp/save", async (ErpConfigRequest r, HttpContext h, ErpRegistry erps, CancellationToken ct) =>
{
    var m = Erp(h, erps);
    await m.SaveAsync(FromRequest(m, r), r.ApiKey, ct);
    return Results.Ok(ErpView(m));
});
staff.MapPost("/erp/excel", async (HttpRequest http, ErpRegistry erps, CancellationToken ct) =>
{
    var m = Erp(http.HttpContext, erps);
    var form = await http.ReadFormAsync(ct);
    var f = form.Files.GetFile("file") ?? throw new AppError(400, "Choose an .xlsx file");
    if (!f.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || f.Length > 10 * 1024 * 1024) throw new AppError(400, "Upload an .xlsx file under 10 MB");
    var dest = Path.Combine(m.DataDir, "erp_customers.xlsx");
    var tmp = dest + ".upload";
    await using (var fs = File.Create(tmp)) await f.CopyToAsync(fs, ct);
    int count;
    try { count = XlsxReader.ReadSheet(tmp, "Policies").Count(r => !string.IsNullOrWhiteSpace(r.GetValueOrDefault("PolicyNo"))); }
    catch (Exception ex) { File.Delete(tmp); throw new AppError(400, "Could not read the file: " + ex.Message + ". It needs a sheet named Policies with the same columns as the sample."); }
    File.Move(tmp, dest, overwrite: true);
    var s = m.Settings;
    await m.SaveAsync(new ErpSettings { Provider = s.Provider, ExcelPath = dest, Odoo = s.Odoo, OdooKeyProtected = s.OdooKeyProtected }, null, ct);
    return Results.Ok(new { count, view = ErpView(m) });
}).DisableAntiforgery();

// ---------- UBG admin portal API (/admin): companies, their users and licenses ----------
var ubg = app.MapGroup("/api/ubg").AddEndpointFilter(async (ctx, next) =>
{
    var http = ctx.HttpContext; var sp = http.RequestServices;
    var me = sp.GetRequiredService<AuthService>().Validate(http.Request.Headers["X-Staff-Key"].FirstOrDefault());
    if (me is not { IsUbg: true }) return Results.Json(new { error = "login" }, statusCode: 401);
    http.Items["session"] = me;
    if (!(http.Request.Path.Value ?? "").StartsWith("/api/ubg/me", StringComparison.OrdinalIgnoreCase)
        && sp.GetRequiredService<UserStore>().Find(me.Username) is { MustChangePassword: true })
        return Results.Json(new { error = "password-change" }, statusCode: 403);
    return await next(ctx);
});
string LoginUrl(HttpRequest r, SurveyOptions o) => (string.IsNullOrWhiteSpace(o.PublicBaseUrl) ? BaseUrl(r) : o.PublicBaseUrl).TrimEnd('/') + "/login";
static bool ValidEmail(string? e) { try { return !string.IsNullOrWhiteSpace(e) && new System.Net.Mail.MailAddress(e.Trim()).Address == e.Trim() && e.Contains('.'); } catch { return false; } }
object UserRow(StaffUser u) => new { u.Username, u.Email, fullName = u.DisplayName, u.Role, u.Active, u.CreatedAt, u.LastLogin,
    locked = u.LockedUntil > DateTimeOffset.UtcNow, mustChange = u.MustChangePassword };
object CompanyRow(Company c, UserStore users) => new { c.Id, c.Name, c.NameAr, c.ContactEmail, logo = c.HasLogo ? $"/api/brand/{c.Id}/logo" : null,
    c.LicenseKey, c.LicenseIssued, c.LicenseExpires, c.DaysLeft, c.Status, users = users.OfCompany(c.Id).Count, maxUsers = CompanyStore.MaxUsers, c.CreatedAt };
Company Co(CompanyStore cs, string id) => cs.Get(id) is { Deleted: false } c ? c : throw new AppError(404, "Company not found");

ubg.MapGet("/me", (HttpContext h, UserStore users) => { var u = users.Find(Me(h).Username)!; return Results.Ok(new { u.Username, u.DisplayName, u.Email, mustChange = u.MustChangePassword }); });
ubg.MapGet("/companies", (CompanyStore cs, UserStore us) => Results.Ok(cs.All().Where(c => !c.Deleted).Select(c => CompanyRow(c, us))));
ubg.MapPost("/companies", (CompanySave r, CompanyStore cs, UserStore us) =>
{
    var name = (r.Name ?? "").Trim();
    if (name.Length is < 2 or > 80) throw new AppError(400, "Enter the company name (2–80 characters).");
    if (cs.All().Any(c => !c.Deleted && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new AppError(400, "A company with this name already exists.");
    if (!string.IsNullOrWhiteSpace(r.ContactEmail) && !ValidEmail(r.ContactEmail)) throw new AppError(400, "The contact email ID is not valid.");
    var c = new Company { Id = cs.NewId(), Name = name, NameAr = (r.NameAr ?? "").Trim(), ContactEmail = (r.ContactEmail ?? "").Trim() };
    cs.IssueLicense(c); cs.Upsert(c);
    return Results.Ok(CompanyRow(c, us));
});
ubg.MapPut("/companies/{id}", (string id, CompanySave r, CompanyStore cs, UserStore us) =>
{
    var c = Co(cs, id); var name = (r.Name ?? "").Trim();
    if (name.Length is < 2 or > 80) throw new AppError(400, "Enter the company name (2–80 characters).");
    if (!string.IsNullOrWhiteSpace(r.ContactEmail) && !ValidEmail(r.ContactEmail)) throw new AppError(400, "The contact email ID is not valid.");
    c.Name = name; c.NameAr = (r.NameAr ?? "").Trim(); c.ContactEmail = (r.ContactEmail ?? "").Trim(); cs.Upsert(c);
    return Results.Ok(CompanyRow(c, us));
});
ubg.MapDelete("/companies/{id}", (string id, CompanyStore cs, UserStore us) =>
{
    var c = Co(cs, id);
    c.Deleted = true; c.DeletedAt = DateTimeOffset.UtcNow; cs.Upsert(c);          // claims and photos are kept (archived)
    foreach (var u in us.OfCompany(id)) { u.Active = false; us.Upsert(u); }
    return Results.Ok();
});
ubg.MapPost("/companies/{id}/logo", async (string id, HttpRequest http, CompanyStore cs, UserStore us, CancellationToken ct) =>
{
    var c = Co(cs, id);
    var f = (await http.ReadFormAsync(ct)).Files.GetFile("logo") ?? throw new AppError(400, "Choose a logo image");
    if (f.Length > 1024 * 1024) throw new AppError(400, "The logo must be under 1 MB");
    using var ms = new MemoryStream(); await f.CopyToAsync(ms, ct);
    if (SniffImage(ms.ToArray()) is null) throw new AppError(400, "Use a PNG, JPG or WebP image");
    await File.WriteAllBytesAsync(cs.LogoPath(id), ms.ToArray(), ct);
    c.HasLogo = true; cs.Upsert(c);
    return Results.Ok(CompanyRow(c, us));
}).DisableAntiforgery();
ubg.MapDelete("/companies/{id}/logo", (string id, CompanyStore cs, UserStore us) => { var c = Co(cs, id); c.HasLogo = false; cs.Upsert(c); return Results.Ok(CompanyRow(c, us)); });
ubg.MapPost("/companies/{id}/license/renew", (string id, CompanyStore cs, UserStore us) => { var c = Co(cs, id); cs.IssueLicense(c); cs.Upsert(c); return Results.Ok(CompanyRow(c, us)); });
ubg.MapPost("/companies/{id}/license/expiry", (string id, ExpiryRequest r, CompanyStore cs, UserStore us) =>
{
    var c = Co(cs, id);
    c.LicenseExpires = r.Expires ?? throw new AppError(400, "Choose the new expiry date");
    cs.Upsert(c);
    return Results.Ok(CompanyRow(c, us));
});
ubg.MapGet("/companies/{id}/users", (string id, CompanyStore cs, UserStore us) => { Co(cs, id); return Results.Ok(us.OfCompany(id).OrderBy(u => u.DisplayName).Select(UserRow)); });
ubg.MapPost("/companies/{id}/users", async (string id, UserCreate r, HttpRequest http, CompanyStore cs, UserStore us, IAccountMailer mail, IOptions<SurveyOptions> o, CancellationToken ct) =>
{
    var c = Co(cs, id);
    if (us.OfCompany(id).Count >= CompanyStore.MaxUsers) throw new AppError(400, $"This company already has the maximum of {CompanyStore.MaxUsers} users.");
    var full = (r.FullName ?? "").Trim(); var name = (r.Username ?? "").Trim(); var email = (r.Email ?? "").Trim();
    if (full.Length is < 2 or > 80) throw new AppError(400, "Enter the person's full name.");
    if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9._-]{3,40}$")) throw new AppError(400, "Username: 3–40 letters, numbers, dot, dash or underscore.");
    if (!ValidEmail(email)) throw new AppError(400, "Enter a valid email ID.");
    if (us.Find(name) != null) throw new AppError(400, "That username is already taken.");
    if (us.All().Any(u => u.Email.Equals(email, StringComparison.OrdinalIgnoreCase))) throw new AppError(400, "That email ID is already used by another user.");
    var pw = Passwords.Generate();
    var u = new StaffUser { Username = name, DisplayName = full, Email = email, CompanyId = id, Role = r.Role == Roles.CompanyAdmin ? Roles.CompanyAdmin : Roles.Staff,
                            PasswordHash = Passwords.Hash(pw), MustChangePassword = true };
    us.Upsert(u);
    var problem = await mail.SendAccountEmailAsync(email, full, name, c.Name, pw, LoginUrl(http, o.Value), false, ct);
    return Results.Ok(new { user = UserRow(u), emailed = problem is null, problem, password = problem is null ? null : pw });
});
StaffUser CompanyUser(UserStore us, string username) => us.Find(username) is { IsUbg: false } u ? u : throw new AppError(404, "User not found");
ubg.MapPost("/users/{username}/reset", async (string username, HttpRequest http, CompanyStore cs, UserStore us, IAccountMailer mail, IOptions<SurveyOptions> o, CancellationToken ct) =>
{
    var u = CompanyUser(us, username); var pw = Passwords.Generate();
    u.PasswordHash = Passwords.Hash(pw); u.TempPasswordHash = null; u.TempPasswordExpires = null; u.MustChangePassword = true; u.FailedLogins = 0; u.LockedUntil = null; us.Upsert(u);
    var problem = await mail.SendAccountEmailAsync(u.Email, u.DisplayName, u.Username, cs.Get(u.CompanyId)?.Name ?? "", pw, LoginUrl(http, o.Value), true, ct);
    return Results.Ok(new { user = UserRow(u), emailed = problem is null, problem, password = problem is null ? null : pw });
});
ubg.MapPost("/users/{username}/active", (string username, ActiveRequest r, UserStore us) => { var u = CompanyUser(us, username); u.Active = r.Active; if (r.Active) { u.LockedUntil = null; u.FailedLogins = 0; } us.Upsert(u); return Results.Ok(UserRow(u)); });
ubg.MapDelete("/users/{username}", (string username, UserStore us) => { var u = CompanyUser(us, username); us.Delete(u.Username); return Results.Ok(); });

await Tenancy.BootstrapAsync(app.Services);
app.Run();

static object Summary(Claim c) => new
{
    c.ClaimNo, c.PolicyNo, c.CustomerName, c.Mobile, c.Email, plate = c.Vehicle.PlateNo, vin = c.Vehicle.Vin,
    vehicle = $"{c.Vehicle.Make} {c.Vehicle.Model} {c.Vehicle.Year}", c.Handler, c.Channel, c.LastDelivery, c.CreatedAt, c.ExpiresAt, c.Status,
    photos = c.Photos.Count, findings = c.Findings.Count, c.Flagged, c.Reviewed, disputed = c.Dispute != null, aiRec = c.AiReview?.Recommendation, c.ErpRef, c.ErpError, c.FiledAt, c.AiStatus,
};

public sealed record ReviewRequest(string? Note);
public sealed record ErpConfigRequest(string Provider, OdooOptions? Odoo, string? ApiKey);
public partial class Program;

public sealed record LoginRequest(string? Login, string? Password);
public sealed record PasswordChange(string? Current, string? New);
public sealed record CompanySave(string? Name, string? NameAr, string? ContactEmail);
public sealed record ExpiryRequest(DateOnly? Expires);
public sealed record UserCreate(string? FullName, string? Username, string? Email, string? Role);
public sealed record ActiveRequest(bool Active);
