using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MotorSurvey.Core;

namespace MotorSurvey.Web.Services;

/// <summary>
/// Turns the HTML report into a PDF with headless Chromium (installed in the Docker image).
/// Chromium shapes Arabic and lays out right-to-left exactly like the browser, so English and Arabic PDFs match the page.
/// Returns null when Chromium is not installed; callers then fall back to the HTML file.
/// </summary>
public sealed class PdfService(IConfiguration cfg, ILogger<PdfService> log)
{
    private static readonly SemaphoreSlim Gate = new(1);   // one Chromium at a time: keeps a 1 GB server safe
    private static readonly string[] Candidates =
        ["/usr/bin/chromium-browser", "/usr/bin/chromium", "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable",
         @"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"];

    public string? ChromePath => cfg["Pdf:ChromePath"] is { Length: > 0 } p && File.Exists(p) ? p : Candidates.FirstOrDefault(File.Exists);
    public bool IsReady => ChromePath != null;

    public async Task<byte[]?> FromHtmlAsync(string html, CancellationToken ct)
    {
        var chrome = ChromePath;
        if (chrome is null) { log.LogWarning("PDF: Chromium not found, sending HTML instead"); return null; }
        var dir = Directory.CreateTempSubdirectory("uni-pdf-");
        await Gate.WaitAsync(ct);
        try
        {
            var input = Path.Combine(dir.FullName, "report.html"); var output = Path.Combine(dir.FullName, "report.pdf");
            await File.WriteAllTextAsync(input, html, ct);
            var psi = new ProcessStartInfo(chrome) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in new[] { "--headless=new", "--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage", "--no-first-run", "--no-default-browser-check",
                         "--disable-extensions", "--hide-scrollbars", "--mute-audio", $"--user-data-dir={Path.Combine(dir.FullName, "profile")}",
                         "--no-pdf-header-footer", "--print-to-pdf-no-header", "--run-all-compositor-stages-before-draw", "--virtual-time-budget=4000",
                         $"--print-to-pdf={output}", new Uri(input).AbsoluteUri })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var err = p.StandardError.ReadToEndAsync(timeout.Token);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new TimeoutException("PDF took too long"); }
            if (!File.Exists(output) || new FileInfo(output).Length < 500)
            {
                log.LogError("PDF failed (exit {Code}): {Err}", p.ExitCode, (await err).Split('\n').LastOrDefault(l => l.Trim().Length > 0));
                return null;
            }
            return await File.ReadAllBytesAsync(output, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "PDF failed"); return null; }
        finally { Gate.Release(); try { dir.Delete(true); } catch { } }
    }
}

/// <summary>
/// A map picture for the report made from OpenStreetMap tiles, embedded in the page so it also shows in the PDF and on paper.
/// Tiles are cached in memory; if OpenStreetMap can't be reached the report uses the live map instead.
/// </summary>
public sealed class MapTiles(IHttpClientFactory http, IConfiguration cfg, ILogger<MapTiles> log)
{
    private string TileUrl => cfg["Map:TileUrl"] is { Length: > 0 } u ? u : "https://tile.openstreetmap.org/{z}/{x}/{y}.png";
    private static readonly ConcurrentDictionary<string, string> Cache = new();
    private static string F(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

    public async Task<string?> BlockAsync(IReadOnlyList<GeoPoint> pts, CancellationToken ct)
    {
        if (pts.Count == 0) return null;
        var mid = new GeoPoint(pts.Select(p => p.Lat).Order().ElementAt(pts.Count / 2), pts.Select(p => p.Lng).Order().ElementAt(pts.Count / 2), null);
        var spread = pts.Max(p => Meters(mid, p));
        int z = spread < 120 ? 18 : spread < 300 ? 17 : spread < 800 ? 16 : spread < 2500 ? 15 : 13;
        const double W = 760, H = 300;
        double n = 256 * Math.Pow(2, z);
        (double X, double Y) P(GeoPoint g) { var r = g.Lat * Math.PI / 180; return ((g.Lng + 180) / 360 * n, (1 - Math.Log(Math.Tan(r) + 1 / Math.Cos(r)) / Math.PI) / 2 * n); }
        var (cx, cy) = P(mid); double left = cx - W / 2, top = cy - H / 2;
        var tiles = new List<(int X, int Y)>();
        for (var tx = (int)Math.Floor(left / 256); tx <= (int)Math.Floor((left + W - 1) / 256); tx++)
            for (var ty = (int)Math.Floor(top / 256); ty <= (int)Math.Floor((top + H - 1) / 256); ty++) tiles.Add((tx, ty));
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(8));
            var client = http.CreateClient("osm");
            var data = await Task.WhenAll(tiles.Select(async t =>
            {
                var key = $"{z}/{t.X}/{t.Y}";
                if (Cache.TryGetValue(key, out var hit)) return hit;
                var bytes = await client.GetByteArrayAsync(TileUrl.Replace("{z}", z.ToString(CultureInfo.InvariantCulture)).Replace("{x}", t.X.ToString(CultureInfo.InvariantCulture)).Replace("{y}", t.Y.ToString(CultureInfo.InvariantCulture)), cts.Token);
                var uri = "data:image/png;base64," + Convert.ToBase64String(bytes);
                if (Cache.Count < 3000) Cache[key] = uri;
                return uri;
            }));
            var sb = new System.Text.StringBuilder();
            sb.Append("<div class=\"smap\" style=\"position:relative;width:100%;aspect-ratio:760/300;overflow:hidden;border:1px solid #ddd;border-radius:6px;background:#eee\">");
            for (int i = 0; i < tiles.Count; i++)
                sb.Append($"<img src=\"{data[i]}\" alt=\"\" style=\"position:absolute;left:{F((tiles[i].X * 256 - left) / W * 100)}%;top:{F((tiles[i].Y * 256 - top) / H * 100)}%;width:{F(256 / W * 100)}%;height:{F(256 / H * 100)}%;border:0;border-radius:0;max-width:none\">");
            foreach (var g in pts.Distinct())
            {
                var (x, y) = P(g);
                sb.Append($"<span style=\"position:absolute;left:{F((x - left) / W * 100)}%;top:{F((y - top) / H * 100)}%;width:9px;height:9px;margin:-5px 0 0 -5px;border-radius:50%;background:#1a73e8;border:2px solid #fff\"></span>");
            }
            sb.Append("<span style=\"position:absolute;left:50%;top:50%;width:22px;height:22px;margin:-22px 0 0 -11px;background:#d93025;border:2px solid #fff;border-radius:50% 50% 50% 0;transform:rotate(-45deg)\"></span>");
            sb.Append("<span style=\"position:absolute;right:0;bottom:0;background:rgba(255,255,255,.85);font-size:10px;padding:1px 5px;direction:ltr\">© OpenStreetMap contributors</span></div>");
            return sb.ToString();
        }
        catch (Exception ex) { log.LogWarning("Map tiles unavailable, using the drawn location map: {Msg}", ex.Message); return Drawn(pts, mid); }
    }

    /// <summary>Location picture that needs no internet: grid, north arrow, photo points, pin, scale and coordinates.</summary>
    public static string Drawn(IReadOnlyList<GeoPoint> pts, GeoPoint mid)
    {
        const double W = 420, H = 210;
        double mx(GeoPoint g) => (g.Lng - mid.Lng) * 111320 * Math.Cos(mid.Lat * Math.PI / 180);
        double my(GeoPoint g) => (g.Lat - mid.Lat) * 111320;
        var r = Math.Max(60, pts.Max(g => Math.Max(Math.Abs(mx(g)), Math.Abs(my(g))))) * 1.6;   // metres from centre to edge (height)
        var k = (H / 2 - 16) / r;                                                                  // pixels per metre
        var sb = new System.Text.StringBuilder();
        sb.Append($"<svg class=\"smap\" viewBox=\"0 0 {W} {H}\" xmlns=\"http://www.w3.org/2000/svg\" style=\"display:block;width:100%;height:auto;border:1px solid #ddd;border-radius:6px;background:#eef2f5\" role=\"img\" aria-label=\"Survey location\">");
        for (var x = 0; x <= W; x += 30) sb.Append($"<line x1=\"{x}\" y1=\"0\" x2=\"{x}\" y2=\"{H}\" stroke=\"#dde3e8\" stroke-width=\"1\"/>");
        for (var y = 0; y <= H; y += 30) sb.Append($"<line x1=\"0\" y1=\"{y}\" x2=\"{W}\" y2=\"{y}\" stroke=\"#dde3e8\" stroke-width=\"1\"/>");
        // accuracy / survey area circle
        var area = Math.Max(14, pts.Max(g => Math.Sqrt(mx(g) * mx(g) + my(g) * my(g))) * k + 12);
        sb.Append($"<circle cx=\"{F(W / 2)}\" cy=\"{F(H / 2)}\" r=\"{F(area)}\" fill=\"#1a73e8\" fill-opacity=\".10\" stroke=\"#1a73e8\" stroke-opacity=\".45\" stroke-dasharray=\"4 3\"/>");
        foreach (var g in pts.Distinct())
            sb.Append($"<circle cx=\"{F(W / 2 + mx(g) * k)}\" cy=\"{F(H / 2 - my(g) * k)}\" r=\"5\" fill=\"#1a73e8\" stroke=\"#fff\" stroke-width=\"2\"/>");
        // pin
        sb.Append($"<g transform=\"translate({F(W / 2)},{F(H / 2)})\"><path d=\"M0 0 C-4 -10 -14 -16 -14 -27 A14 14 0 1 1 14 -27 C14 -16 4 -10 0 0Z\" fill=\"#d93025\" stroke=\"#fff\" stroke-width=\"2\"/><circle cx=\"0\" cy=\"-27\" r=\"5\" fill=\"#fff\"/></g>");
        // north arrow
        sb.Append("<g transform=\"translate(24,30)\"><path d=\"M0 -18 L8 8 L0 3 L-8 8Z\" fill=\"#333\"/><text x=\"0\" y=\"24\" font-family=\"Arial\" font-size=\"12\" font-weight=\"700\" text-anchor=\"middle\" fill=\"#333\">N</text></g>");
        // scale bar: a round number of metres about 1/5 of the width
        var target = W / 5 / k; var nice = new[] { 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000, 2000, 5000 }.OrderBy(v => Math.Abs(v - target)).First();
        var len = nice * k;
        sb.Append($"<g transform=\"translate({F(W - 16 - len)},{H - 14})\"><rect x=\"-8\" y=\"-16\" width=\"{F(len + 16)}\" height=\"26\" rx=\"4\" fill=\"#fff\" fill-opacity=\".85\"/><path d=\"M0 0 H{F(len)} M0 -5 V4 M{F(len)} -5 V4\" stroke=\"#333\" stroke-width=\"2\" fill=\"none\"/><text x=\"{F(len / 2)}\" y=\"-4\" font-family=\"Arial\" font-size=\"11\" text-anchor=\"middle\" fill=\"#333\">{(nice >= 1000 ? (nice / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " km" : nice + " m")}</text></g>");
        // coordinates label
        var label = $"{mid.Lat.ToString("0.00000", CultureInfo.InvariantCulture)}, {mid.Lng.ToString("0.00000", CultureInfo.InvariantCulture)} · {pts.Count} photo point{(pts.Count == 1 ? "" : "s")}";
        sb.Append($"<g transform=\"translate(12,{H - 12})\"><rect x=\"-6\" y=\"-16\" width=\"{F(label.Length * 5.9 + 12)}\" height=\"24\" rx=\"4\" fill=\"#fff\" fill-opacity=\".9\"/><text x=\"0\" y=\"0\" font-family=\"Arial\" font-size=\"10.5\" fill=\"#222\" direction=\"ltr\">{label}</text></g>");
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static double Meters(GeoPoint a, GeoPoint b)
    {
        double rad = Math.PI / 180, dLat = (b.Lat - a.Lat) * rad, dLng = (b.Lng - a.Lng) * rad;
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(a.Lat * rad) * Math.Cos(b.Lat * rad) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * 6371000 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}

/// <summary>Builds report HTML (with the embedded map) and PDFs.</summary>
public sealed class ReportBuilder(ReportRenderer renderer, MapTiles maps, PdfService pdf)
{
    public async Task<string> HtmlAsync(Claim c, bool forCustomer, string lang, bool forPdf, CancellationToken ct)
    {
        var map = await maps.BlockAsync(c.Photos.Where(p => p.Location != null).Select(p => p.Location!).ToList(), ct);
        return renderer.Render(c, embedImages: true, forCustomer: forCustomer, lang: lang, staticMap: map, forPdf: forPdf);
    }

    public Task<byte[]?> PdfFromHtmlAsync(string html, CancellationToken ct) => pdf.FromHtmlAsync(html, ct);

    /// <summary>PDF of the report; falls back to HTML bytes when PDF isn't available. Returns (bytes, isPdf).</summary>
    public async Task<(byte[] Bytes, bool IsPdf)> PdfOrHtmlAsync(Claim c, bool forCustomer, string lang, CancellationToken ct)
    {
        var html = await HtmlAsync(c, forCustomer, lang, forPdf: true, ct);
        var bytes = await pdf.FromHtmlAsync(html, ct);
        return bytes is null ? (System.Text.Encoding.UTF8.GetBytes(html), false) : (bytes, true);
    }
}
