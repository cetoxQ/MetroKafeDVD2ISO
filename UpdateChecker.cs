using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MetroKafeDVD2ISO;

/// <param name="SignatureUrl">exe'nin imzası (aynı adla ".sig"); imzasız sürüm otomatik kurulmaz.</param>
public sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, string Notes, string? DownloadUrl, string? SignatureUrl);

/// <summary>
/// GitHub Releases üzerinden yeni sürüm denetimi ve kurulumu. İndirilen exe, sürümle birlikte yayınlanan imzayla
/// (ECDSA P-256) denetlenir; özel anahtar yalnız yayıncıda durur (bkz. ReleaseTools/Signer). Böylece GitHub hesabı
/// ele geçirilse bile imzasız bir exe kurulmaz.
/// </summary>
public static class UpdateChecker
{
    public const string Owner = "cetoxQ";
    public const string Repo = "MetroKafeDVD2ISO";
    public static string RepoUrl => $"https://github.com/{Owner}/{Repo}";
    public static string ReleasesUrl => RepoUrl + "/releases";
    static string AssetPrefix => RepoUrl + "/releases/download/";

    /// <summary>Güncelleme imzası açık anahtarı (SubjectPublicKeyInfo, base64).</summary>
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE85QJEe+O2jnofJFZl4r3dt0DZb6ELitgLQZ47zsrLthtwtDuKFysPE2owIwoqExw3cegcfdy3rTprL2w6tD60A==";

    public static Version Current => Normalize(typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(1, 0, 0));

    public static string Format(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    static HttpClient CreateClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"{Repo}/{Format(Current)}");
        return http;
    }

    /// <summary>En son yayınlanan sürüm; sürüm yoksa veya depoya erişilemiyorsa null.</summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken ct = default)
    {
        using var http = CreateClient(TimeSpan.FromSeconds(15));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        using var resp = await http.GetAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        Version.TryParse(tag.TrimStart('v', 'V'), out var version);

        // Yalnız bu deponun sürüm dosyaları kabul edilir
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
                if (a.GetProperty("name").GetString() is { } name && a.GetProperty("browser_download_url").GetString() is { } u &&
                    u.StartsWith(AssetPrefix, StringComparison.Ordinal))
                    files[name] = u;
        string? exeName = files.Keys.FirstOrDefault(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        string? download = exeName == null ? null : files[exeName];
        string? signature = exeName != null && files.TryGetValue(exeName + ".sig", out var su) ? su : null;

        return new ReleaseInfo(
            Normalize(version ?? new Version(0, 0, 0)),
            tag,
            root.TryGetProperty("html_url", out var url) ? url.GetString() ?? ReleasesUrl : ReleasesUrl,
            root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            download,
            signature);
    }

    /// <summary>
    /// Yeni exe'yi mevcut exe'nin yanına indirir ve uygulama kapanınca onu yerine koyup yeniden başlatan
    /// küçük bir betik çalıştırır. Dönüşte uygulamanın kapanması gerekir.
    /// </summary>
    public static async Task DownloadAndInstallAsync(ReleaseInfo release, IProgress<double> progress, CancellationToken ct = default)
    {
        if (release.DownloadUrl == null) throw new InvalidOperationException(L.T("Bu sürümde indirilebilir exe yok."));
        if (release.SignatureUrl == null) throw new InvalidOperationException(L.T("Bu sürüm imzalı değil; güvenlik için otomatik kurulmaz."));
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException(L.T("Uygulama yolu bulunamadı."));
        string dir = Path.GetDirectoryName(exe)!;
        string newExe = Path.Combine(dir, Path.GetFileNameWithoutExtension(exe) + ".new.exe");

        try
        {
            using var http = CreateClient(TimeSpan.FromMinutes(10));
            string sigText = await http.GetStringAsync(release.SignatureUrl, ct);
            byte[] signature = new byte[64];
            if (sigText.Length > 1024 || !Convert.TryFromBase64String(sigText.Trim(), signature, out int sigLen) || sigLen != 64) signature = [];
            using var resp = await http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long? length = resp.Content.Headers.ContentLength;
            await using var input = await resp.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(newExe, FileMode.Create, FileAccess.Write);
            var buf = new byte[81920];
            long done = 0;
            int n;
            while ((n = await input.ReadAsync(buf, ct)) > 0)
            {
                await output.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (length > 0) progress.Report(done * 100.0 / length.Value);
            }
            await output.DisposeAsync();
            if (!VerifySignature(newExe, signature))
                throw new IOException(L.T("İndirilen güncellemenin imzası geçersiz; güvenlik nedeniyle kurulmadı."));
        }
        catch (UnauthorizedAccessException)
        {
            throw new IOException(L.F("\"{0}\" klasörüne yazılamıyor. Uygulamayı yazılabilir bir klasöre (ör. Masaüstü) taşıyıp tekrar deneyin.", dir));
        }
        catch
        {
            try { File.Delete(newExe); } catch { }
            throw;
        }

        // Sistem programları tam yolla çağrılır: çalışma klasörüne bırakılmış aynı adlı bir exe çalışmasın
        int pid = Environment.ProcessId;
        string sys = Environment.SystemDirectory;
        string script = Path.Combine(Path.GetTempPath(), $"MetroKafeDVD2ISO_update_{pid}_{Guid.NewGuid():N}.cmd");
        File.WriteAllText(script, $"""
            @echo off
            "{sys}\chcp.com" 65001 >nul
            :wait
            "{sys}\tasklist.exe" /fi "PID eq {pid}" 2>nul | "{sys}\find.exe" "{pid}" >nul && ("{sys}\ping.exe" -n 2 127.0.0.1 >nul & goto wait)
            move /y "{newExe}" "{exe}" >nul
            start "" "{exe}"
            del "%~f0"
            """, new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo(Path.Combine(sys, "cmd.exe"), $"/c \"{script}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = sys,
        });
    }

    /// <summary>exe'nin imzası gömülü açık anahtarla doğrulanıyor mu.</summary>
    public static bool VerifySignature(string file, byte[] signature)
    {
        if (signature.Length == 0) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            return key.VerifyData(fs, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch { return false; }
    }
}
