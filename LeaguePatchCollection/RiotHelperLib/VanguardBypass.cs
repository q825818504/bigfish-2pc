using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LeaguePatchCollection.RiotHelperLib
{
    /// <summary>
    /// Vanguard 绕过的“按需部署”部分。
    ///
    /// 加载方式：外部注入（挂起创建 RiotClientServices.exe → 远程 LoadLibraryW → Resume），
    /// 不再往 Riot Client 安装目录写任何文件。旧方案把内嵌的 vghook.dll 落成
    /// &lt;Riot Client&gt;\version.dll，会被 Riot 自更新判定为 extra file 并尝试删除；
    /// 删除时该 DLL 正被进程映射，返回 error 5，于是弹出
    /// “Riot客户端正在运行中，无法安装”。改成注入后安装目录永远干净。
    ///
    ///   EnsurePayloadOnDisk()     —— 把内嵌 vghook.dll 释放到 %LOCALAPPDATA%\LeaguePatchCollection\hook
    ///   LaunchInjected()          —— 挂起创建并注入，然后恢复运行
    ///   StartLcuPatcher()         —— 后台线程等 LeagueClient.exe，打两处 jns->jmp
    ///   StopLcuPatcher()          —— 结束线程
    ///   CleanInstallDirResidue()  —— 清掉安装目录里的历史残骸（version.dll / .lpcbak / .old）
    /// </summary>
    public static class VanguardBypass
    {
        // LeagueClient.exe 里 patch 的两处（VGC connect / VGC login 的 jns）
        //
        // === 2026-12-16 更新：16.24.848.5056 ===
        //   Riot 每两周更新一次，每次 RVA 都会挪（16.24.846→16.24.848 挪了 +0x140）。
        //   所以这里只当“快速路径/兜底”，真正可靠的是下面的特征扫描 ScanPatches()。
        //   connect: test eax,eax (85 C0) + jns 79 ??  → 79 改 EB
        //   login  : test edi,edi (85 FF) + jns 79 ??  → 79 改 EB
        private static readonly (uint Rva, byte Expect, byte New, string Why)[] LcuPatches =
        {
            (0x15e9c35, 0x79, 0xEB, "VGC connect"),
            (0x15e9d92, 0x79, 0xEB, "VGC login"),
        };

        // ---- 跨版本特征（16.24.848 实测唯一命中）----
        // 命中位置 +2 就是 jns / blob 起点。
        private static readonly byte?[] PatVgcConnect =
        {
            0x85, 0xC0, 0x79, null, 0x8B, 0x4C, 0x24, 0x30, 0x89, 0x4C, 0x24, 0x20, 0x44, 0x8B, 0xC8, 0x4C, 0x8D, 0x05,
        };
        private static readonly byte?[] PatVgcLogin =
        {
            0x85, 0xFF, 0x79, null, 0x44, 0x8B, 0xCF, 0x4C, 0x8D, 0x05,
        };
        private static readonly byte?[] PatVgcBlob =
        {
            0xEB, 0x1A, 0x4C, 0x8D, 0x05, null, null, null, null, 0xBA, 0x02, 0x00, 0x00, 0x00, 0x33, 0xC9, 0xE8,
            null, null, null, null, 0x48, 0x8D, 0x9E, 0x4C, 0x0F, 0x00, 0x00,
        };

        /// <summary>
        /// 多字节补丁：把“发送登录消息成功”那段日志调用替换成直接写会话状态。
        ///
        /// 依据：0x16043b0 是登录结果处理器，它在成功分支里执行
        ///   mov dword [rdi+0xF48], 1     ← 1 就是 CONNECTED
        /// 而这个处理器只在收到 VGC 的异步结果时才被调用；我们既然伪造了“发送成功”，
        /// 结果永远不会回来，所以状态停在 0(IN_PROGRESS)，前端就把 Play 置灰。
        ///
        /// 位置 0x15f0a92（原 19 字节，是一条 lea + mov edx,2 + xor ecx,ecx + call 日志）：
        ///   4c 8d 05 2f 24 2b 00   lea  r8,[日志文本]
        ///   ba 02 00 00 00         mov  edx,2
        ///   33 c9                  xor  ecx,ecx
        ///   e8 8b 01 af fe         call <log>
        /// 改成 10 字节的 mov dword [rsi+0xF48],1 + 9 个 nop，正好在 0x15f0aa5 接回原流程。
        /// </summary>
        private static readonly (uint Rva, byte?[] Expect, byte[] New, string Why)[] BlobPatches =
        {
            (
                0x15e9dc2,
                // 成功分支（"VGC connect+login OK"）：
                //   4c 8d 05 <disp32>   lea  r8,[日志文本]
                //   ba 02 00 00 00      mov  edx,2
                //   33 c9               xor  ecx,ecx
                //   e8 <rel32>          call <log>
                // 替换成 mov dword [rsi+0xF48],1 + 9 nop，把会话状态直接写成 CONNECTED。
                // disp32 / rel32 每次版本更新都会变，用 null 通配。
                new byte?[] { 0x4c, 0x8d, 0x05, null, null, null, null, 0xba, 0x02, 0x00, 0x00, 0x00, 0x33, 0xc9, 0xe8, null, null, null, null },
                new byte[] { 0xc7, 0x86, 0x48, 0x0f, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 },
                "session state -> CONNECTED(1)"
            ),
        };

        private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "lpc.log");
        private static CancellationTokenSource? _cts;
        private static Task? _worker;
        private static readonly object SessionLock = new();
        private static CancellationTokenSource? _sessionWatchCts;
        private static Task? _sessionWatchTask;
        private static volatile bool _sessionActive;

        /// <summary>当前是否处于“点击 LAUNCH CLIENT 打开的绕过会话”中。</summary>
        public static bool IsSessionActive => _sessionActive;

        private static void Log(string s)
        {
            try
            {
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine);
            }
            catch { }
            Trace.WriteLine("[VG] " + s);
        }

        // ---------------- 路径解析 ----------------

        /// <summary>找到 Riot Client 可执行文件所在目录。</summary>
        public static string? FindRiotClientDir()
        {
            try
            {
                var json = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                        "Riot Games", "RiotClientInstalls.json");
                if (File.Exists(json))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(json));
                    foreach (var key in new[] { "rc_live", "rc_default" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var el))
                        {
                            var exe = el.GetString();
                            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                                return Path.GetDirectoryName(exe);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("FindRiotClientDir(json) failed: " + ex.Message);
            }

            foreach (var probe in new[]
                     {
                         @"D:\Riot Games\Riot Client",
                         @"C:\Riot Games\Riot Client",
                     })
            {
                if (Directory.Exists(probe) && File.Exists(Path.Combine(probe, "RiotClientServices.exe")))
                    return probe;
            }
            return null;
        }

        // ---------------- 外部注入（默认路径） ----------------

        /// <summary>
        /// 把内嵌的 vghook.dll 释放到本程序自己的目录（%LOCALAPPDATA%\LeaguePatchCollection\hook），
        /// 绝不再落进 Riot Client 安装目录。
        ///
        /// 这是从“目录劫持”改成“外部注入”的关键：安装目录里一个多余文件都不能有，
        /// 否则 Riot 的自更新会把它们当 extra file 清理，删不掉就报“客户端正在运行中”。
        /// </summary>
        public static string? EnsurePayloadOnDisk()
        {
            try
            {
                byte[]? payload = ReadEmbeddedHook();
                if (payload == null)
                {
                    Log("EnsurePayloadOnDisk: 内嵌资源缺失");
                    return null;
                }

                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LeaguePatchCollection", "hook");
                Directory.CreateDirectory(dir);

                var target = Path.Combine(dir, "vghook.dll");

                bool same = false;
                if (File.Exists(target))
                {
                    try
                    {
                        var existing = File.ReadAllBytes(target);
                        if (existing.Length == payload.Length)
                        {
                            same = true;
                            for (int i = 0; i < payload.Length; i++)
                            {
                                if (existing[i] != payload[i]) { same = false; break; }
                            }
                        }
                    }
                    catch { same = false; }
                }

                if (!same)
                {
                    try
                    {
                        File.WriteAllBytes(target, payload);
                    }
                    catch (IOException)
                    {
                        // 上一次注入的进程还活着，文件正被映射：换唯一名字，绝不覆盖在用的映像
                        target = Path.Combine(dir, "vghook_" + Guid.NewGuid().ToString("N")[..8] + ".dll");
                        File.WriteAllBytes(target, payload);
                    }
                    Log("payload 已释放: " + target + " (" + payload.Length + " bytes)");
                }

                return target;
            }
            catch (Exception ex)
            {
                Log("EnsurePayloadOnDisk failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 清理 Riot Client 安装目录里的历史残骸。
        ///
        /// 命中过的文件名：
        ///   version.dll            —— 旧版目录劫持的 DLL（更新器判 extra file，删除时被锁 → 更新失败）
        ///   version.dll.lpcbak     —— 旧版 Deploy() 留下的“原件”备份，同样算 extra file
        ///   RiotClientServices.old —— 自更新把运行中的 exe 改名后的残留
        ///
        /// 带重试，因为刚 kill 完进程时句柄释放有延迟；仍失败就明确报出来，不再静默跳过
        /// （上次 00:15:33 的 "Undeploy failed: Access denied" 就是这么把死锁固化的）。
        /// </summary>
        public static string CleanInstallDirResidue()
        {
            var dir = FindRiotClientDir();
            if (dir == null)
                return "[skip] Riot Client 目录未找到";

            string[] names = { "version.dll", "version.dll.lpcbak", "RiotClientServices.old" };
            var report = new System.Collections.Generic.List<string>();

            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;

                bool ok = false;
                for (int i = 0; i < 8 && !ok; i++)
                {
                    try { File.Delete(path); } catch { }
                    ok = !File.Exists(path);
                    if (!ok) Thread.Sleep(250);
                }

                report.Add(name + (ok ? " 已删除" : " 仍被占用"));
                Log("清理残骸: " + name + (ok ? " [ok]" : " [locked]"));
            }

            if (report.Count == 0)
                return "[clean] 安装目录无残骸";

            if (report.Exists(r => r.Contains("仍被占用")))
                return "[warn] " + string.Join(" | ", report) + "（退出客户端后重跑本程序）";

            return "[ok] " + string.Join(" | ", report);
        }

        /// <summary>
        /// 挂起启动 RiotClientServices.exe 并注入 hook，然后恢复运行。
        ///
        /// 与旧 <see cref="Deploy"/> 的区别：不在安装目录写任何文件，因此自更新永远
        /// 不会把 hook 当成多余文件处理，也就不会再出现“客户端正在运行中，无法安装”。
        /// 注入发生在主线程 Resume 之前，所有 hook（IAT / NtCreateFile / IsInstalled）
        /// 都比客户端第一行业务代码更早生效。
        /// </summary>
        public static Process? LaunchInjected(System.Collections.Generic.IEnumerable<string>? args = null, bool useConfigProxy = false)
        {
            var dir = FindRiotClientDir();
            if (dir == null)
            {
                Log("LaunchInjected: Riot Client 目录未找到");
                return null;
            }

            var exe = Path.Combine(dir, "RiotClientServices.exe");
            var payload = EnsurePayloadOnDisk();
            if (payload == null)
                return null;

            // 启动前先清干净：既避免旧残骸让客户端自更新失败，也顺带验证目录是否已可写
            var residue = CleanInstallDirResidue();
            Log("启动前清理: " + residue);

            // Vanguard 服务项空壳：客户端用 RegOpenKeyExW 判断反作弊是否就位，
            // 键不存在时 status=ERROR_FILE_NOT_FOUND(2)，依赖状态随之变 2 并弹安装框。
            var vgStub = VanguardServiceStub.Ensure() + " | " + VanguardServiceStub.EnsureVgc();
            Log("vanguard 服务项: " + vgStub);

            var argv = new System.Collections.Generic.List<string>();
            if (useConfigProxy && !LeagueProxy.IsRunning)
            {
                // 代理没起来时把 --client-config-url 指过去只会让客户端加载配置失败，
                // 保持和旧 LaunchRCS 一致的降级语义
                Log("LaunchInjected: 请求了 config proxy 但代理未运行，降级为纯净启动");
                useConfigProxy = false;
            }
            if (useConfigProxy)
                argv.Add($"--client-config-url=http://127.0.0.1:{LeagueProxy.ConfigPort}");
            if (args != null)
                argv.AddRange(args);

            if (!argv.Exists(a => a.StartsWith("--launch-product=", StringComparison.OrdinalIgnoreCase)))
                argv.Add("--launch-product=league_of_legends");
            if (!argv.Exists(a => a.StartsWith("--launch-patchline=", StringComparison.OrdinalIgnoreCase)))
                argv.Add("--launch-patchline=live");

            Log("inject-launch: " + exe + " " + string.Join(' ', argv));

            var proc = ExternalInjector.LaunchInjected(exe, argv, dir, payload, out var detail);
            Log("inject-launch result: " + detail);
            return proc;
        }

        // ---------------- 目录劫持（旧方案，保留兼容） ----------------

        private static byte[]? ReadEmbeddedHook()
        {
            try
            {
                const string resName = "LeaguePatchCollection.Resources.vghook.dll";
                using var s = typeof(VanguardBypass).Assembly.GetManifestResourceStream(resName);
                if (s == null) return null;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 【已弃用】把内嵌的 vghook.dll 部署成 Riot Client 目录下的 version.dll。
        ///
        /// 这条老路径会制造“客户端正在运行中，无法安装”死锁：Riot 自更新全量校验安装目录，
        /// 把 version.dll 判成 extra file 并删除；删除时它正被客户端进程映射 → error 5 →
        /// partial repair 失败 → 报错。请改用 <see cref="LaunchInjected"/>。
        /// </summary>
        [Obsolete("目录劫持会让 Riot 自更新报“客户端正在运行中”，请改用 LaunchInjected()")]
        public static string Deploy()
        {
            var dir = FindRiotClientDir();
            if (dir == null)
                return "[error] Riot Client 目录未找到";

            var target = Path.Combine(dir, "version.dll");
            var backup = target + ".lpcbak";

            try
            {
                byte[]? payload = ReadEmbeddedHook();
                if (payload == null)
                    return "[error] 内嵌资源缺失";

                if (File.Exists(target))
                {
                    bool same = false;
                    try
                    {
                        var existing = File.ReadAllBytes(target);
                        if (existing.Length == payload.Length)
                        {
                            same = true;
                            for (int i = 0; i < payload.Length; i++)
                            {
                                if (existing[i] != payload[i]) { same = false; break; }
                            }
                        }
                    }
                    catch { same = false; }

                    if (same)
                        return "[skip] 已是当前 hook 版本: " + target;

                    if (!File.Exists(backup))
                        File.Move(target, backup);
                    else
                        File.Delete(target);
                }

                File.WriteAllBytes(target, payload);
                Log($"deployed hook: {target} ({payload.Length} bytes)");
                return "[ok] 已部署 " + target;
            }
            catch (Exception ex)
            {
                Log("Deploy failed: " + ex.Message);
                return "[error] 部署失败: " + ex.Message;
            }
        }

        /// <summary>
        /// 撤除 hook：把安装目录里的残骸清干净。
        ///
        /// 不再“恢复 version.dll 原件”—— 那份原件本身也不在 Riot 清单里，恢复回去只会让
        /// 下一次自更新继续报同一个错。现在这条路只负责删，不负责搬回来。
        /// </summary>
        public static string Undeploy()
        {
            var report = CleanInstallDirResidue();
            Log("Undeploy: " + report);
            return report;
        }

        // ---------------- 会话级生命周期：结束即还原 ----------------

        /// <summary>
        /// 删除释放到 %LOCALAPPDATA%\LeaguePatchCollection\hook 的 vghook*.dll。
        /// 属于本次会话的临时文件，会话结束就该清掉，不能留下来。
        /// </summary>
        private static string CleanupPayload()
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LeaguePatchCollection", "hook");
                if (!Directory.Exists(dir)) return "[clean] no hook dir";

                int removed = 0, failed = 0;
                foreach (var f in Directory.GetFiles(dir))
                {
                    if (!Path.GetFileName(f).StartsWith("vghook", StringComparison.OrdinalIgnoreCase)) continue;
                    bool ok = false;
                    for (int i = 0; i < 8 && !ok; i++)
                    {
                        try { File.Delete(f); } catch { }
                        ok = !File.Exists(f);
                        if (!ok) Thread.Sleep(250);
                    }
                    if (ok) removed++; else failed++;
                }
                try
                {
                    if (Directory.Exists(dir) && Directory.GetFiles(dir).Length == 0 && Directory.GetDirectories(dir).Length == 0)
                        Directory.Delete(dir);
                }
                catch { }
                return failed == 0
                    ? $"[clean] removed {removed} payload(s)"
                    : $"[warn] {failed} payload(s) still locked";
            }
            catch (Exception ex)
            {
                return "[error] " + ex.Message;
            }
        }

        /// <summary>删除 vghook.dll 在 %TEMP% 下生成的 vghook_*.yaml 临时副本。</summary>
        private static string CleanupTempHookFiles()
        {
            try
            {
                int removed = 0, failed = 0;
                foreach (var f in Directory.GetFiles(Path.GetTempPath(), "vghook_*.yaml"))
                {
                    try { File.Delete(f); removed++; }
                    catch { failed++; }
                }
                return failed == 0
                    ? $"[clean] removed {removed} temp yaml(s)"
                    : $"[warn] {failed} temp yaml(s) still locked";
            }
            catch (Exception ex)
            {
                return "[error] " + ex.Message;
            }
        }

        /// <summary>
        /// 只清理磁盘上的持久化残留（空壳服务、product_settings.yaml、payload、临时文件），
        /// 不动进程。用于软件启动时兜底清理上一次异常退出留下的东西，确保“只打开软件、
        /// 不点 LAUNCH CLIENT”时系统仍是正常状态。
        /// </summary>
        public static string CleanupStaleState(string reason)
        {
            string service = VanguardServiceStub.Remove();
            string yaml = VanguardDependencyPatcher.Restore();
            string payload = CleanupPayload();
            string temp = CleanupTempHookFiles();
            string residue = CleanInstallDirResidue();
            string report =
                $"cleanup({reason}) service=[{service.Replace("\r\n", " ").Trim()}] " +
                $"yaml=[{yaml.Replace("\r\n", " ").Trim()}] payload=[{payload}] temp=[{temp}] residue=[{residue}]";
            Log(report);
            return report;
        }

        /// <summary>
        /// 启动“会话监视”：用户关闭客户端后自动结束本次绕过并还原所有持久化改动，
        /// 确保再次打开客户端时走正常 Vanguard 检查（需要安装/更新 Vanguard）。
        /// </summary>
        public static string StartSessionWatch(Process launched)
        {
            lock (SessionLock)
            {
                CancelSessionWatch();
                _sessionActive = true;
                _sessionWatchCts = new CancellationTokenSource();
                var token = _sessionWatchCts.Token;
                _sessionWatchTask = Task.Run(() => SessionWatchLoop(launched, token), token);
                string msg = $"[ok] session watch started (pid={launched.Id})";
                Log(msg);
                return msg;
            }
        }

        /// <summary>只取消监视任务，不触发还原（用于重启新会话前）。</summary>
        public static void CancelSessionWatch()
        {
            var cts = _sessionWatchCts;
            _sessionWatchCts = null;
            _sessionWatchTask = null;
            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }
        }

        /// <summary>CLI 自测入口用：阻塞到会话结束（期间监视器已自动还原）。</summary>
        public static void WaitUntilSessionEnds()
        {
            while (_sessionActive)
                Thread.Sleep(500);
        }

        private static async Task SessionWatchLoop(Process launched, CancellationToken token)
        {
            bool seenLeague = false;
            long goneSince = 0;
            string? reason = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool leagueUp = false;
                    try { leagueUp = Process.GetProcessesByName("LeagueClient").Length > 0; } catch { }
                    if (leagueUp)
                    {
                        seenLeague = true;
                        goneSince = 0;
                    }
                    else if (seenLeague)
                    {
                        if (goneSince == 0) goneSince = Environment.TickCount64;
                        else if (Environment.TickCount64 - goneSince >= 2500)
                        {
                            reason = "league-client-closed";
                            break;
                        }
                    }

                    bool alive = false;
                    try { alive = !launched.HasExited; } catch { }
                    bool anyRiot = false;
                    foreach (var n in new[] { "RiotClientServices", "Riot Client", "LeagueClient", "LeagueClientUx" })
                    {
                        try { if (Process.GetProcessesByName(n).Length > 0) { anyRiot = true; break; } } catch { }
                    }
                    if (!alive && !anyRiot)
                    {
                        reason = "riot-processes-closed";
                        break;
                    }

                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("SessionWatch error: " + ex.Message); }

            if (reason != null && !token.IsCancellationRequested)
            {
                Log("session end detected: " + reason);
                EndSession(killClients: true, reason);
            }
        }

        /// <summary>
        /// 结束当前绕过会话并还原：
        ///   1) 停止 LCU 补丁线程与监视器
        ///   2) 可选地终止 Riot/League 进程（卸载内存里的 vghook 与内存补丁）
        ///   3) 删除 vgk/vgc 的 LpcStub 空壳服务
        ///   4) vanguard: false -> true，除去本程序加的只读/Deny
        ///   5) 删除 payload DLL、%TEMP%\vghook_*.yaml、安装目录残骸
        /// </summary>
        public static string EndSession(bool killClients, string reason)
        {
            lock (SessionLock)
            {
                CancelSessionWatch();
                StopLcuPatcher();
                if (killClients)
                    ProcessUtil.TerminateRiotServices();

                string service = VanguardServiceStub.Remove();
                string yaml = VanguardDependencyPatcher.Restore();
                string payload = CleanupPayload();
                string temp = CleanupTempHookFiles();
                string residue = CleanInstallDirResidue();
                bool wasActive = _sessionActive;
                _sessionActive = false;

                string report =
                    $"end-session({reason}, active={wasActive}) " +
                    $"service=[{service.Replace("\r\n", " ").Trim()}] " +
                    $"yaml=[{yaml.Replace("\r\n", " ").Trim()}] " +
                    $"payload=[{payload}] temp=[{temp}] residue=[{residue}]";
                Log(report);
                return report;
            }
        }

        // ---------------- LeagueClient 内存补丁 ----------------

        /// <summary>
        /// 把 Riot Client 主窗口找出来并置前。
        /// 带 --launch-product 启动时客户端会先躲在后台/托盘，用户会以为“没启动起来”。
        /// </summary>
        public static bool ShowClientWindow(int timeoutMs = 60000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                foreach (var name in new[] { "Riot Client", "RiotClientUx", "LeagueClientUx" })
                {
                    Process[] procs;
                    try { procs = Process.GetProcessesByName(name); } catch { continue; }
                    foreach (var p in procs)
                    {
                        try
                        {
                            var h = p.MainWindowHandle;
                            if (h == IntPtr.Zero) continue;
                            Native.ShowWindow(h, Native.SW_RESTORE);
                            Native.SetForegroundWindow(h);
                            Log($"brought window to front: {name} pid={p.Id}");
                            return true;
                        }
                        catch { }
                    }
                }
                Thread.Sleep(300);
            }
            Log("ShowClientWindow: no window within timeout");
            return false;
        }

        public static string StartLcuPatcher()
        {
            if (_worker is { IsCompleted: false })
                return "[skip] 监视线程已在运行";

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _worker = Task.Run(() => PatchLoop(token), token);
            Log("LCU patcher started");
            return "[ok] 已启动 LeagueClient 补丁线程";
        }

        public static void StopLcuPatcher()
        {
            try { _cts?.Cancel(); } catch { }
            _cts = null;
            _worker = null;
            Log("LCU patcher stopped");
        }

        private static async Task PatchLoop(CancellationToken token)
        {
            var done = new HashSet<string>();
            var located = new Dictionary<int, (uint Connect, uint Login, uint Blob)>();
            var scanLastFail = new Dictionary<int, long>();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var procs = Process.GetProcessesByName("LeagueClient");
                    if (procs.Length == 0)
                    {
                        done.Clear();
                        located.Clear();
                        scanLastFail.Clear();
                    }
                    else
                    {
                        var pid = procs[0].Id;
                        done.RemoveWhere(k => !k.StartsWith(pid + ":", StringComparison.Ordinal));
                        if (located.Count > 0 && !located.ContainsKey(pid)) located.Clear();
                        if (scanLastFail.Count > 0 && !scanLastFail.ContainsKey(pid)) scanLastFail.Clear();

                        await Task.Delay(150, token).ConfigureAwait(false);

                        // 1) 特征扫描优先：Riot 每次更新都会挪 RVA（16.24.846→848 挪 +0x140），
                        //    但三段指令模式没变。扫一次记住，进程退出才重来。
                        if (!located.ContainsKey(pid))
                        {
                            long now = Environment.TickCount64;
                            bool canScan = !scanLastFail.TryGetValue(pid, out long last) || now - last >= 3000;
                            if (canScan)
                            {
                                var scan = ScanPatches(pid);
                                if (scan is not null)
                                {
                                    located[pid] = scan.Value;
                                    Log($"[scan] 特征定位: connect=0x{scan.Value.Connect:X} login=0x{scan.Value.Login:X} blob=0x{scan.Value.Blob:X}");
                                }
                                else
                                {
                                    scanLastFail[pid] = now;
                                }
                            }
                        }

                        if (located.TryGetValue(pid, out var loc))
                        {
                            if (TryPatch(pid, loc.Connect, 0x79, 0xEB, "VGC connect")) done.Add(pid + ":c");
                            if (TryPatch(pid, loc.Login, 0x79, 0xEB, "VGC login")) done.Add(pid + ":l");
                            if (TryPatchBlob(pid, loc.Blob, BlobPatches[0].Expect, BlobPatches[0].New, "session state -> CONNECTED(1)")) done.Add(pid + ":b");
                        }
                        else
                        {
                            // 2) 固定 RVA 兜底（扫描还没成功时）
                            foreach (var p in LcuPatches)
                            {
                                var key = pid + ":" + p.Rva.ToString("X");
                                if (done.Contains(key)) continue;

                                if (TryPatch(pid, p.Rva, p.Expect, p.New, p.Why))
                                    done.Add(key);
                            }

                            foreach (var b in BlobPatches)
                            {
                                var key = pid + ":blob:" + b.Rva.ToString("X");
                                if (done.Contains(key)) continue;

                                if (TryPatchBlob(pid, b.Rva, b.Expect, b.New, b.Why))
                                    done.Add(key);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log("PatchLoop error: " + ex.Message);
                }

                try { await Task.Delay(300, token).ConfigureAwait(false); } catch { break; }
            }
        }

        /// <summary>
        /// 在 LeagueClient 的 .text 里扫描三条指令特征，返回三处补丁的 RVA。
        /// 全特征要求唯一命中，命中 +2 即 jns / blob 起点。
        /// 失败返回 null（调用方回退固定 RVA）。
        /// </summary>
        private static (uint Connect, uint Login, uint Blob)? ScanPatches(int pid)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                h = Native.OpenProcess(Native.PROCESS_ALL, false, pid);
                if (h == IntPtr.Zero) return null;

                var mods = new IntPtr[1024];
                if (!Native.EnumProcessModulesEx(h, mods, (uint)(mods.Length * IntPtr.Size), out var needed, Native.LIST_MODULES_ALL))
                    return null;

                int count = (int)(needed / (uint)IntPtr.Size);
                IntPtr baseAddr = IntPtr.Zero;
                var sb = new StringBuilder(1024);
                for (int i = 0; i < count && i < mods.Length; i++)
                {
                    sb.Clear();
                    if (Native.GetModuleFileNameExW(h, mods[i], sb, (uint)sb.Capacity) == 0) continue;
                    if (!string.Equals(Path.GetFileName(sb.ToString()), "LeagueClient.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    baseAddr = mods[i];
                    break;
                }
                if (baseAddr == IntPtr.Zero) return null;

                // PE 头 → .text 节
                var hdr = new byte[0x1000];
                if (!Native.ReadProcessMemory(h, baseAddr, hdr, (IntPtr)hdr.Length, out var got) || got.ToInt64() < 0x100)
                    return null;
                int peOff = BitConverter.ToInt32(hdr, 0x3C);
                if (peOff <= 0 || peOff + 0x40 > hdr.Length) return null;
                int nsec = BitConverter.ToInt16(hdr, peOff + 6);
                int optSize = BitConverter.ToInt16(hdr, peOff + 20);
                int secOff = peOff + 24 + optSize;

                for (int i = 0; i < nsec; i++)
                {
                    int o = secOff + i * 40;
                    if (o + 40 > hdr.Length) return null;
                    string name = Encoding.ASCII.GetString(hdr, o, 8).TrimEnd('\0');
                    if (name != ".text") continue;

                    uint vsize = BitConverter.ToUInt32(hdr, o + 8);
                    uint vaddr = BitConverter.ToUInt32(hdr, o + 12);
                    if (vsize == 0 || vsize > 64 * 1024 * 1024) return null;

                    var buf = new byte[vsize];
                    if (!Native.ReadProcessMemory(h, IntPtr.Add(baseAddr, (int)vaddr), buf, (IntPtr)vsize, out var got2)
                        || got2.ToInt64() < vsize)
                        return null;

                    int c = IndexOfPattern(buf, PatVgcConnect);
                    int l = IndexOfPattern(buf, PatVgcLogin);
                    int b = IndexOfPattern(buf, PatVgcBlob);
                    if (c < 0 || l < 0 || b < 0)
                    {
                        Log($"[scan] 特征未命中 connect={c} login={l} blob={b}");
                        return null;
                    }
                    if (IndexOfPattern(buf, PatVgcConnect, c + 1) >= 0 ||
                        IndexOfPattern(buf, PatVgcLogin, l + 1) >= 0 ||
                        IndexOfPattern(buf, PatVgcBlob, b + 1) >= 0)
                    {
                        Log("[scan] 特征多处命中，拒绝猜测");
                        return null;
                    }
                    return (vaddr + (uint)c + 2, vaddr + (uint)l + 2, vaddr + (uint)b + 2);
                }
                return null;
            }
            catch (Exception ex)
            {
                Log("ScanPatches error: " + ex.Message);
                return null;
            }
            finally
            {
                if (h != IntPtr.Zero) Native.CloseHandle(h);
            }
        }

        private static int IndexOfPattern(byte[] data, byte?[] pat, int start = 0)
        {
            int n = data.Length, m = pat.Length;
            for (int i = start; i <= n - m; i++)
            {
                if (pat[0] is byte b0 && data[i] != b0) continue;
                bool ok = true;
                for (int j = 1; j < m; j++)
                {
                    if (pat[j] is byte b && data[i + j] != b)
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return i;
            }
            return -1;
        }

        private static bool TryPatchBlob(int pid, uint rva, byte?[] expect, byte[] replacement, string why)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                h = Native.OpenProcess(Native.PROCESS_ALL, false, pid);
                if (h == IntPtr.Zero)
                {
                    Log($"OpenProcess({pid}) failed: {Marshal.GetLastWin32Error()}");
                    return false;
                }

                var mods = new IntPtr[1024];
                if (!Native.EnumProcessModulesEx(h, mods, (uint)(mods.Length * IntPtr.Size), out var needed, Native.LIST_MODULES_ALL))
                    return false;

                int count = (int)(needed / (uint)IntPtr.Size);
                IntPtr baseAddr = IntPtr.Zero;
                uint imgSize = 0;
                var sb = new StringBuilder(1024);
                for (int i = 0; i < count && i < mods.Length; i++)
                {
                    sb.Clear();
                    if (Native.GetModuleFileNameExW(h, mods[i], sb, (uint)sb.Capacity) == 0) continue;
                    if (!string.Equals(Path.GetFileName(sb.ToString()), "LeagueClient.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    baseAddr = mods[i];
                    if (Native.GetModuleInformation(h, mods[i], out var mi, (uint)Marshal.SizeOf(typeof(Native.MODULEINFO))))
                        imgSize = mi.SizeOfImage;
                    break;
                }
                if (baseAddr == IntPtr.Zero) return false;
                if (imgSize > 0 && rva >= imgSize) return false;

                var addr = IntPtr.Add(baseAddr, (int)rva);
                var cur = new byte[expect.Length];
                if (!Native.ReadProcessMemory(h, addr, cur, (IntPtr)cur.Length, out var got) || got.ToInt64() < expect.Length)
                    return false;

                bool alreadyNew = true;
                for (int i = 0; i < replacement.Length; i++)
                {
                    if (cur[i] != replacement[i]) { alreadyNew = false; break; }
                }
                if (alreadyNew)
                {
                    Log($"[{why}] 已是目标字节，无需处理");
                    return true;
                }

                for (int i = 0; i < expect.Length; i++)
                {
                    if (expect[i] is byte e && cur[i] != e)
                    {
                        Log($"[{why}] 字节不匹配（第 {i} 字节 got {cur[i]:X2}, expect {e:X2}），跳过");
                        return false;
                    }
                }

                if (!Native.VirtualProtectEx(h, addr, (IntPtr)replacement.Length, Native.PAGE_EXECUTE_READWRITE, out var oldProt))
                {
                    Log("VirtualProtectEx failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                bool ok = Native.WriteProcessMemory(h, addr, replacement, (IntPtr)replacement.Length, out var wrote)
                          && wrote.ToInt64() == replacement.Length;
                Native.VirtualProtectEx(h, addr, (IntPtr)replacement.Length, oldProt, out _);

                if (!ok)
                {
                    Log("WriteProcessMemory failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                Log($"[+] [{why}] 0x{rva:X} 写入 {replacement.Length} 字节 (pid={pid})");
                return true;
            }
            catch (Exception ex)
            {
                Log("TryPatchBlob error: " + ex.Message);
                return false;
            }
            finally
            {
                if (h != IntPtr.Zero) Native.CloseHandle(h);
            }
        }

        private static bool TryPatch(int pid, uint rva, byte expect, byte newByte, string why)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                h = Native.OpenProcess(Native.PROCESS_ALL, false, pid);
                if (h == IntPtr.Zero)
                {
                    Log($"OpenProcess({pid}) failed: {Marshal.GetLastWin32Error()}（需要管理员权限）");
                    return false;
                }

                var mods = new IntPtr[1024];
                if (!Native.EnumProcessModulesEx(h, mods, (uint)(mods.Length * IntPtr.Size), out var needed, Native.LIST_MODULES_ALL))
                {
                    Log("EnumProcessModulesEx failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                int count = (int)(needed / (uint)IntPtr.Size);
                IntPtr baseAddr = IntPtr.Zero;
                uint imgSize = 0;
                var sb = new StringBuilder(1024);

                for (int i = 0; i < count && i < mods.Length; i++)
                {
                    sb.Clear();
                    if (Native.GetModuleFileNameExW(h, mods[i], sb, (uint)sb.Capacity) == 0) continue;
                    if (!string.Equals(Path.GetFileName(sb.ToString()), "LeagueClient.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    baseAddr = mods[i];
                    if (Native.GetModuleInformation(h, mods[i], out var mi, (uint)Marshal.SizeOf(typeof(Native.MODULEINFO))))
                        imgSize = mi.SizeOfImage;
                    break;
                }

                if (baseAddr == IntPtr.Zero)
                {
                    Log("LeagueClient.exe 模块未找到");
                    return false;
                }
                if (imgSize > 0 && rva >= imgSize)
                {
                    Log($"rva 0x{rva:X} 超出映像范围 0x{imgSize:X}");
                    return false;
                }

                var addr = IntPtr.Add(baseAddr, (int)rva);
                var cur = new byte[1];
                if (!Native.ReadProcessMemory(h, addr, cur, (IntPtr)1, out var got) || got != (IntPtr)1)
                {
                    Log("ReadProcessMemory failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                if (cur[0] == newByte)
                {
                    Log($"[{why}] 已是 EB，无需处理");
                    return true;
                }
                if (cur[0] != expect)
                {
                    Log($"[{why}] 字节不匹配 (got {cur[0]:X2}, expect {expect:X2})，跳过");
                    return false;
                }

                if (!Native.VirtualProtectEx(h, addr, (IntPtr)1, Native.PAGE_EXECUTE_READWRITE, out var oldProt))
                {
                    Log("VirtualProtectEx failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                var nb = new[] { newByte };
                bool ok = Native.WriteProcessMemory(h, addr, nb, (IntPtr)1, out var wrote) && wrote == (IntPtr)1;
                Native.VirtualProtectEx(h, addr, (IntPtr)1, oldProt, out _);

                if (!ok)
                {
                    Log("WriteProcessMemory failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                Log($"[+] [{why}] 0x{rva:X}: {expect:X2} -> {newByte:X2} (pid={pid})");
                return true;
            }
            catch (Exception ex)
            {
                Log("TryPatch error: " + ex.Message);
                return false;
            }
            finally
            {
                if (h != IntPtr.Zero) Native.CloseHandle(h);
            }
        }

        private static class Native
        {
            public const uint PROCESS_ALL = 0x1F0FFF;
            public const uint LIST_MODULES_ALL = 0x03;
            public const uint PAGE_EXECUTE_READWRITE = 0x40;

            [StructLayout(LayoutKind.Sequential)]
            public struct MODULEINFO
            {
                public IntPtr lpBaseOfDll;
                public uint SizeOfImage;
                public IntPtr EntryPoint;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool VirtualProtectEx(IntPtr h, IntPtr addr, IntPtr size, uint newProtect, out uint oldProtect);
            [DllImport("kernel32.dll")]
            public static extern bool CloseHandle(IntPtr h);
            [DllImport("psapi.dll", SetLastError = true)]
            public static extern bool EnumProcessModulesEx(IntPtr hProcess, [Out] IntPtr[] lphModule, uint cb, out uint lpcbNeeded, uint filter);
            [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern uint GetModuleFileNameExW(IntPtr hProcess, IntPtr hModule, [Out] StringBuilder name, uint size);
            [DllImport("psapi.dll", SetLastError = true)]
            public static extern bool GetModuleInformation(IntPtr hProcess, IntPtr hModule, out MODULEINFO info, uint cb);

            public const int SW_RESTORE = 9;
            [DllImport("user32.dll")]
            public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
            [DllImport("user32.dll")]
            public static extern bool SetForegroundWindow(IntPtr hWnd);
        }
    }
}
