using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace LeaguePatchCollection.RiotHelperLib
{
    /// <summary>一次性卸载 Vanguard 的结果。</summary>
    public enum VanguardUninstallOutcome
    {
        /// <summary>未检测到 Vanguard，无事可做（按成功处理）。</summary>
        NotInstalled,
        /// <summary>卸载成功（安装目录 / 服务项已消失）。</summary>
        Succeeded,
        /// <summary>本次会话已经执行过一次，不再重复。</summary>
        AlreadyHandled,
        /// <summary>卸载失败或超时。</summary>
        Failed,
    }

    public sealed class VanguardUninstallReport
    {
        public VanguardUninstallOutcome Outcome { get; init; }
        public string? InstallerPath { get; init; }
        public int? InstallerExitCode { get; init; }
        public bool DirectoryRemoved { get; init; }
        public bool ServiceRemoved { get; init; }
        public TimeSpan Elapsed { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// 复刻 NoVgkLauncher.exe（.NET 9 单文件，Setup.RemoveVanguard）的 Vanguard 卸载原理，
    /// 但改成“点一次 = 静默卸载一次”：
    ///
    /// NoVgkLauncher 原始逻辑（IL 还原）：
    ///   1. 候选路径按顺序探测（10 条）：
    ///        %ProgramFiles%\Riot Vanguard\installer.exe
    ///        %ProgramFiles(x86)%\Riot Vanguard\installer.exe
    ///        C:\Program Files\Riot Vanguard\installer.exe
    ///        C:\Program Files (x86)\Riot Vanguard\installer.exe
    ///        C:\Riot Games\Riot Vanguard\installer.exe
    ///        C:\Program Files\Riot Vanguard\uninstall.exe
    ///        C:\Program Files (x86)\Riot Vanguard\uninstall.exe
    ///        C:\Riot Games\Riot Vanguard\uninstall.exe
    ///        C:\Program Files\Riot Vanguard\RiotClientServices.exe
    ///        C:\Program Files (x86)\Riot Vanguard\RiotClientServices.exe
    ///   2. 一个都不存在时退化探测：
    ///        HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\* 的 DisplayName 含 "Vanguard" → "registry_found"
    ///        进程 vgk / vgc / RiotVanguard / vgtray 任一存在                        → "process_found"
    ///   3. 都没有 → 视为未安装，直接返回成功。
    ///   4. 命中 → System.Diagnostics.Process.Start(路径, "--quiet")，WaitForExit，Sleep(5s)，
    ///      再 30 次 × 1s 轮询“安装目录消失”，消失即判定卸载完成。
    ///
    /// 本类相对原版的差异（都是“更静默 / 更彻底 / 只跑一次”）：
    ///   - 全程 UseShellExecute=false + CreateNoWindow=true，不弹任何控制台窗口；
    ///   - 先停 vgk / vgc 服务、杀掉 vgk / vgc / RiotVanguard / vgtray 进程，避免 installer 被占用；
    ///   - installer 之后补刀：残留的真实服务注册项 sc delete、残留目录删除；
    ///   - 进程内单次门闩：成功一次后本会话不再重复执行，不做任何后台循环监控。
    ///
    /// 注意：本类不会删除 LPC 自己造的 vgk 空壳（VanguardServiceStub 写入的 LpcStub 标记），
    /// 那是给 Riot Client 依赖检查用的假服务项，删掉客户端又会弹“安装 Vanguard”。
    /// </summary>
    public static class VanguardUninstaller
    {
        /// <summary>NoVgkLauncher 原版检测用的进程名集合。</summary>
        private static readonly string[] VanguardProcessNames = ["vgk", "vgc", "RiotVanguard", "vgtray"];

        /// <summary>真实 Vanguard 服务项（内核驱动 + 用户态客户端服务）。</summary>
        private static readonly string[] VanguardServiceNames = ["vgk", "vgc"];

        /// <summary>安装目录候选（用于“彻底”补刀与消失判定）。</summary>
        private static readonly string[] InstallDirRelative =
        [
            @"Riot Vanguard",
            @"Riot Games\Riot Vanguard",
        ];

        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string UninstallKeyWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string StubMarkerValue = "LpcStub";

        private static int _running;
        private static int _completed;

        /// <summary>本次会话是否已经彻底卸载过一次。</summary>
        public static bool HasCompletedOnce => Volatile.Read(ref _completed) == 1;

        /// <summary>
        /// 静默卸载一次 Vanguard。可重复调用，但成功后本会话不会再执行。
        /// </summary>
        /// <param name="log">逐行日志回调（调用方负责落盘；本方法在后台线程调用它）。</param>
        public static async Task<VanguardUninstallReport> RunOnceAsync(Action<string> log, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(log);

            if (Volatile.Read(ref _completed) == 1)
            {
                log("[skip] 本次会话已经彻底卸载过一次，不再重复执行。");
                return new VanguardUninstallReport
                {
                    Outcome = VanguardUninstallOutcome.AlreadyHandled,
                    Message = "本次运行已经卸载过一次 Vanguard。",
                };
            }

            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                log("[skip] 上一次卸载仍在进行中。");
                return new VanguardUninstallReport
                {
                    Outcome = VanguardUninstallOutcome.AlreadyHandled,
                    Message = "卸载正在进行中，请稍候。",
                };
            }

            var sw = Stopwatch.StartNew();
            try
            {
                return await Task.Run(() => UninstallCore(log, ct), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log("[warn] 卸载被取消。");
                return new VanguardUninstallReport
                {
                    Outcome = VanguardUninstallOutcome.Failed,
                    Elapsed = sw.Elapsed,
                    Message = "卸载被取消。",
                };
            }
            catch (Exception ex)
            {
                log("[error] 卸载异常: " + ex);
                return new VanguardUninstallReport
                {
                    Outcome = VanguardUninstallOutcome.Failed,
                    Elapsed = sw.Elapsed,
                    Message = "卸载异常: " + ex.Message,
                };
            }
            finally
            {
                Volatile.Write(ref _running, 0);
                sw.Stop();
            }
        }

        private static VanguardUninstallReport UninstallCore(Action<string> log, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            log("=====================================================");
            log("[vg] Uninstall Vanguard（一次性静默卸载，由 NoVgkLauncher 原理移植）");

            // ---- 1. 候选路径探测（与 NoVgkLauncher 完全一致的顺序）----
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            var candidates = new List<string>
            {
                Path.Combine(programFiles, "Riot Vanguard", "installer.exe"),
                Path.Combine(programFilesX86, "Riot Vanguard", "installer.exe"),
                @"C:\Program Files\Riot Vanguard\installer.exe",
                @"C:\Program Files (x86)\Riot Vanguard\installer.exe",
                @"C:\Riot Games\Riot Vanguard\installer.exe",
                @"C:\Program Files\Riot Vanguard\uninstall.exe",
                @"C:\Program Files (x86)\Riot Vanguard\uninstall.exe",
                @"C:\Riot Games\Riot Vanguard\uninstall.exe",
                @"C:\Program Files\Riot Vanguard\RiotClientServices.exe",
                @"C:\Program Files (x86)\Riot Vanguard\RiotClientServices.exe",
            };

            string? installer = null;
            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                bool exists;
                try { exists = File.Exists(candidate); }
                catch { exists = false; }
                // 候选里的路径可能含无效字符（老版本字符串），File.Exists 已返回 false
                if (exists)
                {
                    log("[vg] 找到卸载入口: " + candidate);
                    installer = candidate;
                    break;
                }
            }

            // ---- 2. 退化检测：注册表 / 进程 / 真实服务项 / 目录里的卸载入口 ----
            //     注意：LPC 自己会用 VanguardServiceStub 写 vgk/vgc 的“空壳”服务项，并在
            //     %ProgramFiles%\Riot Vanguard 里留一个 vgrl.dll 给客户端做依赖检查。
            //     这两样都不算“装了 Vanguard”，不能当成卸载目标，更不能删。
            bool registryHit = IsInUninstallRegistry();
            bool processHit = VanguardProcessNames.Any(IsProcessRunning);
            bool realServiceHit = VanguardServiceNames.Any(n => ServiceKeyExists(n) && !IsStubService(n));
            bool stubServiceHit = VanguardServiceNames.Any(n => ServiceKeyExists(n) && IsStubService(n));
            bool installDirHasInstaller = InstallDirs().Any(dir =>
                FileExistsSafe(Path.Combine(dir, "installer.exe")) ||
                FileExistsSafe(Path.Combine(dir, "uninstall.exe")));

            if (installer is null)
            {
                if (registryHit) log("[vg] 注册表中存在 Vanguard 卸载项（registry_found）");
                if (processHit) log("[vg] 检测到 Vanguard 进程在运行（process_found）");
                if (realServiceHit) log("[vg] 检测到真实 Vanguard 服务项（非 LpcStub）");
                if (installDirHasInstaller) log("[vg] 安装目录里还有 installer.exe / uninstall.exe");

                if (!registryHit && !processHit && !realServiceHit && !installDirHasInstaller)
                {
                    if (stubServiceHit)
                    {
                        log("[skip] vgk/vgc 只剩本程序登记的空壳服务项（LpcStub），vgrl.dll 也还在 —— " +
                            "这是 Disable Vanguard 模式的既定状态，不是真实安装。");
                    }
                    log("[ok] 未检测到 Vanguard，无需卸载。");
                    return new VanguardUninstallReport
                    {
                        Outcome = VanguardUninstallOutcome.NotInstalled,
                        Elapsed = sw.Elapsed,
                        Message = "未检测到 Vanguard。",
                    };
                }
            }

            // ---- 3. 先停服务、杀进程（避免卸载器文件被占用）----
            foreach (string name in VanguardProcessNames)
            {
                if (!IsProcessRunning(name)) continue;
                foreach (var p in SafeGetProcesses(name))
                {
                    try
                    {
                        log($"[vg] 结束进程 {name}#{p.Id}");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                    catch (Exception ex)
                    {
                        log($"[warn] 结束 {name}#{p.Id} 失败: {ex.Message}");
                    }
                    finally { p.Dispose(); }
                }
            }

            foreach (string svc in VanguardServiceNames)
            {
                if (!ServiceKeyExists(svc)) continue;
                if (IsStubService(svc))
                {
                    log($"[skip] {svc} 是本程序登记的空壳服务项（LpcStub），不停止。");
                    continue;
                }
                var (code, output) = RunHidden("sc.exe", $"stop {svc}");
                log($"[vg] sc stop {svc} → exit={code} {Trim(output)}");
            }

            // ---- 4. 跑官方卸载器（静默，无窗口）----
            int? exitCode = null;
            if (installer is not null)
            {
                log("[vg] 启动静默卸载: " + installer + " --quiet");
                exitCode = RunInstaller(installer, log, ct);

                // NoVgkLauncher 的收尾节奏：Sleep(5s) + 30 次 × 1s 轮询安装目录消失
                log("[vg] 等待卸载器收尾（5s + 最多 30s 轮询安装目录）…");
                Sleep(5000, ct);
                for (int i = 0; i < 30; i++)
                {
                    bool stillThere;
                    try { stillThere = File.Exists(installer); }
                    catch { stillThere = false; }

                    if (!stillThere || !Directory.Exists(Path.GetDirectoryName(installer) ?? string.Empty))
                    {
                        log("[ok] 安装目录已消失。");
                        break;
                    }
                    Sleep(1000, ct);
                }
            }
            else
            {
                log("[warn] 没找到官方卸载器，改用服务/目录清理路径。");
            }

            // ---- 5. 补刀：删真实服务项、删残留目录 ----
            bool serviceRemoved = true;
            foreach (string svc in VanguardServiceNames)
            {
                if (!ServiceKeyExists(svc)) continue;
                if (IsStubService(svc))
                {
                    log($"[skip] {svc} 是本程序登记的空壳服务项（LpcStub），保留给客户端依赖检查。");
                    continue;
                }

                var (code, output) = RunHidden("sc.exe", $"delete {svc}");
                log($"[vg] sc delete {svc} → exit={code} {Trim(output)}");
                if (ServiceKeyExists(svc)) serviceRemoved = false;
            }

            bool directoryRemoved = true;
            foreach (string dir in InstallDirs())
            {
                if (!Directory.Exists(dir)) continue;

                // 只有真正跑过官方卸载器才动目录。
                // 目录里单独存在的 vgrl.dll 是 LPC 留给 Riot Client 依赖检查的，
                // 没有卸载动作时顺手删掉会让客户端立刻弹 “Install Vanguard”。
                if (installer is null)
                {
                    log("[skip] 没有官方卸载器，保留目录（含 vgrl.dll）: " + dir);
                    continue;
                }

                try
                {
                    log("[vg] 删除残留目录: " + dir);
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex)
                {
                    log($"[warn] 删除目录失败 {dir}: {ex.Message}");
                    directoryRemoved = false;
                }
            }

            // ---- 6. 判定 ----
            bool anythingLeft =
                FileExistsSafe(installer) ||
                VanguardServiceNames.Any(n => ServiceKeyExists(n) && !IsStubService(n)) ||
                (installer is not null && InstallDirs().Any(Directory.Exists)) ||
                VanguardProcessNames.Any(IsProcessRunning);

            sw.Stop();

            if (!anythingLeft)
            {
                Volatile.Write(ref _completed, 1);
                log($"[ok] Vanguard 已彻底卸载（用时 {sw.Elapsed.TotalSeconds:F1}s，exit={exitCode?.ToString() ?? "n/a"}）。");
                log("[tip] 之后启动客户端时建议勾选 Disable Vanguard，让它走空壳服务 + 依赖补丁。");
                return new VanguardUninstallReport
                {
                    Outcome = VanguardUninstallOutcome.Succeeded,
                    InstallerPath = installer,
                    InstallerExitCode = exitCode,
                    DirectoryRemoved = directoryRemoved,
                    ServiceRemoved = serviceRemoved,
                    Elapsed = sw.Elapsed,
                    Message = "Vanguard 已卸载。",
                };
            }

            log("[warn] 仍有残留（可能卸载器被占用或需要重启）。请重启后重试，或以管理员身份重新运行本程序。");
            return new VanguardUninstallReport
            {
                Outcome = VanguardUninstallOutcome.Failed,
                InstallerPath = installer,
                InstallerExitCode = exitCode,
                DirectoryRemoved = directoryRemoved,
                ServiceRemoved = serviceRemoved,
                Elapsed = sw.Elapsed,
                Message = "卸载未完成，仍有残留。",
            };
        }

        /// <summary>静默运行卸载器，逐行回传它的输出（重定向到日志，不弹控制台）。</summary>
        private static int? RunInstaller(string path, Action<string> log, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo(path, "--quiet")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
                };

                using var process = new Process { StartInfo = psi };
                process.OutputDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data)) log("  | " + e.Data.Trim());
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data)) log("  ! " + e.Data.Trim());
                };

                if (!process.Start())
                {
                    log("[error] 卸载器启动失败（进程未创建）。");
                    return null;
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                try
                {
                    process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    log("[warn] 卸载器 3 分钟未退出，强制结束。");
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return null;
                }

                if (!process.HasExited) return null;
                log($"[vg] 卸载器退出码: {process.ExitCode}");
                return process.ExitCode;
            }
            catch (Exception ex)
            {
                log("[error] 启动卸载器失败: " + ex.Message);
                return null;
            }
        }

        // ---------------- 检测辅助 ----------------

        private static IEnumerable<string> InstallDirs()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rel in InstallDirRelative)
            {
                foreach (string root in new[] { pf, pf86 })
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    string dir = Path.Combine(root, rel);
                    if (seen.Add(dir)) yield return dir;
                }
            }
            const string legacy = @"C:\Riot Games\Riot Vanguard";
            if (seen.Add(legacy)) yield return legacy;
        }

        private static bool IsProcessRunning(string name)
        {
            try { return Process.GetProcessesByName(name).Length > 0; }
            catch { return false; }
        }

        private static IEnumerable<Process> SafeGetProcesses(string name)
        {
            try { return Process.GetProcessesByName(name); }
            catch { return []; }
        }

        internal static bool ServiceKeyExists(string name)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
                return key is not null;
            }
            catch { return false; }
        }

        /// <summary>本程序登记的空壳服务项（VanguardServiceStub）——不能删。</summary>
        private static bool IsStubService(string name)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
                return key?.GetValue(StubMarkerValue) is not null;
            }
            catch { return false; }
        }

        private static bool IsInUninstallRegistry()
        {
            foreach (string root in new[] { UninstallKey, UninstallKeyWow })
            {
                try
                {
                    using var uninstall = Registry.LocalMachine.OpenSubKey(root);
                    if (uninstall is null) continue;

                    foreach (string sub in uninstall.GetSubKeyNames())
                    {
                        try
                        {
                            using var entry = uninstall.OpenSubKey(sub);
                            if (entry?.GetValue("DisplayName") is not string display) continue;
                            if (display.Contains("Vanguard", StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return false;
        }

        private static bool FileExistsSafe(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try { return File.Exists(path); }
            catch { return false; }
        }

        // ---------------- 进程辅助 ----------------

        /// <summary>无窗口运行一个控制台程序并收集输出（sc.exe 用）。</summary>
        private static (int Code, string Output) RunHidden(string fileName, string arguments, int timeoutMs = 15000)
        {
            try
            {
                var psi = new ProcessStartInfo(fileName, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };

                using var p = new Process { StartInfo = psi };
                if (!p.Start()) return (-1, "start failed");

                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return (-1, "timeout");
                }
                return (p.ExitCode, (stdout + stderr).Trim());
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }

        private static void Sleep(int ms, CancellationToken ct)
        {
            if (ct.WaitHandle.WaitOne(ms)) throw new OperationCanceledException(ct);
        }

        private static string Trim(string text) =>
            string.IsNullOrWhiteSpace(text) ? string.Empty : " " + text.Replace("\r", " ").Replace("\n", " ").Trim();
    }
}
