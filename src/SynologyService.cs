using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DualPaneFinder
{
    public class SynologyAuthExpiredException : IOException
    {
        public string QuickConnectId { get; private set; }

        public SynologyAuthExpiredException(string quickConnectId, string message)
            : base(message)
        {
            QuickConnectId = quickConnectId ?? "";
        }
    }

    public class SynologySession
    {
        public string QuickConnectId { get; set; }
        public string Alias { get; set; }
        public string BaseUrl { get; set; }
        public string SynoToken { get; set; }
        public string UserName { get; set; }
        public string CookieHeader { get; set; }
        public DateTime ConnectedAtUtc { get; set; }

        public SynologySession()
        {
            QuickConnectId = "";
            Alias = "";
            BaseUrl = "";
            SynoToken = "";
            UserName = "";
            CookieHeader = "";
            ConnectedAtUtc = DateTime.UtcNow;
        }
    }

    public class SynologyService
    {
        private readonly FileService _fileService;
        private readonly JavaScriptSerializer _json;
        private readonly object _sessionLock = new object();
        private readonly Dictionary<string, SynologySession> _sessions =
            new Dictionary<string, SynologySession>(StringComparer.OrdinalIgnoreCase);

        private static readonly object _certLock = new object();
        private static readonly HashSet<string> _allowedHosts =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool _netInitialized = false;

        static SynologyService()
        {
            EnsureNetworkDefaults();
        }

        public SynologyService(FileService fileService)
        {
            _fileService = fileService;
            _json = new JavaScriptSerializer();
            _json.MaxJsonLength = int.MaxValue;
            EnsureNetworkDefaults();
        }

        public static void EnsureNetworkDefaults()
        {
            lock (_certLock)
            {
                if (_netInitialized) return;
                _netInitialized = true;
                try
                {
                    // Enable TLS 1.2 (3072) + TLS 1.1 + TLS 1.0 on .NET Framework 4.x
                    ServicePointManager.SecurityProtocol |=
                        (SecurityProtocolType)3072 |
                        (SecurityProtocolType)768 |
                        SecurityProtocolType.Tls;
                }
                catch { }
                try
                {
                    ServicePointManager.DefaultConnectionLimit = 16;
                    ServicePointManager.Expect100Continue = false;
                }
                catch { }

                ServicePointManager.ServerCertificateValidationCallback = ValidateServerCertificate;
            }
        }

        public static void RegisterAllowedHost(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) return;
            try
            {
                Uri uri = new Uri(baseUrl);
                if (!string.IsNullOrWhiteSpace(uri.Host))
                {
                    lock (_certLock)
                    {
                        _allowedHosts.Add(uri.Host);
                    }
                }
            }
            catch { }
        }

        private static bool ValidateServerCertificate(
            object sender,
            X509Certificate certificate,
            X509Chain chain,
            SslPolicyErrors sslPolicyErrors)
        {
            if (sslPolicyErrors == SslPolicyErrors.None) return true;
            HttpWebRequest req = sender as HttpWebRequest;
            if (req != null && req.RequestUri != null)
            {
                string host = req.RequestUri.Host;
                lock (_certLock)
                {
                    if (_allowedHosts.Contains(host)) return true;
                }
                if (host.EndsWith(".quickconnect.to", StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith(".quickconnect.cn", StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith(".synology.me", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        #region Path Helpers

        public static string SanitizeQuickConnectId(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);
            else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            else if (s.StartsWith("syno://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);

            int slashIdx = s.IndexOf('/');
            if (slashIdx >= 0) s = s.Substring(0, slashIdx);
            int bslashIdx = s.IndexOf('\\');
            if (bslashIdx >= 0) s = s.Substring(0, bslashIdx);

            string[] suffixes = new string[]
            {
                ".direct.quickconnect.to",
                ".quickconnect.to",
                ".direct.quickconnect.cn",
                ".quickconnect.cn"
            };
            for (int i = 0; i < suffixes.Length; i++)
            {
                if (s.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - suffixes[i].Length);
                    break;
                }
            }
            return s.Trim();
        }

        public static bool IsSynologyPath(string path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   path.TrimStart().StartsWith("syno://", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryParsePath(string raw, out string quickConnectId, out string remotePath)
        {
            quickConnectId = "";
            remotePath = "/";
            if (!IsSynologyPath(raw)) return false;

            string rest = raw.Trim().Substring(7).Replace('\\', '/');
            while (rest.StartsWith("/")) rest = rest.Substring(1);
            if (string.IsNullOrEmpty(rest)) return false;

            int idx = rest.IndexOf('/');
            if (idx < 0)
            {
                quickConnectId = rest.Trim();
                remotePath = "/";
                return !string.IsNullOrEmpty(quickConnectId);
            }

            quickConnectId = rest.Substring(0, idx).Trim();
            string rem = rest.Substring(idx);
            while (rem.Contains("//")) rem = rem.Replace("//", "/");
            if (rem.Length > 1 && rem.EndsWith("/")) rem = rem.TrimEnd('/');
            if (string.IsNullOrEmpty(rem)) rem = "/";
            remotePath = rem;
            return !string.IsNullOrEmpty(quickConnectId);
        }

        public static string BuildVirtualPath(string quickConnectId, string remotePath)
        {
            string id = SanitizeQuickConnectId(quickConnectId);
            if (string.IsNullOrWhiteSpace(remotePath) || remotePath == "/")
                return "syno://" + id + "/";

            string p = remotePath.Replace('\\', '/');
            if (!p.StartsWith("/")) p = "/" + p;
            while (p.Contains("//")) p = p.Replace("//", "/");
            if (p.Length > 1 && p.EndsWith("/")) p = p.TrimEnd('/');
            return "syno://" + id + p;
        }

        public static string GetRemoteName(string remotePath)
        {
            if (string.IsNullOrWhiteSpace(remotePath) || remotePath == "/") return "";
            string trimmed = remotePath.TrimEnd('/');
            int idx = trimmed.LastIndexOf('/');
            return idx >= 0 ? trimmed.Substring(idx + 1) : trimmed;
        }

        public static string GetRemoteParent(string remotePath)
        {
            if (string.IsNullOrWhiteSpace(remotePath) || remotePath == "/") return "/";
            string trimmed = remotePath.TrimEnd('/');
            int idx = trimmed.LastIndexOf('/');
            if (idx <= 0) return "/";
            return trimmed.Substring(0, idx);
        }

        public static string CombineRemotePath(string parentRemote, string name)
        {
            string p = string.IsNullOrWhiteSpace(parentRemote) ? "/" : parentRemote.TrimEnd('/');
            string n = (name ?? "").Trim().Trim('/');
            if (string.IsNullOrEmpty(p) || p == "/") return "/" + n;
            return p + "/" + n;
        }

        public static bool IsShareLevelPath(string remotePath)
        {
            if (string.IsNullOrWhiteSpace(remotePath) || remotePath == "/") return false;
            string trimmed = remotePath.Trim('/');
            return trimmed.IndexOf('/') < 0;
        }

        #endregion

        #region Connection & Session Management

        public List<Dictionary<string, object>> GetConnectionViewModels()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            List<SynologyConnectionEntry> saved = _fileService.Settings.synologyConnections;
            if (saved == null) return list;

            lock (_sessionLock)
            {
                for (int i = 0; i < saved.Count; i++)
                {
                    SynologyConnectionEntry entry = saved[i];
                    if (entry == null || string.IsNullOrWhiteSpace(entry.quickConnectId)) continue;
                    SynologySession sess;
                    bool connected = _sessions.TryGetValue(entry.quickConnectId, out sess) && sess != null;
                    list.Add(new Dictionary<string, object>
                    {
                        { "alias", string.IsNullOrWhiteSpace(entry.alias) ? entry.quickConnectId : entry.alias },
                        { "quickConnectId", entry.quickConnectId },
                        { "rootPath", BuildVirtualPath(entry.quickConnectId, "/") },
                        { "connected", connected },
                        { "baseUrl", connected ? sess.BaseUrl : (entry.lastBaseUrl ?? "") },
                        { "user", connected ? (sess.UserName ?? "") : (entry.lastUser ?? "") }
                    });
                }
            }
            return list;
        }

        public SynologyConnectionEntry SaveConnectionEntry(string alias, string rawQuickConnectId, string lastBaseUrl, string lastUser)
        {
            string qcid = SanitizeQuickConnectId(rawQuickConnectId);
            if (string.IsNullOrWhiteSpace(qcid))
                throw new ArgumentException("올바른 QuickConnect ID를 입력하세요.");

            string displayAlias = string.IsNullOrWhiteSpace(alias) ? qcid : alias.Trim();
            List<SynologyConnectionEntry> list = _fileService.Settings.synologyConnections;
            if (list == null)
            {
                list = new List<SynologyConnectionEntry>();
                _fileService.Settings.synologyConnections = list;
            }

            SynologyConnectionEntry target = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].quickConnectId, qcid, StringComparison.OrdinalIgnoreCase))
                {
                    target = list[i];
                    break;
                }
            }

            if (target == null)
            {
                target = new SynologyConnectionEntry
                {
                    alias = displayAlias,
                    quickConnectId = qcid,
                    lastBaseUrl = lastBaseUrl ?? "",
                    lastUser = lastUser ?? ""
                };
                list.Add(target);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(alias)) target.alias = displayAlias;
                if (!string.IsNullOrWhiteSpace(lastBaseUrl)) target.lastBaseUrl = lastBaseUrl;
                if (!string.IsNullOrWhiteSpace(lastUser)) target.lastUser = lastUser;
            }

            _fileService.SaveSettings();
            return target;
        }

        public void RemoveConnectionEntry(string rawQuickConnectId)
        {
            string qcid = SanitizeQuickConnectId(rawQuickConnectId);
            Disconnect(qcid);
            List<SynologyConnectionEntry> list = _fileService.Settings.synologyConnections;
            if (list != null)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(list[i].quickConnectId, qcid, StringComparison.OrdinalIgnoreCase))
                    {
                        list.RemoveAt(i);
                    }
                }
                _fileService.SaveSettings();
            }
        }

        public SynologyConnectionEntry FindSavedEntry(string rawQuickConnectId)
        {
            string qcid = SanitizeQuickConnectId(rawQuickConnectId);
            List<SynologyConnectionEntry> list = _fileService.Settings.synologyConnections;
            if (list == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].quickConnectId, qcid, StringComparison.OrdinalIgnoreCase))
                    return list[i];
            }
            return null;
        }

        public void SetSession(SynologySession session)
        {
            if (session == null || string.IsNullOrWhiteSpace(session.QuickConnectId)) return;
            RegisterAllowedHost(session.BaseUrl);
            lock (_sessionLock)
            {
                _sessions[session.QuickConnectId] = session;
            }
            SaveConnectionEntry(session.Alias, session.QuickConnectId, session.BaseUrl, session.UserName);
        }

        public bool IsConnected(string rawQuickConnectId)
        {
            string qcid = SanitizeQuickConnectId(rawQuickConnectId);
            lock (_sessionLock)
            {
                return _sessions.ContainsKey(qcid);
            }
        }

        public void Disconnect(string rawQuickConnectId)
        {
            string qcid = SanitizeQuickConnectId(rawQuickConnectId);
            lock (_sessionLock)
            {
                _sessions.Remove(qcid);
            }
        }

        private SynologySession RequireSession(string quickConnectId)
        {
            SynologySession sess;
            lock (_sessionLock)
            {
                _sessions.TryGetValue(quickConnectId, out sess);
            }
            if (sess == null)
            {
                throw new SynologyAuthExpiredException(
                    quickConnectId,
                    "시놀로지 NAS(" + quickConnectId + ")에 연결되어 있지 않습니다. 먼저 로그인해 주세요.");
            }
            return sess;
        }

        public static bool VerifyAndHydrateSession(SynologySession session, out string errorMsg)
        {
            errorMsg = "";
            if (session == null || string.IsNullOrWhiteSpace(session.BaseUrl) || string.IsNullOrWhiteSpace(session.CookieHeader))
            {
                errorMsg = "세션 쿠키가 없습니다.";
                return false;
            }

            EnsureNetworkDefaults();
            RegisterAllowedHost(session.BaseUrl);
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;

            // Step 1: If SynoToken is missing, ask /webman/login.cgi with the authenticated cookie
            if (string.IsNullOrWhiteSpace(session.SynoToken))
            {
                try
                {
                    string loginCgiUrl = session.BaseUrl.TrimEnd('/') + "/webman/login.cgi";
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(loginCgiUrl);
                    req.Method = "GET";
                    req.Timeout = 10000;
                    req.ReadWriteTimeout = 10000;
                    req.Headers.Add("Cookie", session.CookieHeader);
                    req.UserAgent = "Mozilla/5.0 DualPaneFinder";

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream st = resp.GetResponseStream())
                    using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                    {
                        string body = sr.ReadToEnd();
                        Dictionary<string, object> dict = serializer.Deserialize<Dictionary<string, object>>(body);
                        if (dict != null)
                        {
                            string tok = GetDictString(dict, "SynoToken");
                            if (string.IsNullOrWhiteSpace(tok)) tok = GetDictString(dict, "synotoken");
                            if (!string.IsNullOrWhiteSpace(tok))
                            {
                                session.SynoToken = tok;
                            }
                        }
                    }
                }
                catch { }
            }

            // Step 2: Verify FileStation access via SYNO.FileStation.List (list_share)
            try
            {
                string url = session.BaseUrl.TrimEnd('/') +
                    "/webapi/entry.cgi?api=SYNO.FileStation.List&version=2&method=list_share&limit=1";
                if (!string.IsNullOrWhiteSpace(session.SynoToken))
                {
                    url += "&SynoToken=" + Uri.EscapeDataString(session.SynoToken);
                }

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 12000;
                req.ReadWriteTimeout = 12000;
                req.Headers.Add("Cookie", session.CookieHeader);
                if (!string.IsNullOrWhiteSpace(session.SynoToken))
                {
                    req.Headers.Add("X-SYNO-TOKEN", session.SynoToken);
                }
                req.UserAgent = "Mozilla/5.0 DualPaneFinder";

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                {
                    string body = sr.ReadToEnd();
                    Dictionary<string, object> dict = serializer.Deserialize<Dictionary<string, object>>(body);
                    if (dict != null && GetDictBool(dict, "success"))
                    {
                        return true;
                    }
                    int code = ExtractErrorCode(dict);
                    errorMsg = "File Station 응답 실패 (오류 코드 " + code + ")";
                    return false;
                }
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                return false;
            }
        }

        #endregion

        #region Core API Call Helpers

        private Dictionary<string, object> CallApi(
            SynologySession session,
            string api,
            int version,
            string method,
            Dictionary<string, string> extraParams,
            bool usePost,
            int timeoutMs)
        {
            RegisterAllowedHost(session.BaseUrl);
            List<string> pairs = new List<string>();
            pairs.Add("api=" + Uri.EscapeDataString(api));
            pairs.Add("version=" + version.ToString());
            pairs.Add("method=" + Uri.EscapeDataString(method));
            if (!string.IsNullOrWhiteSpace(session.SynoToken))
            {
                pairs.Add("SynoToken=" + Uri.EscapeDataString(session.SynoToken));
            }
            if (extraParams != null)
            {
                foreach (KeyValuePair<string, string> kv in extraParams)
                {
                    pairs.Add(Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value ?? ""));
                }
            }
            string query = string.Join("&", pairs.ToArray());

            string url = session.BaseUrl.TrimEnd('/') + "/webapi/entry.cgi";
            if (!usePost) url += "?" + query;

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = usePost ? "POST" : "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Headers.Add("Cookie", session.CookieHeader);
            if (!string.IsNullOrWhiteSpace(session.SynoToken))
            {
                req.Headers.Add("X-SYNO-TOKEN", session.SynoToken);
            }
            req.UserAgent = "Mozilla/5.0 DualPaneFinder";

            if (usePost)
            {
                byte[] postBytes = Encoding.UTF8.GetBytes(query);
                req.ContentType = "application/x-www-form-urlencoded; charset=UTF-8";
                req.ContentLength = postBytes.Length;
                using (Stream reqStream = req.GetRequestStream())
                {
                    reqStream.Write(postBytes, 0, postBytes.Length);
                }
            }

            string rawJson;
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                {
                    rawJson = sr.ReadToEnd();
                }
            }
            catch (WebException wex)
            {
                string detail = wex.Message;
                try
                {
                    if (wex.Response != null)
                    {
                        using (Stream es = wex.Response.GetResponseStream())
                        using (StreamReader sr = new StreamReader(es, Encoding.UTF8))
                        {
                            string errBody = sr.ReadToEnd();
                            if (!string.IsNullOrWhiteSpace(errBody)) detail = errBody;
                        }
                    }
                }
                catch { }
                throw new IOException("시놀로지 NAS 통신 오류: " + detail, wex);
            }

            Dictionary<string, object> parsed = null;
            try
            {
                parsed = _json.Deserialize<Dictionary<string, object>>(rawJson);
            }
            catch
            {
                throw new IOException("시놀로지 NAS 응답을 해석할 수 없습니다. 세션이 만료되었을 수 있습니다.");
            }

            if (parsed == null)
            {
                throw new IOException("시놀로지 NAS에서 빈 응답이 반환되었습니다.");
            }

            if (!GetDictBool(parsed, "success"))
            {
                int code = ExtractErrorCode(parsed);
                if (code == 105 || code == 106 || code == 107 || code == 119)
                {
                    Disconnect(session.QuickConnectId);
                    throw new SynologyAuthExpiredException(
                        session.QuickConnectId,
                        "시놀로지 세션이 만료되었거나 권한이 없습니다 (코드 " + code + "). 다시 로그인해 주세요.");
                }
                throw new IOException(FormatSynologyError(api, code));
            }

            return parsed.ContainsKey("data") ? (parsed["data"] as Dictionary<string, object>) : new Dictionary<string, object>();
        }

        private string EncodeJsonStringArray(List<string> items)
        {
            return _json.Serialize(items ?? new List<string>());
        }

        private static int ExtractErrorCode(Dictionary<string, object> dict)
        {
            if (dict == null || !dict.ContainsKey("error")) return -1;
            Dictionary<string, object> err = dict["error"] as Dictionary<string, object>;
            if (err == null || !err.ContainsKey("code") || err["code"] == null) return -1;
            try { return Convert.ToInt32(err["code"]); }
            catch { return -1; }
        }

        private static string FormatSynologyError(string api, int code)
        {
            switch (code)
            {
                case 100: return "알 수 없는 시놀로지 API 오류 (100)";
                case 101: return "잘못된 요청 파라미터 (101)";
                case 102: return "요청한 File Station API를 NAS가 지원하지 않습니다 (102)";
                case 103: return "요청한 메서드가 지원되지 않습니다 (103)";
                case 104: return "요청한 API 버전이 지원되지 않습니다 (104)";
                case 114: return "필수 파라미터가 누락되었습니다 (114)";
                case 400: return "잘못된 파일 또는 경로 파라미터입니다 (400)";
                case 401: return "알 수 없는 파일 작업 오류 (401)";
                case 402: return "시스템이 바쁩니다. 잠시 후 다시 시도하세요 (402)";
                case 403: return "이 작업을 수행할 계정 권한이 없습니다 (403)";
                case 404: return "파일 또는 폴더를 찾을 수 없습니다 (404)";
                case 407: return "작업을 수행할 수 없는 대상입니다 (407)";
                case 408: return "해당 파일 또는 폴더가 존재하지 않습니다 (408)";
                case 414: return "이미 같은 이름의 파일이 존재합니다 (414)";
                case 415: return "원본과 대상이 동일합니다 (415)";
                case 416: return "복사/이동에 실패했습니다 (416)";
                case 418: return "폴더 이름에 사용할 수 없는 문자가 있습니다 (418)";
                case 419: return "허용된 최대 파일/경로 길이를 초과했습니다 (419)";
                case 900: return "삭제 작업에 실패했습니다 (900)";
                case 1000: return "복사/이동 작업에 실패했습니다 (1000)";
                case 1001: return "같은 이름의 항목이 이미 존재합니다 (1001)";
                case 1002: return "대상 위치에 저장 공간이 부족합니다 (1002)";
                case 1003: return "동일한 폴더로 복사/이동할 수 없습니다 (1003)";
                case 1004: return "같은 이름의 파일과 폴더가 충돌합니다 (1004)";
                case 1100: return "폴더 생성에 실패했습니다. 이미 존재하거나 쓰기 권한이 없습니다 (1100)";
                case 1101: return "폴더 이름이 너무 깁니다 (1101)";
                case 1200: return "이름 변경에 실패했습니다. 이미 같은 이름이 있거나 권한이 없습니다 (1200)";
                case 1800: return "업로드 스트림 오류 (1800)";
                case 1802: return "대상 폴더에 쓰기 권한이 없습니다 (1802)";
                case 1803: return "업로드 연결이 중단되었습니다 (1803)";
                case 1804: return "파일 크기가 허용 한도를 초과했습니다 (1804)";
                case 1805: return "같은 이름의 파일이 이미 존재합니다 (1805)";
                default: return string.Format("시놀로지 오류 ({0}, 코드 {1})", api, code);
            }
        }

        private static string GetDictString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return "";
            return Convert.ToString(dict[key]);
        }

        private static bool GetDictBool(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return false;
            try { return Convert.ToBoolean(dict[key]); }
            catch { return false; }
        }

        private static long GetDictLong(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return 0;
            try { return Convert.ToInt64(dict[key]); }
            catch { return 0; }
        }

        private static double GetDictDouble(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return 0;
            try { return Convert.ToDouble(dict[key]); }
            catch { return 0; }
        }

        private static string UnixSecondsToDateString(long unixSeconds)
        {
            if (unixSeconds <= 0) return "";
            try
            {
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                return epoch.AddSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            }
            catch
            {
                return "";
            }
        }

        #endregion

        #region Directory Listing & Properties

        public DirectoryListingResult ListDirectory(string virtualPath)
        {
            string qcid, remotePath;
            if (!TryParsePath(virtualPath, out qcid, out remotePath))
                throw new ArgumentException("올바른 시놀로지 경로가 아닙니다: " + virtualPath);

            SynologySession session = RequireSession(qcid);
            DirectoryListingResult res = new DirectoryListingResult();
            res.root = BuildVirtualPath(qcid, "/");
            res.path = BuildVirtualPath(qcid, remotePath);

            if (remotePath == "/")
            {
                Dictionary<string, string> p = new Dictionary<string, string>
                {
                    { "additional", "[\"time\",\"volume_status\"]" },
                    { "limit", "0" }
                };
                Dictionary<string, object> data = CallApi(session, "SYNO.FileStation.List", 2, "list_share", p, false, 30000);
                IEnumerable shares = data != null && data.ContainsKey("shares") ? (data["shares"] as IEnumerable) : null;

                long maxFree = -1;
                int idx = 0;
                if (shares != null)
                {
                    foreach (object obj in shares)
                    {
                        Dictionary<string, object> item = obj as Dictionary<string, object>;
                        if (item == null) continue;
                        string name = GetDictString(item, "name");
                        string itemRemotePath = GetDictString(item, "path");
                        if (string.IsNullOrWhiteSpace(itemRemotePath)) itemRemotePath = "/" + name;

                        long mtime = 0;
                        Dictionary<string, object> add = item.ContainsKey("additional") ? (item["additional"] as Dictionary<string, object>) : null;
                        if (add != null)
                        {
                            Dictionary<string, object> timeObj = add.ContainsKey("time") ? (add["time"] as Dictionary<string, object>) : null;
                            if (timeObj != null) mtime = GetDictLong(timeObj, "mtime");

                            Dictionary<string, object> volObj = add.ContainsKey("volume_status") ? (add["volume_status"] as Dictionary<string, object>) : null;
                            if (volObj != null)
                            {
                                long fs = GetDictLong(volObj, "freespace");
                                if (fs > maxFree) maxFree = fs;
                            }
                        }

                        res.items.Add(new FileEntry
                        {
                            id = "syno_s_" + (idx++),
                            name = name,
                            path = BuildVirtualPath(qcid, itemRemotePath),
                            type = "folder",
                            ext = "",
                            sizeBytes = 0,
                            date = UnixSecondsToDateString(mtime),
                            hidden = name.StartsWith(".") || name.StartsWith("@") || name.StartsWith("#"),
                            isEmpty = false,
                            iconUrl = _fileService.GetShellIconDataUrl("", true, "")
                        });
                    }
                }

                res.freeSpace = maxFree >= 0
                    ? ("NAS 여유 " + FileService.FormatBytes((ulong)maxFree))
                    : "Synology NAS";
                return res;
            }
            else
            {
                // Build breadcrumbs
                string[] parts = remotePath.Trim('/').Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                string acc = "";
                for (int i = 0; i < parts.Length; i++)
                {
                    acc = acc + "/" + parts[i];
                    res.segments.Add(new BreadcrumbSegment
                    {
                        name = parts[i],
                        path = BuildVirtualPath(qcid, acc)
                    });
                }

                Dictionary<string, string> p = new Dictionary<string, string>
                {
                    { "folder_path", remotePath },
                    { "additional", "[\"size\",\"time\",\"type\"]" },
                    { "limit", "0" }
                };
                Dictionary<string, object> data = CallApi(session, "SYNO.FileStation.List", 2, "list", p, false, 30000);
                IEnumerable files = data != null && data.ContainsKey("files") ? (data["files"] as IEnumerable) : null;

                int idx = 0;
                if (files != null)
                {
                    foreach (object obj in files)
                    {
                        Dictionary<string, object> item = obj as Dictionary<string, object>;
                        if (item == null) continue;
                        string name = GetDictString(item, "name");
                        string itemRemotePath = GetDictString(item, "path");
                        bool isDir = GetDictBool(item, "isdir");

                        long sizeBytes = 0;
                        long mtime = 0;
                        Dictionary<string, object> add = item.ContainsKey("additional") ? (item["additional"] as Dictionary<string, object>) : null;
                        if (add != null)
                        {
                            sizeBytes = GetDictLong(add, "size");
                            Dictionary<string, object> timeObj = add.ContainsKey("time") ? (add["time"] as Dictionary<string, object>) : null;
                            if (timeObj != null) mtime = GetDictLong(timeObj, "mtime");
                        }

                        string ext = "";
                        if (!isDir)
                        {
                            try { ext = Path.GetExtension(name) ?? ""; }
                            catch { ext = ""; }
                        }

                        res.items.Add(new FileEntry
                        {
                            id = (isDir ? "syno_d_" : "syno_f_") + (idx++),
                            name = name,
                            path = BuildVirtualPath(qcid, itemRemotePath),
                            type = isDir ? "folder" : "file",
                            ext = ext,
                            sizeBytes = isDir ? 0 : sizeBytes,
                            date = UnixSecondsToDateString(mtime),
                            hidden = name.StartsWith(".") || name.StartsWith("@") || name.StartsWith("#"),
                            isEmpty = false,
                            iconUrl = _fileService.GetShellIconDataUrl("", isDir, ext)
                        });
                    }
                }

                res.freeSpace = "Synology NAS (" + qcid + ")";
                return res;
            }
        }

        public Dictionary<string, object> GetItemProperties(string virtualPath)
        {
            string qcid, remotePath;
            if (!TryParsePath(virtualPath, out qcid, out remotePath))
                throw new ArgumentException("올바른 시놀로지 경로가 아닙니다.");

            if (remotePath == "/")
            {
                return new Dictionary<string, object>
                {
                    { "isFolder", true },
                    { "name", qcid },
                    { "path", BuildVirtualPath(qcid, "/") },
                    { "parentPath", BuildVirtualPath(qcid, "/") },
                    { "typeLabel", "Synology NAS 루트" },
                    { "sizeBytes", 0L },
                    { "fileCount", 0 },
                    { "folderCount", 0 },
                    { "isEmpty", false },
                    { "sizePartial", false },
                    { "date", "" },
                    { "readOnly", true },
                    { "hidden", false }
                };
            }

            SynologySession session = RequireSession(qcid);
            Dictionary<string, string> p = new Dictionary<string, string>
            {
                { "path", EncodeJsonStringArray(new List<string> { remotePath }) },
                { "additional", "[\"size\",\"time\",\"owner\",\"perm\"]" }
            };
            Dictionary<string, object> data = CallApi(session, "SYNO.FileStation.List", 2, "getinfo", p, false, 20000);
            IEnumerable files = data != null && data.ContainsKey("files") ? (data["files"] as IEnumerable) : null;
            Dictionary<string, object> info = null;
            if (files != null)
            {
                foreach (object obj in files)
                {
                    info = obj as Dictionary<string, object>;
                    if (info != null) break;
                }
            }
            if (info == null)
                throw new FileNotFoundException("시놀로지 항목 정보를 찾을 수 없습니다: " + virtualPath);

            string name = GetDictString(info, "name");
            bool isDir = GetDictBool(info, "isdir");
            long sizeBytes = 0;
            long mtime = 0;
            Dictionary<string, object> add = info.ContainsKey("additional") ? (info["additional"] as Dictionary<string, object>) : null;
            if (add != null)
            {
                sizeBytes = GetDictLong(add, "size");
                Dictionary<string, object> timeObj = add.ContainsKey("time") ? (add["time"] as Dictionary<string, object>) : null;
                if (timeObj != null) mtime = GetDictLong(timeObj, "mtime");
            }

            string typeLabel;
            if (isDir)
            {
                typeLabel = IsShareLevelPath(remotePath) ? "Synology 공유 폴더" : "Synology 폴더";
            }
            else
            {
                string ext = "";
                try { ext = (Path.GetExtension(name) ?? "").TrimStart('.').ToUpperInvariant(); }
                catch { }
                typeLabel = string.IsNullOrEmpty(ext) ? "Synology 파일" : (ext + " 파일 (Synology)");
            }

            return new Dictionary<string, object>
            {
                { "isFolder", isDir },
                { "name", name },
                { "path", BuildVirtualPath(qcid, remotePath) },
                { "parentPath", BuildVirtualPath(qcid, GetRemoteParent(remotePath)) },
                { "typeLabel", typeLabel },
                { "sizeBytes", sizeBytes },
                { "fileCount", 0 },
                { "folderCount", 0 },
                { "isEmpty", false },
                { "sizePartial", isDir },
                { "date", UnixSecondsToDateString(mtime) },
                { "readOnly", false },
                { "hidden", name.StartsWith(".") || name.StartsWith("@") || name.StartsWith("#") }
            };
        }

        #endregion

        #region Basic Remote Operations (Create, Rename, Open, Delete, CheckConflicts)

        public void CreateFolder(string parentVirtualPath, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("폴더 이름을 입력하세요.");
            string trimmed = name.Trim();
            if (trimmed.IndexOfAny(new char[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new ArgumentException("폴더 이름에 사용할 수 없는 문자가 포함되어 있습니다.");

            string qcid, remoteParent;
            if (!TryParsePath(parentVirtualPath, out qcid, out remoteParent))
                throw new ArgumentException("올바른 시놀로지 경로가 아닙니다.");

            if (remoteParent == "/")
                throw new InvalidOperationException("공유 폴더 루트에서는 새 폴더를 만들 수 없습니다. 공유 폴더 안으로 들어가서 시도하세요.");

            SynologySession session = RequireSession(qcid);
            Dictionary<string, string> p = new Dictionary<string, string>
            {
                { "folder_path", EncodeJsonStringArray(new List<string> { remoteParent }) },
                { "name", EncodeJsonStringArray(new List<string> { trimmed }) },
                { "force_parent", "false" }
            };
            CallApi(session, "SYNO.FileStation.CreateFolder", 2, "create", p, true, 30000);
        }

        public void CreateFile(string parentVirtualPath, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("파일 이름을 입력하세요.");
            string trimmed = name.Trim();
            if (trimmed.IndexOfAny(new char[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new ArgumentException("파일 이름에 사용할 수 없는 문자가 포함되어 있습니다.");

            string qcid, remoteParent;
            if (!TryParsePath(parentVirtualPath, out qcid, out remoteParent))
                throw new ArgumentException("올바른 시놀로지 경로가 아닙니다.");

            if (remoteParent == "/")
                throw new InvalidOperationException("공유 폴더 루트에서는 파일을 만들 수 없습니다. 공유 폴더 안으로 들어가서 시도하세요.");

            SynologySession session = RequireSession(qcid);
            string tempDir = Path.Combine(Path.GetTempPath(), "DualPaneFinder", "SynoNewFile_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string tempFile = Path.Combine(tempDir, trimmed);
            try
            {
                File.WriteAllBytes(tempFile, new byte[0]);
                UploadSingleFile(session, tempFile, remoteParent, trimmed, "false", CancellationToken.None, null);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        public void RenameItem(string virtualPath, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName))
                throw new ArgumentException("새 이름을 입력하세요.");
            string trimmed = newName.Trim();
            if (trimmed.IndexOfAny(new char[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new ArgumentException("이름에 사용할 수 없는 문자가 포함되어 있습니다.");

            string qcid, remotePath;
            if (!TryParsePath(virtualPath, out qcid, out remotePath))
                throw new ArgumentException("올바른 시놀로지 경로가 아닙니다.");

            if (remotePath == "/" || IsShareLevelPath(remotePath))
                throw new InvalidOperationException("공유 폴더 자체의 이름은 DSM 제어판에서 변경할 수 있습니다.");

            SynologySession session = RequireSession(qcid);
            Dictionary<string, string> p = new Dictionary<string, string>
            {
                { "path", EncodeJsonStringArray(new List<string> { remotePath }) },
                { "name", EncodeJsonStringArray(new List<string> { trimmed }) }
            };
            CallApi(session, "SYNO.FileStation.Rename", 2, "rename", p, true, 30000);
        }

        public void OpenItem(string virtualPath)
        {
            string qcid, remotePath;
            if (!TryParsePath(virtualPath, out qcid, out remotePath))
                throw new ArgumentException("올바른 시놀로지 경로가 아닙니다.");
            if (remotePath == "/") return;

            SynologySession session = RequireSession(qcid);
            string fileName = GetRemoteName(remotePath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "file";

            string hash = ComputeShortHash(remotePath);
            string cacheDir = Path.Combine(Path.GetTempPath(), "DualPaneFinder", "SynoCache", SanitizeFileName(qcid), hash);
            Directory.CreateDirectory(cacheDir);
            string localPath = Path.Combine(cacheDir, SanitizeFileName(fileName));

            DownloadSingleFile(session, remotePath, localPath, CancellationToken.None, null);

            ProcessStartInfo psi = new ProcessStartInfo(localPath);
            psi.UseShellExecute = true;
            Process.Start(psi);
        }

        public List<string> CheckConflicts(List<string> sources, string destinationVirtualDir)
        {
            List<string> conflicts = new List<string>();
            if (sources == null || sources.Count == 0) return conflicts;

            string destQcid, destRemote;
            if (!TryParsePath(destinationVirtualDir, out destQcid, out destRemote))
                return conflicts;
            if (destRemote == "/") return conflicts;

            HashSet<string> existingNames = GetRemoteChildNames(RequireSession(destQcid), destRemote);
            for (int i = 0; i < sources.Count; i++)
            {
                string src = sources[i];
                if (string.IsNullOrWhiteSpace(src)) continue;
                string name;
                if (IsSynologyPath(src))
                {
                    string sq, sr;
                    if (!TryParsePath(src, out sq, out sr)) continue;
                    if (string.Equals(sq, destQcid, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(GetRemoteParent(sr), destRemote, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    name = GetRemoteName(sr);
                }
                else
                {
                    name = Path.GetFileName(src.TrimEnd('\\'));
                }

                if (!string.IsNullOrEmpty(name) && existingNames.Contains(name))
                {
                    conflicts.Add(name);
                }
            }
            return conflicts;
        }

        public OperationResult DeleteItems(
            List<string> virtualPaths,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            int total = virtualPaths != null ? virtualPaths.Count : 0;
            if (total == 0) return result;

            // Group by quickConnectId
            Dictionary<string, List<string>> byNas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < virtualPaths.Count; i++)
            {
                string qcid, remotePath;
                if (!TryParsePath(virtualPaths[i], out qcid, out remotePath))
                {
                    result.errors.Add("잘못된 경로: " + virtualPaths[i]);
                    continue;
                }
                if (remotePath == "/" || IsShareLevelPath(remotePath))
                {
                    result.errors.Add(GetRemoteName(remotePath) + ": 공유 폴더 자체는 삭제할 수 없습니다.");
                    continue;
                }
                List<string> grp;
                if (!byNas.TryGetValue(qcid, out grp))
                {
                    grp = new List<string>();
                    byNas[qcid] = grp;
                }
                grp.Add(remotePath);
            }

            int completed = 0;
            foreach (KeyValuePair<string, List<string>> kv in byNas)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }

                SynologySession session = RequireSession(kv.Key);
                List<string> targets = kv.Value;

                reportProgress(new ProgressPayload
                {
                    operation = "delete",
                    detail = string.Format("Synology({0}) {1}개 항목 삭제 중...", kv.Key, targets.Count),
                    speedText = "NAS 처리 중",
                    completed = completed,
                    total = total,
                    percent = total > 0 ? (completed * 100.0 / total) : 0,
                    done = false,
                    cancelled = false
                });

                try
                {
                    DeleteRemotePathsAsyncTask(session, targets, token, delegate(double frac)
                    {
                        double pct = total > 0 ? ((completed + frac * targets.Count) * 100.0 / total) : (frac * 100.0);
                        reportProgress(new ProgressPayload
                        {
                            operation = "delete",
                            detail = string.Format("Synology({0}) 삭제 중...", kv.Key),
                            speedText = "NAS 처리 중",
                            completed = completed + (int)Math.Floor(frac * targets.Count),
                            total = total,
                            percent = Math.Min(99.0, Math.Max(0.0, pct)),
                            done = false,
                            cancelled = false
                        });
                    });
                    completed += targets.Count;
                    result.processed += targets.Count;
                }
                catch (OperationCanceledException)
                {
                    result.cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    result.errors.Add(ex.Message);
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = "delete",
                detail = result.processed + "개 항목 삭제 완료",
                speedText = result.cancelled ? "중단됨" : "완료",
                completed = result.processed,
                total = total,
                percent = result.cancelled ? (total > 0 ? (result.processed * 100.0 / total) : 0) : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private void DeleteRemotePathsAsyncTask(
            SynologySession session,
            List<string> remotePaths,
            CancellationToken token,
            Action<double> onFraction)
        {
            Dictionary<string, string> startParams = new Dictionary<string, string>
            {
                { "path", EncodeJsonStringArray(remotePaths) },
                { "recursive", "true" }
            };
            Dictionary<string, object> startData = CallApi(session, "SYNO.FileStation.Delete", 2, "start", startParams, true, 30000);
            string taskId = GetDictString(startData, "taskid");
            if (string.IsNullOrEmpty(taskId))
                throw new IOException("시놀로지 삭제 작업을 시작하지 못했습니다.");

            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    try
                    {
                        CallApi(session, "SYNO.FileStation.Delete", 2, "stop",
                            new Dictionary<string, string> { { "taskid", taskId } }, true, 10000);
                    }
                    catch { }
                    throw new OperationCanceledException();
                }

                Dictionary<string, object> stData = CallApi(session, "SYNO.FileStation.Delete", 2, "status",
                    new Dictionary<string, string> { { "taskid", taskId } }, false, 20000);

                double prog = GetDictDouble(stData, "progress");
                if (onFraction != null) onFraction(prog);

                if (GetDictBool(stData, "finished"))
                {
                    return;
                }
                Thread.Sleep(350);
            }
        }

        #endregion

        #region Transfer Operations (Upload, Download, Server-Side Copy/Move)

        private class RemoteFileSpec
        {
            public string RemotePath;
            public string RelativePath;
            public long SizeBytes;
            public bool IsDir;
        }

        public OperationResult TransferItems(
            List<string> sources,
            string destinationDir,
            bool isMove,
            string conflictMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            if (sources == null || sources.Count == 0) return new OperationResult();
            bool destIsSyno = IsSynologyPath(destinationDir);
            bool anySrcSyno = false;
            bool allSrcSameSyno = destIsSyno;
            string destQcid = "";
            string destRemote = "";

            if (destIsSyno)
            {
                if (!TryParsePath(destinationDir, out destQcid, out destRemote))
                    throw new ArgumentException("올바른 시놀로지 대상 경로가 아닙니다: " + destinationDir);
                if (destRemote == "/")
                    throw new InvalidOperationException("공유 폴더 루트로 직접 복사하거나 이동할 수 없습니다. 공유 폴더를 선택한 뒤 다시 시도하세요.");
            }

            for (int i = 0; i < sources.Count; i++)
            {
                if (IsSynologyPath(sources[i]))
                {
                    anySrcSyno = true;
                    if (destIsSyno)
                    {
                        string sq, sr;
                        if (!TryParsePath(sources[i], out sq, out sr) ||
                            !string.Equals(sq, destQcid, StringComparison.OrdinalIgnoreCase))
                        {
                            allSrcSameSyno = false;
                        }
                    }
                }
                else
                {
                    allSrcSameSyno = false;
                }
            }

            if (destIsSyno && allSrcSameSyno)
            {
                return TransferSynoToSameSyno(destQcid, sources, destRemote, isMove, conflictMode, token, reportProgress);
            }
            if (destIsSyno && !anySrcSyno)
            {
                return UploadLocalToSyno(destQcid, sources, destRemote, isMove, conflictMode, token, reportProgress);
            }
            if (!destIsSyno && anySrcSyno)
            {
                return DownloadSynoToLocal(sources, destinationDir, isMove, conflictMode, token, reportProgress);
            }
            return TransferMixedCrossNas(sources, destinationDir, isMove, conflictMode, token, reportProgress);
        }

        private OperationResult TransferSynoToSameSyno(
            string qcid,
            List<string> sources,
            string destRemote,
            bool isMove,
            string conflictMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            string opName = isMove ? "move" : "copy";
            SynologySession session = RequireSession(qcid);

            List<string> remoteSources = new List<string>();
            for (int i = 0; i < sources.Count; i++)
            {
                string sq, sr;
                if (TryParsePath(sources[i], out sq, out sr) && sr != "/" && !IsShareLevelPath(sr))
                {
                    remoteSources.Add(sr);
                }
                else
                {
                    result.errors.Add("공유 폴더 루트는 복사/이동할 수 없습니다: " + sources[i]);
                }
            }

            if (remoteSources.Count == 0)
            {
                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = "처리할 항목 없음",
                    speedText = "완료",
                    completed = 0,
                    total = sources.Count,
                    percent = 100,
                    done = true,
                    cancelled = false
                });
                return result;
            }

            // Handle conflictMode == "skip" by filtering existing names
            HashSet<string> existing = GetRemoteChildNames(session, destRemote);
            List<string> toProcess = new List<string>();
            for (int i = 0; i < remoteSources.Count; i++)
            {
                string name = GetRemoteName(remoteSources[i]);
                if (conflictMode == "skip" && existing.Contains(name))
                {
                    continue;
                }
                toProcess.Add(remoteSources[i]);
            }

            if (toProcess.Count == 0)
            {
                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = "모든 충돌 항목을 건너뛰었습니다.",
                    speedText = "완료",
                    completed = 0,
                    total = remoteSources.Count,
                    percent = 100,
                    done = true,
                    cancelled = false
                });
                return result;
            }

            string overwriteFlag = conflictMode == "overwrite" ? "true" : "false";

            // For conflictMode == "rename", process conflicting items individually if needed; otherwise batch via CopyMove v3
            if (conflictMode == "rename")
            {
                int doneCount = 0;
                for (int i = 0; i < toProcess.Count; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        result.cancelled = true;
                        break;
                    }
                    string srcRemote = toProcess[i];
                    string origName = GetRemoteName(srcRemote);
                    bool hasConflict = existing.Contains(origName);
                    try
                    {
                        if (!hasConflict)
                        {
                            RunServerCopyMoveTask(session, new List<string> { srcRemote }, destRemote, isMove, "false", token,
                                delegate(double frac)
                                {
                                    reportProgress(new ProgressPayload
                                    {
                                        operation = opName,
                                        detail = origName + " → " + BuildVirtualPath(qcid, destRemote),
                                        speedText = "NAS 내부 처리",
                                        completed = doneCount,
                                        total = toProcess.Count,
                                        percent = Math.Min(99.0, ((doneCount + frac) * 100.0) / toProcess.Count),
                                        done = false,
                                        cancelled = false
                                    });
                                });
                            existing.Add(origName);
                        }
                        else
                        {
                            // Copy/Move into a unique temp subfolder on NAS, rename, then move up
                            string newName = GetUniqueRemoteName(existing, origName);
                            string tempSub = ".__dp_tmp_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                            CreateFolder(BuildVirtualPath(qcid, destRemote), tempSub);
                            string tempFolderRemote = CombineRemotePath(destRemote, tempSub);
                            try
                            {
                                RunServerCopyMoveTask(session, new List<string> { srcRemote }, tempFolderRemote, isMove, "true", token, null);
                                string movedPath = CombineRemotePath(tempFolderRemote, origName);
                                RenameItem(BuildVirtualPath(qcid, movedPath), newName);
                                string renamedPath = CombineRemotePath(tempFolderRemote, newName);
                                RunServerCopyMoveTask(session, new List<string> { renamedPath }, destRemote, true, "false", token, null);
                                existing.Add(newName);
                            }
                            finally
                            {
                                try { DeleteRemotePathsAsyncTask(session, new List<string> { tempFolderRemote }, CancellationToken.None, null); } catch { }
                            }
                        }
                        doneCount++;
                        result.processed++;
                    }
                    catch (OperationCanceledException)
                    {
                        result.cancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        result.errors.Add(origName + ": " + ex.Message);
                    }
                }
            }
            else
            {
                try
                {
                    RunServerCopyMoveTask(session, toProcess, destRemote, isMove, overwriteFlag, token,
                        delegate(double frac)
                        {
                            reportProgress(new ProgressPayload
                            {
                                operation = opName,
                                detail = string.Format("NAS 내부 {0} ({1}개 항목) → {2}", isMove ? "이동" : "복사", toProcess.Count, destRemote),
                                speedText = "NAS 내부 처리",
                                completed = (int)Math.Floor(frac * toProcess.Count),
                                total = toProcess.Count,
                                percent = Math.Min(99.0, frac * 100.0),
                                done = false,
                                cancelled = false
                            });
                        });
                    result.processed = toProcess.Count;
                }
                catch (OperationCanceledException)
                {
                    result.cancelled = true;
                }
                catch (Exception ex)
                {
                    result.errors.Add(ex.Message);
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = result.processed + "개 항목 " + (isMove ? "이동" : "복사") + " 완료",
                speedText = result.cancelled ? "중단됨" : "완료",
                completed = result.processed,
                total = toProcess.Count,
                percent = result.cancelled ? 0 : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private void RunServerCopyMoveTask(
            SynologySession session,
            List<string> remotePaths,
            string destRemote,
            bool isMove,
            string overwriteFlag,
            CancellationToken token,
            Action<double> onFraction)
        {
            Dictionary<string, string> p = new Dictionary<string, string>
            {
                { "path", EncodeJsonStringArray(remotePaths) },
                { "dest_folder_path", destRemote },
                { "overwrite", overwriteFlag },
                { "remove_src", isMove ? "true" : "false" }
            };
            Dictionary<string, object> startData = CallApi(session, "SYNO.FileStation.CopyMove", 3, "start", p, true, 30000);
            string taskId = GetDictString(startData, "taskid");
            if (string.IsNullOrEmpty(taskId))
                throw new IOException("시놀로지 복사/이동 작업을 시작하지 못했습니다.");

            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    try
                    {
                        CallApi(session, "SYNO.FileStation.CopyMove", 3, "stop",
                            new Dictionary<string, string> { { "taskid", taskId } }, true, 10000);
                    }
                    catch { }
                    throw new OperationCanceledException();
                }

                Dictionary<string, object> st = CallApi(session, "SYNO.FileStation.CopyMove", 3, "status",
                    new Dictionary<string, string> { { "taskid", taskId } }, false, 20000);

                double prog = GetDictDouble(st, "progress");
                if (onFraction != null) onFraction(prog);

                if (GetDictBool(st, "finished"))
                {
                    return;
                }
                Thread.Sleep(350);
            }
        }

        private OperationResult UploadLocalToSyno(
            string qcid,
            List<string> localSources,
            string destRemote,
            bool isMove,
            string conflictMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            string opName = isMove ? "move" : "copy";
            SynologySession session = RequireSession(qcid);

            // Pre-scan local sources
            long totalBytes = 0;
            int totalFiles = 0;
            ScanLocalSources(localSources, token, ref totalBytes, ref totalFiles);
            int displayTotal = totalFiles > 0 ? totalFiles : localSources.Count;

            long transferredBytes = 0;
            int completedFiles = 0;
            Stopwatch sw = Stopwatch.StartNew();
            long lastReportMs = -1000;

            HashSet<string> existingTop = GetRemoteChildNames(session, destRemote);

            for (int i = 0; i < localSources.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }

                string src = localSources[i];
                string itemName = Path.GetFileName(src.TrimEnd('\\'));
                if (string.IsNullOrEmpty(itemName)) continue;

                try
                {
                    if (File.Exists(src))
                    {
                        string targetName = itemName;
                        string overwriteParam = "true";
                        if (existingTop.Contains(targetName))
                        {
                            if (conflictMode == "skip")
                            {
                                completedFiles++;
                                transferredBytes += new FileInfo(src).Length;
                                continue;
                            }
                            else if (conflictMode == "rename")
                            {
                                targetName = GetUniqueRemoteName(existingTop, itemName);
                                overwriteParam = "false";
                            }
                        }

                        UploadSingleFile(session, src, destRemote, targetName, overwriteParam, token, delegate(long delta)
                        {
                            transferredBytes += delta;
                            long now = sw.ElapsedMilliseconds;
                            if (now - lastReportMs >= 120)
                            {
                                lastReportMs = now;
                                double pct = totalBytes > 0 ? Math.Min(99.5, (transferredBytes * 100.0) / totalBytes) : ((completedFiles * 100.0) / displayTotal);
                                reportProgress(new ProgressPayload
                                {
                                    operation = opName,
                                    detail = "업로드: " + targetName + " → " + BuildVirtualPath(qcid, destRemote),
                                    speedText = FormatTransferSpeed(transferredBytes, sw.Elapsed.TotalSeconds),
                                    completed = completedFiles,
                                    total = displayTotal,
                                    percent = pct,
                                    done = false,
                                    cancelled = false
                                });
                            }
                        });

                        existingTop.Add(targetName);
                        completedFiles++;
                        result.processed++;

                        if (isMove)
                        {
                            try { File.Delete(src); }
                            catch (Exception ex) { result.errors.Add(itemName + " 원본 삭제 실패: " + ex.Message); }
                        }
                    }
                    else if (Directory.Exists(src))
                    {
                        string targetFolderName = itemName;
                        if (existingTop.Contains(targetFolderName))
                        {
                            if (conflictMode == "skip")
                            {
                                continue;
                            }
                            else if (conflictMode == "rename")
                            {
                                targetFolderName = GetUniqueRemoteName(existingTop, itemName);
                            }
                        }

                        string targetRemoteFolder = CombineRemotePath(destRemote, targetFolderName);
                        if (!existingTop.Contains(targetFolderName))
                        {
                            CreateFolder(BuildVirtualPath(qcid, destRemote), targetFolderName);
                            existingTop.Add(targetFolderName);
                        }

                        bool folderHadError = false;
                        UploadDirectoryRecursive(
                            session,
                            qcid,
                            src,
                            targetRemoteFolder,
                            conflictMode,
                            token,
                            delegate(string currentName, long delta, bool fileDone)
                            {
                                transferredBytes += delta;
                                if (fileDone) completedFiles++;
                                long now = sw.ElapsedMilliseconds;
                                if (fileDone || now - lastReportMs >= 120)
                                {
                                    lastReportMs = now;
                                    double pct = totalBytes > 0 ? Math.Min(99.5, (transferredBytes * 100.0) / totalBytes) : ((completedFiles * 100.0) / displayTotal);
                                    reportProgress(new ProgressPayload
                                    {
                                        operation = opName,
                                        detail = "업로드: " + currentName,
                                        speedText = FormatTransferSpeed(transferredBytes, sw.Elapsed.TotalSeconds),
                                        completed = completedFiles,
                                        total = displayTotal,
                                        percent = pct,
                                        done = false,
                                        cancelled = false
                                    });
                                }
                            },
                            result.errors,
                            ref folderHadError);

                        if (token.IsCancellationRequested)
                        {
                            result.cancelled = true;
                            break;
                        }

                        result.processed++;
                        if (isMove && !folderHadError)
                        {
                            try { Directory.Delete(src, true); }
                            catch (Exception ex) { result.errors.Add(itemName + " 원본 폴더 삭제 실패: " + ex.Message); }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    result.cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    result.errors.Add(itemName + ": " + ex.Message);
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = result.processed + "개 항목 업로드 완료",
                speedText = result.cancelled ? "중단됨" : FormatTransferSpeed(transferredBytes, sw.Elapsed.TotalSeconds),
                completed = completedFiles,
                total = displayTotal,
                percent = result.cancelled ? (totalBytes > 0 ? (transferredBytes * 100.0 / totalBytes) : 0) : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private void UploadDirectoryRecursive(
            SynologySession session,
            string qcid,
            string localDir,
            string remoteDir,
            string conflictMode,
            CancellationToken token,
            Action<string, long, bool> onProgress,
            List<string> errors,
            ref bool hadError)
        {
            HashSet<string> existing = GetRemoteChildNames(session, remoteDir);
            string[] files = Directory.GetFiles(localDir);
            for (int i = 0; i < files.Length; i++)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException();
                string filePath = files[i];
                string fileName = Path.GetFileName(filePath);
                string targetName = fileName;
                string overwriteParam = "true";

                if (existing.Contains(targetName))
                {
                    if (conflictMode == "skip")
                    {
                        onProgress(fileName, new FileInfo(filePath).Length, true);
                        continue;
                    }
                    else if (conflictMode == "rename")
                    {
                        targetName = GetUniqueRemoteName(existing, fileName);
                        overwriteParam = "false";
                    }
                }

                try
                {
                    UploadSingleFile(session, filePath, remoteDir, targetName, overwriteParam, token,
                        delegate(long delta) { onProgress(targetName, delta, false); });
                    existing.Add(targetName);
                    onProgress(targetName, 0, true);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    hadError = true;
                    errors.Add(fileName + ": " + ex.Message);
                }
            }

            string[] dirs = Directory.GetDirectories(localDir);
            for (int i = 0; i < dirs.Length; i++)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException();
                string subLocal = dirs[i];
                string subName = Path.GetFileName(subLocal);
                string subRemote = CombineRemotePath(remoteDir, subName);
                try
                {
                    if (!existing.Contains(subName))
                    {
                        CreateFolder(BuildVirtualPath(qcid, remoteDir), subName);
                        existing.Add(subName);
                    }
                    UploadDirectoryRecursive(session, qcid, subLocal, subRemote, conflictMode, token, onProgress, errors, ref hadError);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    hadError = true;
                    errors.Add(subName + ": " + ex.Message);
                }
            }
        }

        private void UploadSingleFile(
            SynologySession session,
            string localFilePath,
            string remoteFolderPath,
            string targetFileName,
            string overwriteParam,
            CancellationToken token,
            Action<long> onBytesSent)
        {
            RegisterAllowedHost(session.BaseUrl);
            string boundary = "----DualPaneSynoBoundary" + Guid.NewGuid().ToString("N");
            StringBuilder headerSb = new StringBuilder();

            // Synology FileStation Upload v2 requires all form fields BEFORE the file part
            AppendFormField(headerSb, boundary, "api", "SYNO.FileStation.Upload");
            AppendFormField(headerSb, boundary, "version", "2");
            AppendFormField(headerSb, boundary, "method", "upload");
            AppendFormField(headerSb, boundary, "path", remoteFolderPath);
            AppendFormField(headerSb, boundary, "create_parents", "true");
            AppendFormField(headerSb, boundary, "overwrite", overwriteParam);

            string safeFilename = (targetFileName ?? Path.GetFileName(localFilePath)).Replace("\"", "_");
            headerSb.Append("--").Append(boundary).Append("\r\n");
            headerSb.Append("Content-Disposition: form-data; name=\"file\"; filename=\"").Append(safeFilename).Append("\"\r\n");
            headerSb.Append("Content-Type: application/octet-stream\r\n\r\n");

            byte[] headerBytes = Encoding.UTF8.GetBytes(headerSb.ToString());
            byte[] footerBytes = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");

            FileInfo fi = new FileInfo(localFilePath);
            long totalLen = headerBytes.Length + fi.Length + footerBytes.Length;

            string url = session.BaseUrl.TrimEnd('/') +
                "/webapi/entry.cgi?api=SYNO.FileStation.Upload&version=2&method=upload";
            if (!string.IsNullOrWhiteSpace(session.SynoToken))
            {
                url += "&SynoToken=" + Uri.EscapeDataString(session.SynoToken);
            }

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "multipart/form-data; boundary=" + boundary;
            req.ContentLength = totalLen;
            req.AllowWriteStreamBuffering = false;
            req.SendChunked = false;
            req.Timeout = Timeout.Infinite;
            req.ReadWriteTimeout = 120000;
            req.Headers.Add("Cookie", session.CookieHeader);
            if (!string.IsNullOrWhiteSpace(session.SynoToken))
            {
                req.Headers.Add("X-SYNO-TOKEN", session.SynoToken);
            }
            req.UserAgent = "Mozilla/5.0 DualPaneFinder";

            CancellationTokenRegistration cancelReg = token.Register(delegate()
            {
                try { req.Abort(); } catch { }
            });

            try
            {
                using (Stream reqStream = req.GetRequestStream())
                {
                    reqStream.Write(headerBytes, 0, headerBytes.Length);
                    using (FileStream fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        byte[] buf = new byte[65536];
                        int read;
                        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (token.IsCancellationRequested)
                            {
                                try { req.Abort(); } catch { }
                                throw new OperationCanceledException();
                            }
                            reqStream.Write(buf, 0, read);
                            if (onBytesSent != null) onBytesSent(read);
                        }
                    }
                    reqStream.Write(footerBytes, 0, footerBytes.Length);
                }

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                {
                    string body = sr.ReadToEnd();
                    Dictionary<string, object> dict = _json.Deserialize<Dictionary<string, object>>(body);
                    if (dict == null || !GetDictBool(dict, "success"))
                    {
                        int code = ExtractErrorCode(dict);
                        if (code == 105 || code == 106 || code == 107 || code == 119)
                        {
                            Disconnect(session.QuickConnectId);
                            throw new SynologyAuthExpiredException(session.QuickConnectId, "시놀로지 세션이 만료되었습니다. 다시 로그인해 주세요.");
                        }
                        throw new IOException(FormatSynologyError("SYNO.FileStation.Upload", code));
                    }
                }
            }
            catch (WebException wex)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException();
                throw new IOException("업로드 실패: " + wex.Message, wex);
            }
            finally
            {
                cancelReg.Dispose();
            }
        }

        private static void AppendFormField(StringBuilder sb, string boundary, string name, string value)
        {
            sb.Append("--").Append(boundary).Append("\r\n");
            sb.Append("Content-Disposition: form-data; name=\"").Append(name).Append("\"\r\n\r\n");
            sb.Append(value ?? "").Append("\r\n");
        }

        private OperationResult DownloadSynoToLocal(
            List<string> sources,
            string localDestDir,
            bool isMove,
            string conflictMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            string opName = isMove ? "move" : "copy";

            if (!Directory.Exists(localDestDir))
                throw new DirectoryNotFoundException("대상 로컬 폴더를 찾을 수 없습니다: " + localDestDir);

            // Pre-scan remote sources to collect files and total bytes
            List<KeyValuePair<string, List<RemoteFileSpec>>> plan = new List<KeyValuePair<string, List<RemoteFileSpec>>>();
            long totalBytes = 0;
            int totalFiles = 0;

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = "시놀로지 파일 목록 확인 중...",
                speedText = "준비 중",
                completed = 0,
                total = sources.Count,
                percent = 0,
                done = false,
                cancelled = false
            });

            for (int i = 0; i < sources.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }
                string qcid, remotePath;
                if (!TryParsePath(sources[i], out qcid, out remotePath) || remotePath == "/")
                {
                    result.errors.Add("잘못된 시놀로지 경로: " + sources[i]);
                    continue;
                }
                SynologySession session = RequireSession(qcid);
                List<RemoteFileSpec> specs = new List<RemoteFileSpec>();
                try
                {
                    CollectRemoteTree(session, remotePath, "", specs, token, ref totalBytes, ref totalFiles);
                    plan.Add(new KeyValuePair<string, List<RemoteFileSpec>>(sources[i], specs));
                }
                catch (OperationCanceledException)
                {
                    result.cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    result.errors.Add(GetRemoteName(remotePath) + ": " + ex.Message);
                }
            }

            int displayTotal = totalFiles > 0 ? totalFiles : sources.Count;
            long transferredBytes = 0;
            int completedFiles = 0;
            Stopwatch sw = Stopwatch.StartNew();
            long lastReportMs = -1000;

            for (int i = 0; i < plan.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }

                string topVirtual = plan[i].Key;
                string qcid, topRemote;
                TryParsePath(topVirtual, out qcid, out topRemote);
                SynologySession session = RequireSession(qcid);
                List<RemoteFileSpec> specs = plan[i].Value;
                string topName = GetRemoteName(topRemote);

                bool topIsFolder = specs.Count > 0 && specs[0].IsDir && string.IsNullOrEmpty(specs[0].RelativePath);
                string topLocalName = SanitizeFileName(topName);
                string topLocalTarget = Path.Combine(localDestDir, topLocalName);

                if (File.Exists(topLocalTarget) || Directory.Exists(topLocalTarget))
                {
                    if (conflictMode == "skip")
                    {
                        continue;
                    }
                    else if (conflictMode == "rename")
                    {
                        topLocalTarget = GetUniqueLocalPath(localDestDir, topLocalName, topIsFolder);
                        topLocalName = Path.GetFileName(topLocalTarget);
                    }
                }

                bool itemHadError = false;
                if (topIsFolder)
                {
                    try { Directory.CreateDirectory(topLocalTarget); }
                    catch (Exception ex)
                    {
                        result.errors.Add(topName + ": " + ex.Message);
                        continue;
                    }
                }

                for (int j = 0; j < specs.Count; j++)
                {
                    if (token.IsCancellationRequested)
                    {
                        result.cancelled = true;
                        break;
                    }

                    RemoteFileSpec spec = specs[j];
                    string localPath;
                    if (topIsFolder)
                    {
                        localPath = string.IsNullOrEmpty(spec.RelativePath)
                            ? topLocalTarget
                            : Path.Combine(topLocalTarget, spec.RelativePath.Replace('/', '\\'));
                    }
                    else
                    {
                        localPath = topLocalTarget;
                    }

                    if (spec.IsDir)
                    {
                        try { Directory.CreateDirectory(localPath); }
                        catch (Exception ex)
                        {
                            itemHadError = true;
                            result.errors.Add(spec.RemotePath + ": " + ex.Message);
                        }
                        continue;
                    }

                    if (File.Exists(localPath))
                    {
                        if (conflictMode == "skip")
                        {
                            completedFiles++;
                            transferredBytes += spec.SizeBytes;
                            continue;
                        }
                        else if (conflictMode == "rename" && topIsFolder)
                        {
                            localPath = GetUniqueLocalPath(Path.GetDirectoryName(localPath), Path.GetFileName(localPath), false);
                        }
                    }

                    string dispName = GetRemoteName(spec.RemotePath);
                    try
                    {
                        string parentDir = Path.GetDirectoryName(localPath);
                        if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

                        DownloadSingleFile(session, spec.RemotePath, localPath, token, delegate(long delta)
                        {
                            transferredBytes += delta;
                            long now = sw.ElapsedMilliseconds;
                            if (now - lastReportMs >= 120)
                            {
                                lastReportMs = now;
                                double pct = totalBytes > 0 ? Math.Min(99.5, (transferredBytes * 100.0) / totalBytes) : ((completedFiles * 100.0) / displayTotal);
                                reportProgress(new ProgressPayload
                                {
                                    operation = opName,
                                    detail = "다운로드: " + dispName + " → " + localDestDir,
                                    speedText = FormatTransferSpeed(transferredBytes, sw.Elapsed.TotalSeconds),
                                    completed = completedFiles,
                                    total = displayTotal,
                                    percent = pct,
                                    done = false,
                                    cancelled = false
                                });
                            }
                        });
                        completedFiles++;
                    }
                    catch (OperationCanceledException)
                    {
                        result.cancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        itemHadError = true;
                        result.errors.Add(dispName + ": " + ex.Message);
                    }
                }

                if (result.cancelled) break;

                result.processed++;
                if (isMove && !itemHadError && !IsShareLevelPath(topRemote))
                {
                    try
                    {
                        DeleteRemotePathsAsyncTask(session, new List<string> { topRemote }, CancellationToken.None, null);
                    }
                    catch (Exception ex)
                    {
                        result.errors.Add(topName + " 원본 NAS 항목 삭제 실패: " + ex.Message);
                    }
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = result.processed + "개 항목 다운로드 완료",
                speedText = result.cancelled ? "중단됨" : FormatTransferSpeed(transferredBytes, sw.Elapsed.TotalSeconds),
                completed = completedFiles,
                total = displayTotal,
                percent = result.cancelled ? (totalBytes > 0 ? (transferredBytes * 100.0 / totalBytes) : 0) : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private OperationResult TransferMixedCrossNas(
            List<string> sources,
            string destVirtualDir,
            bool isMove,
            string conflictMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "DualPaneFinder", "SynoRelay_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                OperationResult dl = DownloadSynoToLocal(sources, tempRoot, false, "overwrite", token, reportProgress);
                if (dl.cancelled) return dl;

                List<string> staged = new List<string>();
                staged.AddRange(Directory.GetDirectories(tempRoot));
                staged.AddRange(Directory.GetFiles(tempRoot));

                string destQcid, destRemote;
                TryParsePath(destVirtualDir, out destQcid, out destRemote);
                OperationResult ul = UploadLocalToSyno(destQcid, staged, destRemote, false, conflictMode, token, reportProgress);
                ul.errors.InsertRange(0, dl.errors);

                if (isMove && !ul.cancelled && ul.errors.Count == 0)
                {
                    DeleteItems(sources, CancellationToken.None, delegate(ProgressPayload p) { });
                }
                return ul;
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        private void DownloadSingleFile(
            SynologySession session,
            string remoteFilePath,
            string localTargetPath,
            CancellationToken token,
            Action<long> onBytesReceived)
        {
            RegisterAllowedHost(session.BaseUrl);
            string url = session.BaseUrl.TrimEnd('/') +
                "/webapi/entry.cgi?api=SYNO.FileStation.Download&version=2&method=download&mode=download&path=" +
                Uri.EscapeDataString(EncodeJsonStringArray(new List<string> { remoteFilePath }));
            if (!string.IsNullOrWhiteSpace(session.SynoToken))
            {
                url += "&SynoToken=" + Uri.EscapeDataString(session.SynoToken);
            }

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 120000;
            req.Headers.Add("Cookie", session.CookieHeader);
            if (!string.IsNullOrWhiteSpace(session.SynoToken))
            {
                req.Headers.Add("X-SYNO-TOKEN", session.SynoToken);
            }
            req.UserAgent = "Mozilla/5.0 DualPaneFinder";

            CancellationTokenRegistration cancelReg = token.Register(delegate()
            {
                try { req.Abort(); } catch { }
            });

            string partPath = localTargetPath + ".__dp_part";
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream respStream = resp.GetResponseStream())
                {
                    using (FileStream fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buf = new byte[65536];
                        int read;
                        while ((read = respStream.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (token.IsCancellationRequested)
                            {
                                throw new OperationCanceledException();
                            }
                            fs.Write(buf, 0, read);
                            if (onBytesReceived != null) onBytesReceived(read);
                        }
                    }
                }

                if (File.Exists(localTargetPath)) File.Delete(localTargetPath);
                File.Move(partPath, localTargetPath);
            }
            catch (WebException wex)
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                if (token.IsCancellationRequested) throw new OperationCanceledException();
                throw new IOException("다운로드 실패: " + wex.Message, wex);
            }
            catch
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                throw;
            }
            finally
            {
                cancelReg.Dispose();
            }
        }

        private void CollectRemoteTree(
            SynologySession session,
            string remotePath,
            string relativePrefix,
            List<RemoteFileSpec> acc,
            CancellationToken token,
            ref long totalBytes,
            ref int totalFiles)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException();

            Dictionary<string, string> infoParams = new Dictionary<string, string>
            {
                { "path", EncodeJsonStringArray(new List<string> { remotePath }) },
                { "additional", "[\"size\"]" }
            };
            Dictionary<string, object> infoData = CallApi(session, "SYNO.FileStation.List", 2, "getinfo", infoParams, false, 20000);
            IEnumerable files = infoData != null && infoData.ContainsKey("files") ? (infoData["files"] as IEnumerable) : null;
            Dictionary<string, object> info = null;
            if (files != null)
            {
                foreach (object o in files)
                {
                    info = o as Dictionary<string, object>;
                    if (info != null) break;
                }
            }
            if (info == null) throw new FileNotFoundException("원격 항목을 찾을 수 없습니다: " + remotePath);

            bool isDir = GetDictBool(info, "isdir");
            long size = 0;
            Dictionary<string, object> add = info.ContainsKey("additional") ? (info["additional"] as Dictionary<string, object>) : null;
            if (add != null) size = GetDictLong(add, "size");

            if (!isDir)
            {
                acc.Add(new RemoteFileSpec
                {
                    RemotePath = remotePath,
                    RelativePath = relativePrefix,
                    SizeBytes = size,
                    IsDir = false
                });
                totalBytes += size;
                totalFiles++;
                return;
            }

            acc.Add(new RemoteFileSpec
            {
                RemotePath = remotePath,
                RelativePath = relativePrefix,
                SizeBytes = 0,
                IsDir = true
            });

            CollectRemoteChildren(session, remotePath, relativePrefix, acc, token, ref totalBytes, ref totalFiles);
        }

        private void CollectRemoteChildren(
            SynologySession session,
            string remoteDir,
            string relativePrefix,
            List<RemoteFileSpec> acc,
            CancellationToken token,
            ref long totalBytes,
            ref int totalFiles)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException();
            Dictionary<string, string> p = new Dictionary<string, string>
            {
                { "folder_path", remoteDir },
                { "additional", "[\"size\"]" },
                { "limit", "0" }
            };
            Dictionary<string, object> data = CallApi(session, "SYNO.FileStation.List", 2, "list", p, false, 30000);
            IEnumerable items = data != null && data.ContainsKey("files") ? (data["files"] as IEnumerable) : null;
            if (items == null) return;

            foreach (object o in items)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException();
                Dictionary<string, object> item = o as Dictionary<string, object>;
                if (item == null) continue;
                string name = GetDictString(item, "name");
                string path = GetDictString(item, "path");
                bool isDir = GetDictBool(item, "isdir");
                string rel = string.IsNullOrEmpty(relativePrefix) ? SanitizeFileName(name) : (relativePrefix + "/" + SanitizeFileName(name));

                if (isDir)
                {
                    acc.Add(new RemoteFileSpec { RemotePath = path, RelativePath = rel, SizeBytes = 0, IsDir = true });
                    CollectRemoteChildren(session, path, rel, acc, token, ref totalBytes, ref totalFiles);
                }
                else
                {
                    long sz = 0;
                    Dictionary<string, object> add = item.ContainsKey("additional") ? (item["additional"] as Dictionary<string, object>) : null;
                    if (add != null) sz = GetDictLong(add, "size");
                    acc.Add(new RemoteFileSpec { RemotePath = path, RelativePath = rel, SizeBytes = sz, IsDir = false });
                    totalBytes += sz;
                    totalFiles++;
                }
            }
        }

        private HashSet<string> GetRemoteChildNames(SynologySession session, string remoteDir)
        {
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Dictionary<string, string> p = new Dictionary<string, string>
                {
                    { "folder_path", remoteDir },
                    { "limit", "0" }
                };
                Dictionary<string, object> data = CallApi(session, "SYNO.FileStation.List", 2, "list", p, false, 20000);
                IEnumerable items = data != null && data.ContainsKey("files") ? (data["files"] as IEnumerable) : null;
                if (items != null)
                {
                    foreach (object o in items)
                    {
                        Dictionary<string, object> item = o as Dictionary<string, object>;
                        if (item == null) continue;
                        string n = GetDictString(item, "name");
                        if (!string.IsNullOrEmpty(n)) set.Add(n);
                    }
                }
            }
            catch { }
            return set;
        }

        private static string GetUniqueRemoteName(HashSet<string> existing, string origName)
        {
            string baseName = Path.GetFileNameWithoutExtension(origName);
            string ext = Path.GetExtension(origName);
            if (string.IsNullOrEmpty(baseName))
            {
                baseName = origName;
                ext = "";
            }
            int idx = 1;
            while (idx < 10000)
            {
                string candidate = string.Format("{0} ({1}){2}", baseName, idx, ext);
                if (!existing.Contains(candidate)) return candidate;
                idx++;
            }
            return baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext;
        }

        private static string GetUniqueLocalPath(string dir, string name, bool isFolder)
        {
            string baseName = isFolder ? name : Path.GetFileNameWithoutExtension(name);
            string ext = isFolder ? "" : Path.GetExtension(name);
            int idx = 1;
            while (idx < 10000)
            {
                string cand = Path.Combine(dir, string.Format("{0} ({1}){2}", baseName, idx, ext));
                if (!File.Exists(cand) && !Directory.Exists(cand)) return cand;
                idx++;
            }
            return Path.Combine(dir, baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }

        private static void ScanLocalSources(List<string> sources, CancellationToken token, ref long totalBytes, ref int totalFiles)
        {
            for (int i = 0; i < sources.Count; i++)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException();
                string p = sources[i];
                if (File.Exists(p))
                {
                    try { totalBytes += new FileInfo(p).Length; } catch { }
                    totalFiles++;
                }
                else if (Directory.Exists(p))
                {
                    Stack<string> stack = new Stack<string>();
                    stack.Push(p);
                    while (stack.Count > 0)
                    {
                        if (token.IsCancellationRequested) throw new OperationCanceledException();
                        string cur = stack.Pop();
                        try
                        {
                            string[] files = Directory.GetFiles(cur);
                            for (int f = 0; f < files.Length; f++)
                            {
                                try { totalBytes += new FileInfo(files[f]).Length; } catch { }
                                totalFiles++;
                            }
                            string[] dirs = Directory.GetDirectories(cur);
                            for (int d = 0; d < dirs.Length; d++) stack.Push(dirs[d]);
                        }
                        catch { }
                    }
                }
            }
        }

        private static string FormatTransferSpeed(long bytes, double elapsedSeconds)
        {
            if (bytes <= 0 || elapsedSeconds <= 0.05) return "";
            double bps = bytes / elapsedSeconds;
            if (bps >= 1024.0 * 1024.0 * 1024.0) return string.Format("{0:0.0} GB/s", bps / (1024.0 * 1024.0 * 1024.0));
            if (bps >= 1024.0 * 1024.0) return string.Format("{0:0.0} MB/s", bps / (1024.0 * 1024.0));
            if (bps >= 1024.0) return string.Format("{0:0.0} KB/s", bps / 1024.0);
            return string.Format("{0:0} B/s", bps);
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "item";
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (c == invalid[j]) { bad = true; break; }
                }
                sb.Append(bad ? '_' : c);
            }
            return sb.ToString();
        }

        private static string ComputeShortHash(string input)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
                StringBuilder sb = new StringBuilder(16);
                for (int i = 0; i < 6 && i < bytes.Length; i++)
                {
                    sb.Append(bytes[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        #endregion
    }
}
