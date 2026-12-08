using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MotorSurvey.Core;
using MotorSurvey.Web.Erp;
using MotorSurvey.Web.Licensing;

namespace MotorSurvey.Web.Services;

public sealed class ClaimService(
    IClaimStore store, IFileStore files, ErpRegistry erps, CompanyStore companies, IDamageDetector detector, ILinkSender sender, IUwNotifier uw,
    AnalysisQueue queue, ReportRenderer reports, ReportBuilder builder, IOptions<SurveyOptions> opt, JsonSerializerOptions json,
    TimeProvider clock, ILogger<ClaimService> log, FolderExport export)
{
    private readonly SurveyOptions _o = opt.Value;
    private DateTimeOffset Now => clock.GetUtcNow();

    // ---------- claims desk ----------
    public async Task<(Claim claim, string link, string message)> RegisterAsync(NewClaimRequest req, string baseUrl, Session me, CancellationToken ct)
    {
        var co = companies.Get(me.CompanyId) ?? throw new AppError(403, "No company");
        var p = await erps.Get(co.Id).GetPolicyAsync(req.PolicyNo, ct) ?? throw new AppError(404, "Policy not found in ERP");
        var claimNo = string.IsNullOrWhiteSpace(req.ClaimNo) ? NewClaimNo() : req.ClaimNo.Trim();
        if (await store.GetAsync(claimNo, ct) != null) throw new AppError(409, $"Claim {claimNo} already exists");
        var c = new Claim
        {
            ClaimNo = claimNo, PolicyNo = p.PolicyNo, CustomerName = p.CustomerName, Mobile = p.Mobile, Email = p.Email,
            Vehicle = new VehicleInfo { Make = p.Make, Model = p.Model, Year = p.Year, Colour = p.Colour, PlateNo = p.PlateNo, Vin = p.Vin },
            IncidentDate = req.IncidentDate, Handler = string.IsNullOrWhiteSpace(req.Handler) ? p.UwHandler : req.Handler!,
            Channel = req.Channel ?? "WhatsApp", CreatedAt = Now,
            CompanyId = co.Id, CompanyName = co.Name, CompanyNameAr = co.NameAr,
            CivilId = new string((req.CivilId ?? "").Where(char.IsDigit).ToArray()) is { Length: > 0 } cid ? cid : null,
        };
        NewToken(c);
        await store.SaveAsync(c, ct);
        var (link, msg) = await SendLinkAsync(c, baseUrl, ct);
        return (c, link, msg);
    }

    public async Task<(Claim claim, string link, string message)> ResendAsync(string claimNo, string baseUrl, Session me, CancellationToken ct)
    {
        var c = await RequiredFor(claimNo, me, ct);
        if (c.Status is ClaimStatus.Filed or ClaimStatus.ErpFailed) throw new AppError(409, "Survey already signed");
        NewToken(c);
        await store.SaveAsync(c, ct);
        var (link, msg) = await SendLinkAsync(c, baseUrl, ct);
        return (c, link, msg);
    }

    private void NewToken(Claim c)
    {
        c.Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        c.ExpiresAt = Now + _o.LinkValid;
    }

    private async Task<(string, string)> SendLinkAsync(Claim c, string baseUrl, CancellationToken ct)
    {
        var link = $"{(string.IsNullOrWhiteSpace(_o.PublicBaseUrl) ? baseUrl : _o.PublicBaseUrl).TrimEnd('/')}/s/{c.Token}";
        var until = c.ExpiresAt.ToOffset(TimeSpan.FromHours(3)).ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture);
        var msg = $"Dear {c.CustomerName}, please complete the vehicle survey for claim {c.ClaimNo} using this secure link (valid until {until}):\n{link}\n" +
                  $"عزيزي العميل، يرجى إكمال معاينة المركبة للمطالبة رقم {c.ClaimNo} من خلال الرابط أعلاه.\n— {c.CompanyName}{(string.IsNullOrWhiteSpace(c.CompanyNameAr) ? "" : " | " + c.CompanyNameAr)}";
        c.LastDelivery = await sender.SendAsync(c, link, msg, ct);
        await store.SaveAsync(c, ct);
        return (link, msg);
    }

    public async Task ReviewAsync(string claimNo, string? note, Session me, CancellationToken ct)
    {
        var c = await RequiredFor(claimNo, me, ct);
        c.Reviewed = true; c.ReviewedAt = Now; c.ReviewNote = note;
        await store.SaveAsync(c, ct);
    }

    // ---------- client survey ----------
    /// <summary>After signing, the link stays open this long so the customer can save their PDF; then it closes.</summary>
    public static readonly TimeSpan SaveWindow = TimeSpan.FromMinutes(15);
    public static DateTimeOffset ClosesAt(Claim c) => (c.SignedAt ?? c.FiledAt ?? c.CreatedAt) + SaveWindow;

    /// <summary>Opening the link: the survey while it runs, or the "save your PDF" page for 15 minutes after signing.</summary>
    public async Task<Claim> ViewAsync(string token, CancellationToken ct)
    {
        var c = await store.FindByTokenAsync(token, ct) ?? throw new AppError(404, "link-invalid");
        EnsureCompanyActive(c);
        if (c.Status is ClaimStatus.Filed or ClaimStatus.ErpFailed)
            return Now <= ClosesAt(c) ? c : throw new AppError(410, "link-used");
        if (Now >= c.ExpiresAt) throw new AppError(410, "link-expired");
        return c;
    }

    public async Task<Claim> OpenAsync(string token, CancellationToken ct)
    {
        var c = await store.FindByTokenAsync(token, ct) ?? throw new AppError(404, "link-invalid");
        EnsureCompanyActive(c);
        if (c.Status is ClaimStatus.Filed or ClaimStatus.ErpFailed) throw new AppError(410, "link-used");
        if (Now >= c.ExpiresAt) throw new AppError(410, "link-expired");
        return c;
    }

    public async Task<Claim> ConsentAsync(string token, ConsentRequest req, CancellationToken ct)
    {
        var c = await OpenAsync(token, ct);
        if (!req.Agree) throw new AppError(400, "Consent is required");
        if (_o.RequireGps && (req.Lat is null || req.Lng is null)) throw new AppError(400, "gps-required");
        if (c.ConsentAt is null && _o.FinishMinutes > 0)   // started in time: give them time to finish the photos and sign
        {
            var finish = Now.AddMinutes(_o.FinishMinutes);
            if (finish > c.ExpiresAt) c.ExpiresAt = finish;
        }
        c.ConsentAt ??= Now;
        c.ConsentLocation = req.Lat is { } la && req.Lng is { } ln ? new GeoPoint(la, ln, req.Acc) : null;
        c.Language = req.Language == "ar" ? "ar" : "en";
        if (c.Status == ClaimStatus.LinkSent) c.Status = ClaimStatus.InSurvey;
        await store.SaveAsync(c, ct);
        return c;
    }

    public async Task<Photo> AddPhotoAsync(string token, PhotoUpload up, CancellationToken ct)
    {
        var c = await OpenAsync(token, ct);
        if (c.ConsentAt is null) throw new AppError(400, "Consent is required before photos");
        if (c.Status is ClaimStatus.Analysing) throw new AppError(409, "Photos are being analysed");
        var slot = Slots.Find(up.Slot) ?? throw new AppError(400, "Unknown photo position");
        if (_o.RequireGps && (up.Lat is null || up.Lng is null)) throw new AppError(400, "gps-required");
        if (up.Length == 0 || up.Length > _o.MaxPhotoMb * 1024L * 1024) throw new AppError(413, "Photo is empty or too large");

        // read once: validate it is really a JPEG/PNG/WebP and hash it
        using var ms = new MemoryStream();
        await up.Data.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        var (ext, mime) = Sniff(bytes) ?? throw new AppError(415, "Only JPEG, PNG or WebP photos are accepted");
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (c.Photos.Any(x => x.Slot != slot.Key && x.Sha256 == sha)) throw new AppError(400, "duplicate-photo");
        if (up.QualityIssues?.Contains("blank", StringComparison.OrdinalIgnoreCase) == true) throw new AppError(400, "blank-photo");
        var id = Guid.NewGuid().ToString("N")[..12];
        ms.Position = 0;
        var path = await files.SaveAsync(c.ClaimNo, $"{slot.Key}_{id}{ext}", ms, ct);

        var photo = new Photo
        {
            Id = id, Slot = slot.Key, Label = slot.Label, Path = path, ContentType = mime, Size = bytes.Length,
            Sha256 = sha, ReceivedAt = Now,
            CapturedAtClient = up.CapturedAt, LiveCamera = up.Live,
            Location = up.Lat is { } la && up.Lng is { } ln ? new GeoPoint(la, ln, up.Acc) : null,
            Quality = string.IsNullOrWhiteSpace(up.QualityIssues) ? "ok" : up.QualityIssues!, QualityOverride = up.QualityOverride,
            Place = string.IsNullOrWhiteSpace(up.Place) ? null : up.Place.Trim()[..Math.Min(up.Place.Trim().Length, 200)],
        };
        photo.FarWarned = up.FarWarned;
        if (photo.Location is { } here && c.Photos.Where(x => x.Slot != slot.Key && x.Location != null).OrderBy(x => x.ReceivedAt).FirstOrDefault() is { Location: { } first })
        {
            photo.FromFirstM = Math.Round(MetresBetween(first, here), 1);
            photo.GpsSlackM = Math.Min(20, Math.Round((first.AccuracyM ?? 0) + (here.AccuracyM ?? 0), 1));
        }
        c.Photos.RemoveAll(x => x.Slot == slot.Key);   // retake replaces the previous photo for that position
        c.Photos.Add(photo);
        if (c.Status == ClaimStatus.ReadyToSign) { c.Status = ClaimStatus.InSurvey; c.AiStatus = "pending"; c.Findings.Clear(); c.AiReview = null; }
        await store.SaveAsync(c, ct);
        return photo;
    }

    public static double MetresBetween(GeoPoint a, GeoPoint b)
    {
        double rad = Math.PI / 180, dLat = (b.Lat - a.Lat) * rad, dLng = (b.Lng - a.Lng) * rad;
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(a.Lat * rad) * Math.Cos(b.Lat * rad) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * 6371000 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public async Task<Claim> RequestAnalysisAsync(string token, CancellationToken ct)
    {
        var c = await OpenAsync(token, ct);
        var missing = Slots.All.Where(s => s.Required && c.Photos.All(p => p.Slot != s.Key)).Select(s => s.Label).ToList();
        if (missing.Count > 0) throw new AppError(400, "Missing required photos: " + string.Join(", ", missing));   // BR-05
        if (c.Status != ClaimStatus.Analysing)
        {
            c.Status = ClaimStatus.Analysing; c.AiStatus = "pending";
            await store.SaveAsync(c, ct);
            await queue.EnqueueAsync(c.ClaimNo);
        }
        return c;
    }

    /// <summary>Runs on the background worker (BR-07).</summary>
    public async Task RunAnalysisAsync(string claimNo, CancellationToken ct)
    {
        var c = await Required(claimNo, ct);
        if (c.Status != ClaimStatus.Analysing) return;
        var findings = new List<Finding>();
        var photoIssues = new List<string>();
        try
        {
            var ordered = c.Photos.OrderBy(p => Slots.All.ToList().FindIndex(s => s.Key == p.Slot)).ToList();
            IReadOnlyList<DetectionResult> results;
            if (detector is IBatchDamageDetector batch && detector.IsReady)
            {
                var v = c.Vehicle;
                var r0 = await batch.DetectAllAsync(ordered.Select(p => (files.FullPath(p.Path), Slots.Find(p.Slot)!)).ToList(),
                    new SurveyContext(v.Make, v.Model, v.Year, v.Colour, v.PlateNo, c.IncidentDate), ct);
                results = r0.Photos;
                c.AiReview = r0.Review;
            }
            else
            {
                var list = new List<DetectionResult>();
                foreach (var p in ordered) list.Add(await detector.DetectAsync(files.FullPath(p.Path), Slots.Find(p.Slot)!, ct));
                results = list;
            }
            for (int k = 0; k < ordered.Count && k < results.Count; k++)
            {
                var p = ordered[k]; var r = results[k];
                if (detector.IsReady && !string.IsNullOrWhiteSpace(r.Issue)) photoIssues.Add($"{p.Label}: {r.Issue}");
                if (!string.IsNullOrWhiteSpace(r.PlateText)) c.Vehicle.PlateRead ??= r.PlateText;
                if (!string.IsNullOrWhiteSpace(r.VinText)) c.Vehicle.VinRead ??= r.VinText;
                if (!string.IsNullOrWhiteSpace(r.OdometerText)) c.Vehicle.Odometer ??= r.OdometerText;
                if (!string.IsNullOrWhiteSpace(r.CivilIdText)) c.CivilIdRead = r.CivilIdText;
                p.DamagePct = Slots.IsDocument(p.Slot) ? null
                    : r.DamagePct is > 0 ? r.DamagePct
                    : r.Damages.Count > 0 ? Math.Clamp((int)Math.Round(r.Damages.Sum(d => d.W * d.H) / 0.5 * 100), 1, 100) : (detector.IsReady ? 0 : null);
                findings.AddRange(r.Damages.Select(d => new Finding
                {
                    Type = d.Type, Part = d.Part, Confidence = Math.Round(d.Confidence, 3), PhotoId = p.Id, PhotoLabel = p.Label,
                    Severity = d.Severity is "Low" or "Medium" or "High" ? d.Severity : SeverityRules.For(d.Type, d.W * d.H),
                    Box = d.W > 0 ? [d.X, d.Y, d.W, d.H] : null, Note = d.Note, PartAr = d.PartAr, NoteAr = d.NoteAr,
                    NeedsReview = d.Confidence < _o.ReviewConfidence,
                }));
            }
            c.AiStatus = detector.IsReady ? "ok" : "no-model";
            c.AiMessage = detector.IsReady ? null : "AI model not installed yet — every survey goes to manual UW review.";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Detector failed on {Claim}", claimNo);
            c.AiStatus = "error"; c.AiMessage = "AI check could not run (" + Short(ex.Message) + ") — sent to manual UW review.";
        }
        c.DetectorName = detector.Name;
        c.Findings = findings;
        var history = await CompareWithPreviousAsync(c, ct);
        c.Checks = BuildChecks(c);
        c.Checks.AddRange(history);
        c.Checks.AddRange(photoIssues.Select(x => new EvidenceCheck(false, "AI: " + x)));
        c.Flagged = c.AiStatus != "ok" || findings.Any(f => f.NeedsReview) || c.Checks.Any(x => x.Ok == false)
                    || (c.AiReview != null && c.AiReview.Recommendation != "Approve");
        c.Status = ClaimStatus.ReadyToSign;
        await store.SaveAsync(c, ct);
    }

    // ---------- comparison with earlier claims on the same vehicle ----------
    private static readonly string[] CompareSlots = ["front", "fr", "right", "rr", "rear", "rl", "left", "fl", "top"];
    private static string Norm(string? s) => new((s ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Fills c.Comparison and returns the evidence checks it produces. Never throws.</summary>
    private async Task<List<EvidenceCheck>> CompareWithPreviousAsync(Claim c, CancellationToken ct)
    {
        var checks = new List<EvidenceCheck>();
        IReadOnlyList<Claim> all;
        try { all = (await store.ListAsync(ct)).Where(o => o.CompanyId == c.CompanyId).ToList(); }
        catch (Exception ex) { log.LogError(ex, "Claim list failed"); c.Comparison = new Comparison { Status = "error", Message = "Earlier claims could not be read." }; return checks; }

        // the same photo file used in another claim = reused evidence
        var mine = c.Photos.ToDictionary(p => p.Sha256, p => p.Label);
        foreach (var o in all.Where(o => o.ClaimNo != c.ClaimNo))
        {
            var same = o.Photos.Where(p => mine.ContainsKey(p.Sha256)).Select(p => mine[p.Sha256]).Distinct().ToList();
            if (same.Count > 0) checks.Add(new(false, $"Reused photo(s) — identical to claim {o.ClaimNo}: {string.Join(", ", same)}"));
        }

        if (!_o.ComparePrevious) { c.Comparison = null; return checks; }   // comparison switched off: only the reused-photo check runs

        string plate = Norm(c.Vehicle.PlateNo), vin = Norm(c.Vehicle.Vin);
        var prev = all.Where(o => o.ClaimNo != c.ClaimNo && o.CreatedAt < c.CreatedAt && o.Photos.Count > 0
                                  && o.Status is ClaimStatus.Filed or ClaimStatus.ErpFailed
                                  && (o.PolicyNo == c.PolicyNo || (plate.Length > 0 && Norm(o.Vehicle.PlateNo) == plate) || (vin.Length > 0 && Norm(o.Vehicle.Vin) == vin)))
                      .OrderByDescending(o => o.CreatedAt).FirstOrDefault();
        if (prev is null)
        {
            c.Comparison = new Comparison { Status = "none", Message = "No previous images were found for this vehicle to compare." };
            checks.Add(new(null, c.Comparison.Message));
            return checks;
        }

        var cmp = new Comparison { PreviousClaimNo = prev.ClaimNo, PreviousDate = prev.SignedAt ?? prev.CreatedAt };
        var pairs = new List<ComparePair>();
        foreach (var key in CompareSlots)
        {
            var now = c.Photos.FirstOrDefault(p => p.Slot == key); var before = prev.Photos.FirstOrDefault(p => p.Slot == key);
            if (now is null || before is null || !File.Exists(files.FullPath(before.Path))) continue;
            cmp.Items.Add(new ComparisonItem { Slot = key, Label = now.Label, PreviousPhotoId = before.Id, PreviousPath = before.Path, CurrentPhotoId = now.Id });
            pairs.Add(new ComparePair(files.FullPath(before.Path), files.FullPath(now.Path), Slots.Find(key)!, cmp.PreviousDate.Value));
        }
        var when = cmp.PreviousDate.Value.ToOffset(TimeSpan.FromHours(3)).ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
        if (pairs.Count == 0)
        {
            cmp.Status = "none"; cmp.Message = $"Claim {prev.ClaimNo} ({when}) has no photos from the same positions to compare.";
            checks.Add(new(null, cmp.Message));
        }
        else if (detector is IImageComparer comparer && detector.IsReady)
        {
            try
            {
                var r = await comparer.CompareAsync(pairs, ct);
                for (int i = 0; i < cmp.Items.Count; i++)
                    if ((r.Pairs.FirstOrDefault(x => x.N == i + 1) ?? (i < r.Pairs.Count ? r.Pairs[i] : null)) is { } v) { cmp.Items[i].Verdict = v.Verdict; cmp.Items[i].Note = v.Note; }
                cmp.Status = "ok"; cmp.Summary = r.Summary;
                cmp.Message = $"Compared {pairs.Count} position(s) with claim {prev.ClaimNo} ({when}).";
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Comparison failed on {Claim}", c.ClaimNo);
                cmp.Status = "error"; cmp.Message = $"Previous photos from claim {prev.ClaimNo} ({when}) are shown side by side; the AI comparison could not run ({Short(ex.Message)}).";
            }
        }
        else { cmp.Status = "no-ai"; cmp.Message = $"Previous photos from claim {prev.ClaimNo} ({when}) are shown side by side; AI comparison is off."; }
        c.Comparison = cmp;

        if (cmp.Status == "ok")
        {
            string Labels(string verdict) => string.Join(", ", cmp.Items.Where(x => x.Verdict == verdict).Select(x => x.Label));
            if (cmp.Items.Any(x => x.Verdict == "Different vehicle")) checks.Add(new(false, $"Looks like a different vehicle from claim {prev.ClaimNo}: {Labels("Different vehicle")}"));
            if (cmp.Items.Any(x => x.Verdict == "Pre-existing")) checks.Add(new(false, $"Damage already visible in claim {prev.ClaimNo} ({when}): {Labels("Pre-existing")}"));
            if (cmp.Items.Any(x => x.Verdict == "New damage")) checks.Add(new(null, $"New damage since claim {prev.ClaimNo}: {Labels("New damage")}"));
            if (cmp.Items.All(x => x.Verdict is "No change" or "Repaired")) checks.Add(new(true, $"No new or old damage differences against claim {prev.ClaimNo}"));
        }
        else if (pairs.Count > 0) checks.Add(new(null, cmp.Message));

        // odometer can only go up
        static long? Km(string? s) { var d = new string((s ?? "").Where(char.IsDigit).ToArray()); return d.Length is > 0 and < 10 ? long.Parse(d, CultureInfo.InvariantCulture) : null; }
        if (Km(c.Vehicle.Odometer) is { } kmNow && Km(prev.Vehicle.Odometer) is { } kmBefore && kmNow < kmBefore)
            checks.Add(new(false, $"Odometer {c.Vehicle.Odometer} is lower than at claim {prev.ClaimNo} ({prev.Vehicle.Odometer})"));
        return checks;
    }

    private static double Meters(GeoPoint a, GeoPoint b)
    {
        const double R = 6371000; double rad = Math.PI / 180;
        var dLat = (b.Lat - a.Lat) * rad; var dLng = (b.Lng - a.Lng) * rad;
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(a.Lat * rad) * Math.Cos(b.Lat * rad) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    private static List<EvidenceCheck> BuildChecks(Claim c)
    {
        static string N(string? s) => new((s ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        var list = new List<EvidenceCheck>();
        if (!string.IsNullOrEmpty(c.Vehicle.PlateRead))
        {
            var ok = N(c.Vehicle.PlateRead).Contains(N(c.Vehicle.PlateNo)) || N(c.Vehicle.PlateNo).Contains(N(c.Vehicle.PlateRead));
            list.Add(new(ok, ok ? $"Plate read ({c.Vehicle.PlateRead}) matches policy" : $"Plate read ({c.Vehicle.PlateRead}) does not match policy plate {c.Vehicle.PlateNo}"));
        }
        else list.Add(new(null, "Plate not read automatically — check the plate photo"));
        if (!string.IsNullOrEmpty(c.Vehicle.VinRead))
        {
            var ok = N(c.Vehicle.VinRead) == N(c.Vehicle.Vin);
            list.Add(new(ok, ok ? "VIN matches policy" : $"VIN read ({c.Vehicle.VinRead}) differs from policy"));
        }
        if (!string.IsNullOrEmpty(c.CivilIdRead) && !string.IsNullOrEmpty(c.CivilId))
        {
            var ok = c.CivilIdRead == c.CivilId;
            list.Add(new(ok, ok ? "Civil ID on the card matches the claim" : $"Civil ID on the card ({c.CivilIdRead}) differs from the claim ({c.CivilId})"));
        }
        else if (c.Photos.Any(p => p.Slot == "civil") && string.IsNullOrEmpty(c.CivilIdRead) && c.AiStatus == "ok")
            list.Add(new(null, "Civil ID number could not be read from the card photo: check it"));
        var gps = c.Photos.Count(p => p.Location != null);
        list.Add(new(gps == c.Photos.Count, gps == c.Photos.Count ? "GPS location on every photo" : $"{c.Photos.Count - gps} photo(s) without GPS location"));
        var pts = c.Photos.Where(p => p.Location != null).Select(p => p.Location!).ToList();
        if (pts.Count > 1)
        {
            var mid = new GeoPoint(pts.Select(p => p.Lat).Order().ElementAt(pts.Count / 2), pts.Select(p => p.Lng).Order().ElementAt(pts.Count / 2), null);
            var far = pts.Max(p => Meters(mid, p));
            list.Add(far <= 300
                ? new(true, $"All photos taken at the same place (within {Math.Max(5, Math.Round(far / 5) * 5):0} m)")
                : new(false, $"Photos taken at different places — up to {Math.Round(far):0} m apart"));
        }
        var times = c.Photos.Select(p => p.ReceivedAt).ToList();
        var span = times.Count > 0 ? (times.Max() - times.Min()).TotalMinutes : 0;
        list.Add(new(span <= 60, $"All photos taken within {Math.Max(1, Math.Round(span))} min"));
        var notLive = c.Photos.Count(p => !p.LiveCamera);
        if (notLive > 0) list.Add(new(false, $"{notLive} photo(s) uploaded from the gallery (not taken live)"));
        var noCar = c.Photos.Count(p => p.Quality.Contains("no car", StringComparison.OrdinalIgnoreCase));
        if (noCar > 0) list.Add(new(false, $"{noCar} photo(s) where no car was detected"));
        var q = c.Photos.Count(p => p.QualityOverride);
        if (q > 0) list.Add(new(false, $"{q} photo(s) kept despite a quality warning"));
        var dup = c.Photos.GroupBy(p => p.Sha256).Count(g => g.Count() > 1);
        if (dup > 0) list.Add(new(false, "The same photo was used for more than one position"));
        return list;
    }

    public async Task<Claim> SignAsync(string token, SignRequest req, string baseUrl, CancellationToken ct)
    {
        var c = await OpenAsync(token, ct);
        if (c.Status != ClaimStatus.ReadyToSign) throw new AppError(409, "The report is not ready to sign yet");
        if (!req.Agree) throw new AppError(400, "Please confirm the declaration");
        var sig = ParsePngDataUrl(req.SignaturePng) ?? throw new AppError(400, "Signature missing");
        if (req.Dispute is { } d)
        {
            var reasons = (d.Reasons ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()[..Math.Min(r.Trim().Length, 80)]).Distinct().Take(6).ToList();
            var note = (d.Note ?? "").Trim(); if (note.Length > 1000) note = note[..1000];
            if (reasons.Count == 0 && note.Length == 0) throw new AppError(400, "Tell us what is wrong with the report");
            c.Dispute = new CustomerDispute(reasons, note, Now);
            c.Flagged = true;
            c.Checks.RemoveAll(x => x.Text.StartsWith("Customer requested", StringComparison.Ordinal));
            c.Checks.Insert(0, new(false, "Customer requested a manual review: " + string.Join("; ", reasons.Count > 0 ? reasons : ["see note"])));
        }
        else c.Dispute = null;
        if (req.Language is "ar" or "en") c.Language = req.Language;

        c.SignaturePath = await files.SaveAsync(c.ClaimNo, "signature.png", new MemoryStream(sig), ct);
        c.SignedAt = Now;
        c.ReportHash = ComputeReportHash(c, Convert.ToHexStringLower(SHA256.HashData(sig)));
        var html = await builder.HtmlAsync(c, forCustomer: false, lang: "en", forPdf: false, ct);
        c.ReportPath = await files.SaveAsync(c.ClaimNo, "report.html", new MemoryStream(Encoding.UTF8.GetBytes(html)), ct);
        c.Status = ClaimStatus.ErpFailed; // becomes Filed once the ERP accepts it
        if (c.Dispute != null) c.UwNotice = "Sending…";
        c.CustomerNotice = "Sending…";
        await store.SaveAsync(c, ct);
        await PushToErpAsync(c, ct);
        var console = $"{(string.IsNullOrWhiteSpace(_o.PublicBaseUrl) ? baseUrl : _o.PublicBaseUrl).TrimEnd('/')}/#records";
        _ = Task.Run(() => AfterSignAsync(c.ClaimNo, console));   // PDFs and emails: the customer doesn't wait for them
        return c;
    }

    /// <summary>After signing: PDF of the signed report, UW email (manual review), customer email with their PDF.</summary>
    private async Task AfterSignAsync(string claimNo, string consoleUrl)
    {
        var ct = CancellationToken.None;
        try
        {
            var c = await Required(claimNo, ct);
            var pdf = await builder.PdfFromHtmlAsync(await File.ReadAllTextAsync(files.FullPath(c.ReportPath!), ct), ct);
            if (pdf != null) c.ReportPdfPath = await files.SaveAsync(c.ClaimNo, "report.pdf", new MemoryStream(pdf), ct);
            if (c.Dispute != null) c.UwNotice = await uw.SendReviewRequestAsync(c, files.FullPath(c.ReportPdfPath ?? c.ReportPath!), consoleUrl, ct);
            var (bytes, isPdf) = await builder.PdfOrHtmlAsync(c, forCustomer: true, lang: c.Language, ct);
            var copy = await files.SaveAsync(c.ClaimNo, isPdf ? "report-customer.pdf" : "report-customer.html", new MemoryStream(bytes), ct);
            c.CustomerNotice = await uw.SendCustomerReportAsync(c, files.FullPath(copy), ct);
            await store.SaveAsync(c, ct);
            await ExportToFolderAsync(c, ct);
        }
        catch (Exception ex) { log.LogError(ex, "After-sign work failed for {Claim}", claimNo); }
    }

    /// <summary>Copies the photos and reports to the company storage folder (if one is set).</summary>
    public async Task ExportToFolderAsync(Claim c, CancellationToken ct)
    {
        var extra = new List<(string, string)>();
        if (c.ReportPdfPath != null) extra.Add(("report.pdf", files.FullPath(c.ReportPdfPath)));
        else if (c.ReportPath != null) extra.Add(("report.html", files.FullPath(c.ReportPath)));
        var claimDir = c.ReportPath != null ? Path.GetDirectoryName(files.FullPath(c.ReportPath)) : null;
        foreach (var f in new[] { "report-customer.pdf", "report-customer.html" })
        {
            if (claimDir == null) break;
            var full = Path.Combine(claimDir, f);
            if (File.Exists(full)) { extra.Add((f, full)); break; }
        }
        if (c.SignaturePath != null) extra.Add(("signature.png", files.FullPath(c.SignaturePath)));
        var note = await export.ExportAsync(c, extra, ct);
        if (note == null) return;
        c.ExportFolder = Path.Combine(companies.Get(c.CompanyId)?.StorageFolder ?? "", FolderExport.FolderName(c));
        c.ExportNote = note;
        await store.SaveAsync(c, ct);
    }

    /// <summary>The customer's copy of the report: a draft before signing, the signed copy for 15 minutes after (it is also emailed).</summary>
    public async Task<Claim> CustomerReportClaimAsync(string token, CancellationToken ct)
    {
        var c = await store.FindByTokenAsync(token, ct) ?? throw new AppError(404, "link-invalid");
        EnsureCompanyActive(c);
        var signed = c.Status is ClaimStatus.Filed or ClaimStatus.ErpFailed;
        if (signed ? Now > ClosesAt(c) : Now >= c.ExpiresAt) throw new AppError(410, "link-used");
        if (!signed && c.Status != ClaimStatus.ReadyToSign) throw new AppError(409, "The report is not ready yet");
        return c;
    }

    public async Task<Claim> RetryErpAsync(string claimNo, Session me, CancellationToken ct)
    {
        var c = await RequiredFor(claimNo, me, ct);
        if (c.Status != ClaimStatus.ErpFailed) throw new AppError(409, "Nothing to retry");
        await PushToErpAsync(c, ct);
        return c;
    }

    private async Task PushToErpAsync(Claim c, CancellationToken ct)
    {
        var pkg = new SurveyPackage(c,
            [new("report.html", "text/html", files.FullPath(c.ReportPath!)), new("signature.png", "image/png", files.FullPath(c.SignaturePath!)),
             .. c.Photos.Select(p => new PackageFile($"{p.Slot}{Path.GetExtension(p.Path)}", p.ContentType, files.FullPath(p.Path)))],
            JsonSerializer.Serialize(Payload(c), json), Summary(c));
        var r = await erps.Get(c.CompanyId).UploadSurveyAsync(pkg, ct);
        if (r.Ok) { c.Status = ClaimStatus.Filed; c.ErpRef = r.Reference; c.ErpError = null; c.FiledAt = Now; }
        else { c.Status = ClaimStatus.ErpFailed; c.ErpError = r.Error; }
        await store.SaveAsync(c, ct);
    }

    public object Payload(Claim c) => new
    {
        c.ClaimNo, c.PolicyNo, c.CustomerName, status = "SURVEY_SIGNED", c.Vehicle, c.IncidentDate,
        findings = c.Findings.Select(f => new { f.Type, f.Part, f.Severity, f.Confidence, photo = f.PhotoLabel, f.NeedsReview }),
        photos = c.Photos.Select(p => new { position = p.Label, p.Sha256, capturedAt = p.ReceivedAt, gps = p.Location, p.LiveCamera, p.Quality }),
        checks = c.Checks,
        signature = new { signedBy = c.CustomerName, c.SignedAt, reportSha256 = c.ReportHash },
        aiReview = c.AiReview,
        customerDispute = c.Dispute,
        comparison = c.Comparison is { } cm ? new { cm.Status, cm.Message, cm.PreviousClaimNo, cm.Summary, items = cm.Items.Select(i => new { position = i.Label, i.Verdict, i.Note }) } : null,
        routing = new { department = "Underwriting", handler = c.Handler, flaggedForReview = c.Flagged, ai = c.AiStatus },
    };

    private static string Summary(Claim c) =>
        $"Motor self-survey filed — claim {c.ClaimNo}\n" +
        $"Customer: {c.CustomerName} · Vehicle: {c.Vehicle.Make} {c.Vehicle.Model} {c.Vehicle.Year} · Plate {c.Vehicle.PlateNo}\n" +
        $"Findings: {c.Findings.Count} ({string.Join(", ", c.Findings.GroupBy(f => f.Severity).Select(g => $"{g.Count()} {g.Key}"))})\n" +
        $"Signed: {c.SignedAt:yyyy-MM-dd HH:mm} UTC · SHA-256 {c.ReportHash}\n" +
        (c.AiReview is { } ar ? $"AI review: {ar.Recommendation} — {ar.Summary}\n" : "") +
        (c.Dispute != null ? $"⚠ Customer requested a manual review: {string.Join("; ", c.Dispute.Reasons)} {c.Dispute.Note}\n" : "") +
        (c.Flagged ? $"⚠ Flagged for UW review — handler {c.Handler}" : $"Handler: {c.Handler}");

    private string ComputeReportHash(Claim c, string signatureSha)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            c.ClaimNo, c.PolicyNo, c.Vehicle,
            findings = c.Findings.Select(f => new { f.Type, f.Part, f.Severity, f.Confidence, f.PhotoId }),
            photos = c.Photos.OrderBy(p => p.Slot, StringComparer.Ordinal).Select(p => new { p.Slot, p.Sha256, p.ReceivedAt, p.Location }),
            c.SignedAt, signatureSha, c.Dispute,
        }, json);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    // ---------- helpers ----------
    public Task<Claim?> FindByTokenAsync(string token, CancellationToken ct) => store.FindByTokenAsync(token, ct);
    public async Task<Claim> Required(string claimNo, CancellationToken ct) => await store.GetAsync(claimNo, ct) ?? throw new AppError(404, "Claim not found");
    /// <summary>A claim of the signed-in user's company; anything else is "not found".</summary>
    public async Task<Claim> RequiredFor(string claimNo, Session me, CancellationToken ct)
    {
        var c = await Required(claimNo, ct);
        return c.CompanyId == me.CompanyId ? c : throw new AppError(404, "Claim not found");
    }
    /// <summary>Survey links stop working when the company's license has ended or the company was removed.</summary>
    private void EnsureCompanyActive(Claim c)
    {
        if (companies.Get(c.CompanyId) is not { LicenseValid: true }) throw new AppError(503, "service-unavailable");
    }
    private static string NewClaimNo() => $"CLM-{DateTime.UtcNow:yy}-{RandomNumberGenerator.GetInt32(100000, 999999)}";

    private static string Short(string s) => s.Length > 140 ? s[..140] + "…" : s;

    private static (string ext, string mime)? Sniff(byte[] b) =>
        b.Length > 12 && b[0] == 0xFF && b[1] == 0xD8 ? (".jpg", "image/jpeg")
        : b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? (".png", "image/png")
        : b.Length > 12 && Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && Encoding.ASCII.GetString(b, 8, 4) == "WEBP" ? (".webp", "image/webp")
        : null;

    private static byte[]? ParsePngDataUrl(string? s)
    {
        const string prefix = "data:image/png;base64,";
        if (s is null || !s.StartsWith(prefix, StringComparison.Ordinal) || s.Length > 2_000_000) return null;
        try { var b = Convert.FromBase64String(s[prefix.Length..]); return Sniff(b)?.mime == "image/png" ? b : null; } catch { return null; }
    }
}

public sealed record NewClaimRequest(string PolicyNo, string? ClaimNo, DateOnly? IncidentDate, string? Handler, string? Channel, string? CivilId = null);
public sealed record ConsentRequest(bool Agree, double? Lat, double? Lng, double? Acc, string? Language);
public sealed record SignRequest(bool Agree, string? SignaturePng, DisputeRequest? Dispute = null, string? Language = null);
public sealed record DisputeRequest(List<string>? Reasons, string? Note);
public sealed record PhotoUpload(string Slot, Stream Data, long Length, double? Lat, double? Lng, double? Acc,
    DateTimeOffset? CapturedAt, bool Live, string? QualityIssues, bool QualityOverride, string? Place = null, bool FarWarned = false);
public sealed class AppError(int status, string message) : Exception(message) { public int Status { get; } = status; }
