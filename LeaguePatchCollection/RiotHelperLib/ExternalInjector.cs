using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LeaguePatchCollection.RiotHelperLib
{
    /// <summary>
    /// 挂在创建阶段的 DLL 注入器：CREATE_SUSPENDED 起进程 → 远程 LoadLibraryW → ResumeThread。
    ///
    /// 为什么要有这个东西
    /// ------------------
    /// 旧做法是把 vghook.dll 落成 &lt;Riot Client&gt;\version.dll，靠 RiotClientServices.exe 的静态
    /// 导入表加载。问题是 Riot 的自更新会全量校验安装目录：任何清单之外的文件都被判成
    /// extra file 并尝试删除。而该 DLL 已经被正在运行的客户端映射，删除返回 error 5，
    /// 于是 partial repair 失败，界面弹出“Riot客户端正在运行中，无法安装”——哪怕一个
    /// Riot 进程都没开。一旦卸载环节因为 Access denied 漏掉这个文件，死锁就固化下来。
    ///
    /// 换成外部注入后：目标进程里多一个模块，磁盘上一个文件都不多，更新器从此看不见
    /// 任何多余文件，冲突从根本上消失。
    ///
    /// 时序上还更快：注入发生在目标进程主线程 Resume 之前，等于在它执行第一条指令前
    /// 就已经挂好 IAT hook 和 ntdll!NtCreateFile 的 inline hook，比静态导入劫持更早，
    /// 不会被“配置已读过一次”抢先。
    /// </summary>
    public static class ExternalInjector
    {
        private const uint CREATE_SUSPENDED = 0x00000004;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

        private const uint MEM_COMMIT = 0x00001000;
        private const uint MEM_RESERVE = 0x00002000;
        private const uint MEM_RELEASE = 0x00008000;
        private const uint PAGE_READWRITE = 0x04;

        private const uint WAIT_OBJECT_0 = 0x00000000;
        private const uint LIST_MODULES_ALL = 0x03;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOW
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX, dwY, dwXSize, dwYSize;
            public int dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
            IntPtr lpEnvironment, string? lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, IntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, IntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, IntPtr dwStackSize,
            IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out int lpThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeThread(IntPtr hThread, out IntPtr lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EnumProcessModulesEx(IntPtr hProcess, [Out] IntPtr[] lphModule, uint cb,
            out uint lpcbNeeded, uint filter);

        [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileNameExW(IntPtr hProcess, IntPtr hModule, [Out] StringBuilder name, uint size);

        private static void Log(string s)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "lpc.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " [inject] " + s + Environment.NewLine);
            }
            catch { }
            Trace.WriteLine("[inject] " + s);
        }

        /// <summary>目标进程里某个模块（按文件名）的基址；找不到返回 Zero。</summary>
        public static IntPtr GetRemoteModuleBase(IntPtr hProcess, string fileName)
        {
            var mods = new IntPtr[2048];
            if (!EnumProcessModulesEx(hProcess, mods, (uint)(mods.Length * IntPtr.Size), out var needed, LIST_MODULES_ALL))
                return IntPtr.Zero;

            int count = (int)(needed / (uint)IntPtr.Size);
            var sb = new StringBuilder(1024);
            for (int i = 0; i < count && i < mods.Length; i++)
            {
                sb.Clear();
                if (GetModuleFileNameExW(hProcess, mods[i], sb, (uint)sb.Capacity) == 0) continue;
                if (string.Equals(Path.GetFileName(sb.ToString()), fileName, StringComparison.OrdinalIgnoreCase))
                    return mods[i];
            }
            return IntPtr.Zero;
        }

        /// <summary>进程里是否已加载指定文件名的模块（注入结果校验用）。</summary>
        public static bool IsModuleLoaded(IntPtr hProcess, string fileName) => GetRemoteModuleBase(hProcess, fileName) != IntPtr.Zero;

        /// <summary>
        /// 解析 LoadLibraryW 在目标进程里的真实地址。
        /// kernel32 是 KnownDll，正常情况下两个进程基址相同；但仍按 RVA 重算，避免
        /// 目标进程因 AppContainer/重定向拿到别的映射时把远程线程打到空地址上。
        /// </summary>
        private static IntPtr ResolveRemoteLoadLibraryW(IntPtr hProcess)
        {
            IntPtr localK32 = GetModuleHandleW("kernel32.dll");
            if (localK32 == IntPtr.Zero) return IntPtr.Zero;

            IntPtr localProc = GetProcAddress(localK32, "LoadLibraryW");
            if (localProc == IntPtr.Zero) return IntPtr.Zero;

            IntPtr remoteK32 = GetRemoteModuleBase(hProcess, "kernel32.dll");
            if (remoteK32 == IntPtr.Zero || remoteK32 == localK32)
                return localProc;

            long offset = localProc.ToInt64() - localK32.ToInt64();
            return new IntPtr(remoteK32.ToInt64() + offset);
        }

        /// <summary>
        /// 在已挂起的进程里注入 DLL。成功返回 true，并在 detail 里写明模块基址。
        /// </summary>
        public static bool InjectDll(IntPtr hProcess, IntPtr hThread, string dllPath, out string detail)
        {
            detail = string.Empty;
            if (!File.Exists(dllPath))
            {
                detail = "payload 不存在: " + dllPath;
                return false;
            }

            IntPtr remoteMem = IntPtr.Zero;
            IntPtr remoteThread = IntPtr.Zero;
            try
            {
                int bytes = Encoding.Unicode.GetByteCount(dllPath) + 2;
                remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, (IntPtr)bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remoteMem == IntPtr.Zero)
                {
                    detail = "VirtualAllocEx failed: " + Marshal.GetLastWin32Error();
                    return false;
                }

                var buf = new byte[bytes];
                var str = Encoding.Unicode.GetBytes(dllPath + "\0");
                Array.Copy(str, buf, str.Length);

                if (!WriteProcessMemory(hProcess, remoteMem, buf, (IntPtr)bytes, out var written) || written.ToInt64() != bytes)
                {
                    detail = "WriteProcessMemory failed: " + Marshal.GetLastWin32Error();
                    return false;
                }

                IntPtr loadLibrary = ResolveRemoteLoadLibraryW(hProcess);
                if (loadLibrary == IntPtr.Zero)
                {
                    detail = "解析 LoadLibraryW 失败";
                    return false;
                }

                remoteThread = CreateRemoteThread(hProcess, IntPtr.Zero, IntPtr.Zero, loadLibrary, remoteMem, 0, out _);
                if (remoteThread == IntPtr.Zero)
                {
                    detail = "CreateRemoteThread failed: " + Marshal.GetLastWin32Error();
                    return false;
                }

                uint wait = WaitForSingleObject(remoteThread, 15000);
                if (wait != WAIT_OBJECT_0)
                {
                    detail = "远程 LoadLibrary 超时 (wait=" + wait + ")";
                    return false;
                }

                GetExitCodeThread(remoteThread, out var hmod);
                if (hmod == IntPtr.Zero)
                {
                    detail = "远程 LoadLibraryW 返回 NULL（DllMain 返回 FALSE 或依赖缺失）";
                    return false;
                }

                detail = $"已注入 {Path.GetFileName(dllPath)} @ 0x{hmod.ToInt64():X}";
                return true;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (remoteThread != IntPtr.Zero) CloseHandle(remoteThread);
                if (remoteMem != IntPtr.Zero) VirtualFreeEx(hProcess, remoteMem, IntPtr.Zero, MEM_RELEASE);
            }
        }

        /// <summary>
        /// 挂起方式启动进程并注入 DLL，然后恢复运行。
        /// 成功返回 <see cref="Process"/>；任何一步失败都会把目标进程杀掉并返回 null，
        /// 绝不留下一个“没注入却还在跑”的客户端（那才是真正会造成双实例/异常状态的坑）。
        /// </summary>
        public static Process? LaunchInjected(string exePath, IEnumerable<string> arguments, string? workingDirectory,
                                              string dllPath, out string detail)
        {
            detail = string.Empty;
            if (!File.Exists(exePath))
            {
                detail = "exe 不存在: " + exePath;
                return null;
            }
            if (workingDirectory is null || !Directory.Exists(workingDirectory))
                workingDirectory = Path.GetDirectoryName(exePath);

            // CreateProcess 要求可变的命令行缓冲；带空格的路径必须自己加引号
            var cmd = new StringBuilder();
            cmd.Append('"').Append(exePath).Append('"');
            foreach (var a in arguments)
                cmd.Append(' ').Append(a);

            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };

            if (!CreateProcessW(exePath, cmd, IntPtr.Zero, IntPtr.Zero, false,
                                CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero,
                                workingDirectory, ref si, out var pi))
            {
                int err = Marshal.GetLastWin32Error();
                detail = $"CreateProcessW(suspended) failed: {err} ({new System.ComponentModel.Win32Exception(err).Message})";
                return null;
            }

            bool injected = false;
            try
            {
                injected = InjectDll(pi.hProcess, pi.hThread, dllPath, out var injDetail);
                detail = injDetail;

                if (!injected)
                {
                    // 注入失败就不要让它跑起来：一个没有 hook 的 RiotClientServices 会把
                    // 产品和主机都按原生流程初始化一遍，反而制造出“半开状态”。
                    TerminateProcess(pi.hProcess, 1);
                    return null;
                }

                uint r = ResumeThread(pi.hThread);
                if (r == uint.MaxValue)
                {
                    detail = "ResumeThread failed: " + Marshal.GetLastWin32Error();
                    TerminateProcess(pi.hProcess, 1);
                    return null;
                }

                var proc = Process.GetProcessById(pi.dwProcessId);
                Log($"{Path.GetFileName(exePath)} pid={pi.dwProcessId} {detail}");

                // 二次校验：模块确实在目标进程里（远程 LoadLibrary 返回句柄也可能被 DllMain 提前卸载）
                bool present = IsModuleLoaded(pi.hProcess, Path.GetFileName(dllPath));
                if (!present)
                    Log("警告：模块列表里没有 " + Path.GetFileName(dllPath) + "，hook 可能未生效");

                return proc;
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
    }
}
