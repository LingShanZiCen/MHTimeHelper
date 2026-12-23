namespace Nightforge.Models;

/// <summary>
/// 配置模型。字段名与旧版 AutoHotkey 脚本的 config.ini 完全一致，
/// 老用户直接复用原配置文件即可，无需重新填写。
/// </summary>
public sealed class AppConfig
{
    // ---- [Settings] ----
    public string GamePath { get; set; } = "";
    public string WinTitle { get; set; } = "梦幻西游";
    public int LastCount { get; set; } = 1;
    public string SyncPath { get; set; } = "";
    public int WinWidth { get; set; } = 800;
    public int WinHeight { get; set; } = 600;
    public int WaitSec { get; set; } = 7;
    public string ResMode { get; set; } = "自动适配（按比例）";
    public string ResPreset { get; set; } = "1920x1080";

    /// <summary>窗口之间的空隙（像素）。0 表示窗口彼此紧贴。</summary>
    public int WindowGap { get; set; } = 0;

    /// <summary>
    /// 游戏画面比例，取值为 <see cref="AspectRatioOption.Key"/>，
    /// 与游戏自己存在 UserDefault.xml 里的 DeviceScreenResolution 同一个字符串。
    /// </summary>
    public string AspectRatio { get; set; } = "Ratio16to9";

    // ---- [Settings] 更新检查 ----
    /// <summary>启动时联网检查 GitHub 上是否有新版本。</summary>
    public bool CheckUpdateOnStart { get; set; } = true;

    /// <summary>用户点过「本版本不再提示」的版本号，对该版本不再弹窗。</summary>
    public string SkipVersion { get; set; } = "";

    /// <summary>上一次运行时的程序版本号，用于识别「更新完成后首次启动」并弹出本次更新内容。</summary>
    public string LastRunVersion { get; set; } = "";

    /// <summary>发现新版本时后台自动下载，下次启动自动换成新版；关闭则只提示、由用户手动下载。</summary>
    public bool AutoDownloadUpdate { get; set; } = true;

    /// <summary>
    /// 给游戏窗口标题加 ①~⑤ 序号（按屏幕位置排，① 在左上），
    /// 同时把 Ctrl+Alt+1~5 注册成「直达对应窗口」。
    /// </summary>
    public bool NumberCaptions { get; set; } = true;

    /// <summary>窗口数量少于启动数量时自动补开（掉线、闪退补位）。默认关闭，避免误判后反复弹窗。</summary>
    public bool AutoRevive { get; set; }

    /// <summary>
    /// 每周三维护后先单开更新：维护完游戏第一次只能开一个客户端更新，更新好才能多开。
    /// 开启后周三 08:00 起第一次点「一键启动」时自动先只开 1 个，等它更新完退出后再开满。
    /// </summary>
    public bool MaintenanceUpdate { get; set; } = true;

    /// <summary>上次完成「维护更新」的日期（yyyy-MM-dd），当天不再自动走维护流程。</summary>
    public string MaintenanceDoneOn { get; set; } = "";

    /// <summary>已下载完成、等待重启替换的版本号（空表示没有待应用的更新）。</summary>
    public string PendingUpdateVersion { get; set; } = "";

    /// <summary>待应用更新文件的完整路径，正常情况下是程序目录下 update\Nightforge_new.exe。</summary>
    public string PendingUpdateFile { get; set; } = "";

    // ---- [Hotkeys] ----
    // 默认值需避开系统与其他软件已占用的组合（如 Ctrl+Alt+M / Ctrl+Alt+R 常被占用，注册会失败）
    public string HotkeyFront { get; set; } = "Ctrl+Alt+T";
    public string HotkeyMinimize { get; set; } = "Ctrl+Alt+B";
    public string HotkeyGetSize { get; set; } = "Ctrl+Alt+S";

    /// <summary>不重启游戏，把已开的窗口按布局重新摆一遍。</summary>
    public string HotkeyArrange { get; set; } = "Ctrl+Alt+G";

    public AppConfig Clone() => (AppConfig)MemberwiseClone();

    /// <summary>分辨率预设可选项。</summary>
    public static readonly string[] PresetOptions =
    [
        "1920x1080", "1600x900", "1440x900", "1280x720", "1024x768"
    ];

    /// <summary>分辨率模式可选项。第一项为默认值。</summary>
    public static readonly string[] ModeOptions =
    [
        "自动适配（按比例）", "自定义宽高", "使用预设", "不改变窗口大小"
    ];
}
