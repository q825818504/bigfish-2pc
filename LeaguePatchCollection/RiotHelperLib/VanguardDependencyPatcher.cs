using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LeaguePatchCollection.RiotHelperLib
{
    /// <summary>
    /// 把产品元数据里的 vanguard 依赖关掉并锁成只读。
    ///
    /// 背景（实测）：Riot Client 在启动时会读
    ///   C:\ProgramData\Riot Games\Metadata\&lt;product&gt;\&lt;product&gt;.product_settings.yaml
    /// 里的 dependencies.vanguard。只要这一项是 true，客户端就会去走
    ///   vgk 服务注册表 -> 加载 vgrl.dll -> 重置 vgk boot status -> 回退启动 vgc 服务
    /// 这条链；而 VG 已卸载的机器上这三步全失败（vgc 的 ImagePath 是 conhost 空壳，
    /// StartService 直接 OS error 2），最终 LeagueClient 弹 VAN-81、PLAY 变灰并停在
    /// “Vanguard 会话正在初始化”。
    ///
    /// 把 vanguard 改成 false 之后整条检查链根本不会触发（日志里一行 vanguard 都没有）。
    /// 但客户端下次生成这份文件时会从服务器 manifest 重新写回 true，所以要设成只读锁住。
    ///
    /// 2026-12-12 补充（踩过的坑）：
    ///   早期排查脚本 _inject_work\deny_delete.ps1 / lock_vg_dir.ps1 给这些文件加过
    ///   `Deny Write` ACE —— 本类的 WriteAllText 于是每次都抛 UnauthorizedAccessException
    ///   （日志 `[error] ... is denied`），vanguard 从 12-04 起一直停在 true，
    ///   客户端每次启动都去起 vgc 会话，表现为时好时坏的 VAN-81。
    ///   所以现在写之前先清 Deny，写完只设 ReadOnly 属性，绝不再加 Deny。
    /// </summary>
    public static class VanguardDependencyPatcher
    {
        private static readonly string[] ProductSettingsPaths =
        {
            @"C:\ProgramData\Riot Games\Metadata\league_of_legends.live\league_of_legends.live.product_settings.yaml",
            @"C:\ProgramData\Riot Games\Metadata\teamfighttactics.live\teamfighttactics.live.product_settings.yaml",
        };

        public static string Apply()
        {
            var sb = new StringBuilder();
            foreach (string path in ProductSettingsPaths)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        sb.AppendLine("[skip] not found: " + path);
                        continue;
                    }

                    // 0) 清掉历史遗留的 Deny 写/删 ACE。不清就会在这里 throw，
                    //    后面 4 行全部走不到，vanguard 永远保持 true。
                    string acl = ClearDenyAces(path);
                    if (acl.Length > 0)
                        sb.AppendLine("[acl] " + acl);

                    var fi = new FileInfo(path);
                    if (fi.IsReadOnly)
                        fi.IsReadOnly = false;

                    string text = File.ReadAllText(path, Encoding.UTF8);
                    bool changed = false;
                    if (Regex.IsMatch(text, @"(\r?\n\s*vanguard:\s*)true"))
                    {
                        text = Regex.Replace(text, @"(\r?\n\s*vanguard:\s*)true", "${1}false");
                        changed = true;
                    }

                    // 只在确实需要时重写，避免无谓改动 mtime
                    if (changed)
                    {
                        File.WriteAllText(path, text, new UTF8Encoding(false));
                        sb.AppendLine("[patched] vanguard -> false: " + path);
                    }

                    fi.IsReadOnly = true;
                    sb.AppendLine("[locked] readonly: " + path);

                    // 客户端保存这份 yaml 的逻辑是“先删再写”（日志里
                    //   Failed to remove existing product settings file: Error code 5），
                    // 删不掉就放弃保存。所以再补一条 Deny Delete：
                    // 下次它启动时删不动 -> 只能读现有内容 -> vanguard 保持 false。
                    // 注意别 Deny Write，否则本程序自己下次也写不进去。
                    EnsureDenyDelete(path);
                    sb.AppendLine("[guarded] deny-delete: " + path);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("[error] " + path + " -> " + ex.Message);
                }
            }
            return sb.ToString();
        }

        /// <summary>把两份文件的只读解除（排障用）。</summary>
        public static string Unlock()
        {
            var sb = new StringBuilder();
            foreach (string path in ProductSettingsPaths)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    string acl = ClearDenyAces(path);
                    if (acl.Length > 0) sb.AppendLine("[acl] " + acl);
                    var fi = new FileInfo(path);
                    if (fi.IsReadOnly) fi.IsReadOnly = false;
                    sb.AppendLine("[unlocked] " + path);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("[error] " + path + " -> " + ex.Message);
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 会话结束时的还原：去掉本程序加的只读 / Deny ACE，把 vanguard 改回 true。
        /// 和 Apply() 配对使用；这样用户关闭客户端后再打开，Riot Client 会按正常流程
        /// 检查并提示安装 / 更新 Vanguard，而不是继续走绕过。
        /// </summary>
        public static string Restore()
        {
            var sb = new StringBuilder();
            foreach (string path in ProductSettingsPaths)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        sb.AppendLine("[skip] not found: " + path);
                        continue;
                    }

                    string acl = ClearDenyAces(path);
                    if (acl.Length > 0)
                        sb.AppendLine("[acl] " + acl);

                    Exception? last = null;
                    bool done = false;
                    for (int i = 0; i < 10 && !done; i++)
                    {
                        try
                        {
                            var fi = new FileInfo(path);
                            if (fi.IsReadOnly) fi.IsReadOnly = false;

                            string text = File.ReadAllText(path, Encoding.UTF8);
                            string restored = Regex.Replace(text, @"(\r?\n\s*vanguard:\s*)false", "${1}true");
                            if (restored != text)
                            {
                                File.WriteAllText(path, restored, new UTF8Encoding(false));
                                sb.AppendLine("[restored] vanguard -> true: " + path);
                            }
                            else
                            {
                                sb.AppendLine("[unchanged] vanguard already true: " + path);
                            }

                            fi.Refresh();
                            if (fi.IsReadOnly) fi.IsReadOnly = false;
                            done = true;
                        }
                        catch (Exception ex)
                        {
                            last = ex;
                            Thread.Sleep(500);
                        }
                    }
                    if (!done)
                        sb.AppendLine("[error] " + path + " -> " + (last?.Message ?? "unknown"));
                }
                catch (Exception ex)
                {
                    sb.AppendLine("[error] " + path + " -> " + ex.Message);
                }
            }
            return sb.ToString();
        }

        // ---------------- ACL 辅助 ----------------

        /// <summary>
        /// 阻止 Riot Client 删除并重建 product_settings.yaml。
        /// 客户端以管理员身份运行，同样命中这些 Deny；它删不动就会放弃保存
        /// （它的保存流程是“先删再写”），于是我们写的 vanguard:false 得以保留。
        /// </summary>
        private static void EnsureDenyDelete(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                var security = fi.GetAccessControl();

                string[] subjects =
                {
                    @"BUILTIN\Administrators",
                    @"BUILTIN\Users",
                    Environment.UserName,
                };

                foreach (string subject in subjects)
                {
                    try
                    {
                        security.AddAccessRule(new FileSystemAccessRule(
                            subject, FileSystemRights.Delete, AccessControlType.Deny));
                    }
                    catch { }
                }

                fi.SetAccessControl(security);
            }
            catch
            {
                // 非提权时改不了 DACL：不影响读，只是锁不住重建。
            }
        }

        /// <summary>
        /// 移除文件上所有显式 Deny ACE。
        /// 用 icacls 而不是 .NET 的 FileSecurity：后者在 .NET 8 上要额外包，
        /// 而 icacls 是系统自带、对“本进程非提权但文件 owner 是自己”的场景更宽松。
        /// </summary>
        private static string ClearDenyAces(string path)
        {
            var notes = new StringBuilder();
            try
            {
                string[] principals = ReadDenyPrincipals(path);
                foreach (string principal in principals)
                {
                    var (code, _) = RunHidden("icacls.exe", $"\"{path}\" /remove:d \"{principal}\"");
                    notes.Append(code == 0
                        ? $"-{principal} "
                        : $"!{principal}({code}) ");
                }
            }
            catch (Exception ex)
            {
                notes.Append("acl-error:" + ex.Message);
            }
            return notes.ToString().Trim();
        }

        /// <summary>解析当前文件 DACL 里的 Deny 主体名。</summary>
        private static string[] ReadDenyPrincipals(string path)
        {
            try
            {
                var security = new FileSecurity(path, AccessControlSections.Access);
                var names = new List<string>();
                foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(NTAccount)))
                {
                    if (rule.AccessControlType != AccessControlType.Deny) continue;
                    string name = rule.IdentityReference.Value;
                    if (name.Length > 0 && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        names.Add(name);
                }
                return names.ToArray();
            }
            catch
            {
                // 拿不到 DACL（文件被独占/权限不足）时返回空：上层会在写文件时再报错一次。
                return [];
            }
        }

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
                return (p.ExitCode, (stdout + stderr));
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }
    }
}
