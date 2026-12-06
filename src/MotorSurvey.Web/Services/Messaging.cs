using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Options;
using MotorSurvey.Core;

namespace MotorSurvey.Web.Services;

public sealed class MessagingOptions
{
    public EmailOptions Email { get; set; } = new();
    public TwilioOptions Twilio { get; set; } = new();
    /// <summary>Underwriting inbox that receives "manual review requested" emails with the report attached.</summary>
    public string UwEmail { get; set; } = "";
}

/// <summary>Emails a new user their sign-in details (or a reset password).</summary>
public interface IAccountMailer
{
    /// <summary>Returns null when sent, else the reason it could not be sent.</summary>
    Task<string?> SendAccountEmailAsync(string email, string fullName, string username, string companyName, string password, string loginUrl, bool reset, CancellationToken ct);
}

/// <summary>Tells Underwriting that a customer asked for a manual review.</summary>
public interface IUwNotifier
{
    /// <summary>Returns a short delivery note (never throws).</summary>
    Task<string> SendReviewRequestAsync(Claim c, string reportFullPath, string consoleUrl, CancellationToken ct);
    /// <summary>Sends the customer their signed report (PDF) at the registered email; mentions the manual-review request if they made one.</summary>
    Task<string> SendCustomerReportAsync(Claim c, string reportFullPath, CancellationToken ct);
}

/// <summary>Gmail: smtp.gmail.com, port 587, your Gmail address and a Google "App password" (needs 2-Step Verification).</summary>
public sealed class EmailOptions
{
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string FromName { get; set; } = "Uni Claims";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(User) && !string.IsNullOrWhiteSpace(Password);
}

/// <summary>Twilio SMS and WhatsApp. Trial accounts can only send to numbers verified in the Twilio console.</summary>
public sealed class TwilioOptions
{
    public string AccountSid { get; set; } = "";
    public string AuthToken { get; set; } = "";
    /// <summary>Your Twilio phone number or approved sender ID, e.g. +15551234567.</summary>
    public string SmsFrom { get; set; } = "";
    /// <summary>WhatsApp sender, e.g. +14155238886 for the Twilio sandbox.</summary>
    public string WhatsAppFrom { get; set; } = "";
    /// <summary>Approved WhatsApp template (Twilio Content SID, HX…). WhatsApp requires a template for business-started messages.</summary>
    public string WhatsAppContentSid { get; set; } = "";
    /// <summary>Which values fill the template's {{1}}, {{2}}…, e.g. "1=name;2=claim;3=link". Values: name, claim, link, company, expires, policy.</summary>
    public string WhatsAppContentVars { get; set; } = "1=name;2=link";
    public string BaseUrl { get; set; } = "https://api.twilio.com";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(AccountSid) && !string.IsNullOrWhiteSpace(AuthToken);
}

/// <summary>Sends the survey link by Email (Gmail SMTP), SMS or WhatsApp (Twilio), or "SMS + Email".</summary>
public sealed class LinkSender(IOptions<MessagingOptions> opt, IHttpClientFactory http, ILogger<LinkSender> log) : ILinkSender, IUwNotifier, IAccountMailer
{
    private readonly MessagingOptions _o = opt.Value;

    public async Task<string?> SendAccountEmailAsync(string email, string fullName, string username, string companyName, string password, string loginUrl, bool reset, CancellationToken ct)
    {
        var e = _o.Email;
        if (!e.IsConfigured) return "Email is not set up on this server";
        if (string.IsNullOrWhiteSpace(email)) return "The user has no email ID";
        try
        {
            static string H(string? x) => WebUtility.HtmlEncode(x ?? "");
            var body = $"""
<div style="font-family:Arial,Helvetica,sans-serif;max-width:560px;margin:auto;color:#111;line-height:1.6">
<h2 style="margin:0 0 12px">Uni Claims — {(reset ? "your new password" : "your account")}</h2>
<p>Dear {H(fullName)},</p>
<p>{(reset ? "Here is a new password for Uni Claims. Please use it within 24 hours. If you did not ask for it, tell your admin." : $"A Uni Claims account was created for you at <b>{H(companyName)}</b>.")}</p>
<table style="border-collapse:collapse;margin:10px 0">
<tr><td style="padding:4px 14px 4px 0;color:#555">Sign in at</td><td><a href="{H(loginUrl)}">{H(loginUrl)}</a></td></tr>
<tr><td style="padding:4px 14px 4px 0;color:#555">Username</td><td><b>{H(username)}</b> (or your email ID)</td></tr>
<tr><td style="padding:4px 14px 4px 0;color:#555">Password</td><td style="font:700 16px monospace">{H(password)}</td></tr>
</table>
<p>You will be asked to choose your own password when you sign in.</p>
<p style="color:#888;font-size:12px;margin-top:24px">— UBG · Uni Claims. If you did not expect this email, ignore it.</p>
</div>
""";
            using var mail = new MailMessage { From = new MailAddress(e.User, "Uni Claims"), Subject = reset ? "Your new Uni Claims password" : "Your Uni Claims account", Body = body, IsBodyHtml = true, BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
            mail.To.Add(new MailAddress(email, fullName));
            using var smtp = new SmtpClient(e.Host, e.Port) { EnableSsl = e.UseSsl, Credentials = new NetworkCredential(e.User, e.Password), Timeout = 60000 };
            await smtp.SendMailAsync(mail, ct);
            return null;
        }
        catch (Exception ex) { log.LogError(ex, "Account email failed for {User}", username); return "Email failed: " + Short(ex.GetBaseException().Message); }
    }

    private static Attachment ReportAttachment(string path, string baseName)
    {
        var pdf = path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        return new Attachment(path, pdf ? "application/pdf" : "text/html") { Name = baseName + (pdf ? ".pdf" : ".html") };
    }

    public async Task<string> SendCustomerReportAsync(Claim c, string reportFullPath, CancellationToken ct)
    {
        var e = _o.Email;
        if (!e.IsConfigured) return "Customer email not sent (email not configured)";
        if (string.IsNullOrWhiteSpace(c.Email)) return "Customer email not sent (no email on the policy)";
        try
        {
            static string H(string? x) => WebUtility.HtmlEncode(x ?? "");
            var d = c.Dispute; var ar = c.Language == "ar";
            var en = d is null
                ? $"<p>Thank you. We received your signed vehicle survey for claim <b>{H(c.ClaimNo)}</b>. Your report is attached as a PDF. Our team will contact you if anything else is needed.</p>"
                : $"<p>We received your signed survey for claim <b>{H(c.ClaimNo)}</b> and your request for a <b>manual review</b>. Our Underwriting team will check your photos and contact you.</p>" +
                  $"<p style=\"background:#f3f3ef;padding:10px 12px;border-radius:8px\"><b>What you told us:</b> {H(string.Join("; ", d.Reasons))}{(string.IsNullOrWhiteSpace(d.Note) ? "" : $"<br>“{H(d.Note)}”")}</p><p>Your report is attached as a PDF.</p>";
            var arText = d is null
                ? $"<p>شكراً لك. استلمنا المعاينة الذاتية الموقّعة للمطالبة رقم <b>{H(c.ClaimNo)}</b>. تقريرك مرفق بصيغة PDF، وسيتواصل معك فريقنا إذا احتجنا إلى أي شيء آخر.</p>"
                : $"<p>استلمنا المعاينة الموقّعة للمطالبة رقم <b>{H(c.ClaimNo)}</b> وطلبك <b>للمراجعة اليدوية</b>. سيراجع فريق الاكتتاب صورك ويتواصل معك. تقريرك مرفق بصيغة PDF.</p>";
            var body = $"""
<div style="font-family:Arial,Tahoma,Helvetica,sans-serif;max-width:560px;margin:auto;color:#111;line-height:1.6">
<h2 style="margin:0 0 12px">{H(c.CompanyName)} — {(d is null ? "your survey report" : "manual review requested")}</h2>
<p>Dear {H(c.CustomerName)},</p>{en}
<hr style="border:0;border-top:1px solid #ddd;margin:22px 0">
<div dir="rtl" style="text-align:right"><h3 style="margin:0 0 8px">{H(string.IsNullOrWhiteSpace(c.CompanyNameAr) ? c.CompanyName : c.CompanyNameAr)} — {(d is null ? "تقرير المعاينة" : "طلب مراجعة يدوية")}</h3><p>عزيزي/عزيزتي {H(c.CustomerName)}،</p>{arText}</div>
<p style="color:#888;font-size:12px;margin-top:24px">— {H(c.CompanyName)} Claims · Uni Claims</p>
</div>
""";
            using var mail = new MailMessage
            {
                From = new MailAddress(e.User, string.IsNullOrWhiteSpace(c.CompanyName) ? e.FromName : c.CompanyName + " Claims"),
                Subject = d is null ? $"Your survey report — claim {c.ClaimNo} | تقرير المعاينة — المطالبة {c.ClaimNo}"
                                    : $"Manual review requested — claim {c.ClaimNo} | طلب مراجعة يدوية — المطالبة {c.ClaimNo}",
                Body = body, IsBodyHtml = true, BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8,
            };
            mail.To.Add(new MailAddress(c.Email, c.CustomerName));
            if (File.Exists(reportFullPath)) mail.Attachments.Add(ReportAttachment(reportFullPath, $"survey-report-{c.ClaimNo}{(ar ? "-ar" : "")}"));
            using var smtp = new SmtpClient(e.Host, e.Port) { EnableSsl = e.UseSsl, Credentials = new NetworkCredential(e.User, e.Password), Timeout = 60000 };
            await smtp.SendMailAsync(mail, ct);
            return $"Report emailed to customer ({c.Email})";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Customer report email failed for {Claim}", c.ClaimNo);
            return "Customer email failed: " + Short(ex.GetBaseException().Message);
        }
    }

    public async Task<string> SendReviewRequestAsync(Claim c, string reportFullPath, string consoleUrl, CancellationToken ct)
    {
        var e = _o.Email;
        if (string.IsNullOrWhiteSpace(_o.UwEmail)) return "UW email not set (UW_EMAIL) — see UW records";
        if (!e.IsConfigured) return "Email not configured — see UW records";
        try
        {
            static string H(string? x) => WebUtility.HtmlEncode(x ?? "");
            var d = c.Dispute;
            var body = $"""
<div style="font-family:Arial,Helvetica,sans-serif;max-width:620px;color:#111;line-height:1.5">
<h2 style="margin:0 0 10px">Manual review requested — claim {H(c.ClaimNo)}</h2>
<p><b>{H(c.CustomerName)}</b> signed the survey but says the report is not correct.</p>
<table style="border-collapse:collapse">
<tr><td style="padding:3px 12px 3px 0;color:#555">Policy</td><td>{H(c.PolicyNo)}</td></tr>
<tr><td style="padding:3px 12px 3px 0;color:#555">Vehicle</td><td>{H($"{c.Vehicle.Make} {c.Vehicle.Model} {c.Vehicle.Year} · plate {c.Vehicle.PlateNo}")}</td></tr>
<tr><td style="padding:3px 12px 3px 0;color:#555">Handler</td><td>{H(c.Handler)}</td></tr>
<tr><td style="padding:3px 12px 3px 0;color:#555">What is wrong</td><td>{H(string.Join("; ", d?.Reasons ?? []))}</td></tr>
<tr><td style="padding:3px 12px 3px 0;color:#555;vertical-align:top">Customer note</td><td style="white-space:pre-wrap">{H(string.IsNullOrWhiteSpace(d?.Note) ? "—" : d!.Note)}</td></tr>
</table>
<p>AI findings: {c.Findings.Count}{(c.AiReview is { } r ? $" · AI suggestion: {H(r.Recommendation)}" : "")}</p>
<p>The signed report (photos, findings, location) is attached. Full record: <a href="{H(consoleUrl)}">{H(consoleUrl)}</a></p>
</div>
""";
            using var mail = new MailMessage
            {
                From = new MailAddress(e.User, string.IsNullOrWhiteSpace(c.CompanyName) ? e.FromName : c.CompanyName + " Claims"),
                Subject = $"Manual review requested — claim {c.ClaimNo} ({c.CustomerName})",
                Body = body, IsBodyHtml = true, BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8,
            };
            foreach (var to in _o.UwEmail.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) mail.To.Add(to);
            if (File.Exists(reportFullPath)) mail.Attachments.Add(ReportAttachment(reportFullPath, $"survey-{c.ClaimNo}"));
            using var smtp = new SmtpClient(e.Host, e.Port) { EnableSsl = e.UseSsl, Credentials = new NetworkCredential(e.User, e.Password), Timeout = 60000 };
            await smtp.SendMailAsync(mail, ct);
            return $"Review request emailed to {_o.UwEmail}";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "UW review email failed for {Claim}", c.ClaimNo);
            return "UW email failed: " + Short(ex.GetBaseException().Message);
        }
    }

    public async Task<string> SendAsync(Claim c, string url, string message, CancellationToken ct)
    {
        var ch = c.Channel.ToLowerInvariant();
        var notes = new List<string>();
        if (ch.Contains("email")) notes.Add(await EmailAsync(c, url, ct));
        if (ch.Contains("sms")) notes.Add(await TwilioAsync(c.Mobile, _o.Twilio.SmsFrom, message, "SMS", ct));
        if (ch.Contains("whatsapp")) notes.Add(await TwilioAsync("whatsapp:" + c.Mobile, string.IsNullOrWhiteSpace(_o.Twilio.WhatsAppFrom) ? "" : "whatsapp:" + _o.Twilio.WhatsAppFrom, message, "WhatsApp", ct,
            TemplateVars(c, url)));
        if (notes.Count == 0) notes.Add($"Unknown channel '{c.Channel}'");
        var result = string.Join(" · ", notes);
        log.LogInformation("Link for {Claim}: {Result}", c.ClaimNo, result);
        return result;
    }

    private async Task<string> EmailAsync(Claim c, string url, CancellationToken ct)
    {
        var e = _o.Email;
        if (!e.IsConfigured) return "Email not configured — copy the message and send it yourself";
        if (string.IsNullOrWhiteSpace(c.Email)) return "Email: no address on the policy";
        try
        {
            using var mail = new MailMessage
            {
                From = new MailAddress(e.User, string.IsNullOrWhiteSpace(c.CompanyName) ? e.FromName : c.CompanyName + " Claims"),
                Subject = $"Vehicle survey for claim {c.ClaimNo} | معاينة المركبة للمطالبة {c.ClaimNo}",
                Body = EmailHtml(c, url), IsBodyHtml = true, BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8,
            };
            mail.To.Add(new MailAddress(c.Email, c.CustomerName));
            using var smtp = new SmtpClient(e.Host, e.Port) { EnableSsl = e.UseSsl, Credentials = new NetworkCredential(e.User, e.Password), Timeout = 30000 };
            await smtp.SendMailAsync(mail, ct);
            return $"Email sent to {c.Email}";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Email failed for {Claim}", c.ClaimNo);
            return "Email failed: " + Short(ex.GetBaseException().Message);
        }
    }

    /// <summary>Values for the WhatsApp template's {{1}}, {{2}}… taken from the claim.</summary>
    private Dictionary<string, string> TemplateVars(Claim c, string url)
    {
        var src = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = c.CustomerName, ["claim"] = c.ClaimNo, ["link"] = url, ["company"] = c.CompanyName, ["policy"] = c.PolicyNo,
            ["expires"] = c.ExpiresAt.ToOffset(TimeSpan.FromHours(3)).ToString("dd MMM yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        };
        var vars = new Dictionary<string, string>();
        foreach (var part in (_o.Twilio.WhatsAppContentVars ?? "").Split(';', ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length == 2) vars[kv[0]] = src.TryGetValue(kv[1], out var v) ? v : kv[1];
        }
        return vars;
    }

    private async Task<string> TwilioAsync(string to, string from, string body, string label, CancellationToken ct, Dictionary<string, string>? templateVars = null)
    {
        var t = _o.Twilio;
        if (!t.IsConfigured || string.IsNullOrWhiteSpace(from)) return $"{label} not configured — copy the message and send it yourself";
        if (to.EndsWith(':') || string.IsNullOrWhiteSpace(to)) return $"{label}: no mobile number on the policy";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{t.BaseUrl.TrimEnd('/')}/2010-04-01/Accounts/{Uri.EscapeDataString(t.AccountSid)}/Messages.json")
            {
                Content = new FormUrlEncodedContent(templateVars != null && !string.IsNullOrWhiteSpace(t.WhatsAppContentSid)
                    ? new Dictionary<string, string> { ["To"] = to, ["From"] = from, ["ContentSid"] = t.WhatsAppContentSid.Trim(), ["ContentVariables"] = System.Text.Json.JsonSerializer.Serialize(templateVars) }
                    : new Dictionary<string, string> { ["To"] = to, ["From"] = from, ["Body"] = body }),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{t.AccountSid}:{t.AuthToken}")));
            using var resp = await http.CreateClient("twilio").SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode) return $"{label} sent to {to.Replace("whatsapp:", "")}";
            var msg = System.Text.Json.Nodes.JsonNode.Parse(text)?["message"]?.ToString() ?? text;
            if (label == "WhatsApp" && msg.Contains("ContentSid", StringComparison.OrdinalIgnoreCase))
                msg = "WhatsApp needs an approved template. Set TWILIO_WHATSAPP_CONTENT_SID on the server.";
            return $"{label} failed: {Short(msg)}";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "{Label} failed", label);
            return $"{label} failed: {Short(ex.Message)}";
        }
    }

    private static string Short(string s) => s.Length > 160 ? s[..160] + "…" : s;

    private static string EmailHtml(Claim c, string url)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var until = c.ExpiresAt.ToOffset(TimeSpan.FromHours(3)).ToString("dd MMM yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var btn = $"<a href=\"{E(url)}\" style=\"display:inline-block;background:#111;color:#fff;text-decoration:none;padding:14px 22px;border-radius:8px;font-weight:bold\">";
        return $"""
<div style="font-family:Arial,Helvetica,sans-serif;max-width:560px;margin:auto;color:#111;line-height:1.5">
<h2 style="margin:0 0 12px">{E(c.CompanyName)} — vehicle survey</h2>
<p>Dear {E(c.CustomerName)},</p>
<p>Please complete the vehicle survey for claim <b>{E(c.ClaimNo)}</b> ({E(c.Vehicle.Make)} {E(c.Vehicle.Model)}, plate {E(c.Vehicle.PlateNo)}). Open the link on your phone and take the photos around your car. It takes about 5 minutes.</p>
<p>{btn}Start the survey</a></p>
<p style="color:#555;font-size:13px">The link works once and is valid until {until} (Kuwait time).</p>
<hr style="border:0;border-top:1px solid #ddd;margin:22px 0">
<div dir="rtl" style="text-align:right">
<p>عزيزي/عزيزتي {E(c.CustomerName)}،</p>
<p>يرجى إكمال معاينة المركبة للمطالبة رقم <b>{E(c.ClaimNo)}</b>. افتح الرابط على هاتفك والتقط الصور حول مركبتك. يستغرق ذلك حوالي 5 دقائق.</p>
<p>{btn}ابدأ المعاينة</a></p>
<p style="color:#555;font-size:13px">يعمل الرابط مرة واحدة وهو صالح حتى {until} (بتوقيت الكويت).</p>
</div>
<p style="color:#888;font-size:12px;margin-top:24px">If the button does not work, copy this link: {E(url)}</p>
</div>
""";
    }
}
