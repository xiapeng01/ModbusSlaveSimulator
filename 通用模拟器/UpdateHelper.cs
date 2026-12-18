using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace 通用模拟器
{
    /// <summary>
    /// 便携部署的升级助手。
    ///
    /// 便携模式下程序目录由用户掌控（解压即用），升级不需要管理员权限：
    /// 下载便携包 → 解压到暂存目录 → 覆盖程序目录 → 重新启动。
    ///
    /// 但运行中的 exe 与 dll 被系统占用，无法直接覆盖。因此让程序自身再启动一个
    /// 「助手实例」（带 --apply-update 参数），由它等待主进程退出后完成替换：
    ///   通用模拟器.exe --apply-update &lt;暂存目录&gt; &lt;目标目录&gt; &lt;主进程号&gt;
    ///
    /// 助手必须从「暂存目录」里的新版 exe 启动，而不是从程序目录启动：
    /// 从程序目录启动的助手会自己锁定程序目录里的 exe/dll（运行中的文件不能被覆盖），
    /// 等主进程退出后依然无法完成替换。
    ///
    /// 助手是控制台子命令，不弹界面；完成后拉起新版本并退出。
    /// </summary>
    public static class UpdateHelper
    {
        /// <summary>
        /// 升级助手的命令行参数名</summary>
        public const string ArgName = "--apply-update";

        /// <summary>
        /// 「只覆盖不启动」开关：仅供自动化回归测试使用，
        /// 免得测试进程真的拉起一个 WPF 主窗口。
        /// </summary>
        public const string NoLaunchArg = "--no-launch";

        /// <summary>
        /// 判断当前进程是否以升级助手模式启动。
        /// </summary>
        public static bool IsHelperMode(string[] args)
        {
            if (args.Length < 3) return false;
            for (int i = 0; i < args.Length - 2; i++)
            {
                if (string.Equals(args[i], ArgName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 取助手模式需要的参数：暂存目录、目标目录、主进程号，以及是否只覆盖不启动。
        /// </summary>
        public static bool TryGetArgs(string[] args, out string stagingDir, out string targetDir,
            out int mainPid, out bool noLaunch)
        {
            stagingDir = "";
            targetDir = "";
            mainPid = 0;
            noLaunch = false;
            for (int i = 0; i < args.Length - 2; i++)
            {
                if (!string.Equals(args[i], ArgName, StringComparison.OrdinalIgnoreCase)) continue;
                stagingDir = args[i + 1];
                targetDir = args[i + 2];
                // 第 4 个参数是主进程号：按 PID 精确等待，避免按进程名误判
                if (i + 3 < args.Length && int.TryParse(args[i + 3], out var pid)) mainPid = pid;
                // 可选的第 5 个参数：只覆盖不启动
                for (int j = i + 4; j < args.Length; j++)
                {
                    if (string.Equals(args[j], NoLaunchArg, StringComparison.OrdinalIgnoreCase))
                        noLaunch = true;
                }
                return Directory.Exists(stagingDir);
            }
            return false;
        }

        /// <summary>
        /// 以升级助手模式运行：等待主进程退出、覆盖文件、拉起新版本，然后退出。
        /// </summary>
        public static int Run(string stagingDir, string targetDir, int mainPid, bool noLaunch = false)
        {
            try
            {
                // 等待主程序退出：它还在运行时 exe/dll 被占用，覆盖必然失败
                WaitForMainProcessExit(mainPid, TimeSpan.FromSeconds(60));

                AppLogger.Info($"升级助手：开始覆盖程序目录 {targetDir}", nameof(UpdateHelper));
                var count = CopyWithRetry(stagingDir, targetDir);
                AppLogger.Info($"升级助手：已覆盖 {count} 个文件", nameof(UpdateHelper));

                // 拉起新版本
                var exe = Path.Combine(targetDir, UpdateService.AppExeName);
                if (noLaunch)
                {
                    AppLogger.Info("升级助手：按参数要求只覆盖不启动新版本", nameof(UpdateHelper));
                }
                else if (File.Exists(exe))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = true,
                        WorkingDirectory = targetDir,
                    };
                    using var p = Process.Start(psi);
                    AppLogger.Info("升级助手：已启动新版本", nameof(UpdateHelper));
                }
                else
                {
                    AppLogger.Error($"升级助手：找不到新版本程序 {exe}", nameof(UpdateHelper));
                }
                return 0;
            }
            catch (Exception ex)
            {
                AppLogger.Exception("升级助手执行失败", ex, nameof(UpdateHelper));
                return 1;
            }
        }

        /// <summary>
        /// 覆盖文件，遇到「被占用」时重试。
        /// 主进程退出后文件锁会很快释放，但杀毒软件可能还在扫描，需要留出重试窗口。
        /// </summary>
        static int CopyWithRetry(string sourceDir, string targetDir)
        {
            const int maxAttempts = 20;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return UpdateService.CopyOverDirectory(sourceDir, targetDir);
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(500);
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(500);
                }
            }
        }

        /// <summary>等待主程序进程退出（按 PID 精确等待）</summary>
        static void WaitForMainProcessExit(int mainPid, TimeSpan timeout)
        {
            // 拿不到 PID 时退化为按进程名等待
            if (mainPid <= 0)
            {
                WaitForMainProcessExitByName(timeout);
                return;
            }
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var p = Process.GetProcessById(mainPid);
                    if (p.HasExited) return;
                }
                catch (ArgumentException)
                {
                    // 进程不存在：已退出
                    return;
                }
                Thread.Sleep(300);
            }
            AppLogger.Warning("升级助手：等待主程序退出超时，仍尝试覆盖", nameof(UpdateHelper));
        }

        /// <summary>退化路径：按进程名等待其它同名进程退出</summary>
        static void WaitForMainProcessExitByName(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            var self = Process.GetCurrentProcess().Id;
            var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "通用模拟器";
            while (DateTime.UtcNow < deadline)
            {
                var others = 0;
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p) { if (p.Id != self) others++; }
                }
                if (others == 0) return;
                Thread.Sleep(500);
            }
            AppLogger.Warning("升级助手：等待主程序退出超时，仍尝试覆盖", nameof(UpdateHelper));
        }
    }
}
