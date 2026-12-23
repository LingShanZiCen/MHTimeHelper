using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Nightforge.Models;
using Nightforge.Services;
using WinForms = System.Windows.Forms;

namespace Nightforge;

public partial class MainWindow : Window
{
    private readonly LogService _log = new();
    private readonly WindowService _windows;
    private readonly GameShutdownService _shutdown = new();
    private readonly AudioService _audio = new();
    private HotkeyService? _hotkeys;
    private WinForms.NotifyIcon? _tray;
    private AppConfig _config = new();
    private List<IntPtr> _gameWindows = [];
    private bool _reallyExit;
    private bool _busy;
    private bool _checkingUpdate;
    private bool _downloadingUpdate;
    private DispatcherTimer? _updateTimer;

    /// <summary>「声音」下拉框在初始化填充时会触发 SelectionChanged，填完之前不响应用户动作。</summary>
    private bool _audioReady;

    /// <summary>当前被本程序静音的进程，退出时一律恢复，免得留下没声音的游戏。</summary>
    private readonly HashSet<uint> _mutedPids = [];

    /// <summary>窗口监控（补开 + 序号修复）。</summary>
    private DispatcherTimer? _monitorTimer;

    /// <summary>是否处于「维持窗口数量」状态：点过一键启动或手动勾选后开启，一键退出后关闭。</summary>
    private bool _reviveArmed;
    private DateTime _lastReviveAt = DateTime.MinValue;
    private int _reviveFailStreak;

    /// <summary>维护更新：正在等待单开的那个更新客户端退出。</summary>
    private bool _maintenanceWaiting;

    /// <summary>维护更新等待期间，用户第二次点击按钮：跳过等待，直接开满。</summary>
    private bool _maintenanceSkip;

    /// <summary>本次运行里已经提醒过「下载失败」的版本号，避免每 6 小时检查一次就弹一次窗。</summary>
    private readonly HashSet<string> _downloadFailNotified = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();
        _windows = new WindowService(_log);
        _log.LineAdded += AppendLog;
        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnWindowStateChanged;
    }

    // ================= 初始化 =================

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CmbCount.ItemsSource = Enumerable.Range(1, 5).Select(i => i.ToString()).ToList();
        CmbResMode.ItemsSource = AppConfig.ModeOptions;
        CmbResPreset.ItemsSource = AppConfig.PresetOptions;
        CmbAspect.ItemsSource = AspectRatioOption.All;
        CmbAudio.ItemsSource = AudioModes;

        // 必须先读配置再注册：SourceInitialized 阶段文本框还是空的，会把空手势当成快捷键
        LoadConfigToUi();
        _audioReady = true;
        SyncRatioFromGame(silent: true);
        InitHotkeys();
        InitTray();
        InitMonitor();
        UpdateAdminBanner();
        UpdateNavHighlight();

        TxtVersion.Text = $"v{UpdateService.CurrentVersionText}";
        _log.Add($"幻夜工坊已启动（版本 {UpdateService.CurrentVersionText}）。");
        _log.Add($"配置文件：{ConfigService.ConfigPath}");
        if (!IsAdministrator())
        {
            _log.Add("提示：当前不是管理员权限，建议以管理员身份运行。");
        }

        InitUpdateCheck();
        ShowWhatsNewIfUpdated();

        if (SilentUpdateService.HasPendingUpdate(_config))
        {
            _log.Add($"新版本 {_config.PendingUpdateVersion} 已下载完成，下次启动会自动替换（也可点「检查更新」重新确认）。");
        }

        _ = ClearStaleCaptionsAsync();
    }

    /// <summary>「声音」下拉框的选项：前两项是整体状态，后面按窗口序号单独保留。</summary>
    private static readonly string[] AudioModes =
    [
        "全部有声", "全部静音", "只留 ①", "只留 ②", "只留 ③", "只留 ④", "只留 ⑤"
    ];

    /// <summary>
    /// 上次异常退出（或本程序被强杀）会在游戏标题里留下「① 」这种前缀，
    /// 启动时清一次，免得用户看到莫名其妙的序号。
    /// </summary>
    private async Task ClearStaleCaptionsAsync()
    {
        await Task.Delay(1500);
        try
        {
            List<IntPtr> windows = RefreshWindows();
            int cleared = CaptionService.ClearAll(windows);
            if (cleared > 0)
            {
                _log.Add($"已清掉上次运行残留的窗口序号（{cleared} 个）。");
            }
        }
        catch
        {
            // 清理失败不影响启动
        }
    }

    /// <summary>窗口监控：① 游戏自己改了标题就补回序号；② 掉线/闪退后按需补开。</summary>
    private void InitMonitor()
    {
        _monitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _monitorTimer.Tick += async (_, _) => await OnMonitorTickAsync();
        _monitorTimer.Start();
    }

    private async Task OnMonitorTickAsync()
    {
        if (_busy)
        {
            return;
        }

        try
        {
            List<IntPtr> windows = RefreshWindows();
            if (windows.Count == 0)
            {
                return;
            }

            if (_config.NumberCaptions)
            {
                EnsureCaptions(windows);
            }

            if (_config.AutoRevive)
            {
                await CheckReviveAsync(windows);
            }
        }
        catch
        {
            // 监控是后台心跳，出错不该影响界面
        }
    }

    /// <summary>
    /// 更新完成后首次启动：上次运行版本比当前版本低时弹出「本次更新内容」；
    /// 首次安装（没有记录）只写入当前版本不打扰；版本相同不弹窗。
    /// </summary>
    private void ShowWhatsNewIfUpdated()
    {
        string current = UpdateService.CurrentVersionText;
        string last = (_config.LastRunVersion ?? "").Trim();

        // 没有记录 = 首次安装：不弹窗，只记下当前版本
        if (last.Length == 0)
        {
            _config.LastRunVersion = current;
            ConfigService.Save(_config);
            _log.Add($"首次运行，已记录版本 {current}。");
            return;
        }

        Version? lastVersion = UpdateService.ParseVersion(last);
        Version? currentVersion = UpdateService.ParseVersion(current);

        if (lastVersion is not null && currentVersion is not null && currentVersion > lastVersion)
        {
            var dialog = new WhatsNewWindow(current);
            if (IsVisible)
            {
                dialog.Owner = this;
            }

            dialog.ShowDialog();

            _config.LastRunVersion = current;
            ConfigService.Save(_config);
            _log.Add($"已从 {last} 更新到 {current}，已展示本次更新内容。");
            return;
        }

        // 版本相同、降级或版本号无法比较：不弹窗，只把记录同步成当前版本，避免每次启动反复判断
        if (!string.Equals(Normalize(last), Normalize(current), StringComparison.OrdinalIgnoreCase))
        {
            _config.LastRunVersion = current;
            ConfigService.Save(_config);
            _log.Add($"版本记录已更新为 {current}（上次记录 {last}）。");
        }
    }

    /// <summary>「更新日志」按钮：随时查看当前版本的更新内容。</summary>
    private void OnShowChangeLogClick(object sender, RoutedEventArgs e)
    {
        var dialog = new WhatsNewWindow(UpdateService.CurrentVersionText) { Owner = this };
        dialog.ShowDialog();
    }

    /// <summary>启动时联网检查更新：界面先显示，稍后再发起请求，失败只写日志不打扰。</summary>
    private void InitUpdateCheck()
    {
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += async (_, _) => await CheckUpdateAsync(silent: true);

        if (!_config.CheckUpdateOnStart)
        {
            return;
        }

        _updateTimer.Start();
        _ = AutoCheckAfterStartupAsync();
    }

    private async Task AutoCheckAfterStartupAsync()
    {
        // 让主界面先渲染出来，避免启动瞬间弹窗打断用户
        await Task.Delay(TimeSpan.FromSeconds(3));
        await CheckUpdateAsync(silent: true);
    }

    private void InitHotkeys()
    {
        _hotkeys ??= new HotkeyService(this);
        RegisterHotkeys(_config);
    }

    private void InitTray()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (_, _) => RestoreFromTray());
        menu.Items.Add("退出", null, (_, _) => ExitApplication());

        _tray = new WinForms.NotifyIcon
        {
            Text = "幻夜工坊",
            Icon = LoadApplicationIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
    }

    /// <summary>读取随程序打包的 app.ico 作为托盘图标；资源缺失时退回系统默认图标。</summary>
    private static System.Drawing.Icon LoadApplicationIcon()
    {
        try
        {
            Stream? stream = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"))?.Stream;
            if (stream is not null)
            {
                using (stream)
                {
                    return new System.Drawing.Icon(stream, new System.Drawing.Size(32, 32));
                }
            }
        }
        catch
        {
            // 图标读取失败不影响主流程
        }

        return System.Drawing.SystemIcons.Application;
    }

    private void UpdateAdminBanner()
    {
        AdminBanner.Visibility = IsAdministrator() ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // ================= 配置 =================

    private void LoadConfigToUi()
    {
        _config = ConfigService.Load();

        // 不再支持 Win 组合：旧配置里的 Win 热键会导致启动即注册失败，一次性迁移为新默认值并落盘
        if (HasWinModifier(_config.HotkeyFront) || HasWinModifier(_config.HotkeyMinimize)
            || HasWinModifier(_config.HotkeyGetSize) || HasWinModifier(_config.HotkeyArrange))
        {
            var defaults = new AppConfig();
            if (HasWinModifier(_config.HotkeyFront)) _config.HotkeyFront = defaults.HotkeyFront;
            if (HasWinModifier(_config.HotkeyMinimize)) _config.HotkeyMinimize = defaults.HotkeyMinimize;
            if (HasWinModifier(_config.HotkeyGetSize)) _config.HotkeyGetSize = defaults.HotkeyGetSize;
            if (HasWinModifier(_config.HotkeyArrange)) _config.HotkeyArrange = defaults.HotkeyArrange;
            ConfigService.Save(_config);
            _log.Add($"旧配置中的 Win 组合已不再支持，已自动改为 {_config.HotkeyFront} / {_config.HotkeyMinimize} / {_config.HotkeyGetSize}。");
        }

        TxtGamePath.Text = _config.GamePath;
        TxtWinTitle.Text = _config.WinTitle;
        CmbCount.SelectedIndex = Math.Clamp(_config.LastCount, 1, 5) - 1;
        TxtWinWidth.Text = _config.WinWidth.ToString();
        TxtWinHeight.Text = _config.WinHeight.ToString();
        TxtWaitSec.Text = _config.WaitSec.ToString();
        CmbResMode.SelectedItem = AppConfig.ModeOptions.Contains(_config.ResMode) ? _config.ResMode : AppConfig.ModeOptions[0];
        CmbResPreset.SelectedItem = AppConfig.PresetOptions.Contains(_config.ResPreset) ? _config.ResPreset : AppConfig.PresetOptions[0];
        CmbAspect.SelectedItem = AspectRatioOption.FromKeyOrDefault(_config.AspectRatio);
        TxtWinGap.Text = _config.WindowGap.ToString();
        TxtSyncPath.Text = _config.SyncPath;
        TxtHotkeyFront.Text = _config.HotkeyFront;
        TxtHotkeyMinimize.Text = _config.HotkeyMinimize;
        TxtHotkeyGetSize.Text = _config.HotkeyGetSize;
        TxtHotkeyArrange.Text = _config.HotkeyArrange;
        ChkNumberCaptions.IsChecked = _config.NumberCaptions;
        ChkAutoRevive.IsChecked = _config.AutoRevive;
        ChkMaintenance.IsChecked = _config.MaintenanceUpdate;
        CmbAudio.SelectedIndex = 0;
        ChkAutoUpdate.IsChecked = _config.CheckUpdateOnStart;
        ChkAutoDownload.IsChecked = _config.AutoDownloadUpdate;

        UpdateResControls();
    }

    private AppConfig CollectConfig(bool persist = true)
    {
        var cfg = new AppConfig
        {
            GamePath = TxtGamePath.Text.Trim().Trim('"'),
            WinTitle = string.IsNullOrWhiteSpace(TxtWinTitle.Text) ? "梦幻西游" : TxtWinTitle.Text.Trim(),
            LastCount = Math.Clamp(CmbCount.SelectedIndex + 1, 1, 5),
            WinWidth = ParseInt(TxtWinWidth.Text, 800),
            WinHeight = ParseInt(TxtWinHeight.Text, 600),
            WaitSec = Math.Clamp(ParseInt(TxtWaitSec.Text, 7), 1, 120),
            ResMode = CmbResMode.SelectedItem as string ?? AppConfig.ModeOptions[0],
            ResPreset = CmbResPreset.SelectedItem as string ?? AppConfig.PresetOptions[0],
            WindowGap = Math.Clamp(ParseInt(TxtWinGap.Text, 0), 0, LayoutCalculator.MaxGap),
            AspectRatio = (CmbAspect.SelectedItem as AspectRatioOption)?.Key ?? AspectRatioOption.Default.Key,
            SyncPath = TxtSyncPath.Text.Trim().Trim('"'),
            HotkeyFront = TxtHotkeyFront.Text.Trim(),
            HotkeyMinimize = TxtHotkeyMinimize.Text.Trim(),
            HotkeyGetSize = TxtHotkeyGetSize.Text.Trim(),
            HotkeyArrange = TxtHotkeyArrange.Text.Trim(),
            NumberCaptions = ChkNumberCaptions.IsChecked == true,
            AutoRevive = ChkAutoRevive.IsChecked == true,
            MaintenanceUpdate = ChkMaintenance.IsChecked == true,
            // 维护更新完成日期不属于界面收集项，按当前值透传，避免保存时被重置
            MaintenanceDoneOn = _config.MaintenanceDoneOn,
            // 更新检查开关与「不再提示的版本」不属于界面收集项，按当前值透传，避免保存时被重置
            CheckUpdateOnStart = ChkAutoUpdate.IsChecked == true,
            SkipVersion = _config.SkipVersion,
            // 「更新完成后弹窗」依赖的上次运行版本号同样不属于界面收集项，按当前值透传
            LastRunVersion = _config.LastRunVersion,
            // 自动下载开关是界面项；已下载待重启的更新登记也不能被保存冲掉
            AutoDownloadUpdate = ChkAutoDownload.IsChecked == true,
            PendingUpdateVersion = _config.PendingUpdateVersion,
            PendingUpdateFile = _config.PendingUpdateFile
        };

        if (persist)
        {
            ConfigService.Save(cfg);
        }

        return cfg;
    }

    private static int ParseInt(string text, int fallback)
        => int.TryParse(text.Trim(), out int value) ? value : fallback;

    /// <summary>判断手势里是否含 Win 修饰键。</summary>
    private static bool HasWinModifier(string gesture)
        => gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Any(p => p.Equals("Win", StringComparison.OrdinalIgnoreCase)
                        || p.Equals("Windows", StringComparison.OrdinalIgnoreCase));

    // ================= 热键 =================

    /// <summary>重新注册全部热键，返回三条是否全部注册成功。</summary>
    private bool RegisterHotkeys(AppConfig cfg)
    {
        if (_hotkeys is null)
        {
            return false;
        }

        _hotkeys.UnregisterAll();
        bool allOk = true;

        if (!_hotkeys.Register(cfg.HotkeyFront, () => BringAllWindows("热键"), out string err1))
        {
            _log.Add(err1);
            allOk = false;
        }

        if (!_hotkeys.Register(cfg.HotkeyMinimize, () => MinimizeAllWindows("热键"), out string err2))
        {
            _log.Add(err2);
            allOk = false;
        }

        if (!_hotkeys.Register(cfg.HotkeyGetSize, () => ReadWindowSize("热键"), out string err3))
        {
            _log.Add(err3);
            allOk = false;
        }

        if (!_hotkeys.Register(cfg.HotkeyArrange, () => RearrangeWindows("热键"), out string err4))
        {
            _log.Add(err4);
            allOk = false;
        }

        // Ctrl+Alt+1~5 直达对应窗口，和标题序号是一套功能，关掉序号就一起释放
        if (cfg.NumberCaptions)
        {
            for (int i = 1; i <= CaptionService.MaxIndex; i++)
            {
                int index = i;
                if (!_hotkeys.Register($"Ctrl+Alt+{i}", () => FocusWindowByIndex(index), out string err))
                {
                    _log.Add(err);
                }
            }
        }

        return allOk;
    }

    private void OnSetHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string which)
        {
            return;
        }

        string current = which switch
        {
            "Front" => TxtHotkeyFront.Text,
            "Minimize" => TxtHotkeyMinimize.Text,
            "Arrange" => TxtHotkeyArrange.Text,
            _ => TxtHotkeyGetSize.Text
        };

        // 录制期间先注销本程序的全部全局热键：
        // 否则用户按下当前已注册的组合（如 Ctrl+Alt+T）时会被热键抢先响应，
        // 按键根本送不到录制窗口，表现就是「按了没反应、设置不了」。
        _hotkeys?.UnregisterAll();

        string? captured = null;
        try
        {
            var dialog = new HotkeyCaptureWindow(current) { Owner = this };
            if (dialog.ShowDialog() == true && !string.IsNullOrEmpty(dialog.Result))
            {
                captured = dialog.Result;
            }
        }
        finally
        {
            // 无论确定还是取消，都必须恢复热键注册，避免取消一次后热键全部失效。
            if (captured is not null)
            {
                switch (which)
                {
                    case "Front":
                        TxtHotkeyFront.Text = captured;
                        break;
                    case "Minimize":
                        TxtHotkeyMinimize.Text = captured;
                        break;
                    case "Arrange":
                        TxtHotkeyArrange.Text = captured;
                        break;
                    default:
                        TxtHotkeyGetSize.Text = captured;
                        break;
                }
            }

            AppConfig cfg = CollectConfig();
            _config = cfg;
            bool allOk = RegisterHotkeys(cfg);

            if (captured is not null)
            {
                _log.Add(allOk
                    ? $"快捷键已更新：{captured}"
                    : $"快捷键 {captured} 已保存，但未能全部生效（可能被系统或其他程序占用），详见上方日志");
            }
        }
    }

    // ================= 主要动作 =================

    private async void OnLaunchClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            // 维护更新等待期间再点一次：不等客户端自己退出了，直接继续
            if (_maintenanceWaiting)
            {
                _maintenanceSkip = true;
                _log.Add("收到继续指令：不再等待更新客户端退出，马上开满窗口。");
            }
            return;
        }

        AppConfig cfg = CollectConfig();
        _config = cfg;

        if (!ValidateGamePath(cfg))
        {
            return;
        }

        // 周三维护时段内（08:00 起）第一次一键启动：先只开一个客户端更新，当天完成过后不再自动触发
        if (cfg.MaintenanceUpdate
            && IsMaintenanceWindow(DateTime.Now)
            && !string.Equals(cfg.MaintenanceDoneOn, DateKey(DateTime.Now), StringComparison.Ordinal))
        {
            await RunMaintenanceUpdateAsync(cfg, automatic: true);
            return;
        }

        _busy = true;
        try
        {
            await LaunchFullAsync(cfg);
        }
        catch (Exception ex)
        {
            _log.Add($"启动过程出错：{ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>周三维护时间窗：周三 08:00 起直到当天结束。</summary>
    private static bool IsMaintenanceWindow(DateTime now)
        => now.DayOfWeek == DayOfWeek.Wednesday && now.Hour >= 8;

    private static string DateKey(DateTime time) => time.ToString("yyyy-MM-dd");

    private bool ValidateGamePath(AppConfig cfg)
    {
        if (cfg.GamePath.Length == 0 || !File.Exists(cfg.GamePath))
        {
            MessageBox.Show("请先填写正确的游戏路径（必须包含 .exe 文件名，且文件真实存在）。",
                "路径无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        return true;
    }

    /// <summary>按「启动数量」正常开满并排列。调用前 _busy 已置 true。</summary>
    private async Task<bool> LaunchFullAsync(AppConfig cfg)
    {
        _log.AddSeparator();
        _log.Add($"一键启动：{cfg.LastCount} 个窗口，关键词「{cfg.WinTitle}」");

        // 先落盘画面比例：游戏只有在启动时才会读这个值，启动之后再改就没用了
        ApplyRatioBeforeLaunch(cfg);

        _gameWindows = await _windows.LaunchMultipleAsync(
            cfg.GamePath, cfg.WinTitle, cfg.LastCount, cfg.WaitSec, _log.Add, CancellationToken.None);

        if (_gameWindows.Count == 0)
        {
            _log.Add("未捕获到任何游戏窗口，请检查游戏路径与标题关键词。");
            return false;
        }

        _log.Add($"共捕获 {_gameWindows.Count} 个窗口，开始排列...");
        ArrangeWindows(cfg, _gameWindows);

        // 从这里开始进入「维持数量」状态：掉线一个就补一个（需在「多开辅助」里勾选）
        _reviveArmed = true;
        _reviveFailStreak = 0;
        return true;
    }

    private void OnMaintenanceChanged(object sender, RoutedEventArgs e)
    {
        AppConfig cfg = CollectConfig();
        _config = cfg;
        _log.Add(cfg.MaintenanceUpdate
            ? "已开启「周三维护后先单开更新」：周三 08:00 后第一次点「一键启动」会先单开 1 个，更新完退出后再开满。"
            : "已关闭「周三维护后先单开更新」。");
    }

    private async void OnMaintenanceClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            if (_maintenanceWaiting)
            {
                _maintenanceSkip = true;
                _log.Add("收到继续指令：不再等待更新客户端退出，马上开满窗口。");
                return;
            }

            _log.Add("正在执行其它操作，请稍候再试。");
            return;
        }

        AppConfig cfg = CollectConfig();
        _config = cfg;

        if (!ValidateGamePath(cfg))
        {
            return;
        }

        await RunMaintenanceUpdateAsync(cfg, automatic: false);
    }

    /// <summary>
    /// 维护更新：先只启动 1 个客户端让它更新，等它自己退出（或手动关掉）后再开满全部窗口。
    /// 先开的那个更新完会被关掉，不算在「启动数量」里，所以接下来仍然按设置的数量开满。
    /// </summary>
    private async Task RunMaintenanceUpdateAsync(AppConfig cfg, bool automatic)
    {
        _busy = true;
        _maintenanceSkip = false;
        _maintenanceWaiting = false;
        try
        {
            _log.AddSeparator();
            _log.Add((automatic ? "检测到周三维护时段：" : "维护更新：")
                     + $"先只启动 1 个客户端更新，更新完它自动退出后再开满 {cfg.LastCount} 个。");

            List<IntPtr> existing = RefreshWindows();
            if (existing.Count > 0)
            {
                _log.Add($"当前已有 {existing.Count} 个游戏窗口在运行，不需要走维护更新。");
                return;
            }

            string? gameRoot = MaintenanceService.FindGameRoot(cfg.GamePath);
            List<string> running = MaintenanceService.RunningGameProcesses(gameRoot);
            if (running.Count > 0)
            {
                _log.Add($"检测到已有游戏进程在运行（{string.Join("、", running)}），请先全部关闭后再试。");
                return;
            }

            _reviveArmed = false;
            ApplyRatioBeforeLaunch(cfg);

            string versionBefore = MaintenanceService.ReadVersion(gameRoot);
            ProcessHelper.StartExternal(cfg.GamePath);
            _log.Add($"已启动 1 个客户端{(versionBefore.Length > 0 ? $"（当前版本 {versionBefore}）" : string.Empty)}，等待它完成更新并自动退出…");
            _log.Add("若更新完它没有自己退出，手动关掉它即可继续；也可以再点一次「一键启动」立即继续。");

            _maintenanceWaiting = true;
            MaintenanceService.WaitResult result = await MaintenanceService.WaitForUpdateClientExitAsync(
                gameRoot, versionBefore, _log.Add, () => _maintenanceSkip);
            _maintenanceWaiting = false;

            if (result == MaintenanceService.WaitResult.NoProcess)
            {
                _log.Add("启动后 90 秒内没有检测到游戏进程，已停止等待；请检查游戏路径后重试。");
                return;
            }

            if (result == MaintenanceService.WaitResult.Timeout)
            {
                _log.Add("等待更新客户端退出超时（15 分钟），已停止等待；确认更新完成后手动点「一键启动」即可。");
                return;
            }

            if (result == MaintenanceService.WaitResult.Exited)
            {
                string versionAfter = MaintenanceService.ReadVersion(gameRoot);
                if (versionBefore.Length > 0 && versionAfter.Length > 0
                    && !string.Equals(versionBefore, versionAfter, StringComparison.OrdinalIgnoreCase))
                {
                    _log.Add($"版本已更新：{versionBefore} → {versionAfter}。");
                }
                else if (versionAfter.Length > 0)
                {
                    _log.Add($"更新客户端已退出（版本仍为 {versionAfter}）。");
                }
                else
                {
                    _log.Add("更新客户端已退出，继续开满窗口…");
                }

                // 给更新器留一点收尾时间，马上重新拉起更稳
                await Task.Delay(2000);
            }
            else
            {
                _log.Add("已跳过等待，直接开满窗口…");
            }

            bool ok = await LaunchFullAsync(cfg);
            if (ok)
            {
                cfg.MaintenanceDoneOn = DateKey(DateTime.Now);
                _config.MaintenanceDoneOn = cfg.MaintenanceDoneOn;
                ConfigService.Save(cfg);
                _log.Add($"已记录 {cfg.MaintenanceDoneOn} 完成维护更新，今天稍后再点「一键启动」会直接正常多开。");
            }
        }
        catch (Exception ex)
        {
            _log.Add($"维护更新出错：{ex.Message}");
        }
        finally
        {
            _maintenanceWaiting = false;
            _busy = false;
        }
    }

    /// <summary>
    /// 按当前设置算出一套排布并把窗口摆上去。
    /// 自动适配模式下窗口尺寸由「数量 + 画面比例 + 屏幕工作区」反算，
    /// 保证既不重叠、也不超出屏幕，且每个窗口的客户区正好等于所选比例。
    /// </summary>
    private void ArrangeWindows(AppConfig cfg, IReadOnlyList<IntPtr> windows)
    {
        if (windows.Count == 0)
        {
            return;
        }

        WindowService.WorkArea area = _windows.GetWorkArea();
        AspectRatioOption ratio = AspectRatioOption.FromKeyOrDefault(cfg.AspectRatio);
        bool resize = cfg.ResMode != "不改变窗口大小";
        int gap = cfg.WindowGap;

        // 客户区可用范围：先把标题栏和边框占的空间扣掉再算。
        // 否则单个 16:9 窗口会被算成「高度正好等于整个工作区」，标题栏顶到屏幕外，
        // 最小化 / 关闭按钮都点不到，窗口也没法用手拖回来。
        WindowService.WindowFrame frame = _windows.MeasureFrame(windows);
        var clientArea = new WindowService.WorkArea(
            area.Left + Math.Max(0, frame.OffsetX),
            area.Top + Math.Max(0, frame.OffsetY),
            Math.Max(LayoutCalculator.MinWindowWidth, area.Width - Math.Max(0, frame.ExtraWidth)),
            Math.Max(LayoutCalculator.MinWindowHeight, area.Height - Math.Max(0, frame.ExtraHeight)));

        if (frame.ExtraHeight > 0 || frame.ExtraWidth > 0)
        {
            _log.Add($"已为窗口标题栏与边框预留空间（{frame.ExtraWidth} × {frame.ExtraHeight}），"
                     + $"客户区可用 {clientArea.Width}×{clientArea.Height}。");
        }

        LayoutPlan plan;
        string modeText;

        if (cfg.ResMode == "自动适配（按比例）")
        {
            plan = LayoutCalculator.AutoFit(
                windows.Count, clientArea.Left, clientArea.Top, clientArea.Width, clientArea.Height,
                ratio.RatioW, ratio.RatioH, gap);
            modeText = $"自动适配 · {ratio.Name}";
        }
        else if (cfg.ResMode == "不改变窗口大小")
        {
            (int width, int height) = LargestClientSize(windows);
            plan = LayoutCalculator.Fixed(
                windows.Count, clientArea.Left, clientArea.Top, clientArea.Width, clientArea.Height, width, height, gap);
            modeText = $"保持原大小 {width}×{height}";
        }
        else
        {
            int width = cfg.WinWidth;
            int height = cfg.WinHeight;

            if (cfg.ResMode == "使用预设")
            {
                string[] parts = cfg.ResPreset.Split('x', 'X');
                if (parts.Length == 2 && int.TryParse(parts[0], out int pw) && int.TryParse(parts[1], out int ph))
                {
                    width = pw;
                    height = ph;
                }
            }

            plan = LayoutCalculator.Fixed(
                windows.Count, clientArea.Left, clientArea.Top, clientArea.Width, clientArea.Height, width, height, gap);
            modeText = $"固定 {width}×{height}";
        }

        if (plan.IsEmpty)
        {
            _log.Add("排列失败：没能算出可用的窗口位置，请检查窗口宽高与间距是否合理。");
            return;
        }

        int moved = _windows.ApplyLayout(windows, plan, resize, area);
        _log.Add($"排列完成（{modeText}，{plan.Columns} 列 × {plan.Rows} 行，"
                 + $"每窗口客户区 {plan.WindowWidth}×{plan.WindowHeight}，成功 {moved} / {windows.Count} 个）。");

        WarnIfCrowded(plan, clientArea, windows.Count, ratio, gap);

        // 摆好位置再编号：序号按屏幕位置算，这样 ① 就是左上角那个窗口
        ApplyCaptions(cfg, windows);
    }

    /// <summary>
    /// 不重启游戏，把已经在跑的窗口按当前布局重新摆一遍。
    /// 挂机途中游戏自己改了分辨率、或者被手滑拖乱了，用它回到原位。
    /// </summary>
    private void OnArrangeClick(object sender, RoutedEventArgs e) => RearrangeWindows("按钮");

    private void RearrangeWindows(string source)
    {
        if (_busy)
        {
            _log.Add("正在执行其它操作，请稍候再重新排列。");
            return;
        }

        List<IntPtr> windows = RefreshWindows();
        if (windows.Count == 0)
        {
            _log.Add($"重新排列（{source}）：没有找到匹配的窗口，请先启动游戏。");
            return;
        }

        _log.AddSeparator();
        _log.Add($"重新排列（{source}）：共 {windows.Count} 个窗口");

        // 读界面上的最新设置，但不必落盘——用户可能只是想试试某个尺寸
        AppConfig cfg = CollectConfig(persist: false);
        _config = cfg;
        ArrangeWindows(cfg, windows);
    }

    // ================= 窗口序号 =================

    /// <summary>按屏幕位置给窗口标 ①~⑤；关掉开关时反过来把序号去掉。</summary>
    private void ApplyCaptions(AppConfig cfg, IReadOnlyList<IntPtr> windows)
    {
        if (windows.Count == 0)
        {
            return;
        }

        if (!cfg.NumberCaptions)
        {
            int cleared = CaptionService.ClearAll(windows);
            if (cleared > 0)
            {
                _log.Add($"已去掉 {cleared} 个窗口的标题序号。");
            }

            return;
        }

        List<IntPtr> ordered = WindowService.OrderByPosition(windows);
        int ok = CaptionService.Apply(ordered);
        if (ok > 0)
        {
            _log.Add($"窗口已按位置编号 ①~{CaptionService.MarkOf(Math.Min(ok, CaptionService.MaxIndex))}"
                     + $"（① 在左上），Ctrl+Alt+数字 可直达。");
        }
    }

    /// <summary>游戏重新设置标题后序号会丢，监控时静默补回来（不写日志，免得每 5 秒刷一条）。</summary>
    private static void EnsureCaptions(IReadOnlyList<IntPtr> windows)
    {
        List<IntPtr> ordered = WindowService.OrderByPosition(windows);
        bool missing = ordered.Any(hwnd => !CaptionService.HasMark(WindowService.GetTitle(hwnd)));
        if (missing)
        {
            CaptionService.Apply(ordered);
        }
    }

    /// <summary>Ctrl+Alt+1~5：跳到指定序号的窗口并置顶。</summary>
    private void FocusWindowByIndex(int index)
    {
        List<IntPtr> ordered = WindowService.OrderByPosition(RefreshWindows());

        if (ordered.Count == 0)
        {
            _log.Add($"直达 {CaptionService.MarkOf(index)} 号窗口：现在没有游戏窗口。");
            return;
        }

        if (index > ordered.Count)
        {
            _log.Add($"直达 {CaptionService.MarkOf(index)} 号窗口：现在只开了 {ordered.Count} 个。");
            return;
        }

        // 成功时不写日志：窗口已经切过去了，看见就是结果
        if (!_windows.BringOne(ordered[index - 1]))
        {
            _log.Add($"直达 {CaptionService.MarkOf(index)} 号窗口：系统拒绝了置顶，再按一次通常就好。");
        }
    }

    private void OnNumberCaptionsChanged(object sender, RoutedEventArgs e)
    {
        AppConfig cfg = CollectConfig();
        _config = cfg;
        RegisterHotkeys(cfg);

        List<IntPtr> windows = RefreshWindows();
        ApplyCaptions(cfg, windows);

        _log.Add(cfg.NumberCaptions
            ? "已开启窗口序号：Ctrl+Alt+1~5 直达对应窗口。"
            : "已关闭窗口序号，Ctrl+Alt+1~5 直达热键也一并释放。");
    }

    // ================= 声音 =================

    private void OnAudioModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_audioReady)
        {
            return;
        }

        ApplyAudioMode(CmbAudio.SelectedIndex);
    }

    private static uint PidOf(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    /// <summary>
    /// 0 = 全部有声，1 = 全部静音，2~6 = 只留 ①~⑤。
    /// 只动游戏进程的音频会话，浏览器、音乐播放器一概不碰。
    /// </summary>
    private void ApplyAudioMode(int mode)
    {
        List<IntPtr> ordered = WindowService.OrderByPosition(RefreshWindows());
        if (ordered.Count == 0)
        {
            _log.Add("声音：现在没有游戏窗口，等游戏起来再选。");
            return;
        }

        List<uint> pids = ordered.Select(PidOf).Where(p => p != 0).Distinct().ToList();
        if (pids.Count == 0)
        {
            _log.Add("声音：读不到游戏进程号，没法调音量。");
            return;
        }

        if (mode <= 0)
        {
            int n = _audio.SetMute(pids, false, out string msg);
            _mutedPids.Clear();
            _log.Add(n > 0
                ? $"声音：{n} 个游戏会话已恢复有声。"
                : $"声音：没找到可控制的游戏音频会话{(msg.Length > 0 ? $"（{msg}）" : string.Empty)}。");
            return;
        }

        if (mode == 1)
        {
            int n = _audio.SetMute(pids, true, out string msg);
            foreach (uint pid in pids)
            {
                _mutedPids.Add(pid);
            }

            _log.Add(n > 0
                ? $"声音：{n} 个游戏会话已静音（系统音量不变）。"
                : $"声音：没找到可控制的游戏音频会话{(msg.Length > 0 ? $"（{msg}）" : string.Empty)}。");
            return;
        }

        int index = mode - 1;
        if (index > ordered.Count)
        {
            _log.Add($"声音：现在只开了 {ordered.Count} 个窗口，没有 {CaptionService.MarkOf(index)} 号。");

            // 下拉框回退，避免界面显示「只留 ③」而实际什么都没做
            _audioReady = false;
            CmbAudio.SelectedIndex = 0;
            _audioReady = true;
            return;
        }

        uint keep = PidOf(ordered[index - 1]);
        _audio.SetMute(pids, true, out _);
        _audio.SetMute([keep], false, out string keepMsg);

        _mutedPids.Clear();
        foreach (uint pid in pids.Where(p => p != keep))
        {
            _mutedPids.Add(pid);
        }

        _log.Add(keepMsg.Length > 0
            ? $"声音：只留 {CaptionService.MarkOf(index)} 号有声失败（{keepMsg}）。"
            : $"声音：只留 {CaptionService.MarkOf(index)} 号窗口有声，其余 {_mutedPids.Count} 个已静音。");
    }

    // ================= 掉线补开 =================

    private void OnAutoReviveChanged(object sender, RoutedEventArgs e)
    {
        AppConfig cfg = CollectConfig();
        _config = cfg;
        _reviveFailStreak = 0;

        if (cfg.AutoRevive)
        {
            // 勾上就先接管：之后只要窗口变少就补。窗口数为 0 时不补（那是还没启动，不是掉线）
            _reviveArmed = true;
            _log.Add("已开启掉线自动补开：窗口数量少于「启动数量」时会自动补一个并重排。");
        }
        else
        {
            _log.Add("已关闭掉线自动补开。");
        }
    }

    /// <summary>
    /// 窗口数量少于「启动数量」就补开。只在「已经有过窗口」时动手——
    /// 一个窗口都没有说明游戏压根没启动，这时候补开会变成偷偷启动游戏。
    /// </summary>
    private async Task CheckReviveAsync(List<IntPtr> windows)
    {
        if (!_reviveArmed || _reviveFailStreak >= 3)
        {
            return;
        }

        int expected = Math.Clamp(_config.LastCount, 1, CaptionService.MaxIndex);
        if (windows.Count >= expected)
        {
            _reviveFailStreak = 0;
            return;
        }

        // 补开一次要跑几十秒，期间别重复触发
        if (DateTime.Now - _lastReviveAt < TimeSpan.FromSeconds(25))
        {
            return;
        }

        if (_config.GamePath.Length == 0 || !File.Exists(_config.GamePath))
        {
            return;
        }

        int gap = expected - windows.Count;
        _lastReviveAt = DateTime.Now;
        _busy = true;
        try
        {
            _log.Add($"检测到只剩 {windows.Count} / {expected} 个窗口，自动补开 {gap} 个…");

            List<IntPtr> added = await _windows.LaunchMultipleAsync(
                _config.GamePath, _config.WinTitle, gap, _config.WaitSec, _log.Add, CancellationToken.None);

            if (added.Count == 0)
            {
                _reviveFailStreak++;
                _log.Add(_reviveFailStreak >= 3
                    ? "连着 3 次没补上，自动补开已暂停。多半是游戏检测到已有实例、只把旧窗口切到前台；关掉开关手动开一个即可。"
                    : $"这次没补上（{_reviveFailStreak} / 3），稍后会自动再试。");
                return;
            }

            _reviveFailStreak = 0;
            _gameWindows = RefreshWindows();
            _log.Add($"已补开 {added.Count} 个窗口，重新排列…");
            ArrangeWindows(_config, _gameWindows);
        }
        catch (Exception ex)
        {
            _reviveFailStreak++;
            _log.Add($"自动补开出错：{ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 排列结果如果有重叠或跑出屏幕，在日志里说清楚怎么改，
    /// 顺带把「自动适配」下会得到的尺寸算出来，省得用户自己试。
    /// </summary>
    private void WarnIfCrowded(
        LayoutPlan plan,
        WindowService.WorkArea area,
        int count,
        AspectRatioOption ratio,
        int gap)
    {
        bool overlap = LayoutCalculator.TryFindOverlap(plan.Slots, out _, out _);
        bool outside = plan.Slots.Any(s => LayoutCalculator.IsOutside(s, area.Left, area.Top, area.Width, area.Height));

        if (!overlap && !outside)
        {
            return;
        }

        _log.Add(overlap
            ? "提示：当前尺寸下窗口会互相压住，把「分辨率模式」改成「自动适配（按比例）」，或调小窗口宽高/间距。"
            : "提示：有窗口排到了屏幕之外，把「分辨率模式」改成「自动适配（按比例）」，或调小窗口宽高。");

        LayoutPlan suggestion = LayoutCalculator.AutoFit(
            count, area.Left, area.Top, area.Width, area.Height, ratio.RatioW, ratio.RatioH, gap);

        if (!suggestion.IsEmpty)
        {
            _log.Add($"参考：按自动适配计算，{count} 个窗口每个可用 "
                     + $"{suggestion.WindowWidth}×{suggestion.WindowHeight}（{suggestion.Columns} 列 × {suggestion.Rows} 行），不会重叠。");
        }
    }

    /// <summary>「不改变窗口大小」模式下用全部窗口里最大的客户区尺寸来算格子，避免各自大小不一时挤在一起。</summary>
    private (int Width, int Height) LargestClientSize(IReadOnlyList<IntPtr> windows)
    {
        int width = 0;
        int height = 0;
        foreach (IntPtr hwnd in windows)
        {
            (int cw, int ch) = _windows.GetClientSize(hwnd);
            width = Math.Max(width, cw);
            height = Math.Max(height, ch);
        }

        return width > 0 && height > 0 ? (width, height) : (800, 600);
    }

    /// <summary>启动游戏前把画面比例写进游戏设置；写不进去只记日志，不拦着启动。</summary>
    private void ApplyRatioBeforeLaunch(AppConfig cfg)
    {
        AspectRatioOption ratio = AspectRatioOption.FromKeyOrDefault(cfg.AspectRatio);
        GameProfileService.TryWriteRatio(cfg.GamePath, ratio, out string message);
        _log.Add($"画面比例：{message}");
    }

    /// <summary>把游戏设置文件里的当前比例读回界面。</summary>
    private void SyncRatioFromGame(bool silent)
    {
        string gamePath = TxtGamePath.Text.Trim().Trim('"');
        AspectRatioOption? actual = GameProfileService.ReadRatio(gamePath);

        if (actual is null)
        {
            if (!silent)
            {
                _log.Add("读取画面比例失败：没找到游戏设置文件 LocalData\\UserDefault.xml，请确认游戏路径。");
            }

            return;
        }

        CmbAspect.SelectedItem = actual;
        bool changed = !string.Equals(actual.Key, _config.AspectRatio, StringComparison.OrdinalIgnoreCase);
        if (!silent || changed)
        {
            _log.Add($"已从游戏读取画面比例：{actual.Name}。");
        }
    }

    private void OnBringAllClick(object sender, RoutedEventArgs e) => BringAllWindows("按钮");

    private void BringAllWindows(string source)
    {
        List<IntPtr> windows = RefreshWindows();
        if (windows.Count == 0)
        {
            _log.Add($"前置全部（{source}）：没有找到匹配的窗口。");
            return;
        }

        int ok = _windows.BringAllToFront(windows);
        _log.Add($"前置全部（{source}）：{ok} / {windows.Count} 个窗口已置顶。");
    }

    /// <summary>
    /// 一键退出游戏：对每个游戏窗口模拟点右上角 ×，再自动把弹出的确认框点掉。
    /// 逐个处理并实时写日志，中途能看到卡在哪一个窗口。
    /// </summary>
    private async void OnShutdownGamesClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _log.Add("正在执行其它操作，请稍候再退出游戏。");
            return;
        }

        List<IntPtr> windows = RefreshWindows();
        if (windows.Count == 0)
        {
            _log.Add("一键退出游戏：没有找到匹配的窗口。");
            return;
        }

        WarnIfWindowCountOff(windows);

        MessageBoxResult confirm = MessageBox.Show(
            $"确定要退出全部 {windows.Count} 个游戏窗口吗？\n\n"
            + "会先模拟点右上角 ×，游戏弹出确认框后自动点「确定」；\n"
            + "只有正常退出不生效时才会强制结束进程。",
            "一键退出游戏", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        // 主动退出全部窗口，就别再自动补开了，否则刚退完又给你开回来
        _reviveArmed = false;
        _busy = true;
        try
        {
            _log.AddSeparator();
            _log.Add($"一键退出游戏：共 {windows.Count} 个窗口");

            GameShutdownService.Summary summary =
                await _shutdown.ShutdownAsync(windows, _log.Add, CancellationToken.None);

            _log.Add($"退出完成：正常退出 {summary.Graceful} 个，强制结束 {summary.Forced} 个"
                     + (summary.Failed > 0 ? $"，失败 {summary.Failed} 个" : string.Empty)
                     + $"，耗时 {summary.Seconds:F1} 秒。");
            _gameWindows = [];
        }
        catch (Exception ex)
        {
            _log.Add($"一键退出游戏出错：{ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnBossKeyClick(object sender, RoutedEventArgs e) => MinimizeAllWindows("按钮");

    private void MinimizeAllWindows(string source)
    {
        List<IntPtr> windows = RefreshWindows();
        if (windows.Count == 0)
        {
            _log.Add($"老板键（{source}）：没有找到匹配的窗口。");
            return;
        }

        int ok = _windows.MinimizeAll(windows);
        _log.Add($"老板键（{source}）：已最小化 {ok} 个窗口。");
    }

    private void OnGetSizeClick(object sender, RoutedEventArgs e) => ReadWindowSize("按钮");

    private void ReadWindowSize(string source)
    {
        List<IntPtr> windows = RefreshWindows();
        if (windows.Count == 0)
        {
            _log.Add($"获取窗口大小（{source}）：没有找到匹配的窗口，请先启动游戏。");
            return;
        }

        (int Width, int Height) size = _windows.GetWindowSize(windows[0]);
        if (size.Width <= 0 || size.Height <= 0)
        {
            _log.Add($"获取窗口大小（{source}）：读取失败。");
            return;
        }

        TxtWinWidth.Text = size.Width.ToString();
        TxtWinHeight.Text = size.Height.ToString();
        CmbResMode.SelectedItem = "自定义宽高";
        UpdateResControls();
        _log.Add($"获取窗口大小（{source}）：{size.Width} × {size.Height}，已回填到界面。");
    }

    /// <summary>
    /// 取当前所有游戏窗口。
    ///
    /// 每次都实时扫描一遍，再把缓存里「仍然有效、但这次没扫到」的句柄补上。
    /// 以前只在缓存为空时才扫描，一旦某个句柄失效（例如登录器进游戏后把窗口重建了），
    /// 过滤后列表还剩 4 个、不为空，于是再也不会重新扫描——表现就是「永远少一个」。
    /// </summary>
    private List<IntPtr> RefreshWindows()
    {
        string keyword = string.IsNullOrWhiteSpace(TxtWinTitle.Text) ? "梦幻西游" : TxtWinTitle.Text.Trim();

        List<IntPtr> windows = _windows.Snapshot(keyword, includeGameProcesses: true);

        // 缓存里还活着、但这次枚举没出现的，补回来（可能是刚启动、枚举时还没就绪）
        foreach (IntPtr hwnd in _gameWindows)
        {
            if (NativeMethods.IsWindow(hwnd) && !windows.Contains(hwnd))
            {
                windows.Add(hwnd);
            }
        }

        _gameWindows = windows;
        return _gameWindows;
    }

    /// <summary>找窗口时数量对不上，就在日志里把识别到的列出来，避免只看「找到 N 个」无从下手。</summary>
    private void WarnIfWindowCountOff(IReadOnlyList<IntPtr> windows)
    {
        int expected = _config.LastCount;
        if (expected <= 0 || windows.Count >= expected)
        {
            return;
        }

        string keyword = string.IsNullOrWhiteSpace(TxtWinTitle.Text) ? "梦幻西游" : TxtWinTitle.Text.Trim();
        _log.Add($"提示：只找到 {windows.Count} 个窗口（配置是 {expected} 个），已识别到这些：");
        foreach (IntPtr hwnd in windows)
        {
            _log.Add($"  · {WindowService.GetTitle(hwnd)}");
        }

        _log.Add($"少掉的那个，多半是标题里不含关键词「{keyword}」，或者标题还是空的（还在加载）。");
    }

    private void OnSaveConfigClick(object sender, RoutedEventArgs e)
    {
        // 手输或录制得到的热键先校验格式，避免把无效写法存进配置
        var problems = new List<string>();
        CheckHotkey("前置全部窗口", TxtHotkeyFront.Text, problems);
        CheckHotkey("老板键（最小化）", TxtHotkeyMinimize.Text, problems);
        CheckHotkey("获取窗口大小", TxtHotkeyGetSize.Text, problems);
        CheckHotkey("重新排列", TxtHotkeyArrange.Text, problems);

        if (problems.Count > 0)
        {
            MessageBox.Show(
                "以下快捷键写得不合法，请修正后再保存：\n\n"
                + string.Join("\n", problems)
                + "\n\n正确示例：Ctrl+Alt+T、Ctrl+Shift+F5、F8（修饰键可省略，但字母/数字单键会吞掉全局输入，不建议）。",
                "快捷键格式有误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _config = CollectConfig();
        bool allOk = RegisterHotkeys(_config);
        _log.Add(allOk
            ? "配置已保存。"
            : "配置已保存，但部分快捷键未能注册（可能被系统或其他程序占用），详见上方日志。");
    }

    private static void CheckHotkey(string label, string gesture, List<string> problems)
    {
        string text = gesture.Trim();
        var (_, virtualKey) = HotkeyService.Parse(text);

        if (virtualKey == 0)
        {
            problems.Add($"· {label}：「{text}」无法识别");
        }
    }

    // ================= 浏览与外部程序 =================

    private void OnBrowseGameClick(object sender, RoutedEventArgs e)
    {
        string? path = PickExe("选择游戏启动程序");
        if (path is not null)
        {
            TxtGamePath.Text = path;
        }
    }

    private void OnBrowseSyncClick(object sender, RoutedEventArgs e)
    {
        string? path = PickExe("选择同步器程序");
        if (path is not null)
        {
            TxtSyncPath.Text = path;
        }
    }

    private static string? PickExe(string title)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private void OnOpenSyncClick(object sender, RoutedEventArgs e)
    {
        string path = TxtSyncPath.Text.Trim().Trim('"');
        if (path.Length == 0 || !File.Exists(path))
        {
            MessageBox.Show("请先填写正确的同步器路径。", "路径无效",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            ProcessHelper.StartExternal(path);
            _log.Add($"已启动同步器：{path}");
        }
        catch (Exception ex)
        {
            _log.Add($"同步器启动失败：{ex.Message}");
        }
    }

    private void OnRestartAdminClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                return;
            }

            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            _reallyExit = true;
            Close();
        }
        catch (Exception ex)
        {
            _log.Add($"提权重启失败：{ex.Message}");
        }
    }

    // ================= 更新检查 =================

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        _log.Add("正在联网检查更新...");
        await CheckUpdateAsync(silent: false);
    }

    private void OnOpenRepoClick(object sender, RoutedEventArgs e)
        => UpdateWindow.OpenUrl(UpdateService.RepoUrl);

    private void OnAutoUpdateChanged(object sender, RoutedEventArgs e)
    {
        _config.CheckUpdateOnStart = ChkAutoUpdate.IsChecked == true;
        ConfigService.Save(_config);

        if (_config.CheckUpdateOnStart)
        {
            _updateTimer?.Start();
            _log.Add("已开启启动时自动检查更新。");
            _ = CheckUpdateAsync(silent: true);
        }
        else
        {
            _updateTimer?.Stop();
            _log.Add("已关闭启动时自动检查更新（仍可点「检查更新」手动查询）。");
        }
    }

    private void OnAutoDownloadChanged(object sender, RoutedEventArgs e)
    {
        _config.AutoDownloadUpdate = ChkAutoDownload.IsChecked == true;
        ConfigService.Save(_config);
        _log.Add(_config.AutoDownloadUpdate
            ? "已开启自动下载更新：发现新版本会后台下好，重启后自动换成新版。"
            : "已关闭自动下载更新：发现新版本只提示，由你自行下载。");
    }

    /// <summary>
    /// 联网查询 GitHub 最新版本。silent=true 时只在发现新版本才弹窗，其余情况只写日志。
    /// 全程不抛异常，网络不通也只是提示一下，绝不拖垮主程序。
    /// </summary>
    private async Task CheckUpdateAsync(bool silent)
    {
        if (_checkingUpdate)
        {
            return;
        }

        _checkingUpdate = true;
        try
        {
            UpdateCheckResult result = await UpdateService.CheckAsync();

            if (!result.Succeeded || result.Info is null)
            {
                _log.Add($"检查更新失败：{result.Error}");
                UpdateLog.Write($"检查更新失败：{result.Error}（当前 {UpdateService.CurrentVersionText}）");
                if (!silent)
                {
                    MessageBox.Show(
                        $"暂时查不到最新版本，请稍后再试，或直接前往 GitHub 查看。\n\n原因：{result.Error}\n{UpdateService.ReleasesUrl}",
                        "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                }

                return;
            }

            UpdateInfo info = result.Info;
            string current = UpdateService.CurrentVersionText;

            if (!UpdateService.IsNewer(info.Version))
            {
                _log.Add($"已是最新版本（{current}）。");
                if (!silent)
                {
                    MessageBox.Show($"当前已是最新版本（{current}）。", "检查更新",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }

                return;
            }

            // 用户点过「本版本不再提示」就按配置静默跳过（手动检查时仍然展示）
            if (silent && IsSkipped(info.Version))
            {
                _log.Add($"发现新版本 {info.Version}，但已设置不再提示该版本。");
                return;
            }

            // 开了「自动下载更新」就走静默全量更新：后台整包下好，重启即换新版，不再打断用户
            if (_config.AutoDownloadUpdate)
            {
                _log.Add($"发现新版本：{info.Version}（当前 {current}），开始后台下载。");
                UpdateLog.Write($"发现新版本 {info.Version}（当前 {current}），下载地址：{info.ExeUrl}");
                _ = DownloadUpdateAsync(info, current, manual: !silent);
                return;
            }

            _log.Add($"发现新版本：{info.Version}（当前 {current}），已弹出更新提示。");
            ShowManualUpdateDialog(info, current);
        }
        catch (Exception ex)
        {
            _log.Add($"检查更新出错：{ex.Message}");
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    /// <summary>
    /// 后台下载新版本并在完成后登记为「待应用」，重启即换新版（全量静默更新的第一段）。
    /// 任何失败都不影响当前使用：手动检查时退回更新提示窗，静默场景只写日志。
    /// </summary>
    private async Task DownloadUpdateAsync(UpdateInfo info, string current, bool manual)
    {
        if (_downloadingUpdate)
        {
            _log.Add("新版本正在下载中，请稍候。");
            return;
        }

        _downloadingUpdate = true;
        try
        {
            if (!info.CanAutoDownload)
            {
                _log.Add("服务器未提供新版安装包地址，改为手动下载。");
                if (manual)
                {
                    ShowManualUpdateDialog(info, current);
                }

                return;
            }

            // 目录不可写（Program Files、只读盘等）时没法自替换，只能退回手动下载
            if (!SilentUpdateService.IsAppDirectoryWritable())
            {
                _log.Add("程序目录不可写，无法自动更新，请手动下载新版。");
                if (manual)
                {
                    MessageBox.Show(
                        $"程序所在目录不可写，无法自动更新。\n\n请手动下载新版：{UpdateService.ReleasesUrl}",
                        "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                    ShowManualUpdateDialog(info, current);
                }

                return;
            }

            string? error = await SilentUpdateService.DownloadAsync(info, line => _log.Add(line));
            if (error is not null)
            {
                _log.Add($"自动下载失败：{error}，可手动下载。");
                if (manual)
                {
                    ShowManualUpdateDialog(info, current);
                }
                else
                {
                    NotifyDownloadFailed(info, current, error);
                }

                return;
            }

            SilentUpdateService.MarkPending(_config, info.Version);
            _log.Add($"新版本 {info.Version} 已下载完成，重启后自动换成新版。");

            var ready = new UpdateReadyWindow(info.Version, current);
            if (IsVisible)
            {
                ready.Owner = this;
            }

            ready.ShowDialog();

            if (ready.RestartNow)
            {
                _log.Add("正在重启以应用新版本...");
                App.RestartApplication();
            }
        }
        catch (Exception ex)
        {
            _log.Add($"自动更新出错：{ex.Message}");
        }
        finally
        {
            _downloadingUpdate = false;
        }
    }

    /// <summary>
    /// 静默更新下载失败时主动告知。以前只写日志，用户看到的现象是「说有新版本，然后没动静了」。
    /// 同一个版本本次运行只提示一次，选「是」直接打开下载页，选「否」等下次自动重试（会接着续传）。
    /// </summary>
    private void NotifyDownloadFailed(UpdateInfo info, string current, string error)
    {
        if (!IsVisible || !_downloadFailNotified.Add(info.Version))
        {
            return;
        }

        MessageBoxResult choice = MessageBox.Show(
            $"新版本 {info.Version} 已发布（当前 {current}），但自动下载没有成功。\n\n"
            + $"原因：{error}\n\n"
            + "下载会从上次中断的位置继续，下次启动或 6 小时后会自动重试。\n"
            + "要现在打开下载页手动更新吗？",
            "自动更新失败", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (choice == MessageBoxResult.Yes)
        {
            UpdateWindow.OpenUrl(UpdateService.ReleasesUrl);
        }
    }

    /// <summary>手动更新通道：弹出更新提示窗，跳 GitHub 下载页；用户可勾「本版本不再提示」。</summary>
    private void ShowManualUpdateDialog(UpdateInfo info, string current)
    {
        var dialog = new UpdateWindow(info, current);
        if (IsVisible)
        {
            dialog.Owner = this;
        }

        dialog.ShowDialog();

        if (dialog.SkippedVersion is not null)
        {
            _config.SkipVersion = dialog.SkippedVersion;
            ConfigService.Save(_config);
            _log.Add($"已设置不再提示版本 {dialog.SkippedVersion}。");
        }
    }

    private bool IsSkipped(string version)
        => string.Equals(Normalize(_config.SkipVersion), Normalize(version), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string version) => version.Trim().TrimStart('v', 'V');

    // ================= 日志 =================

    private void AppendLog(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => AppendLog(line));
            return;
        }

        TxtLog.AppendText(line + Environment.NewLine);
        TxtLog.ScrollToEnd();
    }

    /// <summary>快速导航：点一下把对应卡片滚到可视区顶部。</summary>
    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key } && FindName(key) is FrameworkElement card)
        {
            NavigateTo(card);
        }
    }

    private void NavigateTo(FrameworkElement card)
    {
        // 点亮被点的那一节：列表短的时候最后几张卡片都挤在底部，
        // 光看滚动位置分不出是哪一张，只有点击这一下知道你的意图。
        _navClickAt = DateTime.UtcNow;
        ApplyNavHighlight(card.Name);

        // 不用 BringIntoView：它只保证「看得到」，卡片本来露一半时就只挪一点。
        // 按内容偏移直接滚到卡片顶部，才是导航该有的手感（最后一节会被自动夹到底部）。
        ConfigScroll.ScrollToVerticalOffset(card.TranslatePoint(new Point(0, 0), ConfigStack).Y);
    }

    /// <summary>点导航之后 300ms 内的滚动是程序自己滚的，别拿位置去覆盖刚点亮的那一节。</summary>
    private DateTime _navClickAt = DateTime.MinValue;

    private void OnConfigScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if ((DateTime.UtcNow - _navClickAt).TotalMilliseconds < 300)
        {
            return;
        }

        UpdateNavHighlight();
    }

    /// <summary>
    /// 按滚动位置点亮当前所在的那一节：取「顶部已越过视口上沿」的最后一张卡片；
    /// 滚到底时最后一张往往顶不过上沿（卡片比视口矮），这时直接算最后一节。
    /// </summary>
    private void UpdateNavHighlight()
    {
        if (ConfigStack.Children.Count == 0 || ConfigStack.ActualHeight <= 0)
        {
            return;
        }

        double offset = ConfigScroll.VerticalOffset;
        double scrollable = ConfigScroll.ScrollableHeight;
        bool atBottom = scrollable > 40 && offset >= scrollable - 20;

        string? current = null;
        string? last = null;

        foreach (UIElement child in ConfigStack.Children)
        {
            if (child is not FrameworkElement { Name.Length: > 0 } card)
            {
                continue;
            }

            last = card.Name;

            if (!atBottom && card.TranslatePoint(new Point(0, 0), ConfigStack).Y - offset <= 12)
            {
                current = card.Name;
            }
        }

        current ??= atBottom ? last : null;
        current ??= ConfigStack.Children.OfType<FrameworkElement>().FirstOrDefault(c => c.Name.Length > 0)?.Name;

        ApplyNavHighlight(current);
    }

    private void ApplyNavHighlight(string? name)
    {
        foreach (UIElement child in NavBar.Children)
        {
            if (child is not Button chip)
            {
                continue;
            }

            bool on = chip.Tag as string == name;
            chip.Foreground = (System.Windows.Media.Brush)FindResource(on ? "AccentCyan" : "TextMuted");
            chip.Background = on ? NavActiveBackground : System.Windows.Media.Brushes.Transparent;
            chip.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private static readonly System.Windows.Media.Brush NavActiveBackground = MakeNavBackground();

    private static System.Windows.Media.Brush MakeNavBackground()
    {
        var brush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x1E, 0x2A, 0x3F));
        brush.Freeze();
        return brush;
    }

    /// <summary>折叠 / 展开日志，把空间让给上面的配置区（日志平时不用一直盯着）。</summary>
    private void OnToggleLogClick(object sender, RoutedEventArgs e)
    {
        bool collapse = TxtLog.Visibility == Visibility.Visible;
        TxtLog.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        BtnToggleLog.Content = collapse ? "展开" : "收起";
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        TxtLog.Clear();
        _log.Clear();
    }

    private void OnExportLogClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出运行日志",
            Filter = "文本文件 (*.txt)|*.txt",
            FileName = $"梦幻时空助手_日志_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            _log.Export(dialog.FileName);
            _log.Add($"日志已导出：{dialog.FileName}");
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{dialog.FileName}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ================= 其它 =================

    private void OnResModeChanged(object sender, SelectionChangedEventArgs e) => UpdateResControls();

    /// <summary>手动把游戏设置里的当前比例读回界面，用于在启动器里改完之后同步一下。</summary>
    private void OnReadRatioClick(object sender, RoutedEventArgs e)
    {
        string gamePath = TxtGamePath.Text.Trim().Trim('"');
        if (gamePath.Length == 0 || !File.Exists(gamePath))
        {
            MessageBox.Show("请先填写正确的游戏路径（必须包含 .exe 文件名，且文件真实存在）。",
                "路径无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SyncRatioFromGame(silent: false);
    }

    private void UpdateResControls()
    {
        if (TxtWinWidth is null || CmbResPreset is null)
        {
            return;
        }

        string mode = CmbResMode.SelectedItem as string ?? AppConfig.ModeOptions[0];
        bool preset = mode == "使用预设";
        bool autoFit = mode == "自动适配（按比例）";
        bool keepSize = mode == "不改变窗口大小";
        bool manual = !preset && !autoFit && !keepSize;

        CmbResPreset.IsEnabled = preset;
        TxtWinWidth.IsEnabled = manual;
        TxtWinHeight.IsEnabled = manual;
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    // ================= 自绘标题栏 =================

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>最大化 / 还原时切换标题栏图标，避免「已经最大化了还画着最大化按钮」。</summary>
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;

        if (IcoMaximize is not null)
        {
            IcoMaximize.Data = System.Windows.Media.Geometry.Parse(maximized
                ? "M 0,2 H 8 V 10 H 0 Z M 2,0 H 10 V 8"
                : "M 0,0 H 10 V 10 H 0 Z");
        }

        if (BtnMaximize is not null)
        {
            BtnMaximize.ToolTip = maximized ? "还原" : "最大化";
        }
    }

    /// <summary>
    /// 无边框窗口要自己管最大化尺寸。系统默认按「整块屏幕」算，会盖住任务栏；
    /// 改成「显示器工作区」之后，最大化就和普通窗口一样贴住任务栏上沿。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_GETMINMAXINFO)
        {
            ApplyMaximizedBounds(hwnd, lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static void ApplyMaximizedBounds(IntPtr hwnd, IntPtr lParam)
    {
        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
        {
            return;
        }

        var monitorInfo = new NativeMethods.MONITORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };

        if (!NativeMethods.GetMonitorInfo(monitor, ref monitorInfo))
        {
            return;
        }

        var info = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
        NativeMethods.RECT work = monitorInfo.rcWork;
        NativeMethods.RECT screen = monitorInfo.rcMonitor;

        info.ptMaxPosition.X = work.Left - screen.Left;
        info.ptMaxPosition.Y = work.Top - screen.Top;
        info.ptMaxSize.X = work.Right - work.Left;
        info.ptMaxSize.Y = work.Bottom - work.Top;

        Marshal.StructureToPtr(info, lParam, true);
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;

        if (_reallyExit)
        {
            ShutdownAll();
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            "是：彻底退出程序\n否：最小化到托盘继续运行\n取消：返回",
            "关闭幻夜工坊", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        switch (result)
        {
            case MessageBoxResult.Yes:
                ShutdownAll();
                break;
            case MessageBoxResult.No:
                Hide();
                break;
        }
    }

    private void ExitApplication()
    {
        _reallyExit = true;
        Close();
    }

    private void ShutdownAll()
    {
        _hotkeys?.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }

        _monitorTimer?.Stop();

        // 退出前收拾干净：标题里的序号去掉、静音过的游戏恢复有声。
        // 不做的话，下次不启动本程序时窗口会一直挂着「① 梦幻西游」，或者游戏一直没声音。
        try
        {
            IReadOnlyList<IntPtr> known = _gameWindows.Count > 0 ? _gameWindows : RefreshWindows();
            int cleared = CaptionService.ClearAll(known);
            if (cleared > 0)
            {
                _log.Add($"已去掉 {cleared} 个窗口的标题序号。");
            }
        }
        catch
        {
            // 清理失败不影响退出
        }

        try
        {
            if (_mutedPids.Count > 0)
            {
                _audio.SetMute(_mutedPids.ToList(), false, out _);
                _mutedPids.Clear();
            }
        }
        catch
        {
            // 音频恢复失败不影响退出
        }

        _reallyExit = true;
        Application.Current.Shutdown();
    }
}

/// <summary>快捷键录制窗口：勾选修饰键 + 按下主键，避免占用系统级键盘钩子。</summary>
internal sealed class HotkeyCaptureWindow : Window
{
    private readonly CheckBox _cbCtrl = new() { Content = "Ctrl", Margin = new Thickness(0, 0, 16, 0) };
    private readonly CheckBox _cbAlt = new() { Content = "Alt", Margin = new Thickness(0, 0, 16, 0) };
    private readonly CheckBox _cbShift = new() { Content = "Shift" };
    private readonly TextBox _keyBox = new()
    {
        Height = 32,
        IsReadOnly = true,
        VerticalContentAlignment = VerticalAlignment.Center,
        Text = "点击此处后按下主键"
    };
    private readonly TextBlock _preview = new()
    {
        Margin = new Thickness(0, 14, 0, 0),
        FontSize = 14,
        FontWeight = FontWeights.SemiBold
    };
    private string _keyName = string.Empty;
    private bool _hadWin;

    public string? Result { get; private set; }

    public HotkeyCaptureWindow(string current)
    {
        Title = "设置快捷键";
        Width = 440;
        Height = 360;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new Thickness(20) };

        panel.Children.Add(new TextBlock { Text = "修饰键", Margin = new Thickness(0, 0, 0, 8) });

        var mods = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        mods.Children.Add(_cbCtrl);
        mods.Children.Add(_cbAlt);
        mods.Children.Add(_cbShift);
        panel.Children.Add(mods);

        panel.Children.Add(new TextBlock { Text = "主键", Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(_keyBox);
        panel.Children.Add(_preview);
        panel.Children.Add(new TextBlock
        {
            Text = "打开本窗口后直接按组合键即可（如 Ctrl+Alt+T），修饰键会自动勾选，什么都不按时按 Esc 取消。\n"
                 + "字母、数字、F1-F24、回车、方向键等都能录进来；字母/数字单独使用会全局吞掉该键，建议搭配 Ctrl / Alt / Shift。已移除 Win 键支持。",
            Opacity = 0.65,
            FontSize = 11,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var ok = new Button { Content = "确定", Width = 84, Height = 32, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "取消", Width = 84, Height = 32, IsCancel = true };
        ok.Click += (_, _) => Confirm();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        Content = panel;

        _cbCtrl.Checked += (_, _) => UpdatePreview();
        _cbCtrl.Unchecked += (_, _) => UpdatePreview();
        _cbAlt.Checked += (_, _) => UpdatePreview();
        _cbAlt.Unchecked += (_, _) => UpdatePreview();
        _cbShift.Checked += (_, _) => UpdatePreview();
        _cbShift.Unchecked += (_, _) => UpdatePreview();
        // 捕获挂在窗口级：对话框一打开按键盘就能录，不需要用户先点一下文本框
        PreviewKeyDown += OnKeyDownCapture;
        // 兜底：中文输入法激活时字母键会被 IME 先吃掉（WPF 只收到 Key.ImeProcessed），
        // 单靠 KeyDown 会漏字，这里再挂一层文本输入事件把字母补回来。
        PreviewTextInput += OnTextInputCapture;
        // 从根上关掉本窗口的输入法：录制的是物理按键，不该被中文输入法改写。
        InputMethod.SetIsInputMethodEnabled(this, false);
        InputMethod.SetIsInputMethodEnabled(_keyBox, false);
        _keyBox.GotFocus += (_, _) => _keyBox.Text = string.IsNullOrEmpty(_keyName) ? "请按下主键" : _keyBox.Text;
        Loaded += (_, _) => _keyBox.Focus();

        ApplyCurrent(current);
    }

    private void ApplyCurrent(string current)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            UpdatePreview();
            return;
        }

        foreach (string part in current.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    _cbCtrl.IsChecked = true;
                    break;
                case "ALT":
                    _cbAlt.IsChecked = true;
                    break;
                case "SHIFT":
                    _cbShift.IsChecked = true;
                    break;
                case "WIN":
                case "WINDOWS":
                    // 新版不再支持 Win 组合：Win 系组合多为系统保留，注册容易失败
                    _hadWin = true;
                    break;
                default:
                    _keyName = part.ToUpperInvariant();
                    break;
            }
        }

        _keyBox.Text = string.IsNullOrEmpty(_keyName) ? "点击此处后按下主键" : _keyName;

        if (_hadWin)
        {
            _preview.Text = $"原快捷键「{current}」含 Win 键，已不再支持，请重新按一次组合键";
            return;
        }

        UpdatePreview();
    }

    /// <summary>取真实按键：中文输入法下字母键会以 ImeProcessed 形式送达，真实键在 ImeProcessedKey 里。</summary>
    private static Key ResolveKey(KeyEventArgs e)
    {
        Key key = e.Key;

        if (key == Key.ImeProcessed)
        {
            key = e.ImeProcessedKey;
        }
        else if (key == Key.DeadCharProcessed)
        {
            key = e.DeadCharProcessedKey;
        }

        if (key == Key.System)
        {
            key = e.SystemKey;
        }

        return key;
    }

    private void OnKeyDownCapture(object sender, KeyEventArgs e)
    {
        Key key = ResolveKey(e);

        // 按下修饰键本身：自动勾选对应复选框，用户能直观看到当前组合
        switch (key)
        {
            case Key.LeftCtrl or Key.RightCtrl:
                _cbCtrl.IsChecked = true;
                e.Handled = true;
                return;
            case Key.LeftAlt or Key.RightAlt:
                _cbAlt.IsChecked = true;
                e.Handled = true;
                return;
            case Key.LeftShift or Key.RightShift:
                _cbShift.IsChecked = true;
                e.Handled = true;
                return;
            case Key.LWin or Key.RWin:
                // 不再支持 Win 组合，同时吞掉按键，避免弹出开始菜单打断录制
                e.Handled = true;
                return;
        }

        // 一个修饰键都没勾选时按 Esc，视为取消设置
        if (key == Key.Escape
            && _cbCtrl.IsChecked != true && _cbAlt.IsChecked != true
            && _cbShift.IsChecked != true)
        {
            DialogResult = false;
            return;
        }

        string name = KeyToName(key);
        if (name.Length == 0)
        {
            e.Handled = true;
            return;
        }

        _keyName = name;
        _keyBox.Text = name;
        e.Handled = true;
        UpdatePreview();
    }

    /// <summary>输入法吞掉字母键时的兜底：用产生的字符反推主键。</summary>
    private void OnTextInputCapture(object sender, TextCompositionEventArgs e)
    {
        foreach (char ch in e.Text)
        {
            string? name = CharToKeyName(ch);
            if (name is null)
            {
                continue;
            }

            _keyName = name;
            _keyBox.Text = name;
            e.Handled = true;
            UpdatePreview();
            return;
        }
    }

    private static string? CharToKeyName(char ch)
    {
        if (ch is >= 'a' and <= 'z')
        {
            return char.ToUpperInvariant(ch).ToString();
        }

        if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
        {
            return ch.ToString();
        }

        return ch switch
        {
            '`' or '~' => "`",
            '-' or '_' => "-",
            '=' or '+' => "=",
            '[' or '{' => "[",
            ']' or '}' => "]",
            '\\' or '|' => "\\",
            ';' or ':' => ";",
            '\'' or '"' => "'",
            ',' or '<' => ",",
            '.' or '>' => ".",
            '/' or '?' => "/",
            ' ' => "Space",
            _ => null
        };
    }

    /// <summary>是否属于“打字键”（字母、数字、符号、空格）：单独当全局热键会污染整个系统的输入。</summary>
    private static bool IsTypingKey(string name) => name.Length == 1 || name == "Space";

    private void UpdatePreview()
    {
        var parts = new List<string>();
        if (_cbCtrl.IsChecked == true) parts.Add("Ctrl");
        if (_cbAlt.IsChecked == true) parts.Add("Alt");
        if (_cbShift.IsChecked == true) parts.Add("Shift");
        if (!string.IsNullOrEmpty(_keyName)) parts.Add(_keyName);

        if (parts.Count == 0)
        {
            _preview.Text = "（未设置）";
            return;
        }

        _preview.Text = string.Join(" + ", parts);

        if (parts.Count == 1 && IsTypingKey(_keyName))
        {
            _preview.Text += "　（字母/数字单键会吞掉全局输入，建议加 Ctrl / Alt / Shift）";
        }
    }

    private void Confirm()
    {
        var parts = new List<string>();
        if (_cbCtrl.IsChecked == true) parts.Add("Ctrl");
        if (_cbAlt.IsChecked == true) parts.Add("Alt");
        if (_cbShift.IsChecked == true) parts.Add("Shift");

        if (string.IsNullOrEmpty(_keyName))
        {
            MessageBox.Show("请先按下主键。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 字母 / 数字 / 符号这类“打字键”单独做全局热键，会把整个电脑上这个键吞掉，
        // 这里明确提醒一次，最终由用户自己决定。
        if (parts.Count == 0 && IsTypingKey(_keyName))
        {
            MessageBoxResult answer = MessageBox.Show(
                $"「{_keyName}」没有搭配任何修饰键。\n\n"
                + "这样设置后，只要本程序在运行，整个电脑上按这个键都会被热键接管（在别的程序里打字会没反应）。\n"
                + "建议改成 Ctrl / Alt / Shift 组合。确定仍要这样设置吗？",
                "确认单独使用该键", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        parts.Add(_keyName);
        Result = string.Join("+", parts);
        DialogResult = true;
    }

    private static string KeyToName(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return key.ToString();
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((int)(key - Key.D0)).ToString();
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            return key.ToString();
        }

        return key switch
        {
            Key.OemTilde => "`",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemPipe => "\\",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Enter => "Enter",
            Key.Escape => "Esc",
            Key.Back => "Backspace",
            Key.Delete => "Delete",
            Key.Insert => "Insert",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            _ => string.Empty
        };
    }
}
