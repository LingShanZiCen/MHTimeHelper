using System.Diagnostics;
using System.IO;

namespace Nightforge.Services;

/// <summary>
/// 维护更新：每周三 08:00–09:00 维护结束后，游戏第一次只能开一个客户端完成更新，
/// 更新好（客户端自己退出 / 手动关掉）之后才能正常多开。
/// <para>
/// 这个类只负责「找游戏目录、读版本号、看游戏进程还在不在、等更新客户端退出」，
/// 启动客户端和开满其余窗口由主窗口负责。
/// </para>
/// </summary>
public static class MaintenanceService
{
    /// <summary>游戏相关进程名（启动器、游戏本体、预加载、标签页、安装器）。</summary>
    private static readonly string[] GameProcessNames =
    [
        "MyLauncher_x64r", "MyPCLauncher_x64r", "MyGame_x64r",
        "MyPreloader_x64r", "MyTabCtrl_x64r", "MyInstaller_x64r"
    ];

    /// <summary>等待更新客户端的结果。</summary>
    public enum WaitResult
    {
        /// <summary>更新客户端已退出（或更新完自己退出），可以开满了。</summary>
        Exited,

        /// <summary>用户再次点击按钮要求跳过等待，直接继续开满。</summary>
        Skipped,

        /// <summary>启动后 90 秒内一直没看到游戏进程，可能路径不对或启动失败。</summary>
        NoProcess,

        /// <summary>等了很久客户端还没退出（超时）。</summary>
        Timeout
    }

    /// <summary>
    /// 从游戏路径向上找包含 version.ini 的目录（通常是 ...\My）。
    /// 游戏路径可能是 ...\My\MyLauncher_x64r.exe，也可能指向 ...\My\Engine\Binaries\Win64\MyGame_x64r.exe。
    /// </summary>
    public static string? FindGameRoot(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return null;
        }

        try
        {
            string? dir = Path.GetDirectoryName(gamePath.Trim().Trim('"'));
            for (int level = 0; level < 4 && !string.IsNullOrEmpty(dir); level++)
            {
                if (File.Exists(Path.Combine(dir, "version.ini")))
                {
                    return dir;
                }

                // 有些安装（例如被摊平过的包）没有 version.ini，但有 LocalData 目录
                if (Directory.Exists(Path.Combine(dir, "LocalData")))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }
        catch (ArgumentException)
        {
            // 路径非法，按找不到处理
        }

        return null;
    }

    /// <summary>读取游戏 version.ini 第一行（资源版本号，如 1.591.0）；读不到返回空串。</summary>
    public static string ReadVersion(string? gameRoot)
    {
        if (string.IsNullOrEmpty(gameRoot))
        {
            return string.Empty;
        }

        try
        {
            string path = Path.Combine(gameRoot, "version.ini");
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            // 游戏更新时可能正持有这个文件，用共享读避免误判
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            return (reader.ReadLine() ?? string.Empty).Trim();
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 当前正在运行的游戏相关进程（进程名对得上，或可执行文件位于游戏目录下）。
    /// 返回进程名列表（去重）；读不到的进程忽略。
    /// </summary>
    public static List<string> RunningGameProcesses(string? gameRoot)
    {
        var names = new List<string>();
        Process[] all;
        try
        {
            all = Process.GetProcesses();
        }
        catch (InvalidOperationException)
        {
            return names;
        }

        string rootPrefix = string.IsNullOrEmpty(gameRoot)
            ? string.Empty
            : gameRoot.TrimEnd('\\', '/') + "\\";

        foreach (Process process in all)
        {
            try
            {
                string processName = process.ProcessName;
                bool match = GameProcessNames.Any(n => n.Equals(processName, StringComparison.OrdinalIgnoreCase));

                if (!match && rootPrefix.Length > 0)
                {
                    try
                    {
                        string? file = process.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(file)
                            && file.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                        }
                    }
                    catch (Exception)
                    {
                        // 读不到 MainModule（进程刚好退出 / 权限不足）就只按进程名判断
                    }
                }

                if (match)
                {
                    names.Add(processName);
                }
            }
            catch (Exception)
            {
                // 进程刚好退出，跳过
            }
            finally
            {
                process.Dispose();
            }
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>游戏是否还有相关进程在跑。</summary>
    public static bool HasRunningGameProcesses(string? gameRoot)
        => RunningGameProcesses(gameRoot).Count > 0;

    /// <summary>
    /// 等待「单开更新」的那个客户端退出。
    /// 检测到游戏进程 → 持续等它全部退出；若 90 秒内一个进程都没出现，认为启动失败。
    /// 等待期间每秒检查一次，每 30 秒写一条日志说明还在等。
    /// </summary>
    /// <param name="gameRoot">游戏根目录（用于按路径识别进程和读版本号），可为 null。</param>
    /// <param name="versionBefore">启动前读到的版本号，更新后版本变化时会提示。</param>
    /// <param name="report">写日志的回调。</param>
    /// <param name="skipRequested">用户是否要求跳过等待，直接继续开满。</param>
    /// <param name="timeoutMinutes">最长等待分钟数，默认 15 分钟。</param>
    public static async Task<WaitResult> WaitForUpdateClientExitAsync(
        string? gameRoot,
        string versionBefore,
        Action<string> report,
        Func<bool> skipRequested,
        int timeoutMinutes = 15)
    {
        var sw = Stopwatch.StartNew();
        bool sawProcess = false;
        int missingTicks = 0;
        bool versionNotified = false;
        DateTime lastReport = DateTime.MinValue;

        while (true)
        {
            if (skipRequested())
            {
                return WaitResult.Skipped;
            }

            List<string> running = RunningGameProcesses(gameRoot);

            if (running.Count > 0)
            {
                sawProcess = true;
                missingTicks = 0;

                if (!versionNotified && versionBefore.Length > 0)
                {
                    string now = ReadVersion(gameRoot);
                    if (now.Length > 0 && !string.Equals(now, versionBefore, StringComparison.OrdinalIgnoreCase))
                    {
                        versionNotified = true;
                        report($"检测到游戏版本已从 {versionBefore} 变为 {now}，等客户端退出后继续。");
                    }
                }

                if (sw.Elapsed.TotalMinutes >= timeoutMinutes)
                {
                    return WaitResult.Timeout;
                }

                if ((DateTime.Now - lastReport).TotalSeconds >= 30)
                {
                    lastReport = DateTime.Now;
                    report($"更新客户端仍在运行（{string.Join("、", running)}），已等待 {sw.Elapsed.TotalSeconds:F0} 秒…");
                }
            }
            else if (sawProcess)
            {
                // 连续 2 秒都没有游戏进程才算真正退出，避免启动器拉起下一个进程的间隙被误判
                missingTicks++;
                if (missingTicks >= 2)
                {
                    return WaitResult.Exited;
                }
            }
            else if (sw.Elapsed.TotalSeconds >= 90)
            {
                return WaitResult.NoProcess;
            }

            await Task.Delay(1000).ConfigureAwait(true);
        }
    }
}
