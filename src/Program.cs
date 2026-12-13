using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace DualPaneFinder
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("shcore.dll")]
        private static extern int SetProcessDpiAwareness(int awareness);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [STAThread]
        private static int Main(string[] args)
        {
            // Enable Per-Monitor DPI awareness on Windows 10/11
            try
            {
                SetProcessDpiAwareness(2); // PROCESS_PER_MONITOR_DPI_AWARE
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }

            // Resolve embedded managed WebView2 DLLs before touching MainForm
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;

            // Pre-extract and preload native WebView2Loader.dll so DualPaneFinder.exe is 100% standalone
            EnsureNativeWebView2Loader();

            if (args != null && args.Length > 0 && args[0] == "--smoke-test")
            {
                return RunSmokeTest();
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            RunApp();
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunApp()
        {
            Application.Run(new MainForm());
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            string simpleName = new AssemblyName(args.Name).Name;
            string resName = "DualPaneFinder.lib." + simpleName + ".dll";
            Assembly self = Assembly.GetExecutingAssembly();
            using (Stream s = self.GetManifestResourceStream(resName))
            {
                if (s == null) return null;
                byte[] bytes = new byte[s.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = s.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                return Assembly.Load(bytes);
            }
        }

        private static void EnsureNativeWebView2Loader()
        {
            const string resName = "DualPaneFinder.native.WebView2Loader.dll";
            Assembly self = Assembly.GetExecutingAssembly();
            using (Stream s = self.GetManifestResourceStream(resName))
            {
                if (s == null) return;
                string nativeDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DualPaneFinder",
                    "native",
                    "1.0.4370.26");
                Directory.CreateDirectory(nativeDir);
                string dllPath = Path.Combine(nativeDir, "WebView2Loader.dll");

                if (!File.Exists(dllPath) || new FileInfo(dllPath).Length != s.Length)
                {
                    try
                    {
                        using (FileStream fs = new FileStream(dllPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                        {
                            s.CopyTo(fs);
                        }
                    }
                    catch { }
                }

                if (File.Exists(dllPath))
                {
                    LoadLibrary(dllPath);
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunSmokeTest()
        {
            try
            {
                Assembly self = Assembly.GetExecutingAssembly();
                if (self.GetManifestResourceStream("DualPaneFinder.index.html") == null)
                    throw new Exception("Missing embedded index.html");

                // Verify WebView2 types resolve cleanly from embedded assemblies
                Type wvType = typeof(Microsoft.Web.WebView2.WinForms.WebView2);
                if (wvType == null) throw new Exception("Failed to load WebView2 type");

                FileService fs = new FileService();
                List<DriveEntry> drives = fs.GetDrives();
                if (drives.Count == 0) throw new Exception("No drives detected");
                List<QuickFolderEntry> quickFolders = fs.GetQuickFolders();
                if (quickFolders == null || quickFolders.Count != 4)
                    throw new Exception("Expected 4 quick folders, got " + (quickFolders == null ? 0 : quickFolders.Count));

                // End-to-end temp filesystem test: create, list, copy, rename, move, delete
                string root = Path.Combine(Path.GetTempPath(), "DualPaneFinder_Smoke_" + Guid.NewGuid().ToString("N"));
                string leftDir = Path.Combine(root, "Left");
                string rightDir = Path.Combine(root, "Right");
                Directory.CreateDirectory(leftDir);
                Directory.CreateDirectory(rightDir);

                try
                {
                    fs.CreateFolder(leftDir, "SubFolder");
                    string sampleFile = Path.Combine(leftDir, "hello.txt");
                    File.WriteAllText(sampleFile, "DualPane Finder Smoke Test");

                    DirectoryListingResult leftList = fs.ListDirectory(leftDir);
                    if (leftList.items.Count != 2)
                        throw new Exception("Expected 2 items in leftDir, got " + leftList.items.Count);
                    FileEntry subEntryBefore = leftList.items.Find(delegate(FileEntry fe) { return fe.name == "SubFolder"; });
                    if (subEntryBefore == null || !subEntryBefore.isEmpty)
                        throw new Exception("Expected SubFolder to be detected as empty");

                    OperationResult copyRes = fs.TransferItems(
                        new List<string> { sampleFile },
                        rightDir,
                        false,
                        "overwrite",
                        CancellationToken.None,
                        delegate(ProgressPayload p) { });
                    if (copyRes.processed != 1 || !File.Exists(Path.Combine(rightDir, "hello.txt")))
                        throw new Exception("Copy verification failed");

                    fs.RenameItem(Path.Combine(rightDir, "hello.txt"), "renamed.txt");
                    if (!File.Exists(Path.Combine(rightDir, "renamed.txt")))
                        throw new Exception("Rename verification failed");

                    OperationResult moveRes = fs.TransferItems(
                        new List<string> { Path.Combine(rightDir, "renamed.txt") },
                        leftDir,
                        true,
                        "overwrite",
                        CancellationToken.None,
                        delegate(ProgressPayload p) { });
                    if (moveRes.processed != 1 || File.Exists(Path.Combine(rightDir, "renamed.txt")) || !File.Exists(Path.Combine(leftDir, "renamed.txt")))
                        throw new Exception("Move verification failed");

                    string subFolder = Path.Combine(leftDir, "SubFolder");
                    List<string> conflictsBefore = fs.CheckConflicts(new List<string> { Path.Combine(leftDir, "renamed.txt") }, subFolder);
                    if (conflictsBefore.Count != 0)
                        throw new Exception("Expected no conflicts before subfolder move");

                    OperationResult subMoveRes = fs.TransferItems(
                        new List<string> { Path.Combine(leftDir, "renamed.txt") },
                        subFolder,
                        true,
                        "rename",
                        CancellationToken.None,
                        delegate(ProgressPayload p) { });
                    if (subMoveRes.processed != 1 || File.Exists(Path.Combine(leftDir, "renamed.txt")) || !File.Exists(Path.Combine(subFolder, "renamed.txt")))
                        throw new Exception("Subfolder move verification failed");

                    DirectoryListingResult leftAfterMove = fs.ListDirectory(leftDir);
                    FileEntry subEntryAfter = leftAfterMove.items.Find(delegate(FileEntry fe) { return fe.name == "SubFolder"; });
                    if (subEntryAfter == null || subEntryAfter.isEmpty)
                        throw new Exception("Expected SubFolder to be non-empty after moving file into it");

                    File.WriteAllText(Path.Combine(leftDir, "renamed.txt"), "conflict test");
                    List<string> conflictsAfter = fs.CheckConflicts(new List<string> { Path.Combine(leftDir, "renamed.txt") }, subFolder);
                    if (conflictsAfter.Count != 1 || conflictsAfter[0] != "renamed.txt")
                        throw new Exception("Conflict check verification failed");

                    OperationResult delRes = fs.DeleteItems(
                        new List<string> { Path.Combine(leftDir, "renamed.txt"), Path.Combine(subFolder, "renamed.txt") },
                        false,
                        CancellationToken.None,
                        delegate(ProgressPayload p) { });
                    if (delRes.processed != 2 || File.Exists(Path.Combine(leftDir, "renamed.txt")) || File.Exists(Path.Combine(subFolder, "renamed.txt")))
                        throw new Exception("Delete verification failed");
                }
                finally
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }

                Console.WriteLine("SMOKE_TEST_OK");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SMOKE_TEST_FAIL: " + ex.ToString());
                return 1;
            }
        }
    }
}
