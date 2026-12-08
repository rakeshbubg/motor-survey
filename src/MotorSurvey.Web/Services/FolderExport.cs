using System.Text;
using MotorSurvey.Core;
using MotorSurvey.Web.Licensing;

namespace MotorSurvey.Web.Services;

/// <summary>
/// Saves a signed claim's photos and reports into the company's storage folder on the server:
/// {StorageFolder}/{mobile}_{civilID}/{claimNo}_01_Front.jpg … {claimNo}_report.pdf
/// The folder is inside the app container: in docker it must be a mounted folder (deploy/storage → /storage).
/// </summary>
public sealed class FolderExport(IFileStore files, CompanyStore companies, ILogger<FolderExport> log)
{
    public static string Digits(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());

    /// <summary>Folder name for the customer: mobile number + civil ID (typed at registration, else read from the card).</summary>
    public static string FolderName(Claim c)
    {
        var mobile = Digits(c.Mobile); if (mobile.Length == 0) mobile = "nomobile";
        var civil = Digits(c.CivilId) is { Length: > 0 } a ? a : Digits(c.CivilIdRead) is { Length: > 0 } b ? b : "nocivilid";
        return $"{mobile}_{civil}";
    }

    /// <summary>Checks a folder can be used: absolute, can be created and written. Returns an error message or null.</summary>
    public static string? Check(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Length > 1 && path[1] == ':' || path.StartsWith(@"\\"))
            return "That is a Windows path. The app runs on the server, so use a server folder such as /storage (see the note below the box).";
        if (!Path.IsPathRooted(path)) return "Use a full path starting with /, e.g. /storage/claims";
        try
        {
            Directory.CreateDirectory(path);
            var test = Path.Combine(path, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(test, "ok"); File.Delete(test);
            return null;
        }
        catch (Exception ex) { return $"Cannot write to {path}: {ex.Message}"; }
    }

    private static string Safe(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        return sb.ToString().Trim('-');
    }

    /// <summary>Copies everything; returns a short note for the claim (shown to staff). Never throws.</summary>
    public async Task<string?> ExportAsync(Claim c, IEnumerable<(string Name, string FullPath)> extra, CancellationToken ct)
    {
        var root = companies.Get(c.CompanyId)?.StorageFolder;
        if (string.IsNullOrWhiteSpace(root)) return null;
        try
        {
            var dir = Path.Combine(root, FolderName(c));
            Directory.CreateDirectory(dir);
            var order = Slots.All.Select(s => s.Key).ToList();
            var n = 0;
            foreach (var p in c.Photos.OrderBy(p => order.IndexOf(p.Slot)))
            {
                var src = files.FullPath(p.Path);
                if (!File.Exists(src)) continue;
                var name = $"{c.ClaimNo}_{++n:00}_{Safe(p.Label)}{Path.GetExtension(p.Path)}";
                await Copy(src, Path.Combine(dir, name), ct);
            }
            foreach (var (name, full) in extra)
                if (File.Exists(full)) await Copy(full, Path.Combine(dir, $"{c.ClaimNo}_{name}"), ct);
            return $"Saved {n} photos and the report to {dir}";
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Folder export failed for {Claim}", c.ClaimNo);
            return $"Could not save to the storage folder: {ex.Message}";
        }
    }

    private static async Task Copy(string src, string dst, CancellationToken ct)
    {
        await using var a = File.OpenRead(src);
        await using var b = File.Create(dst);
        await a.CopyToAsync(b, ct);
    }
}
