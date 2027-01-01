using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Wallpaper
{
    public sealed class GoogleCalendarInfo
    {
        public string Id { get; set; } = "";
        public string Summary { get; set; } = "";
        public string BackgroundColor { get; set; } = "#7AA2F7";
        public bool Primary { get; set; }
        public bool Selected { get; set; }
    }

    public sealed class CalendarEventItem
    {
        public string Id { get; set; } = "";
        public string CalendarId { get; set; } = "";
        public string CalendarName { get; set; } = "";
        public string Color { get; set; } = "#7AA2F7";
        public string Summary { get; set; } = "(제목 없음)";
        public string Description { get; set; } = "";
        public string Location { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public bool AllDay { get; set; }
        public bool IsPublicHoliday { get; set; }
        public string HtmlLink { get; set; } = "";
        public string MeetLink { get; set; } = "";

        public bool OccursOn(DateTime date)
        {
            var day = date.Date;
            if (AllDay)
            {
                var startDay = Start.Date;
                var endDay = End.Date > startDay ? End.Date : startDay.AddDays(1);
                return day >= startDay && day < endDay;
            }
            if (End <= Start) return day == Start.Date;
            return Start < day.AddDays(1) && End > day;
        }

        public string TimeRangeText(DateTime forDate)
        {
            var day = forDate.Date;
            if (AllDay)
            {
                var startDay = Start.Date;
                var lastDay = End.Date > startDay ? End.Date.AddDays(-1) : startDay;
                if (lastDay <= startDay) return "종일";
                return "종일 (" + startDay.ToString("M/d", CultureInfo.InvariantCulture) + " – " + lastDay.ToString("M/d", CultureInfo.InvariantCulture) + ")";
            }
            if (End <= Start) return Start.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (Start.Date == End.Date || (End.TimeOfDay == TimeSpan.Zero && End.Date == Start.Date.AddDays(1)))
                return Start.ToString("HH:mm", CultureInfo.InvariantCulture) + " – " + (End.TimeOfDay == TimeSpan.Zero && End.Date > Start.Date ? "24:00" : End.ToString("HH:mm", CultureInfo.InvariantCulture));
            if (day == Start.Date) return Start.ToString("HH:mm", CultureInfo.InvariantCulture) + " – " + End.ToString("M/d HH:mm", CultureInfo.InvariantCulture);
            if (day == End.Date) return Start.ToString("M/d HH:mm", CultureInfo.InvariantCulture) + " – " + End.ToString("HH:mm", CultureInfo.InvariantCulture);
            return "종일 (진행 중)";
        }
    }

    public sealed class CalendarMonthData
    {
        public int Year { get; set; }
        public int Month { get; set; }
        public bool Connected { get; set; }
        public DateTime? SyncedAt { get; set; }
        public string Error { get; set; } = "";
        public IReadOnlyList<CalendarEventItem> Events { get; set; } = Array.Empty<CalendarEventItem>();

        public List<CalendarEventItem> EventsOn(DateTime date)
        {
            var list = new List<CalendarEventItem>();
            foreach (var item in Events)
                if (item.OccursOn(date)) list.Add(item);
            return list;
        }

        public List<string> ColorsOn(DateTime date, int max = 4)
        {
            var colors = new List<string>();
            foreach (var item in Events)
            {
                if (!item.OccursOn(date)) continue;
                var color = String.IsNullOrWhiteSpace(item.Color) ? "#7AA2F7" : item.Color;
                colors.Add(color);
                if (colors.Count >= max) break;
            }
            return colors;
        }

        public bool IsHoliday(DateTime date)
        {
            foreach (var item in Events)
                if (item.IsPublicHoliday && item.OccursOn(date)) return true;
            return false;
        }

        public string HolidayName(DateTime date)
        {
            var names = new List<string>();
            foreach (var item in Events)
            {
                if (!item.IsPublicHoliday || !item.OccursOn(date)) continue;
                if (!String.IsNullOrWhiteSpace(item.Summary) && !names.Contains(item.Summary))
                    names.Add(item.Summary);
            }
            return String.Join(", ", names);
        }

        public List<CalendarEventItem> Upcoming(DateTime now, int max = 3)
        {
            var today = now.Date;
            var list = new List<CalendarEventItem>();
            foreach (var item in Events)
            {
                bool active = item.AllDay
                    ? (item.End.Date > item.Start.Date ? item.End.Date > today : item.Start.Date >= today)
                    : (item.End > item.Start ? item.End >= now : item.Start >= today);
                if (!active) continue;
                list.Add(item);
                if (list.Count >= max) break;
            }
            return list;
        }
    }

    internal sealed class GoogleCalendarCredentials
    {
        public string ClientId { get; set; } = "";
        public string ClientSecret { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public DateTime ExpiresUtc { get; set; }
        public string AccountLabel { get; set; } = "";

        public bool HasClient { get { return !String.IsNullOrWhiteSpace(ClientId) && !String.IsNullOrWhiteSpace(ClientSecret); } }
        public bool IsSignedIn { get { return HasClient && !String.IsNullOrWhiteSpace(RefreshToken); } }
    }

    // Windows DPAPI(CurrentUser)로 로컬 인증 정보를 암호화해 저장한다.
    internal static class DpapiStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Wallpaper.GoogleCalendar.v1");

        public static byte[] Protect(byte[] plain)
        {
            if (plain == null) return Array.Empty<byte>();
            var input = new DataBlob();
            var entropy = new DataBlob();
            var output = new DataBlob();
            try
            {
                input = Alloc(plain);
                entropy = Alloc(Entropy);
                if (!CryptProtectData(ref input, "Wallpaper", ref entropy, IntPtr.Zero, IntPtr.Zero, 0x01, out output))
                    throw new InvalidOperationException("DPAPI 암호화에 실패했습니다(코드 " + Marshal.GetLastWin32Error() + ").");
                var result = new byte[output.Size];
                if (output.Size > 0) Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                Free(input);
                Free(entropy);
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }

        public static byte[] Unprotect(byte[] encrypted)
        {
            if (encrypted == null || encrypted.Length == 0) return Array.Empty<byte>();
            var input = new DataBlob();
            var entropy = new DataBlob();
            var output = new DataBlob();
            try
            {
                input = Alloc(encrypted);
                entropy = Alloc(Entropy);
                if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 0x01, out output))
                    throw new InvalidOperationException("DPAPI 복호화에 실패했습니다(코드 " + Marshal.GetLastWin32Error() + ").");
                var result = new byte[output.Size];
                if (output.Size > 0) Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                Free(input);
                Free(entropy);
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }

        private static DataBlob Alloc(byte[] bytes)
        {
            var blob = new DataBlob { Size = bytes.Length };
            if (bytes.Length > 0)
            {
                blob.Data = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, blob.Data, bytes.Length);
            }
            return blob;
        }

        private static void Free(DataBlob blob)
        {
            if (blob.Data != IntPtr.Zero) Marshal.FreeHGlobal(blob.Data);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob input, string description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr handle);
    }

    // Google OAuth 2.0 (Desktop PKCE + 루프백) 및 Google Calendar API v3 클라이언트.
    // 비밀 값(ClientSecret·토큰)은 DPAPI 암호화 파일(%LOCALAPPDATA%\Wallpaper\google-calendar.dat)에만 보관한다.
    internal sealed class GoogleCalendarService
    {
        public const string ScopeReadOnly = "https://www.googleapis.com/auth/calendar.readonly";
        private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
        private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
        private const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
        private const string ApiBase = "https://www.googleapis.com/calendar/v3";

        private static readonly string DefaultStorePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Wallpaper", "google-calendar.dat");

        public static readonly GoogleCalendarService Shared = new GoogleCalendarService(DefaultStorePath);

        private readonly string storePath;
        private readonly HttpClient http;
        private readonly SemaphoreSlim authLock = new SemaphoreSlim(1, 1);
        private GoogleCalendarCredentials credentials;
        private List<GoogleCalendarInfo> cachedCalendars;
        private Dictionary<string, string> cachedEventColors;

        public event Action AuthChanged;

        public GoogleCalendarService(string credentialPath = null, HttpClient httpClient = null)
        {
            storePath = String.IsNullOrEmpty(credentialPath) ? DefaultStorePath : credentialPath;
            http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            credentials = LoadCredentials(storePath);
        }

        public bool IsSignedIn { get { return credentials != null && credentials.IsSignedIn; } }
        public string ClientId { get { return credentials != null ? credentials.ClientId : ""; } }
        public string ClientSecret { get { return credentials != null ? credentials.ClientSecret : ""; } }
        public string AccountLabel { get { return credentials != null ? credentials.AccountLabel : ""; } }

        public IReadOnlyList<GoogleCalendarInfo> CachedCalendars
        {
            get { return cachedCalendars ?? (IReadOnlyList<GoogleCalendarInfo>)Array.Empty<GoogleCalendarInfo>(); }
        }

        // Google Cloud Console에서 내려받은 client_secret*.json 파싱
        public static bool TryParseClientSecretJson(string json, out string clientId, out string clientSecret, out string error)
        {
            clientId = "";
            clientSecret = "";
            error = "";
            if (String.IsNullOrWhiteSpace(json)) { error = "JSON 내용이 비어 있습니다."; return false; }
            try
            {
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    JsonElement section = root;
                    if (root.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.Object)
                        section = installed;
                    else if (root.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
                        section = web;

                    clientId = ReadString(section, "client_id").Trim();
                    clientSecret = ReadString(section, "client_secret").Trim();
                    if (String.IsNullOrEmpty(clientId) || String.IsNullOrEmpty(clientSecret))
                    {
                        error = "JSON에서 client_id 또는 client_secret을 찾지 못했습니다. 데스크톱 앱 OAuth JSON인지 확인해 주세요.";
                        return false;
                    }
                    return true;
                }
            }
            catch (JsonException ex)
            {
                error = "JSON 형식이 올바르지 않습니다: " + ex.Message;
                return false;
            }
        }

        public void SaveClientConfig(string clientId, string clientSecret)
        {
            clientId = (clientId ?? "").Trim();
            clientSecret = (clientSecret ?? "").Trim();
            var next = credentials ?? new GoogleCalendarCredentials();
            bool clientChanged = !String.Equals(next.ClientId, clientId, StringComparison.Ordinal) ||
                !String.Equals(next.ClientSecret, clientSecret, StringComparison.Ordinal);
            next.ClientId = clientId;
            next.ClientSecret = clientSecret;
            if (clientChanged)
            {
                next.RefreshToken = "";
                next.AccessToken = "";
                next.ExpiresUtc = DateTime.MinValue;
                next.AccountLabel = "";
                cachedCalendars = null;
                cachedEventColors = null;
            }
            credentials = next;
            SaveCredentials(storePath, credentials);
            if (clientChanged) RaiseAuthChanged();
        }

        public async Task<List<GoogleCalendarInfo>> SignInAsync(string clientId, string clientSecret, CancellationToken ct)
        {
            clientId = (clientId ?? "").Trim();
            clientSecret = (clientSecret ?? "").Trim();
            if (String.IsNullOrEmpty(clientId) || String.IsNullOrEmpty(clientSecret))
                throw new InvalidOperationException("OAuth Client ID와 Client Secret을 먼저 입력해 주세요.");

            string verifier = RandomBase64Url(32);
            string challenge = Sha256Base64Url(verifier);
            string state = RandomBase64Url(16);
            int port = GetFreePort();
            string redirectUri = "http://127.0.0.1:" + port + "/callback/";

            using (var listener = new HttpListener())
            {
                listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
                listener.Start();

                string authUrl = AuthEndpoint
                    + "?client_id=" + Uri.EscapeDataString(clientId)
                    + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
                    + "&response_type=code"
                    + "&scope=" + Uri.EscapeDataString(ScopeReadOnly)
                    + "&code_challenge=" + Uri.EscapeDataString(challenge)
                    + "&code_challenge_method=S256"
                    + "&access_type=offline"
                    + "&prompt=consent"
                    + "&state=" + Uri.EscapeDataString(state);

                Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

                string code = await WaitForCallbackAsync(listener, state, ct).ConfigureAwait(false);
                var token = await ExchangeCodeAsync(clientId, clientSecret, redirectUri, code, verifier, ct).ConfigureAwait(false);

                await authLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    credentials = new GoogleCalendarCredentials
                    {
                        ClientId = clientId,
                        ClientSecret = clientSecret,
                        RefreshToken = !String.IsNullOrEmpty(token.RefreshToken) ? token.RefreshToken : (credentials != null ? credentials.RefreshToken : ""),
                        AccessToken = token.AccessToken,
                        ExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, token.ExpiresIn - 60)),
                        AccountLabel = ""
                    };
                    if (String.IsNullOrEmpty(credentials.RefreshToken))
                        throw new InvalidOperationException("Google에서 Refresh Token을 받지 못했습니다. 다시 로그인해 주세요.");
                    SaveCredentials(storePath, credentials);
                }
                finally { authLock.Release(); }
            }

            var list = await FetchCalendarListAsync(ct).ConfigureAwait(false);
            var primary = list.FirstOrDefault(c => c.Primary) ?? list.FirstOrDefault();
            if (primary != null && credentials != null)
            {
                credentials.AccountLabel = primary.Id.Contains("@") ? primary.Id : primary.Summary;
                SaveCredentials(storePath, credentials);
            }
            RaiseAuthChanged();
            return list;
        }

        public async Task SignOutAsync(bool keepClient = true)
        {
            string tokenToRevoke = null;
            await authLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (credentials != null)
                {
                    tokenToRevoke = !String.IsNullOrEmpty(credentials.RefreshToken) ? credentials.RefreshToken : credentials.AccessToken;
                    if (keepClient && credentials.HasClient)
                    {
                        credentials = new GoogleCalendarCredentials
                        {
                            ClientId = credentials.ClientId,
                            ClientSecret = credentials.ClientSecret
                        };
                        SaveCredentials(storePath, credentials);
                    }
                    else
                    {
                        credentials = new GoogleCalendarCredentials();
                        DeleteCredentials(storePath);
                    }
                }
                cachedCalendars = null;
                cachedEventColors = null;
            }
            finally { authLock.Release(); }

            if (!String.IsNullOrEmpty(tokenToRevoke))
            {
                try
                {
                    using (var content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("token", tokenToRevoke) }))
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                        await http.PostAsync(RevokeEndpoint, content, cts.Token).ConfigureAwait(false);
                }
                catch { }
            }
            RaiseAuthChanged();
        }

        public async Task<List<GoogleCalendarInfo>> FetchCalendarListAsync(CancellationToken ct)
        {
            string json = await GetApiJsonAsync(ApiBase + "/users/me/calendarList?minAccessRole=reader&maxResults=250", ct).ConfigureAwait(false);
            var list = ParseCalendarListJson(json);
            cachedCalendars = list;
            if (credentials != null && String.IsNullOrEmpty(credentials.AccountLabel))
            {
                var primary = list.FirstOrDefault(c => c.Primary) ?? list.FirstOrDefault();
                if (primary != null)
                {
                    credentials.AccountLabel = primary.Id.Contains("@") ? primary.Id : primary.Summary;
                    try { SaveCredentials(storePath, credentials); }
                    catch { }
                }
            }
            return list;
        }

        public async Task<CalendarMonthData> FetchMonthAsync(int year, int month, IList<string> selectedCalendarIds, CancellationToken ct)
        {
            if (!IsSignedIn)
                return new CalendarMonthData { Year = year, Month = month, Connected = false, Events = Array.Empty<CalendarEventItem>() };

            var calendars = cachedCalendars;
            if (calendars == null || calendars.Count == 0)
                calendars = await FetchCalendarListAsync(ct).ConfigureAwait(false);

            var colors = cachedEventColors;
            if (colors == null)
            {
                try
                {
                    string colorJson = await GetApiJsonAsync(ApiBase + "/colors", ct).ConfigureAwait(false);
                    colors = ParseEventColorsJson(colorJson);
                    cachedEventColors = colors;
                }
                catch
                {
                    colors = new Dictionary<string, string>();
                }
            }

            List<GoogleCalendarInfo> targets;
            if (selectedCalendarIds != null && selectedCalendarIds.Count > 0)
            {
                var set = new HashSet<string>(selectedCalendarIds, StringComparer.OrdinalIgnoreCase);
                targets = calendars.Where(c => set.Contains(c.Id)).ToList();
            }
            else
            {
                targets = calendars.Where(c => c.Selected || c.Primary).ToList();
                if (targets.Count == 0 && calendars.Count > 0) targets = new List<GoogleCalendarInfo> { calendars[0] };
            }

            var firstDay = new DateTime(year, month, 1);
            var gridStart = firstDay.AddDays(-7);
            var gridEnd = firstDay.AddMonths(1).AddDays(14);
            string timeMin = Uri.EscapeDataString(new DateTimeOffset(gridStart, TimeZoneInfo.Local.GetUtcOffset(gridStart)).ToString("O", CultureInfo.InvariantCulture));
            string timeMax = Uri.EscapeDataString(new DateTimeOffset(gridEnd, TimeZoneInfo.Local.GetUtcOffset(gridEnd)).ToString("O", CultureInfo.InvariantCulture));

            var allEvents = new List<CalendarEventItem>();
            var tasks = targets.Select(cal => FetchCalendarEventsAsync(cal, timeMin, timeMax, colors, ct)).ToArray();
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var list in results) allEvents.AddRange(list);

            allEvents.Sort((a, b) =>
            {
                int dayCmp = a.Start.Date.CompareTo(b.Start.Date);
                if (dayCmp != 0) return dayCmp;
                if (a.AllDay != b.AllDay) return a.AllDay ? -1 : 1;
                int startCmp = a.Start.CompareTo(b.Start);
                if (startCmp != 0) return startCmp;
                return String.Compare(a.Summary, b.Summary, StringComparison.CurrentCultureIgnoreCase);
            });

            return new CalendarMonthData
            {
                Year = year,
                Month = month,
                Connected = true,
                SyncedAt = DateTime.Now,
                Events = allEvents
            };
        }

        private async Task<List<CalendarEventItem>> FetchCalendarEventsAsync(GoogleCalendarInfo calendar, string timeMin, string timeMax,
            Dictionary<string, string> eventColors, CancellationToken ct)
        {
            var items = new List<CalendarEventItem>();
            string pageToken = null;
            for (int page = 0; page < 10; page++)
            {
                string url = ApiBase + "/calendars/" + Uri.EscapeDataString(calendar.Id) + "/events"
                    + "?singleEvents=true&orderBy=startTime&maxResults=250"
                    + "&timeMin=" + timeMin + "&timeMax=" + timeMax
                    + (String.IsNullOrEmpty(pageToken) ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
                string json = await GetApiJsonAsync(url, ct).ConfigureAwait(false);
                items.AddRange(ParseEventsJson(json, calendar, eventColors, out pageToken));
                if (String.IsNullOrEmpty(pageToken)) break;
            }
            return items;
        }

        private async Task<string> GetApiJsonAsync(string url, CancellationToken ct)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                string token = await EnsureAccessTokenAsync(attempt > 0, ct).ConfigureAwait(false);
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using (var response = await http.SendAsync(request, ct).ConfigureAwait(false))
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
                        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException(FormatGoogleError(response.StatusCode, body));
                        return body;
                    }
                }
            }
            throw new InvalidOperationException("Google API 인증에 실패했습니다.");
        }

        private async Task<string> EnsureAccessTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            await authLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (credentials == null || !credentials.IsSignedIn)
                    throw new InvalidOperationException("Google 계정이 연결되어 있지 않습니다.");
                if (!forceRefresh && !String.IsNullOrEmpty(credentials.AccessToken) && DateTime.UtcNow < credentials.ExpiresUtc)
                    return credentials.AccessToken;

                var form = new Dictionary<string, string>
                {
                    { "client_id", credentials.ClientId },
                    { "client_secret", credentials.ClientSecret },
                    { "refresh_token", credentials.RefreshToken },
                    { "grant_type", "refresh_token" }
                };
                using (var content = new FormUrlEncodedContent(form))
                using (var response = await http.PostAsync(TokenEndpoint, content, ct).ConfigureAwait(false))
                {
                    string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (body.IndexOf("invalid_grant", StringComparison.OrdinalIgnoreCase) >= 0)
                            throw new InvalidOperationException("Google 로그인이 만료되었습니다. 달력 설정에서 다시 로그인해 주세요.");
                        throw new InvalidOperationException(FormatGoogleError(response.StatusCode, body));
                    }
                    var token = ParseTokenResponse(body);
                    credentials.AccessToken = token.AccessToken;
                    if (!String.IsNullOrEmpty(token.RefreshToken)) credentials.RefreshToken = token.RefreshToken;
                    credentials.ExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, token.ExpiresIn - 60));
                    SaveCredentials(storePath, credentials);
                    return credentials.AccessToken;
                }
            }
            finally { authLock.Release(); }
        }

        private async Task<TokenResult> ExchangeCodeAsync(string clientId, string clientSecret, string redirectUri,
            string code, string verifier, CancellationToken ct)
        {
            var form = new Dictionary<string, string>
            {
                { "code", code },
                { "client_id", clientId },
                { "client_secret", clientSecret },
                { "redirect_uri", redirectUri },
                { "code_verifier", verifier },
                { "grant_type", "authorization_code" }
            };
            using (var content = new FormUrlEncodedContent(form))
            using (var response = await http.PostAsync(TokenEndpoint, content, ct).ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(FormatGoogleError(response.StatusCode, body));
                return ParseTokenResponse(body);
            }
        }

        private static async Task<string> WaitForCallbackAsync(HttpListener listener, string expectedState, CancellationToken ct)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                using (timeout.Token.Register(() => { try { listener.Stop(); } catch { } }))
                {
                    while (true)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException("로그인이 취소되었습니다."); }
                        catch (Exception) when (timeout.IsCancellationRequested) { throw new TimeoutException("로그인 응답 시간이 초과되었습니다(3분)."); }

                        if (!ctx.Request.Url.AbsolutePath.StartsWith("/callback", StringComparison.OrdinalIgnoreCase))
                        {
                            ctx.Response.StatusCode = 404;
                            ctx.Response.Close();
                            continue;
                        }

                        var query = ParseQueryString(ctx.Request.Url.Query);
                        query.TryGetValue("error", out string error);
                        query.TryGetValue("state", out string state);
                        query.TryGetValue("code", out string code);

                        bool ok = String.IsNullOrEmpty(error) && state == expectedState && !String.IsNullOrEmpty(code);
                        string html = ok
                            ? "<!doctype html><html><head><meta charset='utf-8'><title>Wallpaper</title></head><body style='font-family:Segoe UI,Malgun Gothic,sans-serif;background:#202020;color:#fff;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div style='text-align:center'><h2>Google 캘린더 연결 완료</h2><p style='color:#c7c7c7'>이 브라우저 탭을 닫고 Wallpaper로 돌아가세요.</p></div></body></html>"
                            : "<!doctype html><html><head><meta charset='utf-8'><title>Wallpaper</title></head><body style='font-family:Segoe UI,Malgun Gothic,sans-serif;background:#202020;color:#fff;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div style='text-align:center'><h2>연결되지 않았습니다</h2><p style='color:#ff99a4'>" + WebUtility.HtmlEncode(error ?? "인증 코드가 올바르지 않습니다.") + "</p></div></body></html>";
                        var bytes = Encoding.UTF8.GetBytes(html);
                        ctx.Response.ContentType = "text/html; charset=utf-8";
                        ctx.Response.ContentLength64 = bytes.Length;
                        try
                        {
                            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                            ctx.Response.Close();
                        }
                        catch { }

                        if (!String.IsNullOrEmpty(error))
                            throw new InvalidOperationException("Google 로그인이 거절되었거나 실패했습니다(" + error + ").");
                        if (state != expectedState)
                            throw new InvalidOperationException("보안 상태값(state)이 일치하지 않습니다.");
                        if (String.IsNullOrEmpty(code))
                            throw new InvalidOperationException("인증 코드를 받지 못했습니다.");
                        return code;
                    }
                }
            }
        }

        // ---- JSON 파서 (단위 테스트에서도 직접 호출) ----

        internal static List<GoogleCalendarInfo> ParseCalendarListJson(string json)
        {
            var list = new List<GoogleCalendarInfo>();
            using (var doc = JsonDocument.Parse(json))
            {
                if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
                foreach (var item in items.EnumerateArray())
                {
                    if (item.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True) continue;
                    string id = ReadString(item, "id");
                    if (String.IsNullOrEmpty(id)) continue;
                    string summary = ReadString(item, "summaryOverride");
                    if (String.IsNullOrEmpty(summary)) summary = ReadString(item, "summary");
                    if (String.IsNullOrEmpty(summary)) summary = id;
                    string color = ReadString(item, "backgroundColor");
                    if (String.IsNullOrEmpty(color)) color = "#7AA2F7";
                    list.Add(new GoogleCalendarInfo
                    {
                        Id = id,
                        Summary = summary,
                        BackgroundColor = color,
                        Primary = ReadBool(item, "primary"),
                        Selected = ReadBool(item, "selected")
                    });
                }
            }
            return list.OrderByDescending(c => c.Primary).ThenBy(c => c.Summary, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        internal static Dictionary<string, string> ParseEventColorsJson(string json)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var doc = JsonDocument.Parse(json))
            {
                if (!doc.RootElement.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object) return map;
                foreach (var prop in ev.EnumerateObject())
                {
                    string bg = ReadString(prop.Value, "background");
                    if (!String.IsNullOrEmpty(bg)) map[prop.Name] = bg;
                }
            }
            return map;
        }

        internal static List<CalendarEventItem> ParseEventsJson(string json, GoogleCalendarInfo calendar,
            IDictionary<string, string> eventColors, out string nextPageToken)
        {
            nextPageToken = null;
            var list = new List<CalendarEventItem>();
            using (var doc = JsonDocument.Parse(json))
            {
                nextPageToken = ReadString(doc.RootElement, "nextPageToken");
                if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
                foreach (var item in items.EnumerateArray())
                {
                    if (String.Equals(ReadString(item, "status"), "cancelled", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!item.TryGetProperty("start", out var startEl) || startEl.ValueKind != JsonValueKind.Object) continue;

                    bool allDay;
                    DateTime start, end;
                    if (!TryParseEventTime(startEl, out start, out allDay)) continue;
                    if (item.TryGetProperty("end", out var endEl) && endEl.ValueKind == JsonValueKind.Object)
                    {
                        bool endAllDay;
                        if (!TryParseEventTime(endEl, out end, out endAllDay)) end = allDay ? start.AddDays(1) : start;
                    }
                    else end = allDay ? start.AddDays(1) : start;

                    string colorId = ReadString(item, "colorId");
                    string color = !String.IsNullOrEmpty(colorId) && eventColors != null && eventColors.TryGetValue(colorId, out var mapped)
                        ? mapped : (calendar != null && !String.IsNullOrEmpty(calendar.BackgroundColor) ? calendar.BackgroundColor : "#7AA2F7");

                    string summary = ReadString(item, "summary").Trim();
                    if (summary.Length == 0) summary = "(제목 없음)";

                    string meetLink = ReadString(item, "hangoutLink");
                    if (String.IsNullOrEmpty(meetLink) && item.TryGetProperty("conferenceData", out var conf) &&
                        conf.TryGetProperty("entryPoints", out var eps) && eps.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ep in eps.EnumerateArray())
                        {
                            if (String.Equals(ReadString(ep, "entryPointType"), "video", StringComparison.OrdinalIgnoreCase))
                            {
                                meetLink = ReadString(ep, "uri");
                                if (!String.IsNullOrEmpty(meetLink)) break;
                            }
                        }
                    }

                    string cleanDesc = CleanDescription(ReadString(item, "description"));
                    list.Add(new CalendarEventItem
                    {
                        Id = ReadString(item, "id"),
                        CalendarId = calendar != null ? calendar.Id : "",
                        CalendarName = calendar != null ? calendar.Summary : "",
                        Color = color,
                        Summary = summary,
                        Description = cleanDesc,
                        Location = ReadString(item, "location").Trim(),
                        Start = start,
                        End = end,
                        AllDay = allDay,
                        IsPublicHoliday = DetectPublicHoliday(calendar, cleanDesc),
                        HtmlLink = ReadString(item, "htmlLink"),
                        MeetLink = meetLink
                    });
                }
            }
            return list;
        }

        // Google '대한민국의 휴일'(#holiday@group.v.calendar.google.com) 등 공휴일 캘린더에서 법정 공휴일만 판별한다.
        // 어버이날·밸런타인데이 같은 '기념일/Observance'는 빨간 날로 칠하지 않는다.
        internal static bool IsHolidayCalendar(GoogleCalendarInfo calendar)
        {
            if (calendar == null) return false;
            string id = calendar.Id ?? "";
            string name = calendar.Summary ?? "";
            if (id.IndexOf("#holiday@group.v.calendar.google.com", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return name.IndexOf("대한민국의 휴일", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("한국 공휴일", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Holidays in South Korea", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool DetectPublicHoliday(GoogleCalendarInfo calendar, string description)
        {
            if (!IsHolidayCalendar(calendar)) return false;
            string desc = description ?? "";
            bool mentionsPublic = desc.IndexOf("공휴일", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  desc.IndexOf("Public holiday", StringComparison.OrdinalIgnoreCase) >= 0;
            bool mentionsObservance = desc.IndexOf("기념일", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      desc.IndexOf("Observance", StringComparison.OrdinalIgnoreCase) >= 0;
            if (mentionsObservance && !mentionsPublic) return false;
            return true;
        }

        private static bool TryParseEventTime(JsonElement el, out DateTime value, out bool allDay)
        {
            string dateOnly = ReadString(el, "date");
            if (!String.IsNullOrEmpty(dateOnly) &&
                DateTime.TryParseExact(dateOnly, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                value = parsedDate.Date;
                allDay = true;
                return true;
            }
            string dateTime = ReadString(el, "dateTime");
            if (!String.IsNullOrEmpty(dateTime) &&
                DateTimeOffset.TryParse(dateTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            {
                value = dto.LocalDateTime;
                allDay = false;
                return true;
            }
            value = DateTime.MinValue;
            allDay = false;
            return false;
        }

        internal static string CleanDescription(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            string text = raw.Replace("\r\n", "\n").Replace("\r", "\n");
            // HTML 태그가 포함된 Google 캘린더 설명을 읽기 쉬운 평문으로 정리한다.
            if (text.IndexOf('<') >= 0 && text.IndexOf('>') > text.IndexOf('<'))
            {
                text = Regex.Replace(text, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
                text = Regex.Replace(text, @"</\s*(p|div|li|tr|h[1-6])\s*>", "\n", RegexOptions.IgnoreCase);
                text = Regex.Replace(text, @"<\s*li[^>]*>", "• ", RegexOptions.IgnoreCase);
                text = Regex.Replace(text, @"<[^>]+>", "");
                text = WebUtility.HtmlDecode(text);
            }
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            return text.Trim();
        }

        // ---- 인증 파일 암복호화 ----

        internal static GoogleCalendarCredentials LoadCredentials(string path)
        {
            if (!File.Exists(path)) return new GoogleCalendarCredentials();
            try
            {
                var encrypted = File.ReadAllBytes(path);
                var plain = DpapiStore.Unprotect(encrypted);
                var json = Encoding.UTF8.GetString(plain);
                return JsonSerializer.Deserialize<GoogleCalendarCredentials>(json) ?? new GoogleCalendarCredentials();
            }
            catch (Exception error)
            {
                SceneLibrary.LogError("Google 캘린더 인증 파일 읽기 실패: " + error.GetType().Name);
                return new GoogleCalendarCredentials();
            }
        }

        internal static void SaveCredentials(string path, GoogleCalendarCredentials creds)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var json = JsonSerializer.Serialize(creds);
            var encrypted = DpapiStore.Protect(Encoding.UTF8.GetBytes(json));
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(tmp, encrypted); File.Move(tmp, path, true); }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private static void DeleteCredentials(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { }
        }

        private void RaiseAuthChanged()
        {
            var handler = AuthChanged;
            if (handler != null) handler();
        }

        private sealed class TokenResult
        {
            public string AccessToken = "";
            public string RefreshToken = "";
            public int ExpiresIn = 3600;
        }

        private static TokenResult ParseTokenResponse(string json)
        {
            using (var doc = JsonDocument.Parse(json))
            {
                var root = doc.RootElement;
                int expires = 3600;
                if (root.TryGetProperty("expires_in", out var exp) && exp.ValueKind == JsonValueKind.Number)
                    expires = exp.GetInt32();
                return new TokenResult
                {
                    AccessToken = ReadString(root, "access_token"),
                    RefreshToken = ReadString(root, "refresh_token"),
                    ExpiresIn = expires
                };
            }
        }

        private static string FormatGoogleError(HttpStatusCode status, string body)
        {
            try
            {
                using (var doc = JsonDocument.Parse(body))
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("error", out var err))
                    {
                        if (err.ValueKind == JsonValueKind.Object)
                        {
                            string message = ReadString(err, "message");
                            if (!String.IsNullOrEmpty(message)) return "Google API 오류(" + (int)status + "): " + message;
                        }
                        else if (err.ValueKind == JsonValueKind.String)
                        {
                            string desc = ReadString(root, "error_description");
                            return "Google 인증 오류(" + err.GetString() + ")" + (String.IsNullOrEmpty(desc) ? "" : ": " + desc);
                        }
                    }
                }
            }
            catch { }
            return "Google 요청 실패(HTTP " + (int)status + ")";
        }

        private static string ReadString(JsonElement el, string name)
        {
            return el.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() ?? "" : "";
        }

        private static bool ReadBool(JsonElement el, string name)
        {
            return el.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.True;
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (String.IsNullOrEmpty(query)) return dict;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                if (eq < 0) dict[Uri.UnescapeDataString(part)] = "";
                else dict[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
            }
            return dict;
        }

        private static int GetFreePort()
        {
            using (var tcp = new TcpListener(IPAddress.Loopback, 0))
            {
                tcp.Start();
                return ((IPEndPoint)tcp.LocalEndpoint).Port;
            }
        }

        private static string RandomBase64Url(int byteCount)
        {
            var bytes = new byte[byteCount];
            RandomNumberGenerator.Fill(bytes);
            return Base64Url(bytes);
        }

        private static string Sha256Base64Url(string input)
        {
            return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(input)));
        }

        private static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    // 달력 위젯 하나당 Google 캘린더 주기 동기화 및 월별 캐시를 관리한다.
    internal sealed class GoogleCalendarFeed : IDisposable
    {
        private readonly GoogleCalendarService service;
        private readonly object gate = new object();
        private readonly Dictionary<string, CalendarMonthData> cache = new Dictionary<string, CalendarMonthData>();
        private Timer timer;
        private List<string> selectedCalendars = new List<string>();
        private int intervalMinutes = 5;
        private bool disposed;
        private int earlyRetries;

        public event Action<CalendarMonthData> Updated;

        public GoogleCalendarFeed(GoogleCalendarService calendarService)
        {
            service = calendarService;
        }

        public void Configure(IList<string> calendarIds, int syncMinutes)
        {
            bool changed;
            lock (gate)
            {
                var next = (calendarIds ?? Array.Empty<string>()).Where(s => !String.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                int nextMinutes = Math.Max(1, Math.Min(60, syncMinutes));
                changed = !next.SequenceEqual(selectedCalendars, StringComparer.OrdinalIgnoreCase);
                selectedCalendars = next;
                intervalMinutes = nextMinutes;
                if (changed) cache.Clear();
            }
            ResetTimer();
            if (changed) _ = RefreshAsync(DateTime.Today.Year, DateTime.Today.Month, true);
        }

        public void Start()
        {
            ResetTimer();
            _ = RefreshAsync(DateTime.Today.Year, DateTime.Today.Month, false);
        }

        public CalendarMonthData Cached(int year, int month)
        {
            lock (gate)
            {
                if (cache.TryGetValue(MonthKey(year, month), out var data)) return data;
            }
            return new CalendarMonthData { Year = year, Month = month, Connected = service.IsSignedIn };
        }

        public async Task<CalendarMonthData> RefreshAsync(int year, int month, bool force)
        {
            if (disposed) return Cached(year, month);
            string key = MonthKey(year, month);
            List<string> targets;
            CalendarMonthData existing;
            lock (gate)
            {
                targets = selectedCalendars.ToList();
                cache.TryGetValue(key, out existing);
            }
            if (!service.IsSignedIn)
            {
                var disconnected = new CalendarMonthData { Year = year, Month = month, Connected = false };
                lock (gate) { cache.Clear(); }
                RaiseUpdated(disconnected);
                return disconnected;
            }
            if (!force && existing != null && existing.SyncedAt.HasValue && DateTime.Now - existing.SyncedAt.Value < TimeSpan.FromSeconds(30))
                return existing;

            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
                {
                    var data = await service.FetchMonthAsync(year, month, targets, cts.Token).ConfigureAwait(false);
                    if (disposed) return data;
                    lock (gate) { cache[key] = data; }
                    RaiseUpdated(data);
                    return data;
                }
            }
            catch (Exception error)
            {
                SceneLibrary.LogError("Google 캘린더 동기화 실패(" + key + "): " + error.Message);
                var fallback = new CalendarMonthData
                {
                    Year = year,
                    Month = month,
                    Connected = service.IsSignedIn,
                    SyncedAt = existing != null ? existing.SyncedAt : (DateTime?)null,
                    Events = existing != null ? existing.Events : Array.Empty<CalendarEventItem>(),
                    Error = error.Message
                };
                lock (gate)
                {
                    cache[key] = fallback;
                    // 로그온 직후 네트워크가 늦게 연결되면 첫 동기화가 실패한다. 다음 주기까지 비워 두지 않고 15초 뒤 다시 시도한다(최대 8번).
                    if (!disposed && timer != null && fallback.SyncedAt == null && earlyRetries++ < 8)
                        timer.Change(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(intervalMinutes));
                }
                RaiseUpdated(fallback);
                return fallback;
            }
        }

        private void ResetTimer()
        {
            lock (gate)
            {
                if (disposed) return;
                if (timer != null) timer.Dispose();
                var period = TimeSpan.FromMinutes(intervalMinutes);
                timer = new Timer(_ => _ = RefreshAsync(DateTime.Today.Year, DateTime.Today.Month, true), null, period, period);
            }
        }

        private void RaiseUpdated(CalendarMonthData data)
        {
            var handler = Updated;
            if (!disposed && handler != null) handler(data);
        }

        private static string MonthKey(int year, int month) { return year.ToString("D4", CultureInfo.InvariantCulture) + "-" + month.ToString("D2", CultureInfo.InvariantCulture); }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (timer != null) { timer.Dispose(); timer = null; }
            }
        }
    }

    // 달력 위젯 옵션 키(preferences.xml <option>) 헬퍼
    internal static class CalendarOptions
    {
        public const string SelectedCalendars = "googleCalendars";
        public const string SyncMinutes = "syncMinutes";
        public const string ShowAgenda = "showAgenda";

        public static List<string> ReadCalendars(IDictionary<string, string> options)
        {
            if (options == null || !options.TryGetValue(SelectedCalendars, out var raw) || String.IsNullOrWhiteSpace(raw))
                return new List<string>();
            return raw.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static void WriteCalendars(IDictionary<string, string> options, IEnumerable<string> ids)
        {
            var list = (ids ?? Array.Empty<string>()).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (list.Length == 0) options.Remove(SelectedCalendars);
            else options[SelectedCalendars] = String.Join("\n", list);
        }

        public static int ReadSyncMinutes(IDictionary<string, string> options)
        {
            if (options != null && options.TryGetValue(SyncMinutes, out var raw) && Int32.TryParse(raw, out var min))
                return Math.Max(1, Math.Min(60, min));
            return 5;
        }

        public static bool ReadShowAgenda(IDictionary<string, string> options)
        {
            return options != null && options.TryGetValue(ShowAgenda, out var raw) &&
                String.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }
    }
}
