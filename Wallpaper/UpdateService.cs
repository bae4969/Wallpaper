using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Wallpaper
{
    internal enum UpdateStatus
    {
        UpToDate,
        UpdateAvailable,
        LocalBuildAhead
    }

    internal sealed class UpdateCheckResult
    {
        public string CurrentVersionLabel;
        public string LatestTag;
        public DateTimeOffset? PublishedAt;
        public UpdateStatus Status;
        public string ReleasePageUrl;
        public string ExeDownloadUrl;
        public string ChecksumDownloadUrl;
        public string ExpectedSha256;
        public string CurrentExeSha256;

        public bool IsUpdateAvailable { get { return Status == UpdateStatus.UpdateAvailable; } }
    }

    // 수동 전용(사용자 요청 시에만 실행) 업데이트 확인 및 SHA-256 검증 자가 업데이터.
    // 시작 시나 백그라운드에서는 자동으로 네트워크 요청을 보내지 않는다.
    internal static class UpdateService
    {
        public const string RepoOwner = "bae4969";
        public const string RepoName = "Wallpaper";
        public const string AssetFileName = "Wallpaper.exe";
        public const string ChecksumFileName = "SHA256SUMS.txt";
        public const string LatestReleaseApiUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
        public const string ReleasesWebUrl = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases";

        public static string GetCurrentExePath()
        {
            if (!String.IsNullOrWhiteSpace(Environment.ProcessPath))
                return Environment.ProcessPath;
            try
            {
                using (var process = Process.GetCurrentProcess())
                    if (process.MainModule != null && !String.IsNullOrWhiteSpace(process.MainModule.FileName))
                        return process.MainModule.FileName;
            }
            catch (Exception) { }
            return Path.Combine(AppContext.BaseDirectory, AssetFileName);
        }

        public static string GetBuildMetadata(string key)
        {
            var assembly = typeof(UpdateService).Assembly;
            foreach (var attr in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
                if (String.Equals(attr.Key, key, StringComparison.OrdinalIgnoreCase) && !String.IsNullOrWhiteSpace(attr.Value))
                    return attr.Value.Trim();
            return "";
        }

        public static string GetCurrentVersionString()
        {
            var tag = GetBuildMetadata("BuildTag");
            if (tag.Length > 0) return tag;
            var version = typeof(UpdateService).Assembly.GetName().Version;
            if (version != null && (version.Major > 1 || version.Minor > 0 || version.Build > 0))
                return "v" + version.Major + "." + version.Minor + "." + Math.Max(0, version.Build);
            return "로컬 빌드";
        }

        public static DateTimeOffset? GetCurrentBuildUtc()
        {
            var text = GetBuildMetadata("BuildUtc");
            DateTimeOffset parsed;
            if (text.Length > 0 && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
                return parsed;
            return null;
        }

        // 태그(vYYYY.MM.DD-<sha7> 또는 vX.Y.Z)에서 앞쪽 3자리 숫자 버전(예: 2026.11.1 / 1.2.3)을 뽑는다.
        public static Version ParseComparableVersion(string tag)
        {
            if (String.IsNullOrWhiteSpace(tag)) return null;
            var cleaned = tag.Trim().TrimStart('v', 'V');
            int dash = cleaned.IndexOf('-');
            if (dash >= 0) cleaned = cleaned.Substring(0, dash);
            int plus = cleaned.IndexOf('+');
            if (plus >= 0) cleaned = cleaned.Substring(0, plus);
            var parts = cleaned.Split('.');
            if (parts.Length < 2) return null;
            int major, minor, patch = 0;
            if (!Int32.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major)) return null;
            if (!Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)) return null;
            if (parts.Length >= 3 && !Int32.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch)) return null;
            return new Version(major, minor, patch);
        }

        // SHA256SUMS.txt 형식("<64hex>  Wallpaper.exe" 또는 "<64hex> *Wallpaper.exe")에서 파일 해시를 찾는다.
        public static string ParseSha256ForFile(string checksumText, string fileName)
        {
            if (String.IsNullOrWhiteSpace(checksumText) || String.IsNullOrWhiteSpace(fileName)) return null;
            foreach (var rawLine in checksumText.Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && IsHexSha256(parts[0]) &&
                    parts[1].TrimStart('*').Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return parts[0].ToLowerInvariant();
                }
            }
            return null;
        }

        // GitHub Releases API 의 asset.digest ("sha256:<64hex>")를 파싱한다.
        public static string ParseAssetDigest(string digest)
        {
            if (String.IsNullOrWhiteSpace(digest)) return null;
            var trimmed = digest.Trim();
            const string prefix = "sha256:";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(prefix.Length).Trim();
            return IsHexSha256(trimmed) ? trimmed.ToLowerInvariant() : null;
        }

        public static bool IsHexSha256(string value)
        {
            if (String.IsNullOrEmpty(value) || value.Length != 64) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        // 실행 중인 EXE 해시·빌드 메타데이터와 최신 릴리즈 정보를 비교해 상태를 판정한다.
        public static UpdateStatus DetermineStatus(
            string currentExeSha256,
            string expectedReleaseSha256,
            string currentBuildTag,
            DateTimeOffset? currentBuildUtc,
            string latestTag,
            DateTimeOffset? latestPublishedAt)
        {
            if (IsHexSha256(currentExeSha256) && IsHexSha256(expectedReleaseSha256) &&
                String.Equals(currentExeSha256, expectedReleaseSha256, StringComparison.OrdinalIgnoreCase))
            {
                return UpdateStatus.UpToDate;
            }

            if (!String.IsNullOrWhiteSpace(currentBuildTag) && !String.IsNullOrWhiteSpace(latestTag) &&
                String.Equals(currentBuildTag.Trim(), latestTag.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return UpdateStatus.UpToDate;
            }

            var currentVer = ParseComparableVersion(currentBuildTag);
            var latestVer = ParseComparableVersion(latestTag);
            if (currentVer != null && latestVer != null)
            {
                if (currentVer > latestVer) return UpdateStatus.LocalBuildAhead;
                if (latestVer > currentVer) return UpdateStatus.UpdateAvailable;
                // 같은 날(또는 같은 번호)인데 해시가 다르면 커밋/빌드 시각이 릴리즈 게시 시각보다 명백히 뒤일 때만 로컬 최신으로 본다.
                if (currentBuildUtc.HasValue && latestPublishedAt.HasValue &&
                    currentBuildUtc.Value > latestPublishedAt.Value.AddMinutes(1))
                {
                    return UpdateStatus.LocalBuildAhead;
                }
                return UpdateStatus.UpdateAvailable;
            }

            if (currentBuildUtc.HasValue && latestPublishedAt.HasValue &&
                currentBuildUtc.Value > latestPublishedAt.Value.AddMinutes(1))
            {
                return UpdateStatus.LocalBuildAhead;
            }

            return UpdateStatus.UpdateAvailable;
        }

        public static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct = default)
        {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true))
            {
                var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
        }

        public static Task<UpdateCheckResult> CheckForUpdateAsync(string currentExePath = null, CancellationToken ct = default)
        {
            return CheckForUpdateAsync(CreateHttpClient(), LatestReleaseApiUrl, currentExePath ?? GetCurrentExePath(),
                GetBuildMetadata("BuildTag"), GetCurrentBuildUtc(), GetCurrentVersionString(), ct, disposeClient: true);
        }

        internal static async Task<UpdateCheckResult> CheckForUpdateAsync(
            HttpClient client,
            string apiUrl,
            string currentExePath,
            string currentBuildTag,
            DateTimeOffset? currentBuildUtc,
            string currentVersionLabel,
            CancellationToken ct,
            bool disposeClient)
        {
            try
            {
                using (var resp = await client.GetAsync(apiUrl, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    using (var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    using (var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false))
                    {
                        var root = doc.RootElement;
                        var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
                        var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? ReleasesWebUrl : ReleasesWebUrl;
                        DateTimeOffset? publishedAt = null;
                        if (root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String)
                        {
                            DateTimeOffset parsed;
                            if (DateTimeOffset.TryParse(pubProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
                                publishedAt = parsed;
                        }

                        string exeUrl = null;
                        string checksumUrl = null;
                        string assetDigest = null;
                        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var asset in assets.EnumerateArray())
                            {
                                var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
                                var dl = asset.TryGetProperty("browser_download_url", out var dlProp) ? dlProp.GetString() : null;
                                if (name.Equals(AssetFileName, StringComparison.OrdinalIgnoreCase))
                                {
                                    exeUrl = dl;
                                    if (asset.TryGetProperty("digest", out var digestProp) && digestProp.ValueKind == JsonValueKind.String)
                                        assetDigest = ParseAssetDigest(digestProp.GetString());
                                }
                                else if (name.Equals(ChecksumFileName, StringComparison.OrdinalIgnoreCase))
                                {
                                    checksumUrl = dl;
                                }
                            }
                        }

                        string expectedSha256 = assetDigest;
                        if (!String.IsNullOrWhiteSpace(checksumUrl))
                        {
                            try
                            {
                                var checksumText = await client.GetStringAsync(checksumUrl, ct).ConfigureAwait(false);
                                var parsedHash = ParseSha256ForFile(checksumText, AssetFileName);
                                if (!String.IsNullOrEmpty(parsedHash)) expectedSha256 = parsedHash;
                            }
                            catch (Exception) when (!ct.IsCancellationRequested)
                            {
                                // SHA256SUMS.txt 조회 실패 시 GitHub asset digest 폴백을 유지한다.
                            }
                        }

                        string currentExeSha256 = null;
                        try { currentExeSha256 = await ComputeFileSha256Async(currentExePath, ct).ConfigureAwait(false); }
                        catch (Exception) when (!ct.IsCancellationRequested) { }

                        var status = DetermineStatus(currentExeSha256, expectedSha256, currentBuildTag, currentBuildUtc, tag, publishedAt);
                        return new UpdateCheckResult
                        {
                            CurrentVersionLabel = currentVersionLabel,
                            LatestTag = tag,
                            PublishedAt = publishedAt,
                            Status = status,
                            ReleasePageUrl = htmlUrl,
                            ExeDownloadUrl = exeUrl,
                            ChecksumDownloadUrl = checksumUrl,
                            ExpectedSha256 = expectedSha256,
                            CurrentExeSha256 = currentExeSha256
                        };
                    }
                }
            }
            finally
            {
                if (disposeClient) client.Dispose();
            }
        }

        public static bool CanWriteBesideExecutable(string exePath)
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(exePath));
                if (String.IsNullOrEmpty(dir)) return false;
                var probe = Path.Combine(dir, ".wallpaper_upd_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
                using (File.Create(probe)) { }
                File.Delete(probe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static Task<string> DownloadAndVerifyUpdateAsync(
            UpdateCheckResult release,
            string currentExePath,
            IProgress<double> progress = null,
            CancellationToken ct = default)
        {
            return DownloadAndVerifyUpdateAsync(CreateHttpClient(), release, currentExePath, progress, ct, disposeClient: true);
        }

        internal static async Task<string> DownloadAndVerifyUpdateAsync(
            HttpClient client,
            UpdateCheckResult release,
            string currentExePath,
            IProgress<double> progress,
            CancellationToken ct,
            bool disposeClient)
        {
            if (release == null || String.IsNullOrWhiteSpace(release.ExeDownloadUrl))
                throw new InvalidOperationException("릴리즈에 " + AssetFileName + " 다운로드 파일이 없습니다.");

            var fullExe = Path.GetFullPath(currentExePath);
            var dir = Path.GetDirectoryName(fullExe) ?? Environment.CurrentDirectory;
            var stagedPath = Path.Combine(dir, Path.GetFileName(fullExe) + ".new");

            try
            {
                using (var resp = await client.GetAsync(release.ExeDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                    using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    using (var dst = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        var buffer = new byte[81920];
                        long readTotal = 0;
                        int read;
                        while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            readTotal += read;
                            if (totalBytes > 0 && progress != null)
                                progress.Report(Math.Min(95.0, (double)readTotal / totalBytes * 95.0));
                        }
                    }
                }

                // SHA-256 무결성 검증: SHA256SUMS.txt 우선, 없으면 GitHub asset digest 사용.
                string expectedHash = null;
                if (!String.IsNullOrWhiteSpace(release.ChecksumDownloadUrl))
                {
                    var checksumText = await client.GetStringAsync(release.ChecksumDownloadUrl, ct).ConfigureAwait(false);
                    expectedHash = ParseSha256ForFile(checksumText, AssetFileName);
                }
                if (String.IsNullOrEmpty(expectedHash))
                    expectedHash = release.ExpectedSha256;

                if (!String.IsNullOrEmpty(expectedHash))
                {
                    var actualHash = await ComputeFileSha256Async(stagedPath, ct).ConfigureAwait(false);
                    if (!String.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("SHA-256 무결성 검증에 실패했습니다.\n예상: " + expectedHash + "\n실제: " + actualHash);
                }

                if (progress != null) progress.Report(100.0);
                return stagedPath;
            }
            catch
            {
                try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch (Exception) { }
                throw;
            }
            finally
            {
                if (disposeClient) client.Dispose();
            }
        }

        public static string BuildSelfReplaceScript(string currentExePath, string stagedNewExePath, int pid, bool relaunch = true)
        {
            var fullExe = EscapeBatchPath(Path.GetFullPath(currentExePath));
            var fullNew = EscapeBatchPath(Path.GetFullPath(stagedNewExePath));
            var relaunchLine = relaunch ? "if exist \"" + fullExe + "\" start \"\" \"" + fullExe + "\"\r\n" : "";

            return "@echo off\r\n"
                + "setlocal enabledelayedexpansion\r\n"
                + "chcp 65001 >nul\r\n"
                + "set /a waited=0\r\n"
                + ":waitloop\r\n"
                + "tasklist /NH /FI \"PID eq " + pid + "\" 2>nul | find \"" + pid + "\" >nul\r\n"
                + "if not errorlevel 1 (\r\n"
                + "    set /a waited+=1\r\n"
                + "    if !waited! geq 60 goto end\r\n"
                + "    timeout /t 1 /nobreak >nul\r\n"
                + "    goto waitloop\r\n"
                + ")\r\n"
                + "set /a retries=0\r\n"
                + ":moveloop\r\n"
                + "move /Y \"" + fullNew + "\" \"" + fullExe + "\" >nul 2>&1\r\n"
                + "if errorlevel 1 (\r\n"
                + "    set /a retries+=1\r\n"
                + "    if !retries! lss 10 (\r\n"
                + "        timeout /t 1 /nobreak >nul\r\n"
                + "        goto moveloop\r\n"
                + "    )\r\n"
                + "    goto end\r\n"
                + ")\r\n"
                + relaunchLine
                + ":end\r\n"
                + "del \"%~f0\"\r\n";
        }

        public static void LaunchSelfReplaceScript(string currentExePath, string stagedNewExePath)
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), "wallpaper_update_" + Guid.NewGuid().ToString("N") + ".cmd");
            var script = BuildSelfReplaceScript(currentExePath, stagedNewExePath, Environment.ProcessId, relaunch: true);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c \"" + scriptPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }

        private static string EscapeBatchPath(string path)
        {
            return path.Replace("%", "%%");
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Wallpaper", "1.0"));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }
    }
}
