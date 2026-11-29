using System.Globalization;
using System.Net;
using System.Text;
using MotorSurvey.Core;

namespace MotorSurvey.Web.Services;

/// <summary>
/// Builds the survey report as a self-contained HTML page (BR-08, BR-09). Print it to PDF from any browser.
/// forCustomer = the customer's copy: no internal AI recommendation, evidence checks or claim-history comparison.
/// </summary>
public sealed class ReportRenderer(IFileStore files)
{
    private static string E(object? v) => WebUtility.HtmlEncode(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
    private static string T(DateTimeOffset? t) => t is null ? "—" : t.Value.ToOffset(TimeSpan.FromHours(3)).ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture) + " (Kuwait)";
    private static string F(double d, int n = 6) => d.ToString("F" + n, CultureInfo.InvariantCulture);

    /// <summary>OpenStreetMap link for one point.</summary>
    public static string MapLink(GeoPoint g) => $"https://www.openstreetmap.org/?mlat={F(g.Lat)}&mlon={F(g.Lng)}#map=18/{F(g.Lat)}/{F(g.Lng)}";

    /// <summary>Embeddable OpenStreetMap view around all photo points, with a pin at the middle one. Null when no GPS.</summary>
    public static (string Embed, string Link, double SpreadM)? Map(IEnumerable<GeoPoint> points)
    {
        var pts = points.ToList();
        if (pts.Count == 0) return null;
        var mid = new GeoPoint(pts.Select(p => p.Lat).Order().ElementAt(pts.Count / 2), pts.Select(p => p.Lng).Order().ElementAt(pts.Count / 2), null);
        double spread = pts.Max(p => Dist(mid, p)), r = Math.Max(150, spread + 80);
        double dLat = r / 111320, dLng = r / (111320 * Math.Cos(mid.Lat * Math.PI / 180));
        var embed = $"https://www.openstreetmap.org/export/embed.html?bbox={F(mid.Lng - dLng)}%2C{F(mid.Lat - dLat)}%2C{F(mid.Lng + dLng)}%2C{F(mid.Lat + dLat)}&layer=mapnik&marker={F(mid.Lat)}%2C{F(mid.Lng)}";
        return (embed, MapLink(mid), spread);
    }

    private static double Dist(GeoPoint a, GeoPoint b)
    {
        double rad = Math.PI / 180, dLat = (b.Lat - a.Lat) * rad, dLng = (b.Lng - a.Lng) * rad;
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(a.Lat * rad) * Math.Cos(b.Lat * rad) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * 6371000 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public string Render(Claim c, bool embedImages, bool forCustomer = false)
    {
        string Img(string path, string mime)
        {
            if (!embedImages || string.IsNullOrEmpty(path)) return "";
            var full = files.FullPath(path);
            return File.Exists(full) ? $"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(full))}" : "";
        }
        var v = c.Vehicle;
        var signed = c.SignaturePath != null;
        var sb = new StringBuilder();
        sb.Append($$"""
<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Uni claims · Survey report {{E(c.ClaimNo)}}</title>
<style>
body{font:14px/1.5 Arial,Helvetica,sans-serif;color:#111;margin:0;background:#fff}
.page{max-width:900px;margin:0 auto;padding:24px 18px}
h1{font-size:22px;margin:0 0 4px}h2{font-size:15px;margin:24px 0 8px;padding-bottom:4px;border-bottom:2px solid #111}
.mut{color:#555}.kv{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:8px 16px}
.kv span{display:block;font-size:11px;color:#666}.kv b{font-weight:600;overflow-wrap:anywhere}
table{width:100%;border-collapse:collapse}th,td{text-align:left;padding:6px;border-bottom:1px solid #ddd;vertical-align:top}th{font-size:12px;color:#555}
.High{color:#b3261e;font-weight:700}.Medium{font-weight:700}.flag{background:#ffe600;padding:2px 6px;border-radius:4px;font-size:12px}
.imgs{display:grid;grid-template-columns:repeat(auto-fill,minmax(200px,1fr));gap:12px}.imgs figure{margin:0}
.imgs img{width:100%;aspect-ratio:4/3;object-fit:cover;border:1px solid #ddd;border-radius:4px}figcaption{font-size:11px;color:#444}
.banner{padding:10px 12px;border-radius:6px;background:#fff4c2;margin-top:12px}.banner.red{background:#fde3e1;border-left:4px solid #b3261e}
.map{width:100%;height:280px;border:1px solid #ddd;border-radius:6px}
.pair{display:grid;grid-template-columns:1fr 1fr;gap:8px;margin:6px 0 14px}.pair img{width:100%;aspect-ratio:4/3;object-fit:cover;border:1px solid #ddd;border-radius:4px}
.v{display:inline-block;padding:2px 8px;border-radius:10px;font-size:12px;font-weight:700;background:#eee}
.v-New{background:#ffe600}.v-Pre,.v-Dif{background:#b3261e;color:#fff}.v-Rep,.v-No{background:#1d6b3a;color:#fff}
.bar{display:flex;gap:8px;margin:0 0 14px}.bar button{font:inherit;font-weight:700;padding:8px 14px;border-radius:8px;border:1.5px solid #111;background:#ffe600;cursor:pointer}
@media print{.page{padding:0}h2{break-after:avoid}figure,.pair{break-inside:avoid}.bar{display:none} }
</style></head><body><div class="page">
<div class="bar"><button onclick="window.print()">Print / save as PDF</button></div>
<div style="margin-bottom:8px"><span style="display:inline-block;background:#ffe600;color:#111;font-weight:700;font-size:15px;padding:5px 14px;border-radius:999px">Uni claims</span></div>
<h1>Motor claim survey report</h1>
<div class="mut">ILAF Takaful{{(forCustomer ? " · Customer copy" : "")}}</div>
<div class="mut">Claim {{E(c.ClaimNo)}} · Policy {{E(c.PolicyNo)}} · {{(signed ? "Signed " + T(c.SignedAt) : "Not signed yet")}}</div>
""");
        if (!signed) sb.Append("<div class=\"banner\"><b>Draft for your review.</b> Check the photos and the damage found, then sign in the survey page.</div>");
        if (c.Dispute is { } d)
            sb.Append($"<div class=\"banner red\"><b>{(forCustomer ? "You asked for a manual review." : "Customer requested a manual review.")}</b> " +
                      $"{E(string.Join("; ", d.Reasons))}{(d.Note.Length > 0 ? $"<br><span style=\"white-space:pre-wrap\">“{E(d.Note)}”</span>" : "")}" +
                      $"<br><span class=\"mut\">{T(d.At)}{(forCustomer ? " · Our Underwriting team will check the photos and contact you." : "")}</span></div>");
        if (!forCustomer && c.Flagged && c.Dispute == null) sb.Append($"<div class=\"banner\"><b>Flagged for UW review.</b> {E(c.AiMessage)}</div>");

        sb.Append("<h2>Vehicle</h2><div class=\"kv\">");
        foreach (var (k, val) in new (string, object?)[] {
            ("Customer", c.CustomerName), ("Make", v.Make), ("Model", v.Model), ("Year", v.Year), ("Colour", v.Colour),
            ("Plate no.", v.PlateNo), ("VIN / chassis no.", v.Vin), ("Odometer", v.Odometer ?? "Not read"),
            ("Incident date", c.IncidentDate?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)), ("UW handler", c.Handler) })
            sb.Append($"<div><span>{E(k)}</span><b>{E(val ?? "—")}</b></div>");
        sb.Append("</div>");

        sb.Append($"<h2>Damage found ({c.Findings.Count})</h2>");
        if (c.Findings.Count == 0)
            sb.Append(c.AiStatus == "ok" ? "<p><b>No visible damage found in the submitted photos.</b></p>" : "<p><b>No automatic findings — our Underwriting team will assess the photos.</b></p>");
        else
        {
            sb.Append("<table><thead><tr><th>Damage</th><th>Part</th><th>Severity</th><th>Confidence</th><th>Photo</th></tr></thead><tbody>");
            foreach (var f in c.Findings)
                sb.Append($"<tr><td>{E(f.Type)}{(string.IsNullOrWhiteSpace(f.Note) ? "" : $"<br><span class=\"mut\">{E(f.Note)}</span>")}</td><td>{E(f.Part)}</td><td class=\"{E(f.Severity)}\">{E(f.Severity)}</td><td>{f.Confidence:P0}{(!forCustomer && f.NeedsReview ? " <span class=\"flag\">UW review</span>" : "")}</td><td>{E(f.PhotoLabel)}</td></tr>");
            sb.Append("</tbody></table>");
        }

        if (!forCustomer && c.AiReview is { } ar)
        {
            var color = ar.Recommendation switch { "Approve" => "#1d6b3a", "Refer" => "#b3261e", _ => "#8a6d00" };
            sb.Append($"<h2>AI review for UW (internal)</h2><p><span style=\"background:{color};color:#fff;padding:3px 10px;border-radius:12px;font-weight:700\">{E(ar.Recommendation)}</span> <span class=\"mut\">confidence {ar.Confidence:P0}</span></p><p>{E(ar.Summary)}</p>");
            if (ar.Reasons.Count > 0) sb.Append("<ul>" + string.Concat(ar.Reasons.Select(r => $"<li>{E(r)}</li>")) + "</ul>");
            sb.Append("<p class=\"mut\" style=\"font-size:11px\">AI suggestion only. The underwriter makes the decision.</p>");
        }

        if (!forCustomer)
        {
            var cm = c.Comparison;
            sb.Append("<h2>Comparison with previous photos (internal)</h2>");
            if (cm is null) sb.Append("<p class=\"mut\">Not checked.</p>");
            else
            {
                sb.Append($"<p>{E(cm.Message)}</p>");
                if (!string.IsNullOrWhiteSpace(cm.Summary)) sb.Append($"<p><b>{E(cm.Summary)}</b></p>");
                foreach (var it in cm.Items)
                {
                    var cur = c.Photos.FirstOrDefault(p => p.Id == it.CurrentPhotoId);
                    var (a, b) = (Img(it.PreviousPath, "image/jpeg"), cur == null ? "" : Img(cur.Path, cur.ContentType));
                    sb.Append($"<div><b>{E(it.Label)}</b> <span class=\"v v-{E(it.Verdict.Length >= 3 ? it.Verdict[..3] : it.Verdict)}\">{E(it.Verdict)}</span> <span class=\"mut\">{E(it.Note)}</span></div>");
                    if (a != "" || b != "")
                        sb.Append($"<div class=\"pair\"><figure style=\"margin:0\">{(a == "" ? "" : $"<img src=\"{a}\" alt=\"\">")}<figcaption>Before · claim {E(cm.PreviousClaimNo)} · {T(cm.PreviousDate)}</figcaption></figure>" +
                                  $"<figure style=\"margin:0\">{(b == "" ? "" : $"<img src=\"{b}\" alt=\"\">")}<figcaption>Now · {T(cur?.ReceivedAt)}</figcaption></figure></div>");
                }
            }
            sb.Append("<h2>Evidence checks</h2><ul>");
            foreach (var ch in c.Checks) sb.Append($"<li>{(ch.Ok == true ? "✓" : ch.Ok == false ? "⚠" : "•")} {E(ch.Text)}</li>");
            sb.Append("</ul>");
        }

        sb.Append("<h2>Where the photos were taken</h2>");
        var place = c.Photos.Select(p => p.Place).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        if (Map(c.Photos.Where(p => p.Location != null).Select(p => p.Location!)) is { } map)
        {
            if (place != null) sb.Append($"<p><b>{E(place)}</b></p>");
            sb.Append($"<p class=\"mut\">{c.Photos.Count(p => p.Location != null)} of {c.Photos.Count} photos have GPS · " +
                      (map.SpreadM <= 300 ? $"all within {Math.Max(5, Math.Round(map.SpreadM / 5) * 5):0} m of each other" : $"<b style=\"color:#b3261e\">spread over {Math.Round(map.SpreadM):0} m</b>") +
                      $" · <a href=\"{E(map.Link)}\" target=\"_blank\" rel=\"noopener\">Open map</a></p>");
            sb.Append($"<iframe class=\"map\" src=\"{E(map.Embed)}\" title=\"Photo location map\" loading=\"lazy\"></iframe>");
        }
        else sb.Append("<p class=\"mut\">No GPS location on the photos.</p>");

        sb.Append($"<h2>Photos ({c.Photos.Count})</h2><div class=\"imgs\">");
        foreach (var p in c.Photos.OrderBy(p => Slots.All.ToList().FindIndex(s => s.Key == p.Slot)))
        {
            var src = Img(p.Path, p.ContentType);
            var gps = p.Location is { } g ? $"<a href=\"{E(MapLink(g))}\" target=\"_blank\" rel=\"noopener\">{F(g.Lat, 5)}, {F(g.Lng, 5)}</a>" : "No GPS";
            sb.Append($"<figure>{(src == "" ? "" : $"<img src=\"{src}\" alt=\"{E(p.Label)}\">")}<figcaption><b>{E(p.Label)}</b><br>{T(p.ReceivedAt)}<br>{gps}" +
                      $"{(string.IsNullOrWhiteSpace(p.Place) ? "" : "<br>" + E(p.Place))}{(forCustomer ? "" : $"<br>SHA-256 {E(p.Sha256[..16])}…")}</figcaption></figure>");
        }
        sb.Append("</div>");

        if (signed)
        {
            var sig = Img(c.SignaturePath!, "image/png");
            sb.Append($"<h2>Client declaration and signature</h2><p>{(c.Dispute != null ? "I confirm the photos are of the insured vehicle and were taken by me for this claim. I ask for a manual review of this report." : "I confirm the photos are of the insured vehicle, were taken by me for this claim, and I agree with this report.")}</p>");
            if (sig != "") sb.Append($"<img src=\"{sig}\" alt=\"Signature\" style=\"max-width:320px;border:1px solid #ddd;border-radius:4px\">");
            sb.Append($"<p class=\"mut\">Signed by {E(c.CustomerName)} on {T(c.SignedAt)}<br>Report fingerprint (SHA-256): {E(c.ReportHash)}</p>");
        }
        sb.Append($"<p class=\"mut\" style=\"margin-top:28px;font-size:11px\">Generated by Uni claims{(forCustomer ? "" : $" · AI engine: {E(c.DetectorName ?? "—")}")}</p></div></body></html>");
        return sb.ToString();
    }
}
