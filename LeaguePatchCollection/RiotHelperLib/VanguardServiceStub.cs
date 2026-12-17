using System;
using Microsoft.Win32;

namespace LeaguePatchCollection.RiotHelperLib
{
    /// <summary>
    /// 给 Vanguard 的服务项做一份“空壳”登记。
    ///
    /// 背景：Riot Client 启动时会按 vgk 的注册表键判断反作弊是否就位，日志里
    ///   vanguard: vgk service registry key not found (status=2)
    /// 的 status=2 就是 RegOpenKeyExW 的 ERROR_FILE_NOT_FOUND。
    /// 依赖状态随之变成 2，UI 弹出“安装Vanguard”。
    ///
    /// 这里只写服务注册项（Type=1 kernel driver、Start=3 demand、ImagePath 指向
    /// 一个不存在的 vgk.sys），让 SCM 能 OpenService 成功。驱动不会被加载，
    /// 也不会被启动，因此不引入内核态代码，也不影响系统稳定性。
    ///
    /// 回滚：Remove()，或直接删
    ///   HKLM\SYSTEM\CurrentControlSet\Services\vgk
    /// </summary>
    public static class VanguardServiceStub
    {
        private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\vgk";
        private const string ClientServiceKey = @"SYSTEM\CurrentControlSet\Services\vgc";
        private static readonly string MarkerValue = "LpcStub";

        /// <summary>确保 vgk 服务项存在（幂等）。返回一行可写日志的结果。</summary>
        public static string Ensure()
        {
            try
            {
                // 本机若已经有真实的 vgk（装了 Vanguard 的机器），一个字都不能改：
                // 覆盖 Start/Type 会破坏真实的驱动服务，轻则 Vanguard 失效，重则系统不稳定。
                using (var existing = Registry.LocalMachine.OpenSubKey(ServiceKey))
                {
                    if (existing is not null && existing.GetValue(MarkerValue) is null)
                        return "[skip] 本机已存在真实 vgk，不覆盖";
                }

                using var key = Registry.LocalMachine.CreateSubKey(ServiceKey, writable: true);
                if (key is null)
                    return "[error] 无法创建服务项（需要管理员权限）";

                bool ours = key.GetValue(MarkerValue) is not null;

                if (key.GetValue("ImagePath") is null)
                    key.SetValue("ImagePath", @"\SystemRoot\System32\drivers\vgk.sys", RegistryValueKind.ExpandString);
                key.SetValue("Type", 1, RegistryValueKind.DWord);          // SERVICE_KERNEL_DRIVER
                key.SetValue("Start", 3, RegistryValueKind.DWord);         // SERVICE_DEMAND_START
                key.SetValue("ErrorControl", 0, RegistryValueKind.DWord);  // ignore
                key.SetValue(MarkerValue, 1, RegistryValueKind.DWord);     // 标记为我们的空壳

                return ours ? "[skip] vgk 服务项已存在" : "[ok] vgk 服务项已登记";
            }
            catch (Exception ex)
            {
                return "[error] vgk 服务项: " + ex.Message;
            }
        }

        /// <summary>删除空壳服务项（只删我们标记过的，避免误删真 Vanguard）。</summary>
        public static string Remove()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var keyPath in new[] { ServiceKey, ClientServiceKey })
            {
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(keyPath, writable: true))
                    {
                        if (key is null) { sb.AppendLine("[skip] 不存在: " + keyPath); continue; }
                        if (key.GetValue(MarkerValue) is null)
                        {
                            sb.AppendLine("[skip] 非本程序创建，保持原样: " + keyPath);
                            continue;
                        }
                    }
                    Registry.LocalMachine.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
                    sb.AppendLine("[ok] 已移除: " + keyPath);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("[error] " + keyPath + " -> " + ex.Message);
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 给 vgc（Vanguard Client 用户态服务）登记一个空壳。
        ///
        /// 客户端日志：vanguard: Failed to start vgc service: Failed opening service:
        ///             OS error 1060（ERROR_SERVICE_DOES_NOT_EXIST）
        /// 失败点在 OpenService 而不是 StartService。先让 OpenService 能过，
        /// 才能看清它下一步到底卡在哪个状态判断上。
        ///
        /// 这里用 SERVICE_WIN32_OWN_PROCESS + 一个真实存在的系统 exe，
        /// 服务不会被真正拉起，也不会引入任何内核组件。
        /// </summary>
        public static string EnsureVgc()
        {
            try
            {
                // 同上：装了真 Vanguard 的机器不动它的服务项
                using (var existing = Registry.LocalMachine.OpenSubKey(ClientServiceKey))
                {
                    if (existing is not null && existing.GetValue(MarkerValue) is null)
                        return "[skip] 本机已存在真实 vgc，不覆盖";
                }

                using var key = Registry.LocalMachine.CreateSubKey(ClientServiceKey, writable: true);
                if (key is null) return "[error] 无法创建 vgc 服务项";

                bool ours = key.GetValue(MarkerValue) is not null;
                if (key.GetValue("ImagePath") is null)
                    key.SetValue("ImagePath", @"C:\Windows\System32\conhost.exe", RegistryValueKind.ExpandString);
                key.SetValue("Type", 0x10, RegistryValueKind.DWord);        // SERVICE_WIN32_OWN_PROCESS
                key.SetValue("Start", 3, RegistryValueKind.DWord);          // SERVICE_DEMAND_START
                key.SetValue("ErrorControl", 0, RegistryValueKind.DWord);
                key.SetValue("DisplayName", "Riot Vanguard Client (stub)", RegistryValueKind.String);
                key.SetValue(MarkerValue, 1, RegistryValueKind.DWord);
                return ours ? "[skip] vgc 服务项已存在" : "[ok] vgc 服务项已登记";
            }
            catch (Exception ex)
            {
                return "[error] vgc 服务项: " + ex.Message;
            }
        }
    }
}
