using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using LeaguePatchCollection.RiotHelperLib;

namespace LeaguePatchCollection
{
    public partial class LeaguePatchCollectionUX : Form
    {
        private static readonly char[] separator = [' '];
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        public static string[] LatestBloatKeys { get; private set; } = [];

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool ReleaseCapture();

        [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
        private static partial int SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        public LeaguePatchCollectionUX()
        {
            InitializeComponent();

            MainHeaderBackdrop.MouseDown += MainHeaderBackdrop_MouseDown!;
            WindowTitle.MouseDown += WindowTitle_MouseDown!;
            TopWindowIcon.MouseDown += TopWindowIcon_MouseDown!;

            SettingsManager.LoadSettings();

            DisableVanguard.Checked = SettingsManager.ConfigSettings.Novgk;
            LegacyHonor.Checked = SettingsManager.ConfigSettings.Legacyhonor;
            SupressBehavior.Checked = SettingsManager.ConfigSettings.Nobehavior;
            NameChangeBypass.Checked = SettingsManager.ConfigSettings.Namebypass;
            NoBloatware.Checked = SettingsManager.ConfigSettings.Nobloatware;
            AutoAccept.Checked = SettingsManager.ConfigSettings.AutoAccept;
            ShowOfflineButton.Checked = SettingsManager.ChatSettings.EnableOffline;
            ShowMobileButton.Checked = SettingsManager.ChatSettings.EnableMobile;
            ShowAwayButton.Checked = SettingsManager.ChatSettings.EnableAway;
            ShowOnlineButton.Checked = SettingsManager.ChatSettings.EnableOnline;
            ArgsBox.Text = SettingsManager.ConfigSettings.Args;
            Shown += LeaguePatchCollectionUX_Shown;
        }

        private async void LeaguePatchCollectionUX_Shown(object? sender, EventArgs e)
        {
            await FetchLatestBloatKeyAsync();

            await LeagueProxy.Start();

            // 不再自动挂补丁线程：只有点击 LAUNCH CLIENT 才会开启一次性绕过会话。
            // 同时清理上一次旧版本可能遗留的持久化绕过（空壳服务 / yaml / payload），
            // 保证“只打开软件不点启动”时系统处于正常 Vanguard 检查状态。
            try
            {
                VanguardBypass.CleanupStaleState("lpc-shown");
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[VG] cleanup stale state failed: " + ex.Message);
            }

            await Task.Delay(1000);

            StartButton.Enabled = true;
            StartButton.Text = "LAUNCH CLIENT";
        }

        private void MainHeaderBackdrop_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _ = ReleaseCapture();
                _ = SendMessage(Handle, 0xA1, 0x2, 0);
            }
        }

        private void TopWindowIcon_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _ = ReleaseCapture();
                _ = SendMessage(Handle, 0xA1, 0x2, 0);
            }

        }

        private void WindowTitle_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _ = ReleaseCapture();
                _ = SendMessage(Handle, 0xA1, 0x2, 0);
            }
        }

        private void BanReasonButton_Click(object sender, EventArgs e)
        {
            string banReason = HttpProxy.banReason;

            string message = $"\n{HttpProxy.banReason}\n\nDo you want to copy this to clipboard?";

            DialogResult result = MessageBox.Show(message, "League Patch Collection", MessageBoxButtons.YesNo, MessageBoxIcon.Information);

            if (result == DialogResult.Yes)
            {
                Clipboard.SetText(banReason);
            }
        }

        private void CleanLogsButton_Click(object sender, EventArgs e)
        {
            LogCleaner.ClearLogs();
        }

        private async void StartButton_Click(object sender, EventArgs e)
        {
            string args = SettingsManager.ConfigSettings.Args ?? string.Empty;
            string[] rawArgs = args.Split(separator, StringSplitOptions.RemoveEmptyEntries);

            // --config-proxy：显式启用“本地配置注入”。
            // 只有需要用到 禁用Vanguard / 旧版荣誉 / 改名绕过 / 去臃肿 等配置补丁时才加这个开关；
            // 默认不加，直接把 --client-config-url 交给客户端会在新版 Riot Client 上
            // 因为 keystone 配置结构变化而启动报错（这就是旧版本“启动游戏失败”的根因）。
            bool useConfigProxy = rawArgs.Any(a => a.Equals("--config-proxy", StringComparison.OrdinalIgnoreCase));
            string[] argsArray = rawArgs
                .Where(a => !a.Equals("--config-proxy", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            bool alreadyRunning = RiotClient.IsRunning();
            bool allowMultiple = argsArray.Contains("--allow-multiple-clients");

            // 落盘日志：方便排查“点了 LAUNCH 到底走的是复用还是重启”
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") +
                    " click: alreadyRunning=" + alreadyRunning +
                    " allowMultiple=" + allowMultiple +
                    " useConfigProxy=" + useConfigProxy +
                    " args=[" + string.Join(" ", argsArray) + "]" + Environment.NewLine);
            }
            catch { }

            // 按你的要求：完全复刻海克斯「启动游戏」的行为 —— 不管客户端是否在跑，
            // 都先关掉再重新拉起（海克斯的流程就是 kill -> 重启 -> 处理配置 -> 注入）。
            // 这里复刻 kill -> 重启 这一段，保持和海克斯一致的启动语义。
            if (!allowMultiple)
            {
                bool allKilled = ProcessUtil.TerminateRiotServices();
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " terminate-riot: allKilled=" + allKilled + Environment.NewLine);
                }
                catch { }
            }

            // 每次点击启动前先把上一次会话残留（旧监视器/线程/空壳服务/yaml/payload）清干净，
            // 避免旧会话的监视器在本次启动过程中误触发还原。
            try
            {
                string reset = VanguardBypass.EndSession(killClients: false, "before-launch");
                Trace.WriteLine("[INFO] vanguard previous session reset: " + reset);
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[WARN] previous session reset failed: " + ex.Message);
            }

            // 关掉产品元数据里的 vanguard 依赖并锁只读。
            // 这是让“VG 已卸载”的机器还能保持 Play 的关键：依赖一旦是 false，
            // 客户端就不会去碰 vgk/vgc/vgrl 那条检查链，也就不会弹 Install Vanguard。
            // 失败不阻塞启动（比如没管理员权限时 ProgramData 写不进去）。
            try
            {
                string depPatch = VanguardDependencyPatcher.Apply();
                Trace.WriteLine("[INFO] vanguard dependency patch:\r\n" + depPatch);
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " vanguard-dependency-patch:" + Environment.NewLine +
                        depPatch + Environment.NewLine);
                }
                catch { }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[WARN] vanguard dependency patch failed: " + ex.Message);
            }

            // 只对“本程序启动的这一次会话”启用 Vanguard 绕过：
            //   1) 把内嵌的 vghook.dll 部署成 <Riot Client>\version.dll
            //      （RiotClientServices.exe 静态导入 VERSION.dll，会在读配置之前加载它）
            //   2) 起后台线程，等 LeagueClient.exe 出现后给它打两处 jns->jmp
            // 关掉客户端（CloseClientsButton_Click）时会撤除，回到原生行为。
            // 只对“本程序启动的这一次会话”启用 Vanguard 绕过，加载方式已改成外部注入：
            //   1) vghook.dll 释放到 %LOCALAPPDATA%\LeaguePatchCollection\hook，不进 Riot 安装目录
            //   2) 挂起启动 RiotClientServices.exe → 远程 LoadLibraryW 注入 → ResumeThread
            //   3) 后台线程等 LeagueClient.exe 出现后给它打两处 jns->jmp
            //
            // 为什么不再用目录劫持：Riot 自更新全量校验安装目录，version.dll 会被判成
            // extra file 并尝试删除；它正被客户端映射时删除失败，界面就弹
            // “Riot客户端正在运行中，无法安装”。外部注入不落任何文件，此坑彻底消失。
            try
            {
                string depPatcher = VanguardBypass.StartLcuPatcher();
                Trace.WriteLine("[INFO] vanguard bypass (external inject): " + depPatcher);
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " vanguard-inject: " + depPatcher + Environment.NewLine);
                }
                catch { }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[WARN] vanguard bypass failed: " + ex.Message);
            }

            StartButton.Enabled = false;
            string originalText = StartButton.Text;
            StartButton.Text = "LAUNCHING...";
            bool sessionStarted = false;

            try
            {
                var launchSw = System.Diagnostics.Stopwatch.StartNew();
                try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " path=LAUNCH (restart)" + Environment.NewLine); } catch { }
                var proc = VanguardBypass.LaunchInjected(argsArray, useConfigProxy);
                launchSw.Stop();
                try
                {
                    bool alive = false;
                    try { alive = proc is { HasExited: false }; } catch { }
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") +
                        " spawn-ms=" + launchSw.ElapsedMilliseconds +
                        " proc-alive=" + alive + Environment.NewLine);
                }
                catch { }
                if (proc == null)
                {
                    VanguardBypass.EndSession(killClients: false, "launch-failed");
                    MessageBox.Show(
                        "无法启动 Riot Client。\r\n\r\n" + (RiotClient.LastError ?? "原因未知。"),
                        "League Patch Collection", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // 会话监视：只在本次启动有效。用户关闭客户端（LeagueClient / Riot 全退出）时
                // 自动结束会话并还原所有持久化改动（空壳服务、product_settings.yaml、payload、临时文件），
                // 下次再打开就是正常 Vanguard 检查，需要安装/更新 Vanguard。
                try
                {
                    string watch = VanguardBypass.StartSessionWatch(proc);
                    Trace.WriteLine("[INFO] vanguard " + watch);
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " " + watch + Environment.NewLine);
                    sessionStarted = true;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("[WARN] session watch start failed: " + ex.Message);
                }
                // 按 Hextech 的方式：启动后等待 LCU 就绪（读取 lockfile 拿 port/password），
                // 确认客户端真的起来，而不是“点一下没反应”。
                // 注意：带 --launch-product 启动时客户端窗口会先躲在后台，
                // 必须主动置前，否则看起来就像“没启动”。
                bool shown = VanguardBypass.ShowClientWindow(60000);
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " client-window-forwarded=" + shown + Environment.NewLine);
                }
                catch { }

                bool clientReady = await LcuProbe.WaitUntilReadyAsync(TimeSpan.FromSeconds(90));
                Trace.WriteLine(clientReady
                    ? $"[INFO] League Client ready. dir={LcuProbe.InstallDir} port={LcuProbe.Port}"
                    : "[WARN] League Client did not report a lockfile within 90s (still logging in?).");
            }
            catch (Exception ex)
            {
                Trace.WriteLine($" [ERROR] StartButton_Click failed: {ex}");
                if (!sessionStarted)
                {
                    try { VanguardBypass.EndSession(killClients: false, "launch-error"); } catch { }
                }
                MessageBox.Show("启动游戏时出错：\r\n" + ex.Message, "League Patch Collection",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                StartButton.Text = originalText;
                StartButton.Enabled = true;
            }
        }

        private void CloseClientsButton_Click(object sender, EventArgs e)
        {
            try
            {
                // 结束会话：杀客户端（卸载内存补丁）+ 删除空壳服务 + 还原 yaml + 删 payload/临时文件
                string un = VanguardBypass.EndSession(killClients: true, "close-clients-button");
                Trace.WriteLine("[INFO] vanguard bypass teardown: " + un);
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " vanguard-teardown: " + un + Environment.NewLine);
                }
                catch { }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[WARN] vanguard bypass teardown failed: " + ex.Message);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 关闭 LPC 时不留下任何持久化绕过：
            //   - 若本次会话仍在生效，顺带终止 Riot/League 进程（让内存里的 vghook/补丁随进程消失）
            //   - 无论是否在会话中，都还原空壳服务、yaml、payload、临时文件
            try
            {
                bool active = VanguardBypass.IsSessionActive;
                string report = VanguardBypass.EndSession(killClients: active, "lpc-closing");
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " lpc-closing teardown (active=" + active + "): " + report + Environment.NewLine);
                }
                catch { }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[WARN] OnFormClosing vanguard teardown failed: " + ex.Message);
            }
            base.OnFormClosing(e);
        }

        private async void RestartUXbutton_Click(object sender, EventArgs e)
        {
            await RiotLocalApi.SendRequest(ApiTarget.Lcu, "/riotclient/kill-and-restart-ux", HttpMethod.Post);
        }

        private async void DodgeButton_Click(object sender, EventArgs e)
        {
            await RiotLocalApi.SendRequest(ApiTarget.Lcu, "/lol-login/v1/session/invoke?destination=lcdsServiceProxy&method=call&args=[\"\",\"teambuilder-draft\",\"quitV2\",\"\"]", HttpMethod.Post);
        }

        private async void DisconnectChatButton_Click(object sender, EventArgs e)
        {
            var response = await RiotLocalApi.SendRequest(ApiTarget.Rcs, "/chat/v1/session", HttpMethod.Get);
            if (response == null || !response.IsSuccessStatusCode)
            {
                Trace.WriteLine(" [ERROR] Failed to fetch chat session state.");
                return;
            }

            string content = await response.Content.ReadAsStringAsync();

            var sessionData = JsonConvert.DeserializeObject<JObject>(content);

            if (sessionData?["state"]?.ToString() == "connected")
            {
                var suspendContent = new StringContent("{\"config\":\"disable\"}", Encoding.UTF8, "application/json");
                await RiotLocalApi.SendRequest(ApiTarget.Rcs, "/chat/v1/suspend", HttpMethod.Post, suspendContent);
            }
            else
            {
                await RiotLocalApi.SendRequest(ApiTarget.Rcs, "/chat/v1/resume", HttpMethod.Post);
            }
        }

        private async void RemoveVgk_Click(object sender, EventArgs e)
        {
            // = Uninstall Vanguard =
            //
            // 行为移植自 NoVgkLauncher.exe 的 Setup.RemoveVanguard（.NET 9 单文件，
            // 已 IL 还原）：候选路径探测（%ProgramFiles%/%ProgramFiles(x86)%/C:\Riot Games
            // 下的 Riot Vanguard\installer.exe、uninstall.exe、RiotClientServices.exe）
            // → 退化查注册表 Uninstall 项与 vgk/vgc/RiotVanguard/vgtray 进程
            // → Process.Start(<卸载器>, "--quiet") → 轮询安装目录消失。
            //
            // 与原版的差别（本按钮要满足的三条）：
            //   1) 全程 CreateNoWindow + UseShellExecute=false，不出现任何 cmd 窗口，
            //      卸载器输出重定向进 lpc.log；
            //   2) 一次点击 = 一次卸载，成功后本会话锁定，不再重复执行；
            //   3) 没有任何后台监控/循环守护，动作结束线程即退出。
            //
            // 卸载完 Vanguard 后，Riot Client 的依赖检查会认为缺反作弊（status=2）。
            // 想正常启动就勾上 Disable Vanguard —— 那条路走空壳服务 + 依赖补丁，正好补这个洞。
            if (!RemoveVgk.Enabled)
            {
                return;
            }

            string originalText = RemoveVgk.Text;
            RemoveVgk.Enabled = false;
            RemoveVgk.Text = "Uninstalling...";

            void Log(string line)
            {
                string text = $"{DateTime.Now:HH:mm:ss.fff} [VG] {line}";
                Trace.WriteLine(text);
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                        text + Environment.NewLine);
                }
                catch { }
            }

            try
            {
                var report = await VanguardUninstaller.RunOnceAsync(Log);

                switch (report.Outcome)
                {
                    case VanguardUninstallOutcome.Succeeded:
                        RemoveVgk.Text = "Vanguard Uninstalled";
                        MessageBox.Show(
                            "Vanguard 已卸载。\n\n" +
                            "下一步：勾选 Disable Vanguard 再启动客户端，\n" +
                            "否则 Riot Client 会把依赖状态判成 2 并提示安装反作弊。",
                            "League Patch Collection", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    case VanguardUninstallOutcome.AlreadyHandled:
                        // 本次会话已经卸过一次（或同一个卸载还没结束），不再重复动作。
                        if (VanguardUninstaller.HasCompletedOnce)
                        {
                            RemoveVgk.Text = "Vanguard Uninstalled";
                        }
                        else
                        {
                            RemoveVgk.Text = originalText;
                            RemoveVgk.Enabled = true;
                        }
                        MessageBox.Show(report.Message, "League Patch Collection",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    case VanguardUninstallOutcome.NotInstalled:
                        RemoveVgk.Text = originalText;
                        RemoveVgk.Enabled = true;
                        MessageBox.Show(
                            "未检测到可卸载的 Vanguard。\n\n" +
                            "本机的 vgk / vgc 只剩本程序登记的空壳服务项（LpcStub），\n" +
                            "Riot Vanguard 目录里也只有给客户端做依赖检查的 vgrl.dll，\n" +
                            "这是 Disable Vanguard 模式的既定状态，不是真实安装。",
                            "League Patch Collection", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        break;

                    default:
                        RemoveVgk.Text = originalText;
                        RemoveVgk.Enabled = true;
                        MessageBox.Show(
                            report.Message + "\n\n请确认：\n" +
                            "  · 本程序以管理员身份运行\n" +
                            "  · 没有客户端/反作弊进程占用安装目录\n" +
                            "  · 必要时重启后再试一次",
                            "League Patch Collection", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($" [ERROR] RemoveVgk_Click failed: {ex}");
                RemoveVgk.Text = originalText;
                RemoveVgk.Enabled = true;
                MessageBox.Show("卸载 Vanguard 失败: " + ex.Message, "League Patch Collection",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void DisableVanguard_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.Novgk = DisableVanguard.Checked;
            SettingsManager.SaveSettings();
        }

        private void LegacyHonor_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.Legacyhonor = LegacyHonor.Checked;
            SettingsManager.SaveSettings();
        }

        private void SupressBehavior_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.Nobehavior = SupressBehavior.Checked;
            SettingsManager.SaveSettings();
        }

        private void NameChangeBypass_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.Namebypass = NameChangeBypass.Checked;
            SettingsManager.SaveSettings();
        }

        private void NoBloatware_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.Nobloatware = NoBloatware.Checked;
            SettingsManager.SaveSettings();
        }

        private void AutoAccept_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.AutoAccept = AutoAccept.Checked;
            SettingsManager.SaveSettings();
        }

        private void ShowOfflineButton_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ChatSettings.EnableOffline = ShowOfflineButton.Checked;
            SettingsManager.SaveSettings();
        }

        private void ShowMobileButton_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ChatSettings.EnableMobile = ShowMobileButton.Checked;
            SettingsManager.SaveSettings();
        }

        private void ShowAwayButton_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ChatSettings.EnableAway = ShowAwayButton.Checked;
            SettingsManager.SaveSettings();
        }

        private void ShowOnlineButton_CheckedChanged(object sender, EventArgs e)
        {
            SettingsManager.ChatSettings.EnableOnline = ShowOnlineButton.Checked;
            SettingsManager.SaveSettings();
        }
        private void ArgsBox_TextChanged(object sender, EventArgs e)
        {
            SettingsManager.ConfigSettings.Args = ArgsBox.Text;
            SettingsManager.SaveSettings();
        }

        public static class SettingsManager
        {
            private static readonly string settingsFolderPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LeaguePatchCollection");
            private static readonly string settingsFilePath = Path.Combine(settingsFolderPath, "settings.json");

            public static ChatSettings ChatSettings { get; set; } = new ChatSettings();
            public static ConfigSettings ConfigSettings { get; set; } = new ConfigSettings();

            public static void LoadSettings()
            {
                if (!Directory.Exists(settingsFolderPath))
                {
                    Directory.CreateDirectory(settingsFolderPath);
                }

                try
                {
                    if (File.Exists(settingsFilePath))
                    {
                        string json = File.ReadAllText(settingsFilePath);
                        dynamic? settings = JsonConvert.DeserializeObject(json);

                        if (settings?.ChatSettings == null ||
                            settings?.ConfigSettings == null ||
                            settings?.ChatSettings.EnableOffline == null ||
                            settings?.ChatSettings.EnableMobile == null ||
                            settings?.ChatSettings.EnableAway == null ||
                            settings?.ChatSettings.EnableOnline == null ||
                            settings?.ConfigSettings.Novgk == null ||
                            settings?.ConfigSettings.Legacyhonor == null ||
                            settings?.ConfigSettings.Namebypass == null ||
                            settings?.ConfigSettings.AutoAccept == null ||
                            settings?.ConfigSettings.Nobloatware == null ||
                            settings?.ConfigSettings.Nobehavior == null ||
                            settings?.ConfigSettings.Args == null)
                        {
                            Trace.WriteLine("[WARN] Settings file is invalid or corrupted. Resetting to default values.");
                            SaveSettings();
                        }
                        else
                        {
                            ChatSettings.EnableOffline = settings?.ChatSettings.EnableOffline;
                            ChatSettings.EnableMobile = settings?.ChatSettings.EnableMobile;
                            ChatSettings.EnableAway = settings?.ChatSettings.EnableAway;
                            ChatSettings.EnableOnline = settings?.ChatSettings.EnableOnline;

                            ConfigSettings.Novgk = settings?.ConfigSettings.Novgk;
                            ConfigSettings.Legacyhonor = settings?.ConfigSettings.Legacyhonor;
                            ConfigSettings.Namebypass = settings?.ConfigSettings.Namebypass;
                            ConfigSettings.AutoAccept = settings?.ConfigSettings.AutoAccept;
                            ConfigSettings.Nobloatware = settings?.ConfigSettings.Nobloatware;
                            ConfigSettings.Nobehavior = settings?.ConfigSettings.Nobehavior;
                            ConfigSettings.Args = settings?.ConfigSettings.Args ?? string.Empty;
                        }
                    }
                    else
                    {
                        SaveSettings();
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($" [ERROR] An error occurred while loading settings, resetting to defaults: {ex.Message}");
                    SaveSettings();
                }
            }
            public static void SaveSettings()
            {
                var settings = new
                {
                    ChatSettings = new
                    {
                        ChatSettings.EnableOffline,
                        ChatSettings.EnableMobile,
                        ChatSettings.EnableAway,
                        ChatSettings.EnableOnline
                    },
                    ConfigSettings = new
                    {
                        ConfigSettings.Novgk,
                        ConfigSettings.Legacyhonor,
                        ConfigSettings.Namebypass,
                        ConfigSettings.AutoAccept,
                        ConfigSettings.Nobloatware,
                        ConfigSettings.Nobehavior,
                        ConfigSettings.MinimalConfig,
                        ConfigSettings.Args
                    }
                };

                string json = JsonConvert.SerializeObject(settings, Formatting.Indented);
                File.WriteAllText(settingsFilePath, json);
            }
        }
        public class ChatSettings
        {
            public bool EnableOffline { get; set; } = false;
            public bool EnableMobile { get; set; } = false;
            public bool EnableAway { get; set; } = false;
            public bool EnableOnline { get; set; } = true;
        }
        public class ConfigSettings
        {
            public bool Novgk { get; set; } = true;
            public bool Legacyhonor { get; set; } = false;
            public bool Namebypass { get; set; } = false;
            public bool AutoAccept { get; set; } = true;
            public bool Nobloatware { get; set; } = true;
            public bool Nobehavior { get; set; } = false;
            /// <summary>最小配置模式：只改 Vanguard 键，不把 mailbox/rms/chat 服务地址改到本地代理
            /// （旧行为会让 Riot Client 的 UI 进程起不来）。</summary>
            public bool MinimalConfig { get; set; } = true;
            public string Args { get; set; } = "--launch-product=league_of_legends --launch-patchline=live";

        }

        public class TimestampedTextWriterTraceListener(string fileName) : TextWriterTraceListener(fileName)
        {
            public override void WriteLine(string? message)
            {
                base.WriteLine($"[{DateTime.Now:MM-dd-yyyy hh:mm:ss tt}] {message}");
            }

            public override void Write(string? message)
            {
                base.Write($"[{DateTime.Now:MM-dd-yyyy hh:mm:ss tt}] {message}");
            }
        }

        private static async Task FetchLatestBloatKeyAsync()
        {
            try
            {
                var githubUrl = "https://raw.githubusercontent.com/Cat1Bot/league-patch-collection/refs/heads/main/latestbloatkey";

                using var client = new HttpClient(new HttpClientHandler
                {
                    UseCookies = false,
                    UseProxy = false,
                    Proxy = null,
                    ServerCertificateCustomValidationCallback = (sender, cert, chain, sslPolicyErrors) => true,
                    CheckCertificateRevocationList = false
                });

                client.Timeout = TimeSpan.FromSeconds(5);

                using var stream = await client.GetStreamAsync(githubUrl);
                using var sr = new StreamReader(stream);
                var bloatKeysList = new List<string>();

                string? line;
                while ((line = await sr.ReadLineAsync()) != null)
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        bloatKeysList.Add(trimmed);
                    }
                }

                LatestBloatKeys = [.. bloatKeysList];
            }
            catch (TaskCanceledException)
            {
                Trace.WriteLine(" [ERROR] Request timed out while fetching the bloat keys.");
            }
            catch (Exception ex)
            {
                Trace.WriteLine($" [ERROR] Failed to fetch latest bloat key: {ex.Message}");
            }
        }

        internal static class Program
        {
            [STAThread]
            static void Main(string[] args)
            {
                string logDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LeaguePatchCollection");
                if (!Directory.Exists(logDirectory))
                {
                    Directory.CreateDirectory(logDirectory);
                }
                string logFilePath = Path.Combine(logDirectory, "debug.log");
                Trace.Listeners.Add(new TimestampedTextWriterTraceListener(logFilePath));
                Trace.AutoFlush = true;

                // ---- 无界面自测入口：脚本化验证“外部注入”链路，不依赖 UI 点击 ----
                // 用法：LeaguePatchCollection.exe --inject-launch
                // 结果写 lpc.log；hook 是否真的进了目标进程看 C:\vghook\vghook.log 的
                // “=== attach pid=” 行。
                if (args.Any(a => a.Equals("--inject-launch", StringComparison.OrdinalIgnoreCase)))
                {
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("cli: inject-launch start");
                    sb.AppendLine("  residue: " + VanguardBypass.CleanInstallDirResidue());
                    ProcessUtil.TerminateRiotServices();
                    sb.AppendLine("  vanguard-dep:" + Environment.NewLine + VanguardDependencyPatcher.Apply());
                    sb.AppendLine("  patcher: " + VanguardBypass.StartLcuPatcher());
                    var p = VanguardBypass.LaunchInjected(null, false);
                    sb.AppendLine(p == null ? "  LAUNCH FAILED" : $"  LAUNCHED pid={p.Id}");
                    if (p != null)
                    {
                        sb.AppendLine("  " + VanguardBypass.StartSessionWatch(p));
                        VanguardBypass.WaitUntilSessionEnds();
                    }
                    else
                    {
                        VanguardBypass.EndSession(false, "cli-launch-failed");
                    }
                    try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"), sb.ToString()); } catch { }
                    Trace.Write(sb.ToString());
                    Environment.ExitCode = p == null ? 1 : 0;
                    return;
                }

                ApplicationConfiguration.Initialize();
                Application.Run(new LeaguePatchCollectionUX());
                LeagueProxy.Stop();
            }
        }
    }
}
