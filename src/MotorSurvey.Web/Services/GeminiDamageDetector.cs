using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MotorSurvey.Core;

namespace MotorSurvey.Web.Services;

public sealed class GeminiOptions
{
    /// <summary>Key from Google AI Studio (aistudio.google.com → Get API key). Keep it in deploy/.env, never in git.</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>Any Gemini model that accepts images. Free-tier models change over time: check ai.google.dev/gemini-api/docs/pricing.</summary>
    public string Model { get; set; } = "gemini-3.5-flash";
    /// <summary>Empty = Google's default address for the chosen service.</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>"Auto" (default): Gemini API first; an "AQ." key the Gemini API refuses is tried on Vertex AI express mode.
    /// "GeminiApi" or "Vertex" to force one. (AI Studio now issues "AQ." keys too, so the prefix alone can't tell them apart.)</summary>
    public string Mode { get; set; } = "Auto";
    public bool ForceVertex => Mode.Equals("Vertex", StringComparison.OrdinalIgnoreCase);
    public bool CanFallBackToVertex => Mode.Equals("Auto", StringComparison.OrdinalIgnoreCase) && ApiKey.Trim().StartsWith("AQ.", StringComparison.Ordinal);
    public int TimeoutSeconds { get; set; } = 120;
}

/// <summary>
/// Damage check with Google Gemini (vision). One request per survey with all photos.
/// Free tier: Google may use the content to improve its products — use test cars for demos, the paid tier or your own model for real customers.
/// </summary>
/// <summary>Quick check of ONE photo while the customer is still taking it.</summary>
public sealed record PhotoCheck(bool Ok, string View, bool RightView, bool Clear, List<string> Problems, bool DamageSeen, string Advice, string AdviceAr);
public interface IPhotoChecker { Task<PhotoCheck?> CheckAsync(byte[] jpeg, Slots.Slot slot, CancellationToken ct); }

public sealed class GeminiDamageDetector(HttpClient http, GeminiOptions o, ILogger<GeminiDamageDetector> log) : IBatchDamageDetector, IImageComparer, IPhotoChecker
{
    private static readonly Dictionary<string, string> SlotWhat = new()
    {
        ["front"] = "the FRONT of the car, straight on: whole front bumper, grille, both headlights and bonnet edge",
        ["fr"] = "the FRONT-RIGHT CORNER at about 45°: front bumper and the whole right front wing/wheel",
        ["right"] = "the whole RIGHT SIDE from front wheel to rear wheel (driver side in Kuwait is the LEFT; right = passenger side)",
        ["rr"] = "the REAR-RIGHT CORNER at about 45°: rear bumper and right rear wing/wheel",
        ["rear"] = "the REAR of the car, straight on: whole rear bumper, both tail lights, boot/tailgate and number plate",
        ["rl"] = "the REAR-LEFT CORNER at about 45°: rear bumper and left rear wing/wheel",
        ["left"] = "the whole LEFT SIDE from front wheel to rear wheel (driver side in Kuwait)",
        ["fl"] = "the FRONT-LEFT CORNER at about 45°: front bumper and the whole left front wing/wheel",
        ["top"] = "the ROOF seen from above or a high angle",
        ["plate"] = "the NUMBER PLATE, close and readable",
        ["vin"] = "the CHASSIS NUMBER / VIN (17 characters, on the windscreen corner, door pillar sticker or engine bay), close and readable",
        ["civil"] = "the FRONT of the customer's Kuwait CIVIL ID card, flat, whole card in the photo, all text readable",
        ["civilb"] = "the BACK of the customer's Kuwait CIVIL ID card, flat, whole card in the photo, all text readable",
        ["odo"] = "the ODOMETER / dashboard with the kilometre reading readable",
    };

    public async Task<PhotoCheck?> CheckAsync(byte[] jpeg, Slots.Slot slot, CancellationToken ct)
    {
        var want = SlotWhat.TryGetValue(slot.Key, out var w) ? w : "a CLOSE-UP of a damaged area of the car (about 30-60 cm away), sharp enough to see scratches";
        var prompt = $$"""
You check ONE photo taken by a customer for a motor insurance survey, BEFORE it is accepted. Be strict but fair.
The dark band at the bottom with date/time/GPS is added by the app; ignore it.
The customer was asked for: {{want}}.
Answer:
- "view": what the photo actually shows, one of: front, front-right corner, right side, rear-right corner, rear, rear-left corner, left side, front-left corner, roof, number plate, VIN, odometer, civil id card, close-up, interior, not a car, unclear.
  Left/right are as seen by a person SITTING IN the car facing forward. The photo may be rotated 90°: judge the car itself.
- "right_view": true if it reasonably matches what was asked (corners may show some of the side; a close-up only needs to show a car panel).
  For a civil ID or VIN photo, right_view only needs the document / number to be the subject.
- "clear": false if glare, haze, strong reflection, blur, too dark, overexposed, too close/cut off, or the asked part is hidden, so small scratches could NOT be seen.
- "problems": short English words from: glare, haze, blurry, too dark, too bright, too close, cut off, rotated, wrong part, no car, screen photo.
- "damage_seen": true if you can see any damage, even a fine scratch, scuff, chip or small dent.
- "advice": ONE short instruction for the customer (max 20 words), e.g. "Stand at the LEFT side of the car, about 3 m away, and fit the whole side in the photo." "" if ok.
- "advice_ar": the same instruction in simple Arabic.
Reply only JSON: {"view":"","right_view":true,"clear":true,"problems":[],"damage_seen":false,"advice":"","advice_ar":""}
""";
        var body = new JsonObject
        {
            ["contents"] = new JsonArray { new JsonObject { ["role"] = "user", ["parts"] = new JsonArray {
                new JsonObject { ["text"] = prompt },
                new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(jpeg) } } } } },
            ["generationConfig"] = new JsonObject { ["responseMimeType"] = "application/json", ["temperature"] = 0.0 },
        };
        try
        {
            var text = await CallOnceAsync(body.ToJsonString(), _vertex, ct);
            var j = JsonNode.Parse(StripFence(text)) as JsonObject;
            if (j is null) return null;
            var probs = (j["problems"] as JsonArray)?.Select(x => Str(x).ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList() ?? [];
            var right = j["right_view"]?.GetValue<bool>() ?? true; var clear = j["clear"]?.GetValue<bool>() ?? true;
            return new PhotoCheck(right && clear, Str(j["view"]), right, clear, probs, j["damage_seen"]?.GetValue<bool>() ?? false, Str(j["advice"]), Str(j["advice_ar"]));
        }
        catch (Exception ex) { log.LogWarning("Photo check skipped: {Msg}", ex.Message); return null; }
    }

    private volatile bool _vertex = o.ForceVertex;   // learned on the first call in Auto mode
    public string Name => $"Gemini ({o.Model}{(_vertex ? ", Vertex AI" : "")})";
    public bool IsReady => !string.IsNullOrWhiteSpace(o.ApiKey);

    public async Task<DetectionResult> DetectAsync(string imagePath, Slots.Slot slot, CancellationToken ct) =>
        (await DetectAllAsync([(imagePath, slot)], new SurveyContext("", "", 0, "", "", null), ct)).Photos[0];

    public async Task<BatchDetection> DetectAllAsync(IReadOnlyList<(string ImagePath, Slots.Slot Slot)> photos, SurveyContext ctx, CancellationToken ct)
    {
        var parts = new JsonArray { new JsonObject { ["text"] = Prompt(photos, ctx) } };
        for (int i = 0; i < photos.Count; i++)
        {
            parts.Add(new JsonObject { ["text"] = $"Photo {i + 1}: {photos[i].Slot.Label}" });
            parts.Add(new JsonObject
            {
                ["inlineData"] = new JsonObject { ["mimeType"] = Mime(photos[i].ImagePath), ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(photos[i].ImagePath, ct)) },
            });
        }
        var body = new JsonObject
        {
            ["contents"] = new JsonArray { new JsonObject { ["role"] = "user", ["parts"] = parts } },
            ["generationConfig"] = new JsonObject { ["responseMimeType"] = "application/json", ["temperature"] = 0.1 },
        };

        var text = await CallAsync(body.ToJsonString(), ct);
        var root = JsonNode.Parse(StripFence(text)) ?? throw new InvalidOperationException("Empty AI reply");
        var arr = (root as JsonObject)?["photos"] as JsonArray ?? root as JsonArray ?? throw new InvalidOperationException("AI reply had no photos list");

        var results = new List<DetectionResult>();
        for (int i = 0; i < photos.Count; i++)
        {
            var p = arr.OfType<JsonObject>().FirstOrDefault(x => Int(x["n"]) == i + 1) ?? (i < arr.Count ? arr[i] as JsonObject : null);
            if (p is null) { results.Add(new DetectionResult([], Issue: "not analysed")); continue; }
            var dmg = (p["findings"] as JsonArray ?? []).OfType<JsonObject>().Select(f =>
            {
                var box = f["box"] as JsonArray;
                float B(int k) => box is { Count: 4 } ? Math.Clamp(Float(box[k]), 0, 1) : 0;
                var type = Str(f["type"]) switch { "Scratch" => "Scratch", "Minor dent" => "Minor dent", "Dent" => "Dent", _ => "Other" };
                return new DetectedDamage(type, Str(f["part"]) is { Length: > 0 } part ? part : photos[i].Slot.Label,
                    Math.Clamp(Float(f["confidence"]), 0, 1), B(0), B(1), B(2), B(3), Str(f["severity"]), Str(f["note"]), Null(Str(f["part_ar"])), Null(Str(f["note_ar"])));
            }).ToList();
            int? pct = p["damage_pct"] is JsonNode dp ? Math.Clamp(Int(dp), 0, 100) : null;
            if (Slots.IsDocument(photos[i].Slot.Key)) { dmg.Clear(); pct = null; }
            results.Add(new DetectionResult(dmg, Null(Str(p["plate"])), Null(Str(p["vin"])), Null(Str(p["odometer"])), Null(Str(p["issue"])),
                Null(new string(Str(p["civil_id"]).Where(char.IsDigit).ToArray())), pct));
        }

        AiReview? review = null;
        if ((root as JsonObject)?["review"] is JsonObject rv)
        {
            var rec = Str(rv["recommendation"]) switch
            {
                var x when x.Equals("Approve", StringComparison.OrdinalIgnoreCase) => "Approve",
                var x when x.Equals("Refer", StringComparison.OrdinalIgnoreCase) => "Refer",
                _ => "Inspect",
            };
            var reasons = (rv["reasons"] as JsonArray ?? []).Select(Str).Where(x => x.Length > 0).Take(8).ToList();
            review = new AiReview(rec, Str(rv["summary"]), reasons, Math.Round(Math.Clamp(Float(rv["confidence"]), 0, 1), 2));
        }
        return new BatchDetection(results, review);
    }

    public async Task<ComparisonResult> CompareAsync(IReadOnlyList<ComparePair> pairs, CancellationToken ct)
    {
        var parts = new JsonArray { new JsonObject { ["text"] = ComparePrompt(pairs.Count) } };
        for (int i = 0; i < pairs.Count; i++)
        {
            var p = pairs[i];
            parts.Add(new JsonObject { ["text"] = $"Pair {i + 1}: {p.Slot.Label}. BEFORE (earlier claim, {p.PreviousDate:yyyy-MM-dd}):" });
            parts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = Mime(p.PreviousPath), ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(p.PreviousPath, ct)) } });
            parts.Add(new JsonObject { ["text"] = $"Pair {i + 1}: {p.Slot.Label}. NOW (this claim):" });
            parts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = Mime(p.CurrentPath), ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(p.CurrentPath, ct)) } });
        }
        var body = new JsonObject
        {
            ["contents"] = new JsonArray { new JsonObject { ["role"] = "user", ["parts"] = parts } },
            ["generationConfig"] = new JsonObject { ["responseMimeType"] = "application/json", ["temperature"] = 0.1 },
        };
        var root = JsonNode.Parse(StripFence(await CallAsync(body.ToJsonString(), ct))) as JsonObject ?? throw new InvalidOperationException("Empty AI reply");
        string[] allowed = ["New damage", "Pre-existing", "Repaired", "No change", "Different vehicle", "Cannot compare"];
        var list = (root["pairs"] as JsonArray ?? []).OfType<JsonObject>().Select(x =>
        {
            var v = Str(x["verdict"]);
            return new PairVerdict(Int(x["n"]), allowed.FirstOrDefault(a => a.Equals(v, StringComparison.OrdinalIgnoreCase)) ?? "Cannot compare", Str(x["note"]));
        }).ToList();
        return new ComparisonResult(list, Str(root["summary"]));
    }

    private static string ComparePrompt(int n) => $$"""
You are a motor-insurance surveyor. You get {{n}} pairs of photos of what should be the SAME vehicle from the SAME position:
BEFORE = from an earlier claim, NOW = from the current claim. Ignore the dark date/GPS stamp band at the bottom of each photo.
For each pair decide "verdict":
- "New damage": damage visible NOW that is not in BEFORE.
- "Pre-existing": the damage visible NOW was already there in BEFORE (possible old damage claimed again).
- "Repaired": damage in BEFORE is gone NOW.
- "No change": no damage difference.
- "Different vehicle": colour, model or plate clearly differ between BEFORE and NOW.
- "Cannot compare": angle, light or framing too different to judge.
"note": one short sentence naming the part and what changed.
Then "summary": 1-2 sentences for the underwriter.
Reply with only JSON: {"pairs":[{"n":1,"verdict":"No change","note":""}],"summary":""}
""";

    private async Task<string> CallAsync(string json, CancellationToken ct)
    {
        try { return await CallOnceAsync(json, _vertex, ct); }
        catch (GeminiHttpException e) when (!_vertex && o.CanFallBackToVertex && e.Status is 400 or 401 or 403 or 404)
        {
            log.LogInformation("Gemini API refused the AQ. key ({Status}); trying Vertex AI express mode", e.Status);
            try { var t = await CallOnceAsync(json, true, ct); _vertex = true; return t; }
            catch (GeminiHttpException) { throw e; }   // report the Gemini API error: that is the likely key type
        }
    }

    private sealed class GeminiHttpException(int status, string message) : InvalidOperationException(message) { public int Status { get; } = status; }

    private async Task<string> CallOnceAsync(string json, bool vertex, CancellationToken ct)
    {
        var url = vertex
            ? $"{(string.IsNullOrWhiteSpace(o.BaseUrl) ? "https://aiplatform.googleapis.com" : o.BaseUrl.TrimEnd('/'))}/v1/publishers/google/models/{Uri.EscapeDataString(o.Model)}:generateContent"
            : $"{(string.IsNullOrWhiteSpace(o.BaseUrl) ? "https://generativelanguage.googleapis.com" : o.BaseUrl.TrimEnd('/'))}/v1beta/models/{Uri.EscapeDataString(o.Model)}:generateContent";
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            req.Headers.Add("x-goog-api-key", o.ApiKey.Trim());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(o.TimeoutSeconds));
            using var resp = await http.SendAsync(req, cts.Token);
            var raw = await resp.Content.ReadAsStringAsync(cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var n = JsonNode.Parse(raw);
                var t = n?["candidates"]?[0]?["content"]?["parts"]?.AsArray().Select(x => x?["text"]?.ToString()).FirstOrDefault(x => !string.IsNullOrEmpty(x));
                return t ?? throw new InvalidOperationException("AI returned no text (" + (n?["promptFeedback"]?["blockReason"]?.ToString() ?? n?["candidates"]?[0]?["finishReason"]?.ToString() ?? "unknown") + ")");
            }
            // free tier: 429 = per-minute limit; wait and retry a couple of times
            if ((resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500) && attempt < 3)
            {
                log.LogWarning("Gemini {Status}, retrying", (int)resp.StatusCode);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 20), ct);
                continue;
            }
            var msg = JsonNode.Parse(raw)?["error"]?["message"]?.ToString() ?? raw;
            throw new GeminiHttpException((int)resp.StatusCode, $"Gemini {(int)resp.StatusCode}: {(msg.Length > 200 ? msg[..200] : msg)}");
        }
    }

    private static string Prompt(IReadOnlyList<(string ImagePath, Slots.Slot Slot)> photos, SurveyContext c) => $$"""
You are a motor-insurance damage surveyor in Kuwait. You get {{photos.Count}} photos of ONE insured vehicle, each labelled with its capture position.
Each photo has a dark band at the bottom with the capture date, time, GPS and claim number stamped by the survey app; it is not damage or tampering. Do not read it as part of the vehicle.
Insured vehicle on the policy: {{c.Make}} {{c.Model}} {{(c.Year > 0 ? c.Year.ToString(CultureInfo.InvariantCulture) : "")}}, colour {{c.Colour}}, plate {{c.PlateNo}}. Incident date: {{c.IncidentDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown"}}.
For every photo:
- List each visible exterior fault. "type" must be one of: "Scratch", "Minor dent", "Dent", "Other" (Other = cracked or broken lamp, glass crack, paint chip, bumper misalignment, tyre damage, missing part; say what in "note").
- "part": the vehicle part, e.g. "Front bumper, left side", "Front-left door". Also "part_ar": the same in Arabic as used in Kuwait (e.g. "الصدام الأمامي، الجهة اليسرى"), and "note_ar": the note in Arabic ("" if no note).
- "severity": "Low" (cosmetic, polish or touch-up), "Medium" (panel repair and paint), "High" (part replacement likely).
- "confidence": 0 to 1. Look closely at every panel, edge, corner, bumper, lamp and wheel: report EVERY fault you can see, however small
  (fine or hairline scratches, scuffs, paint transfer, stone chips, small dents and creases, cracked lamp lenses, kerbed wheels). A small fault with confidence 0.5 is
  still worth reporting. Normal reflections, dirt, water marks and shadows are not damage: if unsure whether a line is a scratch or a reflection, report it with
  confidence below 0.6 and say "possible scratch or reflection" in "note".
- "box": [x, y, w, h] around the damage as fractions (0-1) of the image width/height.
- Read "plate", "vin" and "odometer" if they are visible, else "".
- Photos labelled "Civil ID" show the customer's ID card, not the vehicle: no findings for them; read the 12-digit civil ID number into "civil_id" ("" if not readable).
- "damage_pct": for every vehicle photo, your estimate (0-100) of how much of the vehicle body visible in that photo is damaged
  (0 = no damage, 5 = a small scratch, 20 = one panel dented, 50+ = heavy damage). 0 for document photos.
- "issue": "" if fine. Otherwise a short reason: photo is of a screen or a printout, no vehicle visible, wrong position for its label, too dark or blurry to judge, or it looks like a different vehicle from the other photos.
Then write a "review" for the underwriter (the customer never sees it):
- "recommendation": "Approve" if the photos are genuine, consistent with the insured vehicle and the damage is clear;
  "Inspect" if something needs a closer look or a physical survey (unclear photos, heavy or hidden damage, missing angles);
  "Refer" if there are signs of possible fraud (a different vehicle or colour/make/plate not matching the policy, photos of screens or printouts,
  the same damage shown as different positions, old rust or weathering suggesting damage from before the incident).
- "summary": 2-3 plain sentences for the underwriter.
- "reasons": short bullet reasons for the recommendation. "confidence": 0 to 1.
Do not estimate repair costs.
Reply with only JSON:
{"photos":[{"n":1,"findings":[{"type":"Scratch","part":"Front bumper, left side","severity":"Low","confidence":0.82,"box":[0.1,0.5,0.2,0.1],"note":"","part_ar":"الصدام الأمامي، الجهة اليسرى","note_ar":""}],"plate":"","vin":"","odometer":"","civil_id":"","damage_pct":5,"issue":""}],
 "review":{"recommendation":"Approve","summary":"","reasons":[""],"confidence":0.8} }
""";

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
    private static string StripFence(string t) { t = t.Trim(); if (t.StartsWith("```")) { var a = t.IndexOf('\n'); var b = t.LastIndexOf("```", StringComparison.Ordinal); if (a > 0 && b > a) t = t[(a + 1)..b]; } return t; }
    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : n?.ToString().Trim() ?? "";
    private static string? Null(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static float Float(JsonNode? n) => n is JsonValue v && (v.TryGetValue<double>(out var d) || double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) ? (float)d : 0;
    private static int Int(JsonNode? n) => (int)Math.Round(Float(n));
}
