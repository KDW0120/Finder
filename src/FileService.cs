using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace DualPaneFinder
{
    public class FileService
    {
        private readonly string _settingsPath;
        private readonly JavaScriptSerializer _json;
        private readonly object _isoLock = new object();
        private readonly Dictionary<string, MountedIsoEntry> _trackedMountedIsos = new Dictionary<string, MountedIsoEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly object _iconLock = new object();
        private readonly Dictionary<string, string> _iconCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private AppSettings _settings;

        public FileService()
        {
            _json = new JavaScriptSerializer();
            _json.MaxJsonLength = int.MaxValue;
            string appDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DualPaneFinder");
            Directory.CreateDirectory(appDir);
            _settingsPath = Path.Combine(appDir, "settings.json");
            _settings = LoadSettings();
        }

        #region Win32 P/Invoke

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(
            string lpDirectoryName,
            out ulong lpFreeBytesAvailable,
            out ulong lpTotalNumberOfBytes,
            out ulong lpTotalNumberOfFreeBytes);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHARE_INFO_1
        {
            public string shi1_netname;
            public uint shi1_type;
            public string shi1_remark;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetShareEnum(
            string ServerName,
            int level,
            ref IntPtr bufPtr,
            uint prefmaxlen,
            ref int entriesread,
            ref int totalentries,
            ref int resume_handle);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr Buffer);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath(
            [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
            uint dwFlags,
            IntPtr hToken,
            out IntPtr pszPath);

        public const string ThisPcPath = "thispc://";

        private static readonly Guid FOLDERID_Downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        private static readonly Guid FOLDERID_Desktop = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
        private static readonly Guid FOLDERID_Documents = new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7");
        private static readonly Guid FOLDERID_Pictures = new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB");
        private static readonly Guid FOLDERID_Music = new Guid("4BD8D571-6D19-48D3-BE97-422220080E43");
        private static readonly Guid FOLDERID_Videos = new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC");

        public static bool IsThisPcPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            return string.Equals(s, ThisPcPath, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "thispc:", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "내 PC", StringComparison.OrdinalIgnoreCase);
        }

        private const uint MAX_PREFERRED_LENGTH = 0xFFFFFFFF;
        private const uint STYPE_DISKTREE = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(
            string pszPath,
            uint dwFileAttributes,
            ref SHFILEINFO psfi,
            uint cbSizeFileInfo,
            uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        private const uint SHERB_NOCONFIRMATION = 0x00000001;
        private const uint SHERB_NOPROGRESSUI = 0x00000002;
        private const uint SHERB_NOSOUND = 0x00000004;

        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_LARGEICON = 0x000000000;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        public string GetShellIconDataUrl(string fullPath, bool isDirectory, string ext)
        {
            string normalizedExt = string.IsNullOrEmpty(ext) ? "" : ext.ToLowerInvariant();
            bool isPerFileIcon = !isDirectory &&
                !string.IsNullOrEmpty(fullPath) &&
                !fullPath.StartsWith("\\\\") &&
                (normalizedExt == ".exe" || normalizedExt == ".ico" || normalizedExt == ".lnk" || normalizedExt == ".cur" || normalizedExt == ".scr");

            string cacheKey;
            if (isDirectory)
            {
                cacheKey = "__FOLDER__";
            }
            else if (isPerFileIcon)
            {
                cacheKey = "FILE:" + fullPath.ToLowerInvariant();
            }
            else
            {
                cacheKey = "EXT:" + (string.IsNullOrEmpty(normalizedExt) ? "__NONE__" : normalizedExt);
            }

            lock (_iconLock)
            {
                string cached;
                if (_iconCache.TryGetValue(cacheKey, out cached))
                {
                    return cached;
                }
            }

            string dataUrl = "";
            SHFILEINFO shinfo = new SHFILEINFO();
            uint flags = SHGFI_ICON | SHGFI_LARGEICON;
            uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            string queryTarget;

            if (isPerFileIcon)
            {
                queryTarget = fullPath;
            }
            else
            {
                flags |= SHGFI_USEFILEATTRIBUTES;
                queryTarget = isDirectory ? "folder" : ("file" + normalizedExt);
            }

            try
            {
                IntPtr res = SHGetFileInfo(queryTarget, attrs, ref shinfo, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), flags);
                if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        using (Icon icon = Icon.FromHandle(shinfo.hIcon))
                        using (Bitmap bmp = icon.ToBitmap())
                        using (MemoryStream ms = new MemoryStream())
                        {
                            bmp.Save(ms, ImageFormat.Png);
                            dataUrl = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                        }
                    }
                    finally
                    {
                        DestroyIcon(shinfo.hIcon);
                    }
                }
            }
            catch
            {
                dataUrl = "";
            }

            lock (_iconLock)
            {
                if (_iconCache.Count > 2000)
                {
                    _iconCache.Clear();
                }
                _iconCache[cacheKey] = dataUrl;
            }
            return dataUrl;
        }

        public string GetExactPathIconDataUrl(string actualPath, bool fallbackIsDirectory)
        {
            if (string.IsNullOrWhiteSpace(actualPath))
                return GetShellIconDataUrl("", fallbackIsDirectory, "");

            string cacheKey = "EXACT:" + actualPath.ToLowerInvariant();
            lock (_iconLock)
            {
                string cached;
                if (_iconCache.TryGetValue(cacheKey, out cached))
                {
                    return cached;
                }
            }

            string dataUrl = "";
            SHFILEINFO shinfo = new SHFILEINFO();
            uint flags = SHGFI_ICON | SHGFI_LARGEICON;
            try
            {
                IntPtr res = SHGetFileInfo(actualPath, 0, ref shinfo, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), flags);
                if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        using (Icon icon = Icon.FromHandle(shinfo.hIcon))
                        using (Bitmap bmp = icon.ToBitmap())
                        using (MemoryStream ms = new MemoryStream())
                        {
                            bmp.Save(ms, ImageFormat.Png);
                            dataUrl = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                        }
                    }
                    finally
                    {
                        DestroyIcon(shinfo.hIcon);
                    }
                }
            }
            catch
            {
                dataUrl = "";
            }

            if (string.IsNullOrEmpty(dataUrl))
            {
                dataUrl = GetShellIconDataUrl(actualPath, fallbackIsDirectory, "");
            }

            lock (_iconLock)
            {
                if (_iconCache.Count > 2000)
                {
                    _iconCache.Clear();
                }
                _iconCache[cacheKey] = dataUrl;
            }
            return dataUrl;
        }

        #endregion

        #region Settings

        public AppSettings Settings { get { return _settings; } }

        private AppSettings LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsPath))
                {
                    string raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
                    AppSettings loaded = _json.Deserialize<AppSettings>(raw);
                    if (loaded != null)
                    {
                        if (loaded.networkPaths == null) loaded.networkPaths = new List<NetworkPathEntry>();
                        if (loaded.synologyConnections == null) loaded.synologyConnections = new List<SynologyConnectionEntry>();
                        if (loaded.favoriteFolders == null) loaded.favoriteFolders = new List<FavoriteFolderEntry>();
                        if (loaded.backupPaths == null) loaded.backupPaths = new List<string>();
                        loaded.backupFolderMode = NormalizeBackupFolderMode(loaded.backupFolderMode);
                        if (loaded.tabs == null) loaded.tabs = new List<SavedTabState>();
                        if (string.IsNullOrEmpty(loaded.theme)) loaded.theme = "light";
                        return loaded;
                    }
                }
            }
            catch { }
            return new AppSettings();
        }

        public void SaveSettings()
        {
            try
            {
                string raw = _json.Serialize(_settings);
                File.WriteAllText(_settingsPath, raw, new UTF8Encoding(false));
            }
            catch { }
        }

        public void SaveTheme(string theme)
        {
            _settings.theme = theme == "dark" ? "dark" : "light";
            SaveSettings();
        }

        public void SaveTabs(List<SavedTabState> tabs, int activeTabIndex)
        {
            if (tabs == null) return;
            _settings.tabs = tabs;
            _settings.activeTabIndex = activeTabIndex;
            if (activeTabIndex >= 0 && activeTabIndex < tabs.Count)
            {
                _settings.leftPath = tabs[activeTabIndex].leftPath;
                _settings.rightPath = tabs[activeTabIndex].rightPath;
            }
            SaveSettings();
        }

        public string GetDefaultRootPath()
        {
            if (Directory.Exists("C:\\")) return "C:\\";
            DriveInfo[] drives = DriveInfo.GetDrives();
            for (int i = 0; i < drives.Length; i++)
            {
                if (drives[i].IsReady) return drives[i].RootDirectory.FullName;
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        public string GetHomePath(string pane)
        {
            string saved = pane == "right" ? _settings.rightHomePath : _settings.leftHomePath;
            if (!string.IsNullOrWhiteSpace(saved))
            {
                string norm = NormalizePath(saved);
                if (IsThisPcPath(norm) || norm.StartsWith("\\\\") || Directory.Exists(norm))
                {
                    return norm;
                }
            }
            return GetDefaultRootPath();
        }

        public Dictionary<string, string> GetHomePaths()
        {
            return new Dictionary<string, string>
            {
                { "left", GetHomePath("left") },
                { "right", GetHomePath("right") }
            };
        }

        public Dictionary<string, string> SetHomePath(string pane, string folderPath)
        {
            string normalized = NormalizePath(folderPath);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                if (pane == "right") _settings.rightHomePath = normalized;
                else _settings.leftHomePath = normalized;
                SaveSettings();
            }
            return GetHomePaths();
        }

        public List<SavedTabState> GetInitialTabs()
        {
            return new List<SavedTabState>
            {
                new SavedTabState
                {
                    leftPath = GetHomePath("left"),
                    rightPath = GetHomePath("right"),
                    activePane = "left"
                }
            };
        }

        public void RememberPanePath(string pane, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (pane == "left") _settings.leftPath = path;
            else if (pane == "right") _settings.rightPath = path;
            SaveSettings();
        }

        public List<NetworkPathEntry> AddNetworkPath(string alias, string uncPath)
        {
            string normalized = NormalizePath(uncPath);
            bool found = false;
            for (int i = 0; i < _settings.networkPaths.Count; i++)
            {
                if (string.Equals(_settings.networkPaths[i].path, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.networkPaths[i].alias = alias;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                _settings.networkPaths.Add(new NetworkPathEntry { alias = alias, path = normalized });
            }
            SaveSettings();
            return _settings.networkPaths;
        }

        public List<NetworkPathEntry> RemoveNetworkPath(string uncPath)
        {
            string normalized = NormalizePath(uncPath);
            for (int i = _settings.networkPaths.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_settings.networkPaths[i].path, normalized, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(_settings.networkPaths[i].path, uncPath, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.networkPaths.RemoveAt(i);
                }
            }
            SaveSettings();
            return _settings.networkPaths;
        }

        public List<FavoriteFolderEntry> AddFavoriteFolder(string name, string folderPath)
        {
            string normalized = NormalizePath(folderPath);
            if (string.IsNullOrWhiteSpace(normalized)) return _settings.favoriteFolders;
            string displayName;
            if (!string.IsNullOrWhiteSpace(name))
            {
                displayName = name.Trim();
            }
            else if (SynologyService.IsSynologyPath(normalized))
            {
                string qcid, remotePath;
                if (SynologyService.TryParsePath(normalized, out qcid, out remotePath))
                {
                    displayName = remotePath == "/" ? ("NAS: " + qcid) : SynologyService.GetRemoteName(remotePath);
                }
                else
                {
                    displayName = normalized;
                }
            }
            else
            {
                displayName = Path.GetFileName(normalized.TrimEnd('\\'));
            }
            if (string.IsNullOrWhiteSpace(displayName)) displayName = normalized;

            bool found = false;
            for (int i = 0; i < _settings.favoriteFolders.Count; i++)
            {
                if (string.Equals(_settings.favoriteFolders[i].path, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.favoriteFolders[i].name = displayName;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                _settings.favoriteFolders.Add(new FavoriteFolderEntry { name = displayName, path = normalized });
            }
            SaveSettings();
            return _settings.favoriteFolders;
        }

        public List<FavoriteFolderEntry> RemoveFavoriteFolder(string folderPath)
        {
            string normalized = NormalizePath(folderPath);
            for (int i = _settings.favoriteFolders.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_settings.favoriteFolders[i].path, normalized, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(_settings.favoriteFolders[i].path, folderPath, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.favoriteFolders.RemoveAt(i);
                }
            }
            SaveSettings();
            return _settings.favoriteFolders;
        }

        public List<string> GetBackupPaths()
        {
            List<string> result = new List<string>();
            if (_settings.backupPaths == null) return result;
            for (int i = 0; i < _settings.backupPaths.Count; i++)
            {
                string norm = NormalizeBackupTargetPath(_settings.backupPaths[i]);
                if (string.IsNullOrEmpty(norm)) continue;
                bool exists = false;
                for (int j = 0; j < result.Count; j++)
                {
                    if (string.Equals(result[j], norm, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                {
                    result.Add(norm);
                    if (result.Count >= 2) break;
                }
            }
            return result;
        }

        public string GetBackupFolderMode()
        {
            return NormalizeBackupFolderMode(_settings.backupFolderMode);
        }

        public static string NormalizeBackupFolderMode(string raw)
        {
            if (string.Equals(raw, "folder", StringComparison.OrdinalIgnoreCase))
            {
                return "folder";
            }
            return "iso";
        }

        public List<string> SaveBackupPaths(List<string> paths)
        {
            return SaveBackupSettings(paths, null);
        }

        public List<string> SaveBackupSettings(List<string> paths, string folderMode)
        {
            List<string> cleaned = new List<string>();
            if (paths != null)
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    string norm = NormalizeBackupTargetPath(paths[i]);
                    if (string.IsNullOrEmpty(norm)) continue;
                    bool exists = false;
                    for (int j = 0; j < cleaned.Count; j++)
                    {
                        if (string.Equals(cleaned[j], norm, StringComparison.OrdinalIgnoreCase))
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        cleaned.Add(norm);
                        if (cleaned.Count >= 2) break;
                    }
                }
            }
            _settings.backupPaths = cleaned;
            if (!string.IsNullOrWhiteSpace(folderMode))
            {
                _settings.backupFolderMode = NormalizeBackupFolderMode(folderMode);
            }
            SaveSettings();
            return cleaned;
        }

        private static string NormalizeBackupTargetPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string p = NormalizePath(raw);
            if (p.StartsWith("\\\\"))
            {
                p = p.TrimEnd('\\');
                if (p.Length <= 2) return "";
            }
            return p;
        }

        public void ScheduleSystemShutdown(int delaySeconds)
        {
            int sec = Math.Max(5, Math.Min(300, delaySeconds));
            ProcessStartInfo psi = new ProcessStartInfo("shutdown.exe", string.Format("/s /t {0} /c \"DualPane 파일 작업이 완료되어 {0}초 후 시스템을 종료합니다.\"", sec));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
        }

        public void CancelSystemShutdown()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("shutdown.exe", "/a");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
            }
            catch { }
        }

        public string GetDefaultLeftPath()
        {
            return GetHomePath("left");
        }

        public string GetDefaultRightPath(string leftPath)
        {
            return GetHomePath("right");
        }

        #endregion

        #region Drives & Directory Listing

        public List<MountedIsoEntry> GetMountedIsos()
        {
            HashSet<string> readyCdLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                for (int i = 0; i < drives.Length; i++)
                {
                    try
                    {
                        if (drives[i].DriveType == DriveType.CDRom && drives[i].IsReady)
                        {
                            string root = drives[i].RootDirectory.FullName;
                            if (!string.IsNullOrEmpty(root) && char.IsLetter(root[0]))
                            {
                                readyCdLetters.Add(char.ToUpperInvariant(root[0]).ToString());
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            lock (_isoLock)
            {
                List<string> staleKeys = new List<string>();
                foreach (KeyValuePair<string, MountedIsoEntry> kv in _trackedMountedIsos)
                {
                    if (!readyCdLetters.Contains(kv.Key))
                    {
                        staleKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < staleKeys.Count; i++)
                {
                    _trackedMountedIsos.Remove(staleKeys[i]);
                }

                if (readyCdLetters.Count == 0)
                {
                    return new List<MountedIsoEntry>();
                }

                bool hasUntrackedCd = false;
                foreach (string letter in readyCdLetters)
                {
                    if (!_trackedMountedIsos.ContainsKey(letter))
                    {
                        hasUntrackedCd = true;
                        break;
                    }
                }

                if (hasUntrackedCd)
                {
                    try
                    {
                        const string queryScript =
                            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                            "Get-CimInstance -Namespace root\\Microsoft\\Windows\\Storage -ClassName MSFT_DiskImage -ErrorAction SilentlyContinue | " +
                            "Where-Object { $_.Attached -and $_.ImagePath } | ForEach-Object { " +
                            "  $p = [string]$_.ImagePath; " +
                            "  $v = Get-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Get-Volume -ErrorAction SilentlyContinue | Select-Object -First 1; " +
                            "  if ($v -and $v.DriveLetter) { Write-Output (([string]$v.DriveLetter).ToUpperInvariant() + '|' + $p) } " +
                            "}";

                        string stdout;
                        string stderr;
                        int code = RunHiddenPowerShell(queryScript, null, out stdout, out stderr, 8000);
                        if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
                        {
                            string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            for (int i = 0; i < lines.Length; i++)
                            {
                                int sep = lines[i].IndexOf('|');
                                if (sep <= 0) continue;
                                string letter = lines[i].Substring(0, sep).Trim().ToUpperInvariant();
                                string imgPath = lines[i].Substring(sep + 1).Trim();
                                if (letter.Length == 1 && char.IsLetter(letter[0]) && !string.IsNullOrEmpty(imgPath))
                                {
                                    _trackedMountedIsos[letter] = new MountedIsoEntry
                                    {
                                        letter = letter,
                                        drivePath = letter + ":\\",
                                        isoPath = imgPath,
                                        fileName = Path.GetFileName(imgPath)
                                    };
                                }
                            }
                        }
                    }
                    catch { }
                }

                List<MountedIsoEntry> list = new List<MountedIsoEntry>(_trackedMountedIsos.Values);
                list.Sort(delegate(MountedIsoEntry a, MountedIsoEntry b)
                {
                    return string.Compare(a.letter, b.letter, StringComparison.OrdinalIgnoreCase);
                });
                return list;
            }
        }

        public MountedIsoEntry MountIso(string isoPath, out bool alreadyMounted)
        {
            alreadyMounted = false;
            if (string.IsNullOrWhiteSpace(isoPath))
                throw new ArgumentException("마운트할 ISO 파일 경로가 비어 있습니다.");

            string fullPath = Path.GetFullPath(isoPath.Trim());
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("ISO 파일을 찾을 수 없습니다.", fullPath);

            if (!string.Equals(Path.GetExtension(fullPath), ".iso", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ISO 파일(.iso)만 마운트할 수 있습니다.");

            List<MountedIsoEntry> current = GetMountedIsos();
            for (int i = 0; i < current.Count; i++)
            {
                if (string.Equals(current[i].isoPath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyMounted = true;
                    return current[i];
                }
            }

            const string mountScript =
                "$ErrorActionPreference = 'Stop'; " +
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                "$p = $env:FINDER_ISO_PATH; " +
                "$img = Mount-DiskImage -ImagePath $p -PassThru; " +
                "$letter = $null; " +
                "for ($i = 0; $i -lt 20; $i++) { " +
                "  $v = $img | Get-Volume -ErrorAction SilentlyContinue | Select-Object -First 1; " +
                "  if ($v -and $v.DriveLetter) { $letter = ([string]$v.DriveLetter).Trim().ToUpperInvariant(); break } " +
                "  Start-Sleep -Milliseconds 120; " +
                "} " +
                "if (-not $letter) { throw '가상 드라이브 문자를 할당받지 못했습니다.' } " +
                "Write-Output $letter";

            Dictionary<string, string> env = new Dictionary<string, string>
            {
                { "FINDER_ISO_PATH", fullPath }
            };

            string stdout;
            string stderr;
            int exitCode = RunHiddenPowerShell(mountScript, env, out stdout, out stderr, 20000);
            if (exitCode != 0)
            {
                string errMsg = string.IsNullOrWhiteSpace(stderr) ? "ISO 마운트에 실패했습니다." : stderr.Trim();
                throw new InvalidOperationException(errMsg);
            }

            string assignedLetter = "";
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string candidate = lines[i].Trim().TrimEnd(':', '\\').ToUpperInvariant();
                    if (candidate.Length == 1 && char.IsLetter(candidate[0]))
                    {
                        assignedLetter = candidate;
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(assignedLetter))
                throw new InvalidOperationException("ISO 마운트는 실행되었으나 가상 드라이브 문자를 확인할 수 없습니다.");

            MountedIsoEntry entry = new MountedIsoEntry
            {
                letter = assignedLetter,
                drivePath = assignedLetter + ":\\",
                isoPath = fullPath,
                fileName = Path.GetFileName(fullPath)
            };

            lock (_isoLock)
            {
                _trackedMountedIsos[assignedLetter] = entry;
            }
            return entry;
        }

        public MountedIsoEntry UnmountIso(string letterOrIsoPath)
        {
            if (string.IsNullOrWhiteSpace(letterOrIsoPath))
                throw new ArgumentException("마운트 해제할 대상이 지정되지 않았습니다.");

            string raw = letterOrIsoPath.Trim();
            string targetLetter = "";
            string targetIsoPath = "";

            string stripped = raw.TrimEnd('\\', ':').ToUpperInvariant();
            if (stripped.Length == 1 && char.IsLetter(stripped[0]))
            {
                targetLetter = stripped;
            }
            else
            {
                targetIsoPath = Path.GetFullPath(raw);
            }

            MountedIsoEntry matched = null;
            List<MountedIsoEntry> current = GetMountedIsos();
            for (int i = 0; i < current.Count; i++)
            {
                if (!string.IsNullOrEmpty(targetLetter) &&
                    string.Equals(current[i].letter, targetLetter, StringComparison.OrdinalIgnoreCase))
                {
                    matched = current[i];
                    break;
                }
                if (!string.IsNullOrEmpty(targetIsoPath) &&
                    string.Equals(current[i].isoPath, targetIsoPath, StringComparison.OrdinalIgnoreCase))
                {
                    matched = current[i];
                    break;
                }
            }

            if (matched != null)
            {
                targetLetter = matched.letter;
                targetIsoPath = matched.isoPath;
            }

            Dictionary<string, string> env = new Dictionary<string, string>();
            string unmountScript;
            if (!string.IsNullOrEmpty(targetIsoPath))
            {
                env["FINDER_ISO_PATH"] = targetIsoPath;
                unmountScript =
                    "$ErrorActionPreference = 'Stop'; " +
                    "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                    "Dismount-DiskImage -ImagePath $env:FINDER_ISO_PATH | Out-Null";
            }
            else if (!string.IsNullOrEmpty(targetLetter))
            {
                env["FINDER_ISO_LETTER"] = targetLetter;
                unmountScript =
                    "$ErrorActionPreference = 'Stop'; " +
                    "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                    "$vol = Get-Volume -DriveLetter $env:FINDER_ISO_LETTER -ErrorAction Stop; " +
                    "$img = $vol | Get-DiskImage -ErrorAction Stop; " +
                    "$img | Dismount-DiskImage | Out-Null";
            }
            else
            {
                throw new InvalidOperationException("마운트 해제할 ISO 이미지를 찾을 수 없습니다.");
            }

            string stdout;
            string stderr;
            int exitCode = RunHiddenPowerShell(unmountScript, env, out stdout, out stderr, 20000);
            if (exitCode != 0)
            {
                string errMsg = string.IsNullOrWhiteSpace(stderr) ? "ISO 마운트 해제에 실패했습니다." : stderr.Trim();
                throw new InvalidOperationException(errMsg);
            }

            lock (_isoLock)
            {
                if (!string.IsNullOrEmpty(targetLetter))
                {
                    _trackedMountedIsos.Remove(targetLetter);
                }
                else if (!string.IsNullOrEmpty(targetIsoPath))
                {
                    List<string> keys = new List<string>();
                    foreach (KeyValuePair<string, MountedIsoEntry> kv in _trackedMountedIsos)
                    {
                        if (string.Equals(kv.Value.isoPath, targetIsoPath, StringComparison.OrdinalIgnoreCase))
                            keys.Add(kv.Key);
                    }
                    for (int i = 0; i < keys.Count; i++) _trackedMountedIsos.Remove(keys[i]);
                }
            }

            if (matched != null) return matched;
            return new MountedIsoEntry
            {
                letter = targetLetter,
                drivePath = string.IsNullOrEmpty(targetLetter) ? "" : (targetLetter + ":\\"),
                isoPath = targetIsoPath,
                fileName = string.IsNullOrEmpty(targetIsoPath) ? (targetLetter + ":") : Path.GetFileName(targetIsoPath)
            };
        }

        private static int RunHiddenPowerShell(
            string script,
            Dictionary<string, string> envVars,
            out string stdout,
            out string stderr,
            int timeoutMs)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "powershell.exe";
            psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            if (envVars != null)
            {
                foreach (KeyValuePair<string, string> kv in envVars)
                {
                    psi.EnvironmentVariables[kv.Key] = kv.Value ?? "";
                }
            }

            using (Process proc = new Process())
            {
                proc.StartInfo = psi;
                proc.Start();
                stdout = proc.StandardOutput.ReadToEnd();
                stderr = proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(); } catch { }
                    throw new TimeoutException("ISO 작업 시간이 초과되었습니다.");
                }
                return proc.ExitCode;
            }
        }

        public List<DriveEntry> GetDrives()
        {
            List<DriveEntry> result = new List<DriveEntry>();
            DriveInfo[] drives = DriveInfo.GetDrives();
            for (int i = 0; i < drives.Length; i++)
            {
                DriveInfo d = drives[i];
                try
                {
                    if (!d.IsReady) continue;
                    string letter = d.Name.TrimEnd('\\');
                    string vol = d.VolumeLabel;
                    string display;
                    if (!string.IsNullOrWhiteSpace(vol))
                    {
                        display = string.Format("{0} ({1})", vol, letter);
                    }
                    else if (d.DriveType == DriveType.Fixed)
                    {
                        display = string.Format("로컬 디스크 ({0})", letter);
                    }
                    else if (d.DriveType == DriveType.Removable)
                    {
                        display = string.Format("이동식 디스크 ({0})", letter);
                    }
                    else if (d.DriveType == DriveType.Network)
                    {
                        display = string.Format("네트워크 드라이브 ({0})", letter);
                    }
                    else
                    {
                        display = string.Format("드라이브 ({0})", letter);
                    }

                    result.Add(new DriveEntry
                    {
                        path = d.RootDirectory.FullName,
                        label = display,
                        driveType = d.DriveType.ToString(),
                        freeSpace = FormatBytes((ulong)Math.Max(0, d.AvailableFreeSpace))
                    });
                }
                catch { }
            }
            return result;
        }

        private static string GetKnownFolderPathSafe(Guid folderId, string fallback)
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                int hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out ptr);
                if (hr == 0 && ptr != IntPtr.Zero)
                {
                    string resolved = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrWhiteSpace(resolved))
                        return resolved;
                }
            }
            catch { }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { Marshal.FreeCoTaskMem(ptr); } catch { }
                }
            }
            return fallback;
        }

        private class OneDriveAccountInfo
        {
            public string Label;
            public string FolderPath;
            public string Email;
        }

        private static List<OneDriveAccountInfo> DetectOneDriveAccounts()
        {
            List<OneDriveAccountInfo> result = new List<OneDriveAccountInfo>();
            HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using (RegistryKey accountsKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
                {
                    if (accountsKey != null)
                    {
                        string[] subNames = accountsKey.GetSubKeyNames();
                        Array.Sort(subNames, StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < subNames.Length; i++)
                        {
                            using (RegistryKey sub = accountsKey.OpenSubKey(subNames[i]))
                            {
                                if (sub == null) continue;
                                string folder = sub.GetValue("UserFolder") as string;
                                string email = sub.GetValue("UserEmail") as string;
                                string displayName = sub.GetValue("DisplayName") as string;
                                if (string.IsNullOrWhiteSpace(folder)) continue;

                                string norm = folder.Trim().TrimEnd('\\');
                                if (string.IsNullOrEmpty(norm) || !Directory.Exists(norm)) continue;
                                if (seenPaths.Contains(norm)) continue;
                                seenPaths.Add(norm);

                                string baseLabel = Path.GetFileName(norm);
                                if (string.IsNullOrWhiteSpace(baseLabel)) baseLabel = "OneDrive";
                                if (!string.IsNullOrWhiteSpace(displayName) &&
                                    baseLabel.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) &&
                                    !displayName.Equals("Personal", StringComparison.OrdinalIgnoreCase))
                                {
                                    baseLabel = "OneDrive - " + displayName.Trim();
                                }

                                string fullLabel = !string.IsNullOrWhiteSpace(email)
                                    ? string.Format("{0} ({1})", baseLabel, email.Trim())
                                    : baseLabel;

                                result.Add(new OneDriveAccountInfo
                                {
                                    Label = fullLabel,
                                    FolderPath = norm,
                                    Email = email != null ? email.Trim() : ""
                                });
                            }
                        }
                    }
                }
            }
            catch { }

            // Fallback to OneDrive environment variables if registry yielded none
            if (result.Count == 0)
            {
                string[] envVars = new string[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" };
                for (int i = 0; i < envVars.Length; i++)
                {
                    string envVal = Environment.GetEnvironmentVariable(envVars[i]);
                    if (string.IsNullOrWhiteSpace(envVal)) continue;
                    string norm = envVal.Trim().TrimEnd('\\');
                    if (string.IsNullOrEmpty(norm) || !Directory.Exists(norm)) continue;
                    if (seenPaths.Contains(norm)) continue;
                    seenPaths.Add(norm);

                    string baseLabel = Path.GetFileName(norm);
                    if (string.IsNullOrWhiteSpace(baseLabel)) baseLabel = "OneDrive";
                    result.Add(new OneDriveAccountInfo
                    {
                        Label = baseLabel,
                        FolderPath = norm,
                        Email = ""
                    });
                }
            }

            return result;
        }

        private static void DetectOneDrive(string userProfile, out string oneDrivePath, out string accountEmail)
        {
            oneDrivePath = "";
            accountEmail = "";

            string envDefault = Environment.GetEnvironmentVariable("OneDrive");
            string envCommercial = Environment.GetEnvironmentVariable("OneDriveCommercial");
            string envConsumer = Environment.GetEnvironmentVariable("OneDriveConsumer");

            // Check HKCU\Software\Microsoft\OneDrive\Accounts for logged-in account email and folder
            try
            {
                using (RegistryKey accountsKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
                {
                    if (accountsKey != null)
                    {
                        string[] subNames = accountsKey.GetSubKeyNames();
                        string bestPath = "";
                        string bestEmail = "";
                        int bestScore = -1;

                        for (int i = 0; i < subNames.Length; i++)
                        {
                            using (RegistryKey sub = accountsKey.OpenSubKey(subNames[i]))
                            {
                                if (sub == null) continue;
                                string folder = sub.GetValue("UserFolder") as string;
                                string email = sub.GetValue("UserEmail") as string;
                                if (string.IsNullOrWhiteSpace(folder)) continue;

                                int score = 0;
                                if (Directory.Exists(folder)) score += 10;
                                if (!string.IsNullOrWhiteSpace(envDefault) &&
                                    string.Equals(folder.TrimEnd('\\'), envDefault.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                                {
                                    score += 5;
                                }
                                if (!string.IsNullOrWhiteSpace(email)) score += 2;

                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    bestPath = folder;
                                    bestEmail = email ?? "";
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(bestPath))
                        {
                            oneDrivePath = bestPath;
                            accountEmail = bestEmail;
                        }
                    }
                }
            }
            catch { }

            // Fallback to environment variables
            if (string.IsNullOrWhiteSpace(oneDrivePath) || !Directory.Exists(oneDrivePath))
            {
                string[] envCandidates = new string[] { envDefault, envCommercial, envConsumer };
                for (int i = 0; i < envCandidates.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(envCandidates[i]) && Directory.Exists(envCandidates[i]))
                    {
                        oneDrivePath = envCandidates[i];
                        break;
                    }
                }
            }

            // Final fallback to %USERPROFILE%\OneDrive
            if (string.IsNullOrWhiteSpace(oneDrivePath) && !string.IsNullOrWhiteSpace(userProfile))
            {
                string candidate = Path.Combine(userProfile, "OneDrive");
                if (Directory.Exists(candidate))
                {
                    oneDrivePath = candidate;
                }
                else
                {
                    oneDrivePath = candidate;
                }
            }
        }

        public List<QuickFolderEntry> GetQuickFolders()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
                desktop = GetKnownFolderPathSafe(FOLDERID_Desktop, Path.Combine(userProfile, "Desktop"));

            string downloads = GetKnownFolderPathSafe(FOLDERID_Downloads, Path.Combine(userProfile, "Downloads"));

            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
                documents = GetKnownFolderPathSafe(FOLDERID_Documents, Path.Combine(userProfile, "Documents"));

            string oneDrivePath;
            string oneDriveEmail;
            DetectOneDrive(userProfile, out oneDrivePath, out oneDriveEmail);

            bool hasDesktop = !string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop);
            bool hasDownloads = !string.IsNullOrWhiteSpace(downloads) && Directory.Exists(downloads);
            bool hasDocuments = !string.IsNullOrWhiteSpace(documents) && Directory.Exists(documents);
            bool hasOneDrive = !string.IsNullOrWhiteSpace(oneDrivePath) && Directory.Exists(oneDrivePath);

            string odTooltip = hasOneDrive
                ? (!string.IsNullOrWhiteSpace(oneDriveEmail)
                    ? string.Format("Windows 로그인 계정: {0} ({1})", oneDriveEmail, oneDrivePath)
                    : oneDrivePath)
                : "OneDrive 폴더를 찾을 수 없습니다";

            return new List<QuickFolderEntry>
            {
                new QuickFolderEntry
                {
                    key = "Desktop",
                    label = "바탕화면",
                    subLabel = "Desktop",
                    path = desktop ?? "",
                    tooltip = hasDesktop ? desktop : "바탕화면 폴더를 찾을 수 없습니다",
                    available = hasDesktop
                },
                new QuickFolderEntry
                {
                    key = "Downloads",
                    label = "다운로드",
                    subLabel = "Downloads",
                    path = downloads ?? "",
                    tooltip = hasDownloads ? downloads : "다운로드 폴더를 찾을 수 없습니다",
                    available = hasDownloads
                },
                new QuickFolderEntry
                {
                    key = "Documents",
                    label = "문서",
                    subLabel = "Documents",
                    path = documents ?? "",
                    tooltip = hasDocuments ? documents : "문서 폴더를 찾을 수 없습니다",
                    available = hasDocuments
                },
                new QuickFolderEntry
                {
                    key = "OneDrive",
                    label = "OneDrive",
                    subLabel = !string.IsNullOrWhiteSpace(oneDriveEmail) ? oneDriveEmail : "OneDrive",
                    path = oneDrivePath ?? "",
                    tooltip = odTooltip,
                    available = hasOneDrive
                }
            };
        }

        public DirectoryListingResult ListDirectory(string rawPath)
        {
            if (IsThisPcPath(rawPath))
            {
                return ListThisPc();
            }

            string target = NormalizePath(rawPath);
            if (string.IsNullOrEmpty(target))
                throw new ArgumentException("유효한 경로가 아닙니다.");

            // Check if this is a bare UNC server root like \\172.3.2.1
            if (IsUncServerRoot(target))
            {
                return ListUncHostShares(target);
            }

            if (!Directory.Exists(target))
            {
                throw new DirectoryNotFoundException("경로를 찾을 수 없습니다: " + target);
            }

            DirectoryInfo dirInfo = new DirectoryInfo(target);
            DirectoryListingResult res = new DirectoryListingResult();
            res.path = dirInfo.FullName;
            BuildBreadcrumbs(dirInfo.FullName, res);
            res.freeSpace = GetFreeSpaceLabel(dirInfo.FullName);

            int idx = 0;
            foreach (DirectoryInfo sub in dirInfo.EnumerateDirectories())
            {
                try
                {
                    bool isHidden = ((sub.Attributes & FileAttributes.Hidden) != 0) ||
                                    ((sub.Attributes & FileAttributes.System) != 0) ||
                                    sub.Name.StartsWith(".");

                    bool isEmpty = false;
                    try
                    {
                        using (IEnumerator<string> en = Directory.EnumerateFileSystemEntries(sub.FullName).GetEnumerator())
                        {
                            isEmpty = !en.MoveNext();
                        }
                    }
                    catch
                    {
                        isEmpty = false;
                    }

                    res.items.Add(new FileEntry
                    {
                        id = "d_" + (idx++),
                        name = sub.Name,
                        path = sub.FullName,
                        type = "folder",
                        ext = "",
                        sizeBytes = 0,
                        date = sub.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        hidden = isHidden,
                        isEmpty = isEmpty,
                        iconUrl = GetShellIconDataUrl(sub.FullName, true, "")
                    });
                }
                catch { }
            }

            foreach (FileInfo file in dirInfo.EnumerateFiles())
            {
                try
                {
                    bool isHidden = ((file.Attributes & FileAttributes.Hidden) != 0) ||
                                    ((file.Attributes & FileAttributes.System) != 0) ||
                                    file.Name.StartsWith(".");

                    res.items.Add(new FileEntry
                    {
                        id = "f_" + (idx++),
                        name = file.Name,
                        path = file.FullName,
                        type = "file",
                        ext = file.Extension,
                        sizeBytes = file.Length,
                        date = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        hidden = isHidden,
                        iconUrl = GetShellIconDataUrl(file.FullName, false, file.Extension)
                    });
                }
                catch { }
            }

            return res;
        }

        public DirectoryListingResult ListThisPc()
        {
            DirectoryListingResult res = new DirectoryListingResult();
            res.path = ThisPcPath;
            res.root = ThisPcPath;

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
                desktop = GetKnownFolderPathSafe(FOLDERID_Desktop, Path.Combine(userProfile, "Desktop"));

            string downloads = GetKnownFolderPathSafe(FOLDERID_Downloads, Path.Combine(userProfile, "Downloads"));

            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
                documents = GetKnownFolderPathSafe(FOLDERID_Documents, Path.Combine(userProfile, "Documents"));

            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrWhiteSpace(pictures))
                pictures = GetKnownFolderPathSafe(FOLDERID_Pictures, Path.Combine(userProfile, "Pictures"));

            string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (string.IsNullOrWhiteSpace(music))
                music = GetKnownFolderPathSafe(FOLDERID_Music, Path.Combine(userProfile, "Music"));

            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrWhiteSpace(videos))
                videos = GetKnownFolderPathSafe(FOLDERID_Videos, Path.Combine(userProfile, "Videos"));

            string[,] specialFolders = new string[,]
            {
                { "바탕화면", desktop },
                { "다운로드", downloads },
                { "문서", documents },
                { "사진", pictures },
                { "음악", music },
                { "동영상", videos }
            };

            int idx = 0;
            for (int i = 0; i < specialFolders.GetLength(0); i++)
            {
                string label = specialFolders[i, 0];
                string folderPath = specialFolders[i, 1];
                if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) continue;

                string dateStr = "";
                try
                {
                    dateStr = new DirectoryInfo(folderPath).LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                }
                catch { }

                res.items.Add(new FileEntry
                {
                    id = "pc_f_" + (idx++),
                    name = label,
                    path = folderPath,
                    type = "folder",
                    ext = "special",
                    sizeBytes = 0,
                    date = dateStr,
                    hidden = false,
                    isEmpty = false,
                    iconUrl = GetExactPathIconDataUrl(folderPath, true)
                });
            }

            // Logged-in OneDrive accounts
            List<OneDriveAccountInfo> oneDrives = DetectOneDriveAccounts();
            for (int i = 0; i < oneDrives.Count; i++)
            {
                OneDriveAccountInfo od = oneDrives[i];
                string dateStr = "";
                try
                {
                    dateStr = new DirectoryInfo(od.FolderPath).LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                }
                catch { }

                res.items.Add(new FileEntry
                {
                    id = "pc_od_" + (idx++),
                    name = od.Label,
                    path = od.FolderPath,
                    type = "folder",
                    ext = "onedrive",
                    sizeBytes = 0,
                    date = dateStr,
                    hidden = false,
                    isEmpty = false,
                    iconUrl = GetExactPathIconDataUrl(od.FolderPath, true)
                });
            }

            int driveCount = 0;
            DriveInfo[] drives = DriveInfo.GetDrives();
            for (int i = 0; i < drives.Length; i++)
            {
                DriveInfo d = drives[i];
                try
                {
                    if (!d.IsReady) continue;
                    string letter = d.Name.TrimEnd('\\');
                    string vol = d.VolumeLabel;
                    string display;
                    if (!string.IsNullOrWhiteSpace(vol))
                    {
                        display = string.Format("{0} ({1})", vol, letter);
                    }
                    else if (d.DriveType == DriveType.Fixed)
                    {
                        display = string.Format("로컬 디스크 ({0})", letter);
                    }
                    else if (d.DriveType == DriveType.Removable)
                    {
                        display = string.Format("이동식 디스크 ({0})", letter);
                    }
                    else if (d.DriveType == DriveType.Network)
                    {
                        display = string.Format("네트워크 드라이브 ({0})", letter);
                    }
                    else if (d.DriveType == DriveType.CDRom)
                    {
                        display = string.Format("광학 드라이브 ({0})", letter);
                    }
                    else
                    {
                        display = string.Format("드라이브 ({0})", letter);
                    }

                    long totalSize = 0;
                    long freeSpace = 0;
                    try { totalSize = Math.Max(0, d.TotalSize); } catch { }
                    try { freeSpace = Math.Max(0, d.AvailableFreeSpace); } catch { }

                    string spaceSummary = totalSize > 0
                        ? string.Format("여유 {0} / {1}", FormatBytes((ulong)freeSpace), FormatBytes((ulong)totalSize))
                        : "";

                    res.items.Add(new FileEntry
                    {
                        id = "pc_d_" + (idx++),
                        name = display,
                        path = d.RootDirectory.FullName,
                        type = "folder",
                        ext = "drive",
                        sizeBytes = totalSize,
                        date = spaceSummary,
                        hidden = false,
                        isEmpty = false,
                        iconUrl = GetExactPathIconDataUrl(d.RootDirectory.FullName, true)
                    });
                    driveCount++;
                }
                catch { }
            }

            res.freeSpace = string.Format("드라이브 {0}개", driveCount);
            return res;
        }

        private DirectoryListingResult ListUncHostShares(string serverUnc)
        {
            string host = serverUnc.TrimEnd('\\');
            DirectoryListingResult res = new DirectoryListingResult();
            res.path = host;
            res.root = host;
            res.freeSpace = "네트워크 공유";

            IntPtr bufPtr = IntPtr.Zero;
            int entriesRead = 0;
            int totalEntries = 0;
            int resumeHandle = 0;

            int ret = NetShareEnum(host, 1, ref bufPtr, MAX_PREFERRED_LENGTH, ref entriesRead, ref totalEntries, ref resumeHandle);
            if (ret != 0)
            {
                throw new IOException(string.Format("네트워크 호스트에 연결할 수 없습니다 ({0}, 오류 코드 {1}). 공유 폴더 경로(예: {0}\\공유폴더)를 직접 입력해 보세요.", host, ret));
            }

            try
            {
                int structSize = Marshal.SizeOf(typeof(SHARE_INFO_1));
                IntPtr current = bufPtr;
                int idx = 0;
                for (int i = 0; i < entriesRead; i++)
                {
                    SHARE_INFO_1 info = (SHARE_INFO_1)Marshal.PtrToStructure(current, typeof(SHARE_INFO_1));
                    current = new IntPtr(current.ToInt64() + structSize);

                    if ((info.shi1_type & 0x0FFFFFFF) == STYPE_DISKTREE && !info.shi1_netname.EndsWith("$"))
                    {
                        res.items.Add(new FileEntry
                        {
                            id = "s_" + (idx++),
                            name = info.shi1_netname,
                            path = host + "\\" + info.shi1_netname,
                            type = "folder",
                            ext = "",
                            sizeBytes = 0,
                            date = "",
                            iconUrl = GetShellIconDataUrl(host + "\\" + info.shi1_netname, true, "")
                        });
                    }
                }
            }
            finally
            {
                if (bufPtr != IntPtr.Zero) NetApiBufferFree(bufPtr);
            }

            return res;
        }

        private static bool IsUncServerRoot(string path)
        {
            if (!path.StartsWith("\\\\")) return false;
            string rest = path.Substring(2).TrimEnd('\\');
            return rest.Length > 0 && rest.IndexOf('\\') < 0;
        }

        private static void BuildBreadcrumbs(string fullPath, DirectoryListingResult res)
        {
            if (fullPath.StartsWith("\\\\"))
            {
                string trimmed = fullPath.Substring(2).TrimEnd('\\');
                string[] parts = trimmed.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    res.root = "\\\\" + parts[0] + "\\" + parts[1];
                    string running = res.root;
                    for (int i = 2; i < parts.Length; i++)
                    {
                        running = running + "\\" + parts[i];
                        res.segments.Add(new BreadcrumbSegment { name = parts[i], path = running });
                    }
                }
                else
                {
                    res.root = fullPath;
                }
                return;
            }

            string root = Path.GetPathRoot(fullPath);
            res.root = root;
            string remainder = fullPath.Length > root.Length ? fullPath.Substring(root.Length) : "";
            string[] segs = remainder.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            string acc = root.TrimEnd('\\');
            for (int i = 0; i < segs.Length; i++)
            {
                acc = acc + "\\" + segs[i];
                res.segments.Add(new BreadcrumbSegment { name = segs[i], path = acc });
            }
        }

        private static string NormalizePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (IsThisPcPath(raw)) return ThisPcPath;
            if (SynologyService.IsSynologyPath(raw))
            {
                string qcid, remote;
                if (SynologyService.TryParsePath(raw, out qcid, out remote))
                {
                    return SynologyService.BuildVirtualPath(qcid, remote);
                }
                return raw.Trim();
            }
            string p = raw.Trim().Replace('/', '\\');
            if (p.Length == 2 && char.IsLetter(p[0]) && p[1] == ':')
                return char.ToUpperInvariant(p[0]) + ":\\";
            if (p.Length > 3 && !p.StartsWith("\\\\"))
                p = p.TrimEnd('\\');
            return p;
        }

        private static string GetFreeSpaceLabel(string path)
        {
            try
            {
                ulong freeAvail, totalBytes, totalFree;
                if (GetDiskFreeSpaceEx(path, out freeAvail, out totalBytes, out totalFree))
                {
                    return FormatBytes(freeAvail);
                }
            }
            catch { }
            return "";
        }

        public static string FormatBytes(ulong bytes)
        {
            string[] units = new string[] { "B", "KB", "MB", "GB", "TB" };
            double val = bytes;
            int idx = 0;
            while (val >= 1024.0 && idx < units.Length - 1)
            {
                val /= 1024.0;
                idx++;
            }
            return string.Format("{0:0.0} {1}", val, units[idx]);
        }

        #endregion

        #region File Operations

        public void CreateFolder(string parentPath, string name)
        {
            if (IsThisPcPath(parentPath))
                throw new InvalidOperationException("내 PC 화면에서는 새 폴더를 만들 수 없습니다. 드라이브나 폴더 안으로 이동하세요.");
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("폴더 이름을 입력하세요.");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("폴더 이름에 사용할 수 없는 문자가 포함되어 있습니다.");
            string full = Path.Combine(parentPath, name.Trim());
            if (Directory.Exists(full) || File.Exists(full))
                throw new IOException("같은 이름의 파일이나 폴더가 이미 존재합니다.");
            Directory.CreateDirectory(full);
        }

        public void CreateFile(string parentPath, string name)
        {
            if (IsThisPcPath(parentPath))
                throw new InvalidOperationException("내 PC 화면에서는 새 파일을 만들 수 없습니다. 드라이브나 폴더 안으로 이동하세요.");
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("파일 이름을 입력하세요.");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("파일 이름에 사용할 수 없는 문자가 포함되어 있습니다.");
            string full = Path.Combine(parentPath, name.Trim());
            if (Directory.Exists(full) || File.Exists(full))
                throw new IOException("같은 이름의 파일이나 폴더가 이미 존재합니다.");
            File.WriteAllText(full, string.Empty, new UTF8Encoding(false));
        }

        public void RenameItem(string path, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName))
                throw new ArgumentException("새 이름을 입력하세요.");
            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("이름에 사용할 수 없는 문자가 포함되어 있습니다.");

            string parent = Path.GetDirectoryName(path.TrimEnd('\\'));
            string target = Path.Combine(parent, newName.Trim());
            if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
            {
                // Case-only rename via temp name
                string temp = Path.Combine(parent, ".__dp_tmp_" + Guid.NewGuid().ToString("N"));
                if (Directory.Exists(path))
                {
                    Directory.Move(path, temp);
                    Directory.Move(temp, target);
                }
                else if (File.Exists(path))
                {
                    File.Move(path, temp);
                    File.Move(temp, target);
                }
                return;
            }

            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException("같은 이름의 항목이 이미 존재합니다.");

            if (Directory.Exists(path))
                Directory.Move(path, target);
            else if (File.Exists(path))
                File.Move(path, target);
            else
                throw new FileNotFoundException("항목을 찾을 수 없습니다: " + path);
        }

        public void OpenItem(string path)
        {
            ProcessStartInfo psi = new ProcessStartInfo(path);
            psi.UseShellExecute = true;
            Process.Start(psi);
        }

        public void RevealInExplorer(string path)
        {
            ProcessStartInfo psi = new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"");
            psi.UseShellExecute = true;
            Process.Start(psi);
        }

        public Dictionary<string, object> GetItemProperties(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("경로가 비어 있습니다.");

            string norm = NormalizePath(path);
            bool isFolder = Directory.Exists(norm);
            bool isFile = !isFolder && File.Exists(norm);

            if (!isFolder && !isFile)
                throw new FileNotFoundException("항목을 찾을 수 없습니다: " + norm);

            bool isReadOnlyDrive = false;
            try
            {
                string root = Path.GetPathRoot(norm);
                if (!string.IsNullOrEmpty(root) && !root.StartsWith("\\\\"))
                {
                    DriveInfo di = new DriveInfo(root);
                    if (di.DriveType == DriveType.CDRom)
                        isReadOnlyDrive = true;
                }
            }
            catch { }

            if (isFolder)
            {
                DirectoryInfo dirInfo = new DirectoryInfo(norm);
                FileAttributes attrs = FileAttributes.Directory;
                try { attrs = dirInfo.Attributes; } catch { }

                long totalBytes = 0;
                int fileCount = 0;
                int folderCount = 0;
                bool sizePartial = false;
                Stopwatch sw = Stopwatch.StartNew();
                Stack<string> stack = new Stack<string>();
                stack.Push(dirInfo.FullName);

                while (stack.Count > 0)
                {
                    if (sw.ElapsedMilliseconds > 4000 || (fileCount + folderCount) >= 250000)
                    {
                        sizePartial = true;
                        break;
                    }
                    string cur = stack.Pop();
                    try
                    {
                        DirectoryInfo curDi = new DirectoryInfo(cur);
                        foreach (FileInfo fi in curDi.EnumerateFiles())
                        {
                            fileCount++;
                            try { totalBytes += fi.Length; } catch { }
                            if (fileCount % 500 == 0 && sw.ElapsedMilliseconds > 4000)
                            {
                                sizePartial = true;
                                break;
                            }
                        }
                        if (sizePartial) break;

                        foreach (DirectoryInfo sub in curDi.EnumerateDirectories())
                        {
                            folderCount++;
                            try
                            {
                                if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                                    stack.Push(sub.FullName);
                            }
                            catch { }
                        }
                    }
                    catch { }
                }

                bool isHidden = ((attrs & FileAttributes.Hidden) != 0) ||
                                ((attrs & FileAttributes.System) != 0) ||
                                dirInfo.Name.StartsWith(".");
                bool isReadOnly = isReadOnlyDrive || ((attrs & FileAttributes.ReadOnly) != 0);

                return new Dictionary<string, object>
                {
                    { "isFolder", true },
                    { "name", dirInfo.Name },
                    { "path", dirInfo.FullName },
                    { "parentPath", dirInfo.Parent != null ? dirInfo.Parent.FullName : dirInfo.FullName },
                    { "typeLabel", "파일 폴더" },
                    { "sizeBytes", totalBytes },
                    { "fileCount", fileCount },
                    { "folderCount", folderCount },
                    { "isEmpty", fileCount == 0 && folderCount == 0 && !sizePartial },
                    { "sizePartial", sizePartial },
                    { "date", dirInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm") },
                    { "readOnly", isReadOnly },
                    { "hidden", isHidden }
                };
            }
            else
            {
                FileInfo fileInfo = new FileInfo(norm);
                FileAttributes attrs = FileAttributes.Normal;
                try { attrs = fileInfo.Attributes; } catch { }

                string ext = (fileInfo.Extension ?? "").TrimStart('.').ToUpperInvariant();
                string typeLabel = string.IsNullOrEmpty(ext) ? "파일" : (ext + " 파일");
                bool isHidden = ((attrs & FileAttributes.Hidden) != 0) ||
                                ((attrs & FileAttributes.System) != 0) ||
                                fileInfo.Name.StartsWith(".");
                bool isReadOnly = isReadOnlyDrive || ((attrs & FileAttributes.ReadOnly) != 0);

                return new Dictionary<string, object>
                {
                    { "isFolder", false },
                    { "name", fileInfo.Name },
                    { "path", fileInfo.FullName },
                    { "parentPath", fileInfo.DirectoryName ?? "" },
                    { "typeLabel", typeLabel },
                    { "sizeBytes", fileInfo.Length },
                    { "fileCount", 0 },
                    { "folderCount", 0 },
                    { "isEmpty", false },
                    { "sizePartial", false },
                    { "date", fileInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm") },
                    { "readOnly", isReadOnly },
                    { "hidden", isHidden }
                };
            }
        }

        public List<string> CheckConflicts(List<string> sources, string destinationDir)
        {
            List<string> conflicts = new List<string>();
            if (sources == null || string.IsNullOrWhiteSpace(destinationDir))
                return conflicts;

            string destNorm = NormalizePath(destinationDir);
            if (string.IsNullOrEmpty(destNorm) || !Directory.Exists(destNorm))
                return conflicts;

            for (int i = 0; i < sources.Count; i++)
            {
                string src = sources[i];
                if (string.IsNullOrWhiteSpace(src)) continue;
                string itemName;
                if (SynologyService.IsSynologyPath(src))
                {
                    string sq, sr;
                    if (!SynologyService.TryParsePath(src, out sq, out sr)) continue;
                    itemName = SynologyService.GetRemoteName(sr);
                }
                else
                {
                    itemName = Path.GetFileName(src.TrimEnd('\\'));
                }
                if (string.IsNullOrEmpty(itemName)) continue;

                string targetPath = Path.Combine(destNorm, itemName);
                if (!SynologyService.IsSynologyPath(src))
                {
                    try
                    {
                        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    catch { }
                }

                if (File.Exists(targetPath) || Directory.Exists(targetPath))
                {
                    conflicts.Add(itemName);
                }
            }

            return conflicts;
        }

        private class TransferMetrics
        {
            private readonly Stopwatch _sw;
            private readonly Queue<KeyValuePair<long, long>> _samples;
            private long _windowBytes;
            private long _lastReportMs;
            public long TotalBytes;
            public long TransferredBytes;
            public int TotalFiles;
            public int CompletedFiles;

            public TransferMetrics(long totalBytes, int totalFiles)
            {
                _sw = Stopwatch.StartNew();
                _samples = new Queue<KeyValuePair<long, long>>();
                TotalBytes = totalBytes;
                TotalFiles = totalFiles;
                _lastReportMs = -1000;
            }

            public void AddBytes(long delta)
            {
                if (delta <= 0) return;
                TransferredBytes += delta;
                long now = _sw.ElapsedMilliseconds;
                _samples.Enqueue(new KeyValuePair<long, long>(now, delta));
                _windowBytes += delta;
                PruneOld(now);
            }

            private void PruneOld(long nowMs)
            {
                const long windowMs = 1200; // 1.2s sliding window for smooth real-time speed
                while (_samples.Count > 0 && (nowMs - _samples.Peek().Key) > windowMs)
                {
                    _windowBytes -= _samples.Dequeue().Value;
                }
                if (_windowBytes < 0) _windowBytes = 0;
            }

            public bool ShouldReport(bool force)
            {
                long now = _sw.ElapsedMilliseconds;
                if (force || (now - _lastReportMs) >= 150)
                {
                    _lastReportMs = now;
                    return true;
                }
                return false;
            }

            public double GetPercent()
            {
                if (TotalBytes > 0)
                {
                    double p = (TransferredBytes * 100.0) / TotalBytes;
                    if (p < 0) return 0;
                    if (p > 99.9) return 99.9;
                    return p;
                }
                if (TotalFiles > 0)
                {
                    return Math.Min(99.9, (CompletedFiles * 100.0) / TotalFiles);
                }
                return 0;
            }

            public string GetRealtimeSpeedText()
            {
                long now = _sw.ElapsedMilliseconds;
                PruneOld(now);
                if (_samples.Count == 0 || _windowBytes <= 0)
                {
                    return TransferredBytes > 0 ? "0.0 B/s" : "-";
                }
                long oldest = _samples.Peek().Key;
                double spanSec = Math.Max(0.15, (now - oldest) / 1000.0);
                // During the very first 1.2s of transfer, use elapsed time from start for accuracy
                if (now < 1200)
                {
                    spanSec = Math.Max(0.05, now / 1000.0);
                }
                return FormatSpeed(_windowBytes, spanSec);
            }

            public string GetAverageSpeedText()
            {
                double secs = _sw.Elapsed.TotalSeconds;
                if (TransferredBytes <= 0 || secs <= 0.001) return "완료";
                return FormatSpeed(TransferredBytes, secs);
            }
        }

        private static void ScanSources(List<string> sources, CancellationToken token, out long totalBytes, out int totalFiles)
        {
            totalBytes = 0;
            totalFiles = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string src = sources[i];
                try
                {
                    if (File.Exists(src))
                    {
                        totalFiles++;
                        totalBytes += new FileInfo(src).Length;
                    }
                    else if (Directory.Exists(src))
                    {
                        ScanDirectoryRecursive(src, token, ref totalBytes, ref totalFiles);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        private static void ScanDirectoryRecursive(string dir, CancellationToken token, ref long totalBytes, ref int totalFiles)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        totalFiles++;
                        totalBytes += new FileInfo(f).Length;
                    }
                    catch { }
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    token.ThrowIfCancellationRequested();
                    ScanDirectoryRecursive(sub, token, ref totalBytes, ref totalFiles);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        public OperationResult TransferItems(
            List<string> sources,
            string destinationDir,
            bool isMove,
            string conflictMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            string opName = isMove ? "move" : "copy";

            if (!Directory.Exists(destinationDir))
                throw new DirectoryNotFoundException("대상 폴더를 찾을 수 없습니다: " + destinationDir);

            string destNorm = Path.GetFullPath(destinationDir).TrimEnd('\\') + "\\";

            // Pre-scan exact total bytes & total files (including inside folders) for real-time progress
            long scannedBytes = 0;
            int scannedFiles = 0;
            try
            {
                ScanSources(sources, token, out scannedBytes, out scannedFiles);
            }
            catch (OperationCanceledException)
            {
                result.cancelled = true;
                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = destinationDir,
                    speedText = "중단됨",
                    completed = 0,
                    total = sources.Count,
                    percent = 0,
                    done = true,
                    cancelled = true
                });
                return result;
            }

            int displayTotal = scannedFiles > 0 ? scannedFiles : sources.Count;
            TransferMetrics metrics = new TransferMetrics(scannedBytes, displayTotal);

            for (int i = 0; i < sources.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }

                string src = sources[i];
                string itemName = Path.GetFileName(src.TrimEnd('\\'));
                string targetPath = Path.Combine(destinationDir, itemName);

                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = itemName + " → " + destinationDir,
                    speedText = metrics.GetRealtimeSpeedText(),
                    completed = metrics.CompletedFiles,
                    total = displayTotal,
                    percent = metrics.GetPercent(),
                    done = false,
                    cancelled = false
                });

                try
                {
                    bool isDir = Directory.Exists(src);
                    bool isFile = !isDir && File.Exists(src);
                    if (!isDir && !isFile)
                    {
                        result.errors.Add(itemName + ": 원본을 찾을 수 없습니다.");
                        continue;
                    }

                    // Guard against copying/moving a folder into itself
                    if (isDir)
                    {
                        string srcNorm = Path.GetFullPath(src).TrimEnd('\\') + "\\";
                        if (destNorm.StartsWith(srcNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            result.errors.Add(itemName + ": 폴더를 자기 자신 또는 하위 폴더로 복사/이동할 수 없습니다.");
                            continue;
                        }
                    }

                    bool targetExists = File.Exists(targetPath) || Directory.Exists(targetPath);
                    if (targetExists)
                    {
                        if (conflictMode == "skip")
                        {
                            continue;
                        }
                        else if (conflictMode == "rename")
                        {
                            targetPath = GetUniquePath(destinationDir, itemName, isDir);
                        }
                        else if (conflictMode == "overwrite")
                        {
                            if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (isFile && File.Exists(targetPath))
                                File.Delete(targetPath);
                        }
                    }

                    if (isFile)
                    {
                        if (isMove && SameVolume(src, targetPath))
                        {
                            long fileLen = 0;
                            try { fileLen = new FileInfo(src).Length; } catch { }
                            File.Move(src, targetPath);
                            metrics.AddBytes(fileLen);
                            metrics.CompletedFiles++;
                            if (metrics.ShouldReport(true))
                            {
                                reportProgress(new ProgressPayload
                                {
                                    operation = opName,
                                    detail = itemName + " → " + destinationDir,
                                    speedText = metrics.GetRealtimeSpeedText(),
                                    completed = metrics.CompletedFiles,
                                    total = displayTotal,
                                    percent = metrics.GetPercent(),
                                    done = false,
                                    cancelled = false
                                });
                            }
                        }
                        else
                        {
                            CopyFileWithProgress(src, targetPath, token, delegate(long deltaBytes)
                            {
                                metrics.AddBytes(deltaBytes);
                                if (metrics.ShouldReport(false))
                                {
                                    reportProgress(new ProgressPayload
                                    {
                                        operation = opName,
                                        detail = itemName + " → " + destinationDir,
                                        speedText = metrics.GetRealtimeSpeedText(),
                                        completed = metrics.CompletedFiles,
                                        total = displayTotal,
                                        percent = metrics.GetPercent(),
                                        done = false,
                                        cancelled = false
                                    });
                                }
                            });
                            metrics.CompletedFiles++;
                            if (isMove && !token.IsCancellationRequested)
                            {
                                File.Delete(src);
                            }
                            reportProgress(new ProgressPayload
                            {
                                operation = opName,
                                detail = itemName + " → " + destinationDir,
                                speedText = metrics.GetRealtimeSpeedText(),
                                completed = metrics.CompletedFiles,
                                total = displayTotal,
                                percent = metrics.GetPercent(),
                                done = false,
                                cancelled = false
                            });
                        }
                    }
                    else
                    {
                        if (isMove && SameVolume(src, targetPath) && !Directory.Exists(targetPath))
                        {
                            long dirBytes = 0;
                            int dirFiles = 0;
                            ScanDirectoryRecursive(src, token, ref dirBytes, ref dirFiles);
                            Directory.Move(src, targetPath);
                            metrics.AddBytes(dirBytes);
                            metrics.CompletedFiles += dirFiles;
                            reportProgress(new ProgressPayload
                            {
                                operation = opName,
                                detail = itemName + " → " + destinationDir,
                                speedText = metrics.GetRealtimeSpeedText(),
                                completed = metrics.CompletedFiles,
                                total = displayTotal,
                                percent = metrics.GetPercent(),
                                done = false,
                                cancelled = false
                            });
                        }
                        else
                        {
                            CopyDirectoryRecursive(
                                src,
                                targetPath,
                                itemName,
                                conflictMode == "overwrite",
                                token,
                                delegate(string relFileName, long deltaBytes, bool fileFinished)
                                {
                                    if (deltaBytes > 0) metrics.AddBytes(deltaBytes);
                                    if (fileFinished) metrics.CompletedFiles++;
                                    if (metrics.ShouldReport(fileFinished))
                                    {
                                        reportProgress(new ProgressPayload
                                        {
                                            operation = opName,
                                            detail = relFileName + " → " + destinationDir,
                                            speedText = metrics.GetRealtimeSpeedText(),
                                            completed = metrics.CompletedFiles,
                                            total = displayTotal,
                                            percent = metrics.GetPercent(),
                                            done = false,
                                            cancelled = false
                                        });
                                    }
                                });
                            if (isMove && !token.IsCancellationRequested)
                            {
                                Directory.Delete(src, true);
                            }
                        }
                    }

                    if (!token.IsCancellationRequested)
                        result.processed++;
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
                detail = destinationDir,
                speedText = result.cancelled ? "중단됨" : metrics.GetAverageSpeedText(),
                completed = result.cancelled ? metrics.CompletedFiles : displayTotal,
                total = displayTotal,
                percent = result.cancelled ? metrics.GetPercent() : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        public OperationResult TimestampBackup(
            List<string> sources,
            List<string> targetBasePaths,
            string folderMode,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            const string opName = "backup";
            string effectiveFolderMode = string.IsNullOrWhiteSpace(folderMode)
                ? GetBackupFolderMode()
                : NormalizeBackupFolderMode(folderMode);
            bool useIsoForFolders = string.Equals(effectiveFolderMode, "iso", StringComparison.OrdinalIgnoreCase);
            result.folderMode = effectiveFolderMode;

            List<string> bases = new List<string>();
            List<string> rawBases = (targetBasePaths != null && targetBasePaths.Count > 0)
                ? targetBasePaths
                : GetBackupPaths();

            for (int i = 0; i < rawBases.Count; i++)
            {
                string norm = NormalizeBackupTargetPath(rawBases[i]);
                if (string.IsNullOrEmpty(norm)) continue;
                bool dup = false;
                for (int j = 0; j < bases.Count; j++)
                {
                    if (string.Equals(bases[j], norm, StringComparison.OrdinalIgnoreCase))
                    {
                        dup = true;
                        break;
                    }
                }
                if (!dup)
                {
                    bases.Add(norm);
                    if (bases.Count >= 2) break;
                }
            }

            if (bases.Count == 0)
                throw new InvalidOperationException("백업 저장 위치가 지정되지 않았습니다. 먼저 백업 설정을 지정하세요.");

            if (sources == null || sources.Count == 0)
                return result;

            string stamp = DateTime.Now.ToString("_yyyyMMdd_HHmmss");

            long singleBytes = 0;
            int singleFiles = 0;
            Dictionary<string, int> sourceFileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string src = sources[i];
                    if (string.IsNullOrWhiteSpace(src)) continue;
                    long itemBytes = 0;
                    int itemFiles = 0;
                    ScanSources(new List<string> { src }, token, out itemBytes, out itemFiles);
                    singleBytes += itemBytes;
                    singleFiles += itemFiles;
                    sourceFileCounts[src] = itemFiles;
                }
            }
            catch (OperationCanceledException)
            {
                result.cancelled = true;
                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = string.Join(", ", bases.ToArray()),
                    speedText = "중단됨",
                    completed = 0,
                    total = sources.Count * bases.Count,
                    percent = 0,
                    done = true,
                    cancelled = true
                });
                return result;
            }

            long totalBytes = singleBytes * bases.Count;
            int displayTotal = (singleFiles > 0 ? singleFiles : sources.Count) * bases.Count;
            TransferMetrics metrics = new TransferMetrics(totalBytes, displayTotal);

            // Reuse created ISO for the 2nd backup target (single sequential file copy instead of re-reading source tree)
            Dictionary<string, string> createdIsoBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int b = 0; b < bases.Count; b++)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }

                string basePath = bases[b];
                try
                {
                    if (!Directory.Exists(basePath))
                    {
                        Directory.CreateDirectory(basePath);
                    }
                }
                catch (Exception ex)
                {
                    result.errors.Add(basePath + ": 백업 대상 폴더를 생성/접근할 수 없습니다. (" + ex.Message + ")");
                    continue;
                }

                string baseNorm = Path.GetFullPath(basePath).TrimEnd('\\') + "\\";

                for (int i = 0; i < sources.Count; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        result.cancelled = true;
                        break;
                    }

                    string src = sources[i];
                    if (string.IsNullOrWhiteSpace(src)) continue;
                    string itemName = Path.GetFileName(src.TrimEnd('\\'));

                    try
                    {
                        bool isDir = Directory.Exists(src);
                        bool isFile = !isDir && File.Exists(src);
                        if (!isDir && !isFile)
                        {
                            result.errors.Add(itemName + ": 원본을 찾을 수 없습니다.");
                            continue;
                        }

                        if (isDir)
                        {
                            string srcNorm = Path.GetFullPath(src).TrimEnd('\\') + "\\";
                            if (baseNorm.StartsWith(srcNorm, StringComparison.OrdinalIgnoreCase))
                            {
                                result.errors.Add(itemName + ": 폴더를 자기 자신 또는 하위 폴더로 백업할 수 없습니다.");
                                continue;
                            }

                            if (useIsoForFolders)
                            {
                                string isoFileName = itemName + stamp + ".iso";
                                string destIso = Path.Combine(basePath, isoFileName);

                                reportProgress(new ProgressPayload
                                {
                                    operation = opName,
                                    detail = isoFileName + " → " + basePath,
                                    speedText = metrics.GetRealtimeSpeedText(),
                                    completed = metrics.CompletedFiles,
                                    total = displayTotal,
                                    percent = metrics.GetPercent(),
                                    done = false,
                                    cancelled = false
                                });

                                string existingIsoPath;
                                if (createdIsoBySource.TryGetValue(src, out existingIsoPath) && File.Exists(existingIsoPath))
                                {
                                    CopyFileAtomicallyWithProgress(existingIsoPath, destIso, token, delegate(long deltaBytes)
                                    {
                                        metrics.AddBytes(deltaBytes);
                                        if (metrics.ShouldReport(false))
                                        {
                                            reportProgress(new ProgressPayload
                                            {
                                                operation = opName,
                                                detail = isoFileName + " → " + basePath,
                                                speedText = metrics.GetRealtimeSpeedText(),
                                                completed = metrics.CompletedFiles,
                                                total = displayTotal,
                                                percent = metrics.GetPercent(),
                                                done = false,
                                                cancelled = false
                                            });
                                        }
                                    });

                                    int srcCount;
                                    if (sourceFileCounts.TryGetValue(src, out srcCount) && srcCount > 0)
                                    {
                                        metrics.CompletedFiles += srcCount;
                                    }
                                    else
                                    {
                                        metrics.CompletedFiles++;
                                    }

                                    reportProgress(new ProgressPayload
                                    {
                                        operation = opName,
                                        detail = isoFileName + " → " + basePath,
                                        speedText = metrics.GetRealtimeSpeedText(),
                                        completed = Math.Min(metrics.CompletedFiles, displayTotal),
                                        total = displayTotal,
                                        percent = metrics.GetPercent(),
                                        done = false,
                                        cancelled = false
                                    });
                                }
                                else
                                {
                                    IsoWriter.CreateFromDirectory(
                                        src,
                                        destIso,
                                        itemName,
                                        isoFileName,
                                        token,
                                        delegate(string relFileName, long deltaBytes, bool fileFinished)
                                        {
                                            if (deltaBytes > 0) metrics.AddBytes(deltaBytes);
                                            if (fileFinished) metrics.CompletedFiles++;
                                            if (metrics.ShouldReport(false))
                                            {
                                                reportProgress(new ProgressPayload
                                                {
                                                    operation = opName,
                                                    detail = relFileName + " → " + basePath,
                                                    speedText = metrics.GetRealtimeSpeedText(),
                                                    completed = Math.Min(metrics.CompletedFiles, displayTotal),
                                                    total = displayTotal,
                                                    percent = metrics.GetPercent(),
                                                    done = false,
                                                    cancelled = false
                                                });
                                            }
                                        });

                                    int srcCount;
                                    if (!sourceFileCounts.TryGetValue(src, out srcCount) || srcCount == 0)
                                    {
                                        metrics.CompletedFiles++;
                                    }

                                    if (!token.IsCancellationRequested && File.Exists(destIso))
                                    {
                                        createdIsoBySource[src] = destIso;
                                    }
                                }

                                if (!token.IsCancellationRequested)
                                {
                                    result.processed++;
                                    result.destinations.Add(destIso);
                                }
                            }
                            else
                            {
                                string stampedFolderName = itemName + stamp;
                                string destFolder = Path.Combine(basePath, stampedFolderName);

                                reportProgress(new ProgressPayload
                                {
                                    operation = opName,
                                    detail = stampedFolderName + " → " + basePath,
                                    speedText = metrics.GetRealtimeSpeedText(),
                                    completed = metrics.CompletedFiles,
                                    total = displayTotal,
                                    percent = metrics.GetPercent(),
                                    done = false,
                                    cancelled = false
                                });

                                CopyDirectoryRecursive(
                                    src,
                                    destFolder,
                                    stampedFolderName,
                                    true,
                                    token,
                                    delegate(string relFileName, long deltaBytes, bool fileFinished)
                                    {
                                        if (deltaBytes > 0) metrics.AddBytes(deltaBytes);
                                        if (fileFinished) metrics.CompletedFiles++;
                                        if (metrics.ShouldReport(fileFinished))
                                        {
                                            reportProgress(new ProgressPayload
                                            {
                                                operation = opName,
                                                detail = relFileName + " → " + basePath,
                                                speedText = metrics.GetRealtimeSpeedText(),
                                                completed = metrics.CompletedFiles,
                                                total = displayTotal,
                                                percent = metrics.GetPercent(),
                                                done = false,
                                                cancelled = false
                                            });
                                        }
                                    });

                                if (!token.IsCancellationRequested)
                                {
                                    result.processed++;
                                    result.destinations.Add(destFolder);
                                }
                            }
                        }
                        else
                        {
                            string parentName = GetBackupParentFolderName(src);
                            string stampedFileName = AppendTimestampToFileName(itemName, stamp);
                            string destParentDir = Path.Combine(basePath, parentName);
                            Directory.CreateDirectory(destParentDir);
                            string destFile = Path.Combine(destParentDir, stampedFileName);

                            reportProgress(new ProgressPayload
                            {
                                operation = opName,
                                detail = stampedFileName + " → " + destParentDir,
                                speedText = metrics.GetRealtimeSpeedText(),
                                completed = metrics.CompletedFiles,
                                total = displayTotal,
                                percent = metrics.GetPercent(),
                                done = false,
                                cancelled = false
                            });

                            CopyFileWithProgress(src, destFile, token, delegate(long deltaBytes)
                            {
                                metrics.AddBytes(deltaBytes);
                                if (metrics.ShouldReport(false))
                                {
                                    reportProgress(new ProgressPayload
                                    {
                                        operation = opName,
                                        detail = stampedFileName + " → " + destParentDir,
                                        speedText = metrics.GetRealtimeSpeedText(),
                                        completed = metrics.CompletedFiles,
                                        total = displayTotal,
                                        percent = metrics.GetPercent(),
                                        done = false,
                                        cancelled = false
                                    });
                                }
                            });

                            metrics.CompletedFiles++;
                            reportProgress(new ProgressPayload
                            {
                                operation = opName,
                                detail = stampedFileName + " → " + destParentDir,
                                speedText = metrics.GetRealtimeSpeedText(),
                                completed = metrics.CompletedFiles,
                                total = displayTotal,
                                percent = metrics.GetPercent(),
                                done = false,
                                cancelled = false
                            });

                            if (!token.IsCancellationRequested)
                            {
                                result.processed++;
                                result.destinations.Add(destFile);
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
                        result.errors.Add(itemName + " (" + basePath + "): " + ex.Message);
                    }
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = string.Join(", ", bases.ToArray()),
                speedText = result.cancelled ? "중단됨" : metrics.GetAverageSpeedText(),
                completed = result.cancelled ? metrics.CompletedFiles : displayTotal,
                total = displayTotal,
                percent = result.cancelled ? metrics.GetPercent() : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private static string AppendTimestampToFileName(string fileName, string stamp)
        {
            int dotIdx = fileName.LastIndexOf('.');
            if (dotIdx > 0)
            {
                return fileName.Substring(0, dotIdx) + stamp + fileName.Substring(dotIdx);
            }
            return fileName + stamp;
        }

        private static string GetBackupParentFolderName(string filePath)
        {
            string parentDir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(parentDir))
                return "백업";

            string trimmed = parentDir.TrimEnd('\\');
            if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return char.ToUpperInvariant(trimmed[0]) + "드라이브_루트";
            }

            string name = Path.GetFileName(trimmed);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }

            if (trimmed.StartsWith("\\\\"))
            {
                string cleaned = trimmed.TrimStart('\\').Replace('\\', '_');
                if (!string.IsNullOrWhiteSpace(cleaned))
                    return cleaned;
            }

            return "백업";
        }

        public OperationResult CompressItems(
            List<string> sources,
            string currentDir,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            const string opName = "compress";

            if (sources == null || sources.Count == 0)
                return result;

            string baseDir = NormalizePath(currentDir);
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.GetDirectoryName(sources[0]);
            }
            if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
                throw new DirectoryNotFoundException("압축 파일을 생성할 폴더를 찾을 수 없습니다: " + baseDir);

            string parentName = GetArchiveBaseFolderName(baseDir);
            string stamp = DateTime.Now.ToString("_yyyyMMdd_HHmm");
            string archiveName = parentName + stamp + ".zip";
            string archivePath = Path.Combine(baseDir, archiveName);
            if (File.Exists(archivePath) || Directory.Exists(archivePath))
            {
                archivePath = GetUniquePath(baseDir, archiveName, false);
                archiveName = Path.GetFileName(archivePath);
            }

            long scannedBytes = 0;
            int scannedFiles = 0;
            try
            {
                ScanSources(sources, token, out scannedBytes, out scannedFiles);
            }
            catch (OperationCanceledException)
            {
                result.cancelled = true;
                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = archiveName,
                    speedText = "중단됨",
                    completed = 0,
                    total = sources.Count,
                    percent = 0,
                    done = true,
                    cancelled = true
                });
                return result;
            }

            int displayTotal = scannedFiles > 0 ? scannedFiles : sources.Count;
            TransferMetrics metrics = new TransferMetrics(scannedBytes, displayTotal);

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = archiveName + " (무압축 Store)",
                speedText = "-",
                completed = 0,
                total = displayTotal,
                percent = 0,
                done = false,
                cancelled = false
            });

            bool completedCleanly = false;
            try
            {
                using (FileStream fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 1048576))
                using (ZipArchive archive = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8))
                {
                    string archiveFull = Path.GetFullPath(archivePath);
                    for (int i = 0; i < sources.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        string src = sources[i];
                        if (string.IsNullOrWhiteSpace(src)) continue;
                        string itemName = Path.GetFileName(src.TrimEnd('\\'));
                        if (string.IsNullOrEmpty(itemName)) continue;

                        try
                        {
                            if (File.Exists(src))
                            {
                                if (string.Equals(Path.GetFullPath(src), archiveFull, StringComparison.OrdinalIgnoreCase))
                                    continue;

                                AddFileToZip(archive, src, itemName, token, delegate(long delta)
                                {
                                    metrics.AddBytes(delta);
                                    if (metrics.ShouldReport(false))
                                    {
                                        reportProgress(new ProgressPayload
                                        {
                                            operation = opName,
                                            detail = itemName + " → " + archiveName + " (무압축)",
                                            speedText = metrics.GetRealtimeSpeedText(),
                                            completed = metrics.CompletedFiles,
                                            total = displayTotal,
                                            percent = metrics.GetPercent(),
                                            done = false,
                                            cancelled = false
                                        });
                                    }
                                });
                                metrics.CompletedFiles++;
                                result.processed++;
                                if (metrics.ShouldReport(true))
                                {
                                    reportProgress(new ProgressPayload
                                    {
                                        operation = opName,
                                        detail = itemName + " → " + archiveName + " (무압축)",
                                        speedText = metrics.GetRealtimeSpeedText(),
                                        completed = metrics.CompletedFiles,
                                        total = displayTotal,
                                        percent = metrics.GetPercent(),
                                        done = false,
                                        cancelled = false
                                    });
                                }
                            }
                            else if (Directory.Exists(src))
                            {
                                AddDirectoryToZip(
                                    archive,
                                    src,
                                    itemName,
                                    archiveFull,
                                    token,
                                    delegate(string relEntry, long delta, bool fileFinished)
                                    {
                                        if (delta > 0) metrics.AddBytes(delta);
                                        if (fileFinished) metrics.CompletedFiles++;
                                        if (metrics.ShouldReport(fileFinished))
                                        {
                                            reportProgress(new ProgressPayload
                                            {
                                                operation = opName,
                                                detail = relEntry + " → " + archiveName + " (무압축)",
                                                speedText = metrics.GetRealtimeSpeedText(),
                                                completed = metrics.CompletedFiles,
                                                total = displayTotal,
                                                percent = metrics.GetPercent(),
                                                done = false,
                                                cancelled = false
                                            });
                                        }
                                    });
                                result.processed++;
                            }
                            else
                            {
                                result.errors.Add(itemName + ": 원본을 찾을 수 없습니다.");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            result.errors.Add(itemName + ": " + ex.Message);
                        }
                    }
                }
                completedCleanly = true;
                result.destinations.Add(archivePath);
            }
            catch (OperationCanceledException)
            {
                result.cancelled = true;
            }
            finally
            {
                if (!completedCleanly)
                {
                    try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = archiveName + " (무압축 Store)",
                speedText = result.cancelled ? "중단됨" : metrics.GetAverageSpeedText(),
                completed = result.cancelled ? metrics.CompletedFiles : displayTotal,
                total = displayTotal,
                percent = result.cancelled ? metrics.GetPercent() : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private static string GetArchiveBaseFolderName(string dirPath)
        {
            string trimmed = dirPath.TrimEnd('\\');
            if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return char.ToUpperInvariant(trimmed[0]) + "드라이브";
            }

            string name = Path.GetFileName(trimmed);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return SanitizeFileNameSegment(name);
            }

            if (trimmed.StartsWith("\\\\"))
            {
                string cleaned = SanitizeFileNameSegment(trimmed.TrimStart('\\'));
                if (!string.IsNullOrWhiteSpace(cleaned))
                    return cleaned;
            }

            return "압축파일";
        }

        private static string SanitizeFileNameSegment(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "압축파일";
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (c == invalid[j]) { bad = true; break; }
                }
                sb.Append(bad ? '_' : c);
            }
            string res = sb.ToString().Trim();
            return string.IsNullOrEmpty(res) ? "압축파일" : res;
        }

        private static void AddFileToZip(
            ZipArchive archive,
            string sourceFile,
            string entryName,
            CancellationToken token,
            Action<long> onDeltaBytes)
        {
            token.ThrowIfCancellationRequested();
            string zipEntryPath = entryName.Replace('\\', '/');
            ZipArchiveEntry entry = archive.CreateEntry(zipEntryPath, CompressionLevel.NoCompression);
            try
            {
                entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTime(sourceFile));
            }
            catch { }

            const int bufferSize = 1048576;
            byte[] buffer = new byte[bufferSize];
            using (FileStream src = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize, FileOptions.SequentialScan))
            using (Stream dst = entry.Open())
            {
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    dst.Write(buffer, 0, read);
                    if (onDeltaBytes != null) onDeltaBytes(read);
                }
            }
        }

        private static void AddDirectoryToZip(
            ZipArchive archive,
            string sourceDir,
            string relPrefix,
            string excludeArchiveFullPath,
            CancellationToken token,
            Action<string, long, bool> onFileProgress)
        {
            token.ThrowIfCancellationRequested();
            bool hasAnyChild = false;

            foreach (string file in Directory.EnumerateFiles(sourceDir))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (string.Equals(Path.GetFullPath(file), excludeArchiveFullPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                catch { }

                hasAnyChild = true;
                string name = Path.GetFileName(file);
                string entryName = relPrefix + "/" + name;
                AddFileToZip(archive, file, entryName, token, delegate(long delta)
                {
                    if (onFileProgress != null) onFileProgress(entryName, delta, false);
                });
                if (onFileProgress != null) onFileProgress(entryName, 0, true);
            }

            foreach (string sub in Directory.EnumerateDirectories(sourceDir))
            {
                token.ThrowIfCancellationRequested();
                hasAnyChild = true;
                string name = Path.GetFileName(sub);
                AddDirectoryToZip(archive, sub, relPrefix + "/" + name, excludeArchiveFullPath, token, onFileProgress);
            }

            if (!hasAnyChild)
            {
                string dirEntryName = relPrefix.Replace('\\', '/').TrimEnd('/') + "/";
                archive.CreateEntry(dirEntryName, CompressionLevel.NoCompression);
            }
        }

        public OperationResult ExtractArchive(
            string archivePath,
            string currentDir,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
                throw new FileNotFoundException("압축 파일을 찾을 수 없습니다: " + archivePath);

            string baseDir = NormalizePath(currentDir);
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.GetDirectoryName(archivePath);
            }
            if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
                throw new DirectoryNotFoundException("대상 폴더를 찾을 수 없습니다: " + baseDir);

            string fileName = Path.GetFileName(archivePath);
            string folderName = GetExtractFolderName(fileName);
            string destDir = Path.Combine(baseDir, folderName);
            Directory.CreateDirectory(destDir);
            string destDirNorm = Path.GetFullPath(destDir).TrimEnd('\\') + "\\";

            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (ext == ".zip")
            {
                ExtractZipWithProgress(archivePath, fileName, destDir, destDirNorm, token, reportProgress, result);
            }
            else
            {
                ExtractWithSystemTar(archivePath, fileName, destDir, token, reportProgress, result);
            }

            if (!result.cancelled && result.errors.Count == 0)
            {
                result.destinations.Add(destDir);
            }
            return result;
        }

        private static string GetExtractFolderName(string fileName)
        {
            string lower = fileName.ToLowerInvariant();
            if (lower.EndsWith(".tar.gz") && fileName.Length > 7)
            {
                return fileName.Substring(0, fileName.Length - 7);
            }
            string[] exts = new string[] { ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz" };
            for (int i = 0; i < exts.Length; i++)
            {
                if (lower.EndsWith(exts[i]) && fileName.Length > exts[i].Length)
                {
                    return fileName.Substring(0, fileName.Length - exts[i].Length);
                }
            }
            return fileName + "_압축해제";
        }

        private static void ExtractZipWithProgress(
            string archivePath,
            string archiveName,
            string destDir,
            string destDirNorm,
            CancellationToken token,
            Action<ProgressPayload> reportProgress,
            OperationResult result)
        {
            const string opName = "extract";

            using (FileStream fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576))
            using (ZipArchive archive = new ZipArchive(fs, ZipArchiveMode.Read, false, Encoding.Default))
            {
                long totalBytes = 0;
                int totalFiles = 0;
                for (int i = 0; i < archive.Entries.Count; i++)
                {
                    ZipArchiveEntry e = archive.Entries[i];
                    if (!string.IsNullOrEmpty(e.Name))
                    {
                        totalFiles++;
                        totalBytes += e.Length;
                    }
                }

                int displayTotal = totalFiles > 0 ? totalFiles : Math.Max(1, archive.Entries.Count);
                TransferMetrics metrics = new TransferMetrics(totalBytes, displayTotal);

                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = archiveName + " → " + destDir,
                    speedText = "-",
                    completed = 0,
                    total = displayTotal,
                    percent = 0,
                    done = false,
                    cancelled = false
                });

                const int bufferSize = 1048576;
                byte[] buffer = new byte[bufferSize];

                for (int i = 0; i < archive.Entries.Count; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        result.cancelled = true;
                        break;
                    }

                    ZipArchiveEntry entry = archive.Entries[i];
                    string rawRel = (entry.FullName ?? "").Replace('/', '\\').TrimStart('\\');
                    if (string.IsNullOrWhiteSpace(rawRel)) continue;

                    string targetPath;
                    try
                    {
                        targetPath = Path.GetFullPath(Path.Combine(destDir, rawRel));
                    }
                    catch (Exception ex)
                    {
                        result.errors.Add(entry.FullName + ": 잘못된 경로입니다 (" + ex.Message + ")");
                        continue;
                    }

                    // Zip-Slip guard
                    if (!targetPath.StartsWith(destDirNorm, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(targetPath.TrimEnd('\\'), destDirNorm.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        result.errors.Add(entry.FullName + ": 보안상 허용되지 않는 경로가 포함되어 건너뛰었습니다.");
                        continue;
                    }

                    if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                    {
                        Directory.CreateDirectory(targetPath);
                        continue;
                    }

                    try
                    {
                        string parent = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);

                        bool fileDone = false;
                        try
                        {
                            using (Stream src = entry.Open())
                            using (FileStream dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize))
                            {
                                int read;
                                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    token.ThrowIfCancellationRequested();
                                    dst.Write(buffer, 0, read);
                                    metrics.AddBytes(read);
                                    if (metrics.ShouldReport(false))
                                    {
                                        reportProgress(new ProgressPayload
                                        {
                                            operation = opName,
                                            detail = entry.FullName + " → " + destDir,
                                            speedText = metrics.GetRealtimeSpeedText(),
                                            completed = metrics.CompletedFiles,
                                            total = displayTotal,
                                            percent = metrics.GetPercent(),
                                            done = false,
                                            cancelled = false
                                        });
                                    }
                                }
                            }
                            fileDone = true;
                        }
                        finally
                        {
                            if (!fileDone && token.IsCancellationRequested)
                            {
                                try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                            }
                        }

                        try
                        {
                            File.SetLastWriteTime(targetPath, entry.LastWriteTime.LocalDateTime);
                        }
                        catch { }

                        metrics.CompletedFiles++;
                        result.processed++;
                        if (metrics.ShouldReport(true))
                        {
                            reportProgress(new ProgressPayload
                            {
                                operation = opName,
                                detail = entry.FullName + " → " + destDir,
                                speedText = metrics.GetRealtimeSpeedText(),
                                completed = metrics.CompletedFiles,
                                total = displayTotal,
                                percent = metrics.GetPercent(),
                                done = false,
                                cancelled = false
                            });
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        result.cancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        result.errors.Add(entry.FullName + ": " + ex.Message);
                    }
                }

                reportProgress(new ProgressPayload
                {
                    operation = opName,
                    detail = destDir,
                    speedText = result.cancelled ? "중단됨" : metrics.GetAverageSpeedText(),
                    completed = result.cancelled ? metrics.CompletedFiles : displayTotal,
                    total = displayTotal,
                    percent = result.cancelled ? metrics.GetPercent() : 100,
                    done = true,
                    cancelled = result.cancelled
                });
            }
        }

        private static void ExtractWithSystemTar(
            string archivePath,
            string archiveName,
            string destDir,
            CancellationToken token,
            Action<ProgressPayload> reportProgress,
            OperationResult result)
        {
            const string opName = "extract";

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = archiveName + " → " + destDir,
                speedText = "해제 중...",
                completed = 0,
                total = 1,
                percent = 25,
                done = false,
                cancelled = false
            });

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "tar.exe";
            psi.Arguments = string.Format("-xf \"{0}\" -C \"{1}\"", archivePath, destDir);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = true;

            StringBuilder stderr = new StringBuilder();
            using (Process proc = new Process())
            {
                proc.StartInfo = psi;
                proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs ev)
                {
                    if (!string.IsNullOrEmpty(ev.Data))
                    {
                        if (stderr.Length > 0) stderr.Append(" ");
                        stderr.Append(ev.Data);
                    }
                };
                proc.Start();
                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();

                while (!proc.WaitForExit(150))
                {
                    if (token.IsCancellationRequested)
                    {
                        result.cancelled = true;
                        try { proc.Kill(); } catch { }
                        break;
                    }
                }

                if (!result.cancelled)
                {
                    proc.WaitForExit();
                    if (proc.ExitCode != 0)
                    {
                        string errMsg = stderr.ToString().Trim();
                        if (string.IsNullOrEmpty(errMsg))
                            errMsg = "압축 해제에 실패했습니다 (종료 코드 " + proc.ExitCode + "). 지원되지 않는 형식이거나 암호가 설정된 압축 파일일 수 있습니다.";
                        result.errors.Add(archiveName + ": " + errMsg);
                    }
                    else
                    {
                        result.processed = 1;
                    }
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = opName,
                detail = destDir,
                speedText = result.cancelled ? "중단됨" : "완료",
                completed = result.cancelled ? 0 : 1,
                total = 1,
                percent = result.cancelled ? 25 : 100,
                done = true,
                cancelled = result.cancelled
            });
        }

        public Dictionary<string, object> GetRecycleBinInfo()
        {
            long itemCount = 0;
            long sizeBytes = 0;
            try
            {
                SHQUERYRBINFO info = new SHQUERYRBINFO();
                info.cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO));
                int hr = SHQueryRecycleBin(null, ref info);
                if (hr == 0)
                {
                    itemCount = info.i64NumItems > 0 ? info.i64NumItems : 0;
                    sizeBytes = info.i64Size > 0 ? info.i64Size : 0;
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "itemCount", itemCount },
                { "sizeBytes", sizeBytes },
                { "hasItems", itemCount > 0 || sizeBytes > 0 }
            };
        }

        public Dictionary<string, object> EmptyRecycleBin(IntPtr ownerHwnd)
        {
            Dictionary<string, object> before = GetRecycleBinInfo();
            bool hadItems = before.ContainsKey("hasItems") && Convert.ToBoolean(before["hasItems"]);
            if (!hadItems)
            {
                return new Dictionary<string, object>
                {
                    { "emptied", false },
                    { "alreadyEmpty", true },
                    { "recycleBin", before }
                };
            }

            uint flags = SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND;
            int hr = SHEmptyRecycleBin(ownerHwnd, null, flags);
            // S_OK (0) or E_UNEXPECTED (0x8000FFFF when already empty)
            if (hr != 0 && hr != unchecked((int)0x8000FFFF))
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            Dictionary<string, object> after = GetRecycleBinInfo();
            return new Dictionary<string, object>
            {
                { "emptied", true },
                { "alreadyEmpty", false },
                { "previousCount", before["itemCount"] },
                { "previousBytes", before["sizeBytes"] },
                { "recycleBin", after }
            };
        }

        public OperationResult DeleteItems(
            List<string> paths,
            bool useRecycleBin,
            CancellationToken token,
            Action<ProgressPayload> reportProgress)
        {
            OperationResult result = new OperationResult();
            int total = paths.Count;
            Stopwatch sw = Stopwatch.StartNew();

            for (int i = 0; i < paths.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    result.cancelled = true;
                    break;
                }

                string target = paths[i];
                string itemName = Path.GetFileName(target.TrimEnd('\\'));
                double secs = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                string delSpeed = i > 0 ? string.Format("{0:0}개/초", Math.Max(1, Math.Round(i / secs))) : "";

                reportProgress(new ProgressPayload
                {
                    operation = "delete",
                    detail = itemName,
                    speedText = delSpeed,
                    completed = i,
                    total = total,
                    percent = total > 0 ? (i * 100.0 / total) : 0,
                    done = false,
                    cancelled = false
                });

                try
                {
                    bool isUnc = target.StartsWith("\\\\");
                    bool canRecycle = useRecycleBin && !isUnc;

                    if (Directory.Exists(target))
                    {
                        if (canRecycle)
                            FileSystem.DeleteDirectory(target, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                        else
                            Directory.Delete(target, true);
                        result.processed++;
                    }
                    else if (File.Exists(target))
                    {
                        if (canRecycle)
                            FileSystem.DeleteFile(target, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                        else
                            File.Delete(target);
                        result.processed++;
                    }
                }
                catch (Exception ex)
                {
                    result.errors.Add(itemName + ": " + ex.Message);
                }
            }

            reportProgress(new ProgressPayload
            {
                operation = "delete",
                detail = result.processed + "개 항목 처리됨",
                speedText = result.cancelled ? "중단됨" : "완료",
                completed = result.processed,
                total = total,
                percent = result.cancelled ? (total > 0 ? (result.processed * 100.0 / total) : 0) : 100,
                done = true,
                cancelled = result.cancelled
            });

            return result;
        }

        private static bool SameVolume(string a, string b)
        {
            string ra = Path.GetPathRoot(a);
            string rb = Path.GetPathRoot(b);
            return !string.IsNullOrEmpty(ra) && string.Equals(ra, rb, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetUniquePath(string dir, string name, bool isDir)
        {
            string baseName = isDir ? name : Path.GetFileNameWithoutExtension(name);
            string ext = isDir ? "" : Path.GetExtension(name);
            int counter = 1;
            while (true)
            {
                string candidate = Path.Combine(dir, string.Format("{0} ({1}){2}", baseName, counter, ext));
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    return candidate;
                counter++;
            }
        }

        private static string FormatSpeed(long bytes, double seconds)
        {
            if (bytes <= 0 || seconds <= 0.001) return "";
            double bps = bytes / seconds;
            string[] units = new string[] { "B/s", "KB/s", "MB/s", "GB/s" };
            int idx = 0;
            while (bps >= 1024.0 && idx < units.Length - 1)
            {
                bps /= 1024.0;
                idx++;
            }
            return string.Format("{0:0.0} {1}", bps, units[idx]);
        }

        private static long CopyFileWithProgress(
            string sourcePath,
            string destPath,
            CancellationToken token,
            Action<long> onDeltaBytes)
        {
            const int bufferSize = 1048576; // 1 MB buffer for smooth high-throughput local & SMB/NAS transfers
            byte[] buffer = new byte[bufferSize];
            long copied = 0;

            bool completedCleanly = false;
            try
            {
                using (FileStream src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan))
                using (FileStream dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize))
                {
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        dst.Write(buffer, 0, read);
                        copied += read;
                        if (onDeltaBytes != null) onDeltaBytes(read);
                    }
                }
                completedCleanly = true;
            }
            finally
            {
                if (!completedCleanly && token.IsCancellationRequested)
                {
                    try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                }
            }

            try
            {
                File.SetLastWriteTimeUtc(destPath, File.GetLastWriteTimeUtc(sourcePath));
            }
            catch { }

            return copied;
        }

        private static long CopyFileAtomicallyWithProgress(
            string sourcePath,
            string destPath,
            CancellationToken token,
            Action<long> onDeltaBytes)
        {
            string tempPath = destPath + ".tmp";
            bool succeeded = false;
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
                long copied = CopyFileWithProgress(sourcePath, tempPath, token, onDeltaBytes);
                token.ThrowIfCancellationRequested();
                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tempPath, destPath);
                succeeded = true;
                return copied;
            }
            finally
            {
                if (!succeeded)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
        }

        private static void CopyDirectoryRecursive(
            string sourceDir,
            string destDir,
            string relPrefix,
            bool overwrite,
            CancellationToken token,
            Action<string, long, bool> onFileProgress)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(destDir);

            foreach (string file in Directory.EnumerateFiles(sourceDir))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                string dst = Path.Combine(destDir, name);
                string relName = string.IsNullOrEmpty(relPrefix) ? name : (relPrefix + "\\" + name);
                if (!overwrite && File.Exists(dst))
                {
                    if (onFileProgress != null) onFileProgress(relName, 0, true);
                    continue;
                }
                CopyFileWithProgress(file, dst, token, delegate(long delta)
                {
                    if (onFileProgress != null) onFileProgress(relName, delta, false);
                });
                if (onFileProgress != null) onFileProgress(relName, 0, true);
            }

            foreach (string sub in Directory.EnumerateDirectories(sourceDir))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(sub);
                string nextPrefix = string.IsNullOrEmpty(relPrefix) ? name : (relPrefix + "\\" + name);
                CopyDirectoryRecursive(sub, Path.Combine(destDir, name), nextPrefix, overwrite, token, onFileProgress);
            }
        }

        #endregion
    }
}
