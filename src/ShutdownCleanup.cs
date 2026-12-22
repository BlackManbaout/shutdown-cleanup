// ShutdownCleanup — 关机前关闭会阻塞关机的常驻托盘/后台程序
// 设计目标：清单合理（只碰已知会拖慢关机的进程）、执行快（毫秒级枚举 + 并行杀进程树）、可配置、可审计。
// 编译：见 build.cmd（csc /target:winexe 或 exe）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ShutdownCleanup
{
    internal static class Program
    {
        private const uint WM_CLOSE = 0x0010;
        private const int GW_OWNER = 4;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // 判断「这个进程是不是正挂着一个保存提示框」时要用到的窗口枚举 API。
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, int cmd);

        // 只碰这些进程：都是会拦截/拖延关机的常驻托盘、加速器、壁纸、商店、语音助手类程序。
        private static readonly string[] DefaultTargets =
        {
            "Doubao",                        // 豆包桌面端（实测一次能起 19 个子进程）
            "GameViewer",                    // 联想游戏中心
            "LenovoAppStore",                // 联想应用商店
            "LenovoTray",                    // 联想托盘
            "LenovoInternetSoftwareFramework",
            "Nahimic3",                      // Nahimic 音效
            "nahimicNotifSys",
            "wallpaper32",                   // Wallpaper Engine
            "Rainmeter",                     // 桌面挂件
            "Steam++",                       // Watt Toolkit
            "Steam++.Accelerator",
            "fastpdf",                       // 极速 PDF
            "SOGOUSmartAssistant",           // 搜狗智能助手
            "\u54D2\u54C9\u54D2\u54C9"       // 哔哩哔哩（用码点写，避免源码编码问题）
        };

        // 永远不动：外壳、会话、系统服务与安全组件。即使被误写进 targets 也会被过滤掉。
        private static readonly string[] DefaultNeverKill =
        {
            "explorer", "dwm", "csrss", "winlogon", "wininit", "services", "lsass", "smss",
            "svchost", "System", "Registry", "Idle", "Memory Compression", "fontdrvhost",
            "sihost", "taskhostw", "RuntimeBroker", "ShellExperienceHost",
            "StartMenuExperienceHost", "SearchApp", "TextInputHost", "LockApp", "LogonUI",
            "conhost", "audiodg", "MsMpEng", "NisSrv", "WUDFHost", "powershell", "pwsh",
            "cmd", "ShutdownCleanup"
        };

        private static readonly List<string> LogBuffer = new List<string>();
        private static string _logFile;
        private static int _graceMs = 1500;
        private static int _retryMs = 400;
        private static bool _skipDialogs = true;
        private static bool _quiet;
        private static bool _verbose;

        private static int Main(string[] args)
        {
            bool dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase) || a.Equals("-n", StringComparison.OrdinalIgnoreCase));
            _quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase) || a.Equals("-q", StringComparison.OrdinalIgnoreCase));
            _verbose = args.Any(a => a.Equals("--verbose", StringComparison.OrdinalIgnoreCase) || a.Equals("-v", StringComparison.OrdinalIgnoreCase));
            bool showHelp = args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase));

            Console.OutputEncoding = Encoding.UTF8;

            if (showHelp)
            {
                Console.WriteLine(Usage());
                return 0;
            }

            List<string> targets, neverKill;
            LoadConfig(out targets, out neverKill);

            string extra = args.FirstOrDefault(a => a.StartsWith("--add=", StringComparison.OrdinalIgnoreCase));
            if (extra != null)
            {
                string name = extra.Substring("--add=".Length).Trim();
                if (name.Length > 0)
                {
                    AppendTargetToConfig(name);
                    Log("Added target: " + name, true);
                    return 0;
                }
            }

            var started = Stopwatch.StartNew();
            int myPid = Process.GetCurrentProcess().Id;

            // 一次枚举，全部后续判断都用这份快照，避免反复调用 GetProcesses。
            var snapshot = Process.GetProcesses();
            var neverSet = new HashSet<string>(neverKill, StringComparer.OrdinalIgnoreCase);
            var targetSet = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);

            var matched = new List<Process>();
            foreach (var p in snapshot)
            {
                string name;
                try { name = p.ProcessName; } catch { continue; }
                if (!targetSet.Contains(name)) continue;
                if (neverSet.Contains(name)) continue;
                if (p.Id == myPid) continue;
                int session;
                try { session = p.SessionId; } catch { session = -1; }
                if (session == 0) continue; // 服务会话，不是用户桌面程序
                matched.Add(p);
            }

            string summary = string.Join(", ", matched.Select(p => Name(p) + "#" + p.Id));
            Log(string.Format("Start. Targets: {0}", matched.Count == 0 ? "(none)" : summary), false);

            if (matched.Count == 0)
            {
                Log(string.Format("Done. nothing to do in {0} ms.", started.ElapsedMilliseconds), true);
                FlushLog();
                return 0;
            }

            if (dryRun)
            {
                Log(string.Format("DRYRUN would close: {0} (elapsed {1} ms)", summary, started.ElapsedMilliseconds), true);
                FlushLog();
                return 0;
            }

            // 第一阶段：礼貌关闭。PostMessage(WM_CLOSE) 不阻塞，比 CloseMainWindow 更安全（挂死的窗口不会拖住我们）。
            int asked = 0;
            foreach (var p in matched)
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        if (PostMessage(p.MainWindowHandle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) asked++;
                    }
                }
                catch { }
            }

            // 等到全部退出或宽限期结束（有退出就提前结束，不再无脑后睡 900ms）。
            var alive = matched.Where(IsAlive).ToList();
            while (alive.Count > 0 && started.ElapsedMilliseconds < _graceMs)
            {
                Thread.Sleep(100);
                alive = alive.Where(IsAlive).ToList();
            }

            long closeMs = started.ElapsedMilliseconds;
            Log(string.Format("Close phase: asked {0}, still alive {1} ({2} ms)", asked, alive.Count, closeMs), false);

            // 缓冲判断：幸存者里如果有正弹出「是否保存更改」对话框的，一律不强杀，留给 Windows 的关机提示。
            var guarded = _skipDialogs ? alive.Where(HasSaveDialog).ToList() : new List<Process>();
            if (guarded.Count > 0)
            {
                Log("Skip (save dialog): " + string.Join(", ", guarded.Select(p => Name(p) + "#" + p.Id)), false);
            }
            var killable = alive.Where(p => !guarded.Contains(p)).ToList();

            // 第二阶段：并行强杀幸存者及其子进程树（taskkill /F /T /PID），一次全部启动再统一等待。
            if (killable.Count > 0)
            {
                var procs = new List<Process>();
                foreach (var p in killable)
                {
                    var psi = new ProcessStartInfo("taskkill", "/F /T /PID " + p.Id)
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    try
                    {
                        var tk = Process.Start(psi);
                        if (tk != null) procs.Add(tk);
                        Log("Kill-tree " + Name(p) + "#" + p.Id, false);
                    }
                    catch (Exception ex)
                    {
                        Log("Kill spawn failed " + Name(p) + "#" + p.Id + ": " + ex.Message, false);
                    }
                }

                long killStart = started.ElapsedMilliseconds;
                foreach (var tk in procs)
                {
                    try
                    {
                        int remain = (int)Math.Max(0, _graceMs + 3000 - (started.ElapsedMilliseconds - killStart));
                        tk.WaitForExit(remain);
                    }
                    catch { }
                }
            }

            // 第三阶段：复核，仍有存活就再补一刀（只针对已经强杀过的、且此刻仍然没有弹窗的进程）。
            var survivors = killable.Where(IsAlive).ToList();
            if (survivors.Count > 0)
            {
                Thread.Sleep(_retryMs);
                // 复核前再看一眼：这期间有人弹出保存对话框，也不再补刀。
                survivors = survivors.Where(p => IsAlive(p) && !(_skipDialogs && HasSaveDialog(p))).ToList();
                foreach (var p in survivors)
                {
                    try
                    {
                        p.Kill();
                        Log("Retry kill " + Name(p) + "#" + p.Id, false);
                    }
                    catch (Exception ex)
                    {
                        Log("Retry failed " + Name(p) + "#" + p.Id + ": " + ex.Message, false);
                    }
                }
            }

            var left = matched.Where(IsAlive).Select(p => Name(p) + "#" + p.Id).ToList();
            string guardedNote = guarded.Count > 0 ? string.Format("，{0} 个带保存弹窗已放行", guarded.Count) : "";
            if (left.Count > 0)
                Log("Done with leftovers: " + string.Join(", ", left) + string.Format(" (total {0} ms{1})", started.ElapsedMilliseconds, guardedNote), true);
            else
                Log(string.Format("Done. all closed in {0} ms (close {1} ms{2}).", started.ElapsedMilliseconds, closeMs, guardedNote), true);

            FlushLog();
            return 0;
        }

        private static string Usage()
        {
            return
                "ShutdownCleanup — 关机前关闭拖慢关机的常驻程序\n\n" +
                "用法:\n" +
                "  ShutdownCleanup.exe            正常执行：礼貌关闭 → 缓冲等待 → 强杀进程树\n" +
                "  ShutdownCleanup.exe --dry-run  只看会关掉哪些进程，不动手\n" +
                "  ShutdownCleanup.exe --add=名称 把进程名追加到 config.json 的 targets\n" +
                "  ShutdownCleanup.exe --verbose  额外打印配置路径等调试信息\n" +
                "  ShutdownCleanup.exe --quiet    不输出到控制台，只写日志\n" +
                "  ShutdownCleanup.exe --help     显示本帮助\n\n" +
                "配置文件: exe 同目录 config.json（找不到则 %LOCALAPPDATA%\\ShutdownCleanup\\config.json）\n" +
                "  grace_ms      礼貌关闭的缓冲上限（默认 1500 ms，范围 300–10000）\n" +
                "  skip_dialogs  有「保存更改」弹窗的进程不强杀（默认 true）\n" +
                "日志:     %LOCALAPPDATA%\\ShutdownCleanup\\cleanup.log\n";
        }

        private static string Name(Process p)
        {
            try { return p.ProcessName; } catch { return "?"; }
        }

        private static bool IsAlive(Process p)
        {
            try { return !p.HasExited; } catch { return false; }
        }

        // 判断进程是不是正挂着一个「保存更改 / 确认」类弹窗：
        // 只看该进程的顶层窗口，要求可见、有 owner（对话框而不是主窗口）、类名为 #32770（标准对话框）。
        private static bool HasSaveDialog(Process p)
        {
            int pid;
            try { pid = p.Id; } catch { return false; }

            bool found = false;
            try
            {
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    uint wpid;
                    GetWindowThreadProcessId(hWnd, out wpid);
                    if (wpid != (uint)pid) return true;
                    if (!IsWindowVisible(hWnd)) return true;
                    if (GetWindow(hWnd, GW_OWNER) == IntPtr.Zero) return true;
                    var cls = new StringBuilder(64);
                    GetClassName(hWnd, cls, cls.Capacity);
                    if (cls.ToString() == "#32770")
                    {
                        found = true;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        private static string DataDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShutdownCleanup");
        }

        private static string ConfigFile()
        {
            // 优先用 exe 同目录的 config.json（便携、好改），否则退回 %LOCALAPPDATA%\ShutdownCleanup。
            try
            {
                string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
                if (File.Exists(beside)) return beside;
            }
            catch { }
            return Path.Combine(DataDir(), "config.json");
        }

        private static void LoadConfig(out List<string> targets, out List<string> neverKill)
        {
            targets = new List<string>(DefaultTargets);
            neverKill = new List<string>(DefaultNeverKill);

            string dir = DataDir();
            Directory.CreateDirectory(dir);
            string file = ConfigFile();
            _logFile = Path.Combine(dir, "cleanup.log");

            if (!File.Exists(file))
            {
                Log("Config: " + file + " (not found, using built-in defaults)", _verbose);
                return;
            }
            Log("Config: " + file, _verbose);

            try
            {
                var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8));
                if (json == null) return;

                object o;
                if (json.TryGetValue("grace_ms", out o) && o != null)
                    _graceMs = Math.Max(300, Math.Min(10000, Convert.ToInt32(o, CultureInfo.InvariantCulture)));
                if (json.TryGetValue("retry_ms", out o) && o != null)
                    _retryMs = Math.Max(0, Math.Min(3000, Convert.ToInt32(o, CultureInfo.InvariantCulture)));
                if (json.TryGetValue("skip_dialogs", out o) && o != null)
                {
                    // 是否跳过正在弹「保存更改」对话框的进程（默认跳过，避免丢未保存的数据）。
                    string s = o.ToString().Trim();
                    bool b;
                    _skipDialogs = bool.TryParse(s, out b) ? b : (s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase));
                }
                if (json.TryGetValue("targets", out o))
                {
                    var list = AsStringList(o);
                    if (list.Count > 0) targets = list;
                }
                if (json.TryGetValue("extra_targets", out o))
                {
                    targets.AddRange(AsStringList(o));
                }
                if (json.TryGetValue("never_kill", out o))
                {
                    neverKill.AddRange(AsStringList(o));
                }
            }
            catch (Exception ex)
            {
                Log("Config parse failed: " + ex.Message, false);
            }
        }

        private static void AppendTargetToConfig(string name)
        {
            string file = ConfigFile();
            if (!File.Exists(file))
            {
                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine("  \"grace_ms\": 800,");
                sb.AppendLine("  \"retry_ms\": 400,");
                sb.AppendLine("  \"targets\": [" + string.Join(", ", DefaultTargets.Select(t => "\"" + t + "\"")) + "],");
                sb.AppendLine("  \"extra_targets\": [],");
                sb.AppendLine("  \"never_kill\": []");
                sb.AppendLine("}");
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            }

            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8))
                       ?? new Dictionary<string, object>();
            object cur;
            var names = new List<string>();
            if (root.TryGetValue("extra_targets", out cur)) names.AddRange(AsStringList(cur));
            names.Add(name);
            root["extra_targets"] = names.ToArray();
            File.WriteAllText(file, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(root), new UTF8Encoding(false));
        }

        // JavaScriptSerializer 把 JSON 数组反序列化成 ArrayList 而不是 object[]，统一在这里归一化。
        private static List<string> AsStringList(object o)
        {
            var list = new List<string>();
            if (o == null) return list;
            if (o is string)
            {
                string one = ((string)o).Trim();
                if (one.Length > 0) list.Add(one);
                return list;
            }
            var en = o as System.Collections.IEnumerable;
            if (en == null) return list;
            foreach (object x in en)
            {
                if (x == null) continue;
                string v = x.ToString().Trim();
                if (v.Length > 0) list.Add(v);
            }
            return list;
        }

        private static void Log(string msg, bool echo)
        {
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            LogBuffer.Add(stamp + " " + msg);
            if (echo && !_quiet) Console.WriteLine(stamp + " " + msg);
        }

        private static void FlushLog()
        {
            if (LogBuffer.Count == 0) return;
            try
            {
                if (_logFile == null) _logFile = Path.Combine(DataDir(), "cleanup.log");
                Directory.CreateDirectory(Path.GetDirectoryName(_logFile));

                // 简单滚动：超过 1MB 就换名，避免日志无限增长。
                try
                {
                    var fi = new FileInfo(_logFile);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        string old = _logFile + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(_logFile, old);
                    }
                }
                catch { }

                File.AppendAllLines(_logFile, LogBuffer, new UTF8Encoding(false));
                LogBuffer.Clear();
            }
            catch { }
        }
    }
}
