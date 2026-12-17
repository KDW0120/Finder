using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DualPaneFinder
{
    public class SynologyLoginForm : Form
    {
        private readonly string _quickConnectId;
        private readonly string _alias;
        private readonly bool _forceRelogin;
        private readonly JavaScriptSerializer _json;

        private WebView2 _webView;
        private Label _statusLabel;
        private Button _btnVerifyNow;
        private Button _btnResetSession;
        private Button _btnCancel;
        private System.Windows.Forms.Timer _pollTimer;

        private string _capturedSynoToken = "";
        private string _capturedUser = "";
        private string _lastTestedFingerprint = "";
        private bool _verifying = false;
        private bool _completed = false;

        public SynologySession ResultSession { get; private set; }

        public SynologyLoginForm(string quickConnectId, string alias, bool forceRelogin)
        {
            _quickConnectId = SynologyService.SanitizeQuickConnectId(quickConnectId);
            _alias = string.IsNullOrWhiteSpace(alias) ? _quickConnectId : alias.Trim();
            _forceRelogin = forceRelogin;
            _json = new JavaScriptSerializer();

            Text = "Synology NAS 로그인 — " + _alias + " (" + _quickConnectId + ")";
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(560, 760);
            MinimumSize = new Size(460, 560);
            BackColor = Color.FromArgb(249, 250, 247);

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            BuildLayout();
            Load += OnFormLoad;
            FormClosing += OnFormClosing;
        }

        private void BuildLayout()
        {
            Panel topBar = new Panel();
            topBar.Dock = DockStyle.Top;
            topBar.Height = 76;
            topBar.Padding = new Padding(14, 10, 14, 10);
            topBar.BackColor = Color.FromArgb(239, 243, 238);

            _statusLabel = new Label();
            _statusLabel.Dock = DockStyle.Top;
            _statusLabel.Height = 24;
            _statusLabel.Font = new Font("Malgun Gothic", 9.5f, FontStyle.Bold);
            _statusLabel.ForeColor = Color.FromArgb(0, 101, 44);
            _statusLabel.Text = "QuickConnect(" + _quickConnectId + ")로 연결 중입니다...";

            FlowLayoutPanel btnRow = new FlowLayoutPanel();
            btnRow.Dock = DockStyle.Bottom;
            btnRow.Height = 32;
            btnRow.FlowDirection = FlowDirection.LeftToRight;
            btnRow.WrapContents = false;

            _btnVerifyNow = new Button();
            _btnVerifyNow.Text = "로그인 완료 확인";
            _btnVerifyNow.AutoSize = true;
            _btnVerifyNow.Height = 28;
            _btnVerifyNow.FlatStyle = FlatStyle.Flat;
            _btnVerifyNow.BackColor = Color.FromArgb(0, 101, 44);
            _btnVerifyNow.ForeColor = Color.White;
            _btnVerifyNow.Click += delegate(object s, EventArgs e)
            {
                _lastTestedFingerprint = "";
                TryDetectAndVerifyAsync(true);
            };

            _btnResetSession = new Button();
            _btnResetSession.Text = "세션 초기화 (다시 로그인)";
            _btnResetSession.AutoSize = true;
            _btnResetSession.Height = 28;
            _btnResetSession.FlatStyle = FlatStyle.Flat;
            _btnResetSession.BackColor = Color.White;
            _btnResetSession.ForeColor = Color.FromArgb(40, 48, 44);
            _btnResetSession.Click += delegate(object s, EventArgs e)
            {
                ResetSessionAndReloadAsync();
            };

            _btnCancel = new Button();
            _btnCancel.Text = "취소";
            _btnCancel.AutoSize = true;
            _btnCancel.Height = 28;
            _btnCancel.FlatStyle = FlatStyle.Flat;
            _btnCancel.BackColor = Color.White;
            _btnCancel.ForeColor = Color.FromArgb(90, 96, 92);
            _btnCancel.Click += delegate(object s, EventArgs e)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            btnRow.Controls.Add(_btnVerifyNow);
            btnRow.Controls.Add(_btnResetSession);
            btnRow.Controls.Add(_btnCancel);

            topBar.Controls.Add(_statusLabel);
            topBar.Controls.Add(btnRow);

            _webView = new WebView2();
            _webView.Dock = DockStyle.Fill;
            _webView.DefaultBackgroundColor = Color.White;

            Controls.Add(_webView);
            Controls.Add(topBar);
        }

        private async void OnFormLoad(object sender, EventArgs e)
        {
            try
            {
                string userDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DualPaneFinder",
                    "WebView2_Synology");
                Directory.CreateDirectory(userDataDir);

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await _webView.EnsureCoreWebView2Async(env);

                CoreWebView2 core = _webView.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;

                // Allow self-signed DSM certificates during QuickConnect direct LAN redirect
                core.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
                core.NavigationCompleted += OnNavigationCompleted;
                core.WebResourceResponseReceived += OnWebResourceResponseReceived;
                core.NewWindowRequested += OnNewWindowRequested;

                if (_forceRelogin)
                {
                    await ClearSynologyCookiesForIdAsync();
                }

                string targetUrl = "https://" + _quickConnectId + ".quickconnect.to/";
                SetStatus("QuickConnect로 연결 중... 로그인 및 Secure SignIn 승인을 완료하세요.");
                core.Navigate(targetUrl);

                _pollTimer = new System.Windows.Forms.Timer();
                _pollTimer.Interval = 1200;
                _pollTimer.Tick += delegate(object s, EventArgs args)
                {
                    TryDetectAndVerifyAsync(false);
                };
                _pollTimer.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "시놀로지 로그인 창을 초기화하지 못했습니다.\n\n" + ex.Message,
                    "Synology 로그인 오류",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_pollTimer != null)
            {
                try
                {
                    _pollTimer.Stop();
                    _pollTimer.Dispose();
                }
                catch { }
                _pollTimer = null;
            }
        }

        private void OnServerCertificateErrorDetected(object sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
        {
            try
            {
                // DSM local/direct redirect commonly uses self-signed Synology certificates
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            }
            catch { }
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(e.Uri))
                {
                    e.Handled = true;
                    _webView.CoreWebView2.Navigate(e.Uri);
                }
            }
            catch { }
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (_completed || IsDisposed) return;
            try
            {
                string cur = _webView.Source != null ? _webView.Source.AbsoluteUri : "";
                if (!string.IsNullOrEmpty(cur))
                {
                    SetStatus("DSM 로그인 및 Secure SignIn 승인을 완료하면 자동으로 연결됩니다.");
                }
                TryDetectAndVerifyAsync(false);
            }
            catch { }
        }

        private void OnWebResourceResponseReceived(object sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            if (_completed || IsDisposed) return;
            try
            {
                // Capture X-SYNO-TOKEN sent by DSM web UI after login
                if (e.Request != null && e.Request.Headers != null)
                {
                    foreach (KeyValuePair<string, string> h in e.Request.Headers)
                    {
                        if (string.Equals(h.Key, "X-SYNO-TOKEN", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(h.Value))
                        {
                            _capturedSynoToken = h.Value.Trim();
                        }
                    }
                }

                string url = e.Request != null ? (e.Request.Uri ?? "") : "";
                if (url.IndexOf("auth.cgi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    url.IndexOf("login.cgi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    url.IndexOf("SYNO.API.Auth", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    ReadTokenFromResponseAsync(e.Response);
                }
            }
            catch { }
        }

        private async void ReadTokenFromResponseAsync(CoreWebView2WebResourceResponseView response)
        {
            if (response == null || _completed || IsDisposed) return;
            try
            {
                if (response.StatusCode != 200) return;
                using (Stream st = await response.GetContentAsync())
                {
                    if (st == null) return;
                    using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                    {
                        string text = await sr.ReadToEndAsync();
                        if (string.IsNullOrWhiteSpace(text) || text.Length > 65536) return;
                        Dictionary<string, object> obj = _json.Deserialize<Dictionary<string, object>>(text);
                        if (obj == null) return;

                        string tok = GetStr(obj, "SynoToken");
                        if (string.IsNullOrWhiteSpace(tok)) tok = GetStr(obj, "synotoken");
                        if (string.IsNullOrWhiteSpace(tok) && obj.ContainsKey("data"))
                        {
                            Dictionary<string, object> data = obj["data"] as Dictionary<string, object>;
                            if (data != null)
                            {
                                tok = GetStr(data, "synotoken");
                                if (string.IsNullOrWhiteSpace(tok)) tok = GetStr(data, "SynoToken");
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(tok))
                        {
                            _capturedSynoToken = tok.Trim();
                        }
                    }
                }
            }
            catch { }
        }

        private async void ResetSessionAndReloadAsync()
        {
            if (IsDisposed || _webView == null || _webView.CoreWebView2 == null) return;
            try
            {
                _capturedSynoToken = "";
                _capturedUser = "";
                _lastTestedFingerprint = "";
                await ClearSynologyCookiesForIdAsync();
                SetStatus("세션을 초기화했습니다. QuickConnect로 다시 연결합니다...");
                _webView.CoreWebView2.Navigate("https://" + _quickConnectId + ".quickconnect.to/");
            }
            catch (Exception ex)
            {
                SetStatus("세션 초기화 실패: " + ex.Message);
            }
        }

        private async Task ClearSynologyCookiesForIdAsync()
        {
            try
            {
                CoreWebView2CookieManager mgr = _webView.CoreWebView2.CookieManager;
                List<CoreWebView2Cookie> all = await mgr.GetCookiesAsync("");
                if (all == null) return;
                string curHost = "";
                try
                {
                    if (_webView.Source != null) curHost = _webView.Source.Host;
                }
                catch { }

                for (int i = 0; i < all.Count; i++)
                {
                    CoreWebView2Cookie c = all[i];
                    if (c == null) continue;
                    // Clear session cookie "id" on matching QuickConnect or current NAS host (preserve unrelated domains)
                    bool match =
                        (!string.IsNullOrEmpty(curHost) && c.Domain.IndexOf(curHost, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        c.Domain.IndexOf(_quickConnectId, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (match && string.Equals(c.Name, "id", StringComparison.OrdinalIgnoreCase))
                    {
                        mgr.DeleteCookie(c);
                    }
                }
            }
            catch { }
        }

        private async void TryDetectAndVerifyAsync(bool manualTrigger)
        {
            if (_completed || _verifying || IsDisposed || _webView == null || _webView.CoreWebView2 == null)
                return;

            Uri src = _webView.Source;
            if (src == null || (src.Scheme != "http" && src.Scheme != "https"))
                return;

            // Skip generic global QuickConnect resolver host
            if (string.Equals(src.Host, "global.quickconnect.to", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(src.Host, "global.quickconnect.cn", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(src.Host, "quickconnect.to", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(src.Host, "quickconnect.cn", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _verifying = true;
            try
            {
                string origin = src.GetLeftPart(UriPartial.Authority);
                List<CoreWebView2Cookie> cookies = await _webView.CoreWebView2.CookieManager.GetCookiesAsync(origin);
                if (cookies == null || cookies.Count == 0)
                {
                    if (manualTrigger) SetStatus("아직 로그인 세션 쿠키가 확인되지 않았습니다. 로그인을 먼저 완료하세요.");
                    return;
                }

                string sidValue = "";
                List<string> cookiePairs = new List<string>();
                for (int i = 0; i < cookies.Count; i++)
                {
                    CoreWebView2Cookie c = cookies[i];
                    if (c == null || string.IsNullOrEmpty(c.Name)) continue;
                    cookiePairs.Add(c.Name + "=" + c.Value);
                    if (string.Equals(c.Name, "id", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.Value))
                    {
                        sidValue = c.Value;
                    }
                }

                if (string.IsNullOrWhiteSpace(sidValue))
                {
                    if (manualTrigger) SetStatus("아직 DSM 로그인이 완료되지 않았습니다. Secure SignIn 승인을 확인해 주세요.");
                    return;
                }

                // Also try reading SynoToken and username from DSM JS context
                try
                {
                    string js =
                        "(function(){" +
                        "var t=''; var u='';" +
                        "try{ if(window.SYNO&&window.SYNO.SDS&&window.SYNO.SDS.Session){" +
                        "  if(window.SYNO.SDS.Session.SynoToken) t=String(window.SYNO.SDS.Session.SynoToken);" +
                        "  if(window.SYNO.SDS.Session.user) u=String(window.SYNO.SDS.Session.user);" +
                        "} }catch(e){}" +
                        "try{ if(!t&&window._S&&window._S.SynoToken) t=String(window._S.SynoToken); }catch(e){}" +
                        "return JSON.stringify({token:t,user:u});" +
                        "})();";
                    string jsRes = await _webView.CoreWebView2.ExecuteScriptAsync(js);
                    if (!string.IsNullOrWhiteSpace(jsRes) && jsRes != "null")
                    {
                        string innerJson = _json.Deserialize<string>(jsRes);
                        if (!string.IsNullOrWhiteSpace(innerJson))
                        {
                            Dictionary<string, object> parsed = _json.Deserialize<Dictionary<string, object>>(innerJson);
                            string jsTok = GetStr(parsed, "token");
                            string jsUser = GetStr(parsed, "user");
                            if (!string.IsNullOrWhiteSpace(jsTok)) _capturedSynoToken = jsTok;
                            if (!string.IsNullOrWhiteSpace(jsUser)) _capturedUser = jsUser;
                        }
                    }
                }
                catch { }

                string cookieHeader = string.Join("; ", cookiePairs.ToArray());
                string fingerprint = origin + "|" + sidValue + "|" + _capturedSynoToken;
                if (!manualTrigger && string.Equals(fingerprint, _lastTestedFingerprint, StringComparison.Ordinal))
                {
                    return;
                }
                _lastTestedFingerprint = fingerprint;

                SetStatus("로그인 감지됨 — File Station 연결을 확인하는 중...");

                SynologySession candidate = new SynologySession
                {
                    QuickConnectId = _quickConnectId,
                    Alias = _alias,
                    BaseUrl = origin,
                    SynoToken = _capturedSynoToken,
                    UserName = _capturedUser,
                    CookieHeader = cookieHeader,
                    ConnectedAtUtc = DateTime.UtcNow
                };

                string verifyError = "";
                bool ok = await Task.Run(delegate()
                {
                    return SynologyService.VerifyAndHydrateSession(candidate, out verifyError);
                });

                if (ok && !IsDisposed)
                {
                    _completed = true;
                    ResultSession = candidate;
                    SetStatus("연결 성공! 탐색기로 이동합니다...");
                    DialogResult = DialogResult.OK;
                    Close();
                }
                else if (manualTrigger && !IsDisposed)
                {
                    SetStatus("연결 확인 실패: " + (string.IsNullOrWhiteSpace(verifyError) ? "DSM 로그인 및 File Station 권한을 확인하세요." : verifyError));
                }
            }
            catch (Exception ex)
            {
                if (manualTrigger && !IsDisposed)
                {
                    SetStatus("세션 확인 오류: " + ex.Message);
                }
            }
            finally
            {
                _verifying = false;
            }
        }

        private void SetStatus(string text)
        {
            if (IsDisposed || _statusLabel == null) return;
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)delegate() { if (!IsDisposed) _statusLabel.Text = text; }); }
                catch { }
            }
            else
            {
                _statusLabel.Text = text;
            }
        }

        private static string GetStr(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return "";
            return Convert.ToString(dict[key]);
        }
    }
}
