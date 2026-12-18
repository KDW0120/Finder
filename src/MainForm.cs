using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DualPaneFinder
{
    public class MainForm : Form
    {
        private WebView2 _webView;
        private readonly FileService _fileService;
        private readonly SynologyService _synologyService;
        private readonly WifiService _wifiService;
        private readonly JavaScriptSerializer _json;
        private readonly Dictionary<string, CancellationTokenSource> _runningJobs = new Dictionary<string, CancellationTokenSource>();
        private readonly object _opLock = new object();
        private volatile bool _isMaximized = true;
        private System.Windows.Forms.Timer _recycleBinTimer;
        private long _lastRbItemCount = -1;
        private long _lastRbSizeBytes = -1;
        private int _rbChecking = 0;

        private readonly object _watchLock = new object();
        private readonly Dictionary<string, FileSystemWatcher> _paneWatchers =
            new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _paneWatchedPaths =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, System.Threading.Timer> _paneDebounceTimers =
            new Dictionary<string, System.Threading.Timer>(StringComparer.OrdinalIgnoreCase);

        #region Win32 Frameless Window Interop

        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 0x02;
        private const int SM_CXSIZEFRAME = 32;
        private const int SM_CYSIZEFRAME = 33;
        private const int SM_CXPADDEDBORDER = 92;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NCCALCSIZE_PARAMS
        {
            public RECT rgrc0;
            public RECT rgrc1;
            public RECT rgrc2;
            public IntPtr lppos;
        }

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        #endregion

        public MainForm()
        {
            _fileService = new FileService();
            _synologyService = new SynologyService(_fileService);
            _wifiService = new WifiService();
            _json = new JavaScriptSerializer();
            _json.MaxJsonLength = int.MaxValue;

            Text = "DualPane — 듀얼 파일 탐색기";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1340, 860);
            MinimumSize = new Size(920, 620);
            BackColor = Color.FromArgb(249, 250, 247);
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = FormWindowState.Maximized;

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            _webView = new WebView2();
            _webView.Dock = DockStyle.Fill;
            _webView.DefaultBackgroundColor = Color.FromArgb(249, 250, 247);
            Controls.Add(_webView);

            Load += OnFormLoad;
            Resize += OnFormResize;
            Activated += OnFormActivated;
            FormClosing += OnFormClosing;

            _recycleBinTimer = new System.Windows.Forms.Timer();
            _recycleBinTimer.Interval = 5000;
            _recycleBinTimer.Tick += delegate(object s, EventArgs args)
            {
                if (!IsDisposed && Form.ActiveForm == this)
                {
                    PushRecycleBinStateAsync(false);
                }
            };
            _recycleBinTimer.Start();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                if (WindowState == FormWindowState.Maximized)
                {
                    int pad = GetSystemMetrics(SM_CXPADDEDBORDER);
                    int fx = GetSystemMetrics(SM_CXSIZEFRAME) + pad;
                    int fy = GetSystemMetrics(SM_CYSIZEFRAME) + pad;
                    NCCALCSIZE_PARAMS nc = (NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(NCCALCSIZE_PARAMS));
                    nc.rgrc0.Left += fx;
                    nc.rgrc0.Top += fy;
                    nc.rgrc0.Right -= fx;
                    nc.rgrc0.Bottom -= fy;
                    Marshal.StructureToPtr(nc, m.LParam, false);
                }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private async void OnFormLoad(object sender, EventArgs e)
        {
            try
            {
                string userDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DualPaneFinder",
                    "WebView2");
                Directory.CreateDirectory(userDataDir);

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await _webView.EnsureCoreWebView2Async(env);

                CoreWebView2Settings settings = _webView.CoreWebView2.Settings;
                settings.AreDefaultContextMenusEnabled = false;
                settings.AreDevToolsEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.AreBrowserAcceleratorKeysEnabled = false;
                settings.IsZoomControlEnabled = false;

                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

                string html = ReadEmbeddedResource("DualPaneFinder.index.html");
                _webView.NavigateToString(html);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "WebView2 초기화에 실패했습니다.\nMicrosoft Edge WebView2 런타임이 설치되어 있는지 확인하세요.\n\n상세 오류: " + ex.Message,
                    "DualPane — 오류",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                Close();
            }
        }

        private void OnFormResize(object sender, EventArgs e)
        {
            bool isMax = WindowState == FormWindowState.Maximized;
            _isMaximized = isMax;
            PostEvent("windowState", new Dictionary<string, object>
            {
                { "maximized", isMax }
            });
        }

        private void OnFormActivated(object sender, EventArgs e)
        {
            PushRecycleBinStateAsync(false);
        }

        private void PushRecycleBinStateAsync(bool forcePush)
        {
            if (IsDisposed || _webView == null || _webView.IsDisposed) return;
            if (Interlocked.CompareExchange(ref _rbChecking, 1, 0) != 0) return;

            Task.Run(delegate()
            {
                try
                {
                    Dictionary<string, object> info = _fileService.GetRecycleBinInfo();
                    long count = Convert.ToInt64(info["itemCount"]);
                    long bytes = Convert.ToInt64(info["sizeBytes"]);
                    if (forcePush || count != _lastRbItemCount || bytes != _lastRbSizeBytes)
                    {
                        _lastRbItemCount = count;
                        _lastRbSizeBytes = bytes;
                        PostEvent("recycleBinState", info);
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _rbChecking, 0);
                }
            });
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_recycleBinTimer != null)
            {
                try
                {
                    _recycleBinTimer.Stop();
                    _recycleBinTimer.Dispose();
                }
                catch { }
                _recycleBinTimer = null;
            }
            DisposeAllWatchers();
            CancelAllOperations();
        }

        private static bool IsBareUncHost(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("\\\\")) return false;
            string rest = path.Substring(2).TrimEnd('\\');
            return rest.Length > 0 && rest.IndexOf('\\') < 0;
        }

        private void UpdatePaneWatcher(string paneKey, string rawPath)
        {
            if (IsDisposed || string.IsNullOrEmpty(paneKey)) return;
            string path = string.IsNullOrWhiteSpace(rawPath) ? "" : rawPath.Trim();

            bool watchable = !string.IsNullOrEmpty(path) &&
                !FileService.IsThisPcPath(path) &&
                !SynologyService.IsSynologyPath(path) &&
                !IsBareUncHost(path);

            if (watchable)
            {
                try
                {
                    if (!Directory.Exists(path)) watchable = false;
                }
                catch
                {
                    watchable = false;
                }
            }

            lock (_watchLock)
            {
                string currentPath;
                FileSystemWatcher existing;
                if (watchable &&
                    _paneWatchedPaths.TryGetValue(paneKey, out currentPath) &&
                    string.Equals(currentPath, path, StringComparison.OrdinalIgnoreCase) &&
                    _paneWatchers.TryGetValue(paneKey, out existing) &&
                    existing != null &&
                    existing.EnableRaisingEvents)
                {
                    return;
                }

                DisposePaneWatcherNoLock(paneKey);

                if (!watchable || IsDisposed) return;

                FileSystemWatcher fsw = null;
                try
                {
                    fsw = new FileSystemWatcher();
                    fsw.Path = path;
                    fsw.IncludeSubdirectories = false;
                    fsw.NotifyFilter =
                        NotifyFilters.FileName |
                        NotifyFilters.DirectoryName |
                        NotifyFilters.Size |
                        NotifyFilters.LastWrite |
                        NotifyFilters.Attributes;
                    fsw.InternalBufferSize = 32768;

                    string capturedPane = paneKey;
                    string capturedPath = path;

                    FileSystemEventHandler onChange = delegate(object s, FileSystemEventArgs args)
                    {
                        bool isDelete = args != null && args.ChangeType == WatcherChangeTypes.Deleted;
                        ScheduleWatcherNotify(capturedPane, capturedPath, isDelete);
                    };
                    RenamedEventHandler onRename = delegate(object s, RenamedEventArgs args)
                    {
                        ScheduleWatcherNotify(capturedPane, capturedPath, false);
                    };
                    ErrorEventHandler onError = delegate(object s, ErrorEventArgs args)
                    {
                        lock (_watchLock)
                        {
                            FileSystemWatcher curW;
                            if (_paneWatchers.TryGetValue(capturedPane, out curW) && object.ReferenceEquals(curW, s))
                            {
                                DisposePaneWatcherNoLock(capturedPane);
                            }
                        }
                        ScheduleWatcherNotify(capturedPane, capturedPath, true);
                    };

                    fsw.Created += onChange;
                    fsw.Deleted += onChange;
                    fsw.Changed += onChange;
                    fsw.Renamed += onRename;
                    fsw.Error += onError;
                    fsw.EnableRaisingEvents = true;

                    _paneWatchers[paneKey] = fsw;
                    _paneWatchedPaths[paneKey] = path;
                }
                catch
                {
                    if (fsw != null)
                    {
                        try { fsw.Dispose(); } catch { }
                    }
                }
            }
        }

        private void ScheduleWatcherNotify(string paneKey, string watchedPath, bool checkRecycleBin)
        {
            if (IsDisposed) return;
            int delayMs = 250;
            lock (_opLock)
            {
                if (_runningJobs.Count > 0) delayMs = 800;
            }

            lock (_watchLock)
            {
                System.Threading.Timer oldTimer;
                if (_paneDebounceTimers.TryGetValue(paneKey, out oldTimer) && oldTimer != null)
                {
                    try { oldTimer.Dispose(); } catch { }
                }

                string capturedPane = paneKey;
                string capturedPath = watchedPath;
                bool capturedCheckRb = checkRecycleBin;

                System.Threading.Timer timer = new System.Threading.Timer(delegate(object stateObj)
                {
                    if (IsDisposed) return;
                    bool stillWatching = false;
                    lock (_watchLock)
                    {
                        string cur;
                        if (_paneWatchedPaths.TryGetValue(capturedPane, out cur) &&
                            string.Equals(cur, capturedPath, StringComparison.OrdinalIgnoreCase))
                        {
                            stillWatching = true;
                        }
                        else if (!Directory.Exists(capturedPath))
                        {
                            // Directory itself may have been deleted externally
                            stillWatching = true;
                        }
                    }

                    if (stillWatching)
                    {
                        PostEvent("directoryChanged", new Dictionary<string, object>
                        {
                            { "pane", capturedPane },
                            { "path", capturedPath }
                        });
                    }
                    if (capturedCheckRb)
                    {
                        PushRecycleBinStateAsync(false);
                    }
                }, null, delayMs, Timeout.Infinite);

                _paneDebounceTimers[paneKey] = timer;
            }
        }

        private void ReleaseWatchersForTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            string drivePrefix = "";
            string trimmed = target.Trim();
            if (trimmed.Length >= 1 && char.IsLetter(trimmed[0]) && (trimmed.Length == 1 || trimmed[1] == ':'))
            {
                drivePrefix = char.ToUpperInvariant(trimmed[0]) + ":";
            }

            lock (_watchLock)
            {
                List<string> keys = new List<string>(_paneWatchedPaths.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    string k = keys[i];
                    string wp = _paneWatchedPaths[k];
                    if (string.IsNullOrEmpty(wp)) continue;
                    bool match = false;
                    if (!string.IsNullOrEmpty(drivePrefix))
                    {
                        match = wp.StartsWith(drivePrefix, StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        // ISO path passed instead of drive letter — release all watchers on CD/virtual drives safely
                        match = true;
                    }
                    if (match)
                    {
                        DisposePaneWatcherNoLock(k);
                    }
                }
            }
        }

        private void DisposePaneWatcherNoLock(string paneKey)
        {
            System.Threading.Timer t;
            if (_paneDebounceTimers.TryGetValue(paneKey, out t))
            {
                _paneDebounceTimers.Remove(paneKey);
                if (t != null)
                {
                    try { t.Dispose(); } catch { }
                }
            }
            FileSystemWatcher w;
            if (_paneWatchers.TryGetValue(paneKey, out w))
            {
                _paneWatchers.Remove(paneKey);
                if (w != null)
                {
                    try
                    {
                        w.EnableRaisingEvents = false;
                        w.Dispose();
                    }
                    catch { }
                }
            }
            _paneWatchedPaths.Remove(paneKey);
        }

        private void DisposeAllWatchers()
        {
            lock (_watchLock)
            {
                List<string> keys = new List<string>(_paneWatchers.Keys);
                foreach (string k in _paneDebounceTimers.Keys)
                {
                    if (!keys.Contains(k)) keys.Add(k);
                }
                for (int i = 0; i < keys.Count; i++)
                {
                    DisposePaneWatcherNoLock(keys[i]);
                }
                _paneWatchers.Clear();
                _paneWatchedPaths.Clear();
                _paneDebounceTimers.Clear();
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                Dictionary<string, object> msg = _json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
                if (msg == null) return;

                string action = GetString(msg, "action");
                string id = GetString(msg, "id");
                Dictionary<string, object> payload = msg.ContainsKey("payload")
                    ? msg["payload"] as Dictionary<string, object>
                    : null;

                if (string.IsNullOrEmpty(action)) return;

                // Direct window commands (must run on UI thread)
                if (action == "windowDrag")
                {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
                    return;
                }
                if (action == "windowMinimize")
                {
                    WindowState = FormWindowState.Minimized;
                    return;
                }
                if (action == "windowToggleMaximize")
                {
                    WindowState = WindowState == FormWindowState.Maximized
                        ? FormWindowState.Normal
                        : FormWindowState.Maximized;
                    return;
                }
                if (action == "windowClose")
                {
                    Close();
                    return;
                }
                if (action == "saveTheme")
                {
                    _fileService.SaveTheme(GetString(payload, "theme"));
                    return;
                }
                if (action == "saveTabs")
                {
                    SaveTabsFromPayload(payload);
                    return;
                }
                if (action == "watchPanes")
                {
                    string leftPath = GetString(payload, "leftPath");
                    string rightPath = GetString(payload, "rightPath");
                    Task.Run(delegate()
                    {
                        UpdatePaneWatcher("left", leftPath);
                        UpdatePaneWatcher("right", rightPath);
                    });
                    return;
                }
                if (action == "cancelOperation" || action == "cancelJob")
                {
                    string jid = GetString(payload, "jobId");
                    if (!string.IsNullOrEmpty(jid)) CancelJob(jid);
                    else CancelAllOperations();
                    return;
                }
                if (action == "copyText")
                {
                    string txt = GetString(payload, "text");
                    if (!string.IsNullOrEmpty(txt)) Clipboard.SetText(txt);
                    SendResponse(id, true, new Dictionary<string, object>(), null);
                    return;
                }
                if (action == "setClipboardFiles")
                {
                    List<string> paths = GetStringList(payload, "paths");
                    StringCollection sc = new StringCollection();
                    for (int i = 0; i < paths.Count; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(paths[i])) sc.Add(paths[i]);
                    }
                    if (sc.Count > 0) Clipboard.SetFileDropList(sc);
                    SendResponse(id, true, new Dictionary<string, object> { { "count", sc.Count } }, null);
                    return;
                }
                if (action == "getClipboardFiles")
                {
                    List<string> paths = new List<string>();
                    bool isMove = false;
                    try
                    {
                        if (Clipboard.ContainsFileDropList())
                        {
                            StringCollection sc = Clipboard.GetFileDropList();
                            if (sc != null)
                            {
                                foreach (string s in sc)
                                {
                                    if (!string.IsNullOrWhiteSpace(s)) paths.Add(s);
                                }
                            }
                            IDataObject dataObj = Clipboard.GetDataObject();
                            if (dataObj != null && dataObj.GetDataPresent("Preferred DropEffect"))
                            {
                                MemoryStream ms = dataObj.GetData("Preferred DropEffect") as MemoryStream;
                                if (ms != null && ms.Length >= 4)
                                {
                                    byte[] buf = new byte[4];
                                    ms.Position = 0;
                                    ms.Read(buf, 0, 4);
                                    int eff = BitConverter.ToInt32(buf, 0);
                                    isMove = (eff == 2); // DROPEFFECT_MOVE
                                }
                            }
                        }
                    }
                    catch { }
                    SendResponse(id, true, new Dictionary<string, object>
                    {
                        { "paths", paths },
                        { "isMove", isMove }
                    }, null);
                    return;
                }
                if (action == "browseFolder")
                {
                    string initialPath = GetString(payload, "initialPath");
                    string description = GetString(payload, "description");
                    if (string.IsNullOrWhiteSpace(description))
                        description = "백업 저장 폴더를 선택하세요.";
                    string selectedPath = "";
                    bool cancelled = true;
                    using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                    {
                        dlg.Description = description;
                        dlg.ShowNewFolderButton = true;
                        if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
                        {
                            dlg.SelectedPath = initialPath;
                        }
                        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                        {
                            selectedPath = dlg.SelectedPath;
                            cancelled = false;
                        }
                    }
                    SendResponse(id, true, new Dictionary<string, object>
                    {
                        { "path", selectedPath },
                        { "cancelled", cancelled }
                    }, null);
                    return;
                }
                if (action == "connectSynology")
                {
                    string rawQcId = GetString(payload, "quickConnectId");
                    string alias = GetString(payload, "alias");
                    bool forceRelogin = GetBool(payload, "forceRelogin", false);
                    string qcid = SynologyService.SanitizeQuickConnectId(rawQcId);
                    if (string.IsNullOrWhiteSpace(qcid))
                    {
                        SendResponse(id, false, null, "QuickConnect ID를 입력하세요.");
                        return;
                    }

                    SynologyConnectionEntry existingEntry = _synologyService.FindSavedEntry(qcid);
                    string displayAlias = !string.IsNullOrWhiteSpace(alias)
                        ? alias.Trim()
                        : (existingEntry != null && !string.IsNullOrWhiteSpace(existingEntry.alias) ? existingEntry.alias : qcid);

                    // Save entry even before opening login so user sees it in the list
                    _synologyService.SaveConnectionEntry(displayAlias, qcid, null, null);

                    if (!forceRelogin && _synologyService.IsConnected(qcid))
                    {
                        SendResponse(id, true, new Dictionary<string, object>
                        {
                            { "connected", true },
                            { "cancelled", false },
                            { "quickConnectId", qcid },
                            { "alias", displayAlias },
                            { "rootPath", SynologyService.BuildVirtualPath(qcid, "/") },
                            { "synologyConnections", _synologyService.GetConnectionViewModels() }
                        }, null);
                        return;
                    }

                    string reqId = id;
                    BeginInvoke((Action)delegate()
                    {
                        try
                        {
                            using (SynologyLoginForm dlg = new SynologyLoginForm(qcid, displayAlias, forceRelogin))
                            {
                                DialogResult dr = dlg.ShowDialog(this);
                                if (dr == DialogResult.OK && dlg.ResultSession != null)
                                {
                                    _synologyService.SetSession(dlg.ResultSession);
                                    SendResponse(reqId, true, new Dictionary<string, object>
                                    {
                                        { "connected", true },
                                        { "cancelled", false },
                                        { "quickConnectId", qcid },
                                        { "alias", displayAlias },
                                        { "rootPath", SynologyService.BuildVirtualPath(qcid, "/") },
                                        { "baseUrl", dlg.ResultSession.BaseUrl },
                                        { "user", dlg.ResultSession.UserName ?? "" },
                                        { "synologyConnections", _synologyService.GetConnectionViewModels() }
                                    }, null);
                                }
                                else
                                {
                                    SendResponse(reqId, true, new Dictionary<string, object>
                                    {
                                        { "connected", false },
                                        { "cancelled", true },
                                        { "quickConnectId", qcid },
                                        { "alias", displayAlias },
                                        { "synologyConnections", _synologyService.GetConnectionViewModels() }
                                    }, null);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            SendResponse(reqId, false, null, "시놀로지 로그인 오류: " + ex.Message);
                        }
                    });
                    return;
                }
                if (action == "startExternalDrag")
                {
                    List<string> rawPaths = GetStringList(payload, "paths");
                    StringCollection sc = new StringCollection();
                    for (int i = 0; i < rawPaths.Count; i++)
                    {
                        string p = rawPaths[i];
                        if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                        {
                            sc.Add(p);
                        }
                    }

                    if (sc.Count == 0)
                    {
                        SendResponse(id, true, new Dictionary<string, object> { { "effect", "none" }, { "count", 0 } }, null);
                        return;
                    }

                    string reqId = id;
                    BeginInvoke(new Action(delegate()
                    {
                        string effectStr = "none";
                        try
                        {
                            ReleaseCapture();
                            DataObject dataObj = new DataObject();
                            dataObj.SetFileDropList(sc);
                            DragDropEffects eff = DoDragDrop(dataObj, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
                            if ((eff & DragDropEffects.Move) == DragDropEffects.Move) effectStr = "move";
                            else if ((eff & DragDropEffects.Copy) == DragDropEffects.Copy) effectStr = "copy";
                            else if ((eff & DragDropEffects.Link) == DragDropEffects.Link) effectStr = "link";
                        }
                        catch
                        {
                            effectStr = "none";
                        }
                        SendResponse(reqId, true, new Dictionary<string, object>
                        {
                            { "effect", effectStr },
                            { "count", sc.Count }
                        }, null);
                    }));
                    return;
                }

                // Async RPC operations
                HandleRpcAsync(id, action, payload);
            }
            catch { }
        }

        private async void HandleRpcAsync(string id, string action, Dictionary<string, object> payload)
        {
            try
            {
                object data = await Task.Run(delegate()
                {
                    return DispatchAction(action, payload);
                });
                SendResponse(id, true, data, null);
            }
            catch (SynologyAuthExpiredException aex)
            {
                PostEvent("synologyState", new Dictionary<string, object>
                {
                    { "synologyConnections", _synologyService.GetConnectionViewModels() }
                });
                SendResponse(id, false, null, "[SYNO_AUTH_REQUIRED:" + aex.QuickConnectId + "] " + aex.Message);
            }
            catch (Exception ex)
            {
                SendResponse(id, false, null, ex.Message);
            }
        }

        private object DispatchAction(string action, Dictionary<string, object> payload)
        {
            if (action == "init")
            {
                List<SavedTabState> initialTabs = _fileService.GetInitialTabs();
                int activeIdx = _fileService.Settings.activeTabIndex;
                if (activeIdx < 0 || activeIdx >= initialTabs.Count) activeIdx = 0;
                return new Dictionary<string, object>
                {
                    { "drives", _fileService.GetDrives() },
                    { "mountedIsos", _fileService.GetMountedIsos() },
                    { "quickFolders", _fileService.GetQuickFolders() },
                    { "networkPaths", _fileService.Settings.networkPaths },
                    { "synologyConnections", _synologyService.GetConnectionViewModels() },
                    { "recycleBin", CaptureRecycleBinInfo() },
                    { "favoriteFolders", _fileService.Settings.favoriteFolders },
                    { "homePaths", _fileService.GetHomePaths() },
                    { "backupPaths", _fileService.GetBackupPaths() },
                    { "backupFolderMode", _fileService.GetBackupFolderMode() },
                    { "theme", _fileService.Settings.theme },
                    { "maximized", _isMaximized },
                    { "tabs", initialTabs },
                    { "activeTabIndex", activeIdx },
                    { "defaultLeftPath", _fileService.GetDefaultLeftPath() },
                    { "defaultRightPath", _fileService.GetDefaultRightPath(_fileService.GetDefaultLeftPath()) }
                };
            }

            if (action == "getDrives")
            {
                return new Dictionary<string, object>
                {
                    { "drives", _fileService.GetDrives() },
                    { "mountedIsos", _fileService.GetMountedIsos() },
                    { "quickFolders", _fileService.GetQuickFolders() },
                    { "networkPaths", _fileService.Settings.networkPaths },
                    { "synologyConnections", _synologyService.GetConnectionViewModels() },
                    { "recycleBin", CaptureRecycleBinInfo() }
                };
            }

            if (action == "getRecycleBinInfo")
            {
                return CaptureRecycleBinInfo();
            }

            if (action == "emptyRecycleBin")
            {
                Dictionary<string, object> res = _fileService.EmptyRecycleBin(IntPtr.Zero);
                Dictionary<string, object> rb = res.ContainsKey("recycleBin")
                    ? (res["recycleBin"] as Dictionary<string, object>)
                    : CaptureRecycleBinInfo();
                if (rb != null)
                {
                    _lastRbItemCount = Convert.ToInt64(rb["itemCount"]);
                    _lastRbSizeBytes = Convert.ToInt64(rb["sizeBytes"]);
                    PostEvent("recycleBinState", rb);
                }
                return res;
            }

            if (action == "removeSynologyConnection")
            {
                string qcid = GetString(payload, "quickConnectId");
                _synologyService.RemoveConnectionEntry(qcid);
                return new Dictionary<string, object>
                {
                    { "synologyConnections", _synologyService.GetConnectionViewModels() }
                };
            }

            if (action == "disconnectSynology")
            {
                string qcid = GetString(payload, "quickConnectId");
                _synologyService.Disconnect(qcid);
                return new Dictionary<string, object>
                {
                    { "synologyConnections", _synologyService.GetConnectionViewModels() }
                };
            }

            if (action == "wifiStatus")
            {
                return _wifiService.GetStatus(false, false);
            }

            if (action == "wifiScan")
            {
                bool rescan = GetBool(payload, "rescan", true);
                return _wifiService.GetStatus(true, rescan);
            }

            if (action == "wifiConnect")
            {
                string ssid = GetString(payload, "ssid");
                string password = GetString(payload, "password");
                bool useSaved = GetBool(payload, "useSavedProfile", true);
                bool autoConnect = GetBool(payload, "autoConnect", false);
                return _wifiService.Connect(ssid, password, useSaved, autoConnect);
            }

            if (action == "wifiDisconnect")
            {
                return _wifiService.Disconnect();
            }

            if (action == "wifiForget")
            {
                string profileName = GetString(payload, "profileName");
                return _wifiService.ForgetProfile(profileName);
            }

            if (action == "openLocationSettings")
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "ms-settings:privacy-location",
                        UseShellExecute = true
                    });
                }
                catch { }
                return new Dictionary<string, object> { { "ok", true } };
            }

            if (action == "mountIso")
            {
                string path = GetString(payload, "path");
                bool alreadyMounted;
                MountedIsoEntry mounted = _fileService.MountIso(path, out alreadyMounted);
                return new Dictionary<string, object>
                {
                    { "mounted", mounted },
                    { "alreadyMounted", alreadyMounted },
                    { "drives", _fileService.GetDrives() },
                    { "mountedIsos", _fileService.GetMountedIsos() }
                };
            }

            if (action == "unmountIso")
            {
                string target = GetString(payload, "target");
                ReleaseWatchersForTarget(target);
                MountedIsoEntry removed = _fileService.UnmountIso(target);
                return new Dictionary<string, object>
                {
                    { "removed", removed },
                    { "drives", _fileService.GetDrives() },
                    { "mountedIsos", _fileService.GetMountedIsos() }
                };
            }

            if (action == "listDirectory")
            {
                string path = GetString(payload, "path");
                string pane = GetString(payload, "pane");
                DirectoryListingResult listing = SynologyService.IsSynologyPath(path)
                    ? _synologyService.ListDirectory(path)
                    : _fileService.ListDirectory(path);
                if (!string.IsNullOrEmpty(pane) && !SynologyService.IsSynologyPath(listing.path))
                {
                    _fileService.RememberPanePath(pane, listing.path);
                }
                return listing;
            }

            if (action == "addNetworkPath")
            {
                string alias = GetString(payload, "alias");
                string path = GetString(payload, "path");
                List<NetworkPathEntry> list = _fileService.AddNetworkPath(alias, path);
                return new Dictionary<string, object> { { "networkPaths", list } };
            }

            if (action == "removeNetworkPath")
            {
                string path = GetString(payload, "path");
                List<NetworkPathEntry> list = _fileService.RemoveNetworkPath(path);
                return new Dictionary<string, object> { { "networkPaths", list } };
            }

            if (action == "addFavoriteFolder")
            {
                string name = GetString(payload, "name");
                string path = GetString(payload, "path");
                List<FavoriteFolderEntry> list = _fileService.AddFavoriteFolder(name, path);
                return new Dictionary<string, object> { { "favoriteFolders", list } };
            }

            if (action == "removeFavoriteFolder")
            {
                string path = GetString(payload, "path");
                List<FavoriteFolderEntry> list = _fileService.RemoveFavoriteFolder(path);
                return new Dictionary<string, object> { { "favoriteFolders", list } };
            }

            if (action == "setHomePath")
            {
                string pane = GetString(payload, "pane");
                string path = GetString(payload, "path");
                return new Dictionary<string, object> { { "homePaths", _fileService.SetHomePath(pane, path) } };
            }

            if (action == "saveBackupPaths")
            {
                List<string> paths = GetStringList(payload, "paths");
                string folderMode = GetString(payload, "folderMode");
                List<string> saved = _fileService.SaveBackupSettings(paths, folderMode);
                return new Dictionary<string, object>
                {
                    { "backupPaths", saved },
                    { "backupFolderMode", _fileService.GetBackupFolderMode() }
                };
            }

            if (action == "timestampBackup")
            {
                string jobId = GetString(payload, "jobId");
                if (string.IsNullOrEmpty(jobId)) jobId = "job_" + Guid.NewGuid().ToString("N");
                List<string> sources = GetStringList(payload, "sources");
                List<string> targetPaths = GetStringList(payload, "targetPaths");
                string folderMode = GetString(payload, "folderMode");

                CancellationToken token = BeginJob(jobId);
                try
                {
                    return _fileService.TimestampBackup(
                        sources,
                        targetPaths,
                        folderMode,
                        token,
                        delegate(ProgressPayload p)
                        {
                            p.jobId = jobId;
                            PostEvent("progress", p);
                        });
                }
                finally
                {
                    EndJob(jobId);
                }
            }

            if (action == "compressItems")
            {
                string jobId = GetString(payload, "jobId");
                if (string.IsNullOrEmpty(jobId)) jobId = "job_" + Guid.NewGuid().ToString("N");
                List<string> sources = GetStringList(payload, "sources");
                string currentDir = GetString(payload, "currentDir");

                CancellationToken token = BeginJob(jobId);
                try
                {
                    return _fileService.CompressItems(
                        sources,
                        currentDir,
                        token,
                        delegate(ProgressPayload p)
                        {
                            p.jobId = jobId;
                            PostEvent("progress", p);
                        });
                }
                finally
                {
                    EndJob(jobId);
                }
            }

            if (action == "extractArchive")
            {
                string jobId = GetString(payload, "jobId");
                if (string.IsNullOrEmpty(jobId)) jobId = "job_" + Guid.NewGuid().ToString("N");
                string archivePath = GetString(payload, "archivePath");
                string currentDir = GetString(payload, "currentDir");

                CancellationToken token = BeginJob(jobId);
                try
                {
                    return _fileService.ExtractArchive(
                        archivePath,
                        currentDir,
                        token,
                        delegate(ProgressPayload p)
                        {
                            p.jobId = jobId;
                            PostEvent("progress", p);
                        });
                }
                finally
                {
                    EndJob(jobId);
                }
            }

            if (action == "scheduleShutdown")
            {
                int seconds = 15;
                if (payload != null && payload.ContainsKey("seconds") && payload["seconds"] != null)
                {
                    try { seconds = Convert.ToInt32(payload["seconds"]); } catch { }
                }
                _fileService.ScheduleSystemShutdown(seconds);
                return new Dictionary<string, object> { { "scheduled", true }, { "seconds", seconds } };
            }

            if (action == "cancelShutdown")
            {
                _fileService.CancelSystemShutdown();
                return new Dictionary<string, object> { { "cancelled", true } };
            }

            if (action == "createFolder")
            {
                string parentPath = GetString(payload, "parentPath");
                string name = GetString(payload, "name");
                if (SynologyService.IsSynologyPath(parentPath))
                    _synologyService.CreateFolder(parentPath, name);
                else
                    _fileService.CreateFolder(parentPath, name);
                return new Dictionary<string, object> { { "ok", true } };
            }

            if (action == "createFile")
            {
                string parentPath = GetString(payload, "parentPath");
                string name = GetString(payload, "name");
                if (SynologyService.IsSynologyPath(parentPath))
                    _synologyService.CreateFile(parentPath, name);
                else
                    _fileService.CreateFile(parentPath, name);
                return new Dictionary<string, object> { { "ok", true } };
            }

            if (action == "renameItem")
            {
                string path = GetString(payload, "path");
                string newName = GetString(payload, "newName");
                if (SynologyService.IsSynologyPath(path))
                    _synologyService.RenameItem(path, newName);
                else
                    _fileService.RenameItem(path, newName);
                return new Dictionary<string, object> { { "ok", true } };
            }

            if (action == "openItem")
            {
                string path = GetString(payload, "path");
                if (SynologyService.IsSynologyPath(path))
                    _synologyService.OpenItem(path);
                else
                    _fileService.OpenItem(path);
                return new Dictionary<string, object> { { "ok", true } };
            }

            if (action == "revealInExplorer")
            {
                string path = GetString(payload, "path");
                if (SynologyService.IsSynologyPath(path))
                    throw new InvalidOperationException("시놀로지 NAS 경로는 Windows 탐색기에서 직접 열 수 없습니다.");
                _fileService.RevealInExplorer(path);
                return new Dictionary<string, object> { { "ok", true } };
            }

            if (action == "getItemProperties")
            {
                string path = GetString(payload, "path");
                if (SynologyService.IsSynologyPath(path))
                    return _synologyService.GetItemProperties(path);
                return _fileService.GetItemProperties(path);
            }

            if (action == "checkConflicts")
            {
                List<string> sources = GetStringList(payload, "sources");
                string destDir = GetString(payload, "destinationDir");
                List<string> conflicts = SynologyService.IsSynologyPath(destDir)
                    ? _synologyService.CheckConflicts(sources, destDir)
                    : _fileService.CheckConflicts(sources, destDir);
                return new Dictionary<string, object>
                {
                    { "conflicts", conflicts }
                };
            }

            if (action == "copyItems" || action == "moveItems")
            {
                string jobId = GetString(payload, "jobId");
                if (string.IsNullOrEmpty(jobId)) jobId = "job_" + Guid.NewGuid().ToString("N");
                List<string> sources = GetStringList(payload, "sources");
                string destDir = GetString(payload, "destinationDir");
                string conflictMode = GetString(payload, "conflictMode");
                if (string.IsNullOrEmpty(conflictMode)) conflictMode = "rename";

                bool involvesSyno = SynologyService.IsSynologyPath(destDir);
                if (!involvesSyno)
                {
                    for (int i = 0; i < sources.Count; i++)
                    {
                        if (SynologyService.IsSynologyPath(sources[i])) { involvesSyno = true; break; }
                    }
                }

                CancellationToken token = BeginJob(jobId);
                try
                {
                    Action<ProgressPayload> reporter = delegate(ProgressPayload p)
                    {
                        p.jobId = jobId;
                        PostEvent("progress", p);
                    };
                    if (involvesSyno)
                    {
                        return _synologyService.TransferItems(sources, destDir, action == "moveItems", conflictMode, token, reporter);
                    }
                    return _fileService.TransferItems(sources, destDir, action == "moveItems", conflictMode, token, reporter);
                }
                finally
                {
                    EndJob(jobId);
                }
            }

            if (action == "deleteItems")
            {
                string jobId = GetString(payload, "jobId");
                if (string.IsNullOrEmpty(jobId)) jobId = "job_" + Guid.NewGuid().ToString("N");
                List<string> paths = GetStringList(payload, "paths");
                bool recycleBin = GetBool(payload, "recycleBin", true);

                bool anySyno = false;
                for (int i = 0; i < paths.Count; i++)
                {
                    if (SynologyService.IsSynologyPath(paths[i])) { anySyno = true; break; }
                }

                CancellationToken token = BeginJob(jobId);
                try
                {
                    Action<ProgressPayload> reporter = delegate(ProgressPayload p)
                    {
                        p.jobId = jobId;
                        PostEvent("progress", p);
                    };
                    if (anySyno)
                    {
                        return _synologyService.DeleteItems(paths, token, reporter);
                    }
                    OperationResult delRes = _fileService.DeleteItems(paths, recycleBin, token, reporter);
                    PushRecycleBinStateAsync(true);
                    return delRes;
                }
                finally
                {
                    EndJob(jobId);
                }
            }

            throw new NotSupportedException("지원하지 않는 작업입니다: " + action);
        }

        private Dictionary<string, object> CaptureRecycleBinInfo()
        {
            Dictionary<string, object> info = _fileService.GetRecycleBinInfo();
            try
            {
                _lastRbItemCount = Convert.ToInt64(info["itemCount"]);
                _lastRbSizeBytes = Convert.ToInt64(info["sizeBytes"]);
            }
            catch { }
            return info;
        }

        private CancellationToken BeginJob(string jobId)
        {
            lock (_opLock)
            {
                CancellationTokenSource cts = new CancellationTokenSource();
                _runningJobs[jobId] = cts;
                return cts.Token;
            }
        }

        private void EndJob(string jobId)
        {
            lock (_opLock)
            {
                CancellationTokenSource cts;
                if (_runningJobs.TryGetValue(jobId, out cts))
                {
                    _runningJobs.Remove(jobId);
                    try { cts.Dispose(); } catch { }
                }
            }
        }

        private void CancelJob(string jobId)
        {
            lock (_opLock)
            {
                CancellationTokenSource cts;
                if (_runningJobs.TryGetValue(jobId, out cts))
                {
                    try { cts.Cancel(); } catch { }
                }
            }
        }

        private void CancelAllOperations()
        {
            lock (_opLock)
            {
                foreach (KeyValuePair<string, CancellationTokenSource> kv in _runningJobs)
                {
                    try { kv.Value.Cancel(); } catch { }
                }
            }
        }

        private void SendResponse(string id, bool ok, object data, string error)
        {
            if (string.IsNullOrEmpty(id)) return;
            Dictionary<string, object> envelope = new Dictionary<string, object>
            {
                { "type", "response" },
                { "id", id },
                { "ok", ok },
                { "data", data },
                { "error", error }
            };
            PostJson(envelope);
        }

        private void PostEvent(string eventType, object data)
        {
            Dictionary<string, object> envelope = new Dictionary<string, object>
            {
                { "type", eventType },
                { "data", data }
            };
            PostJson(envelope);
        }

        private void PostJson(object obj)
        {
            if (IsDisposed || _webView == null || _webView.IsDisposed) return;
            string payload = _json.Serialize(obj);
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke((Action)delegate()
                    {
                        if (!IsDisposed && _webView != null && _webView.CoreWebView2 != null)
                            _webView.CoreWebView2.PostWebMessageAsJson(payload);
                    });
                }
                catch { }
            }
            else if (_webView.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsJson(payload);
            }
        }

        private void SaveTabsFromPayload(Dictionary<string, object> payload)
        {
            if (payload == null) return;
            List<SavedTabState> list = new List<SavedTabState>();
            System.Collections.IEnumerable rawTabs = payload.ContainsKey("tabs") ? payload["tabs"] as System.Collections.IEnumerable : null;
            if (rawTabs != null)
            {
                foreach (object o in rawTabs)
                {
                    Dictionary<string, object> td = o as Dictionary<string, object>;
                    if (td == null) continue;
                    list.Add(new SavedTabState
                    {
                        leftPath = GetString(td, "leftPath"),
                        rightPath = GetString(td, "rightPath"),
                        activePane = GetString(td, "activePane")
                    });
                }
            }
            int activeIdx = 0;
            if (payload.ContainsKey("activeTabIndex") && payload["activeTabIndex"] != null)
            {
                try { activeIdx = Convert.ToInt32(payload["activeTabIndex"]); } catch { }
            }
            if (list.Count > 0)
            {
                _fileService.SaveTabs(list, activeIdx);
            }
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return "";
            return Convert.ToString(dict[key]);
        }

        private static bool GetBool(Dictionary<string, object> dict, string key, bool defaultVal)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return defaultVal;
            try { return Convert.ToBoolean(dict[key]); }
            catch { return defaultVal; }
        }

        private static List<string> GetStringList(Dictionary<string, object> dict, string key)
        {
            List<string> list = new List<string>();
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return list;
            object[] arr = dict[key] as object[];
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i] != null) list.Add(Convert.ToString(arr[i]));
                }
            }
            else
            {
                System.Collections.ArrayList al = dict[key] as System.Collections.ArrayList;
                if (al != null)
                {
                    for (int i = 0; i < al.Count; i++)
                    {
                        if (al[i] != null) list.Add(Convert.ToString(al[i]));
                    }
                }
            }
            return list;
        }

        private static string ReadEmbeddedResource(string resourceName)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("내장 리소스를 찾을 수 없습니다: " + resourceName);
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }
    }
}
