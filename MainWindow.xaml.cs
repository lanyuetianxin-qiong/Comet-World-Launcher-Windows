using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using CometLauncher.Jigsaw;
using CometLauncher.Models;
using CometLauncher.Services;
using CometLauncher.Services.Filter;
using CometWorld.JigsawPack;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using ShEllipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using ShPath = Microsoft.UI.Xaml.Shapes.Path;

namespace CometLauncher;

public sealed partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly VersionManager _versionManager;
    private readonly InstanceManager _instanceManager;
    private readonly VideoBackground _background;
    private readonly ImageBackground _bgImage;
    private readonly BackgroundMusic _bgMusic = new();

    /// <summary>
    /// 当前放的是「默认背景（内置 background.mp4）+ 默认配乐（background.mp3）」：
    /// 背景列表循环时按配乐完整播完一轮来切，而不是按 28 秒短片的播完来切。
    /// 仅对默认背景和默认音频生效，自定义背景 / 自定义音乐保持原逻辑。
    /// </summary>
    private bool _defaultBackgroundPairedWithDefaultMusic;

    /// <summary>当前背景是不是用户自己换的图（视频或图片，不是内置 background.mp4）</summary>
    private bool UsingCustomBackground =>
        !string.IsNullOrWhiteSpace(_settings.BackgroundVideo) && File.Exists(_settings.BackgroundVideo);

    /// <summary>自定义背景音乐（配置里有、磁盘上也还在才算数）</summary>
    private string CustomMusicPath =>
        !string.IsNullOrWhiteSpace(_settings.BackgroundMusic) && File.Exists(_settings.BackgroundMusic)
            ? _settings.BackgroundMusic
            : "";

    private bool HasCustomMusic => CustomMusicPath.Length > 0;

    /// <summary>
    /// 视频是否恒定静音：配了自定义音乐（声音全给音乐），或者在用内置视频（内置视频没音轨，声由配乐出）。
    /// 只有「自定义视频 + 没配自定义音乐」才让视频自己出声。
    /// </summary>
    private bool VideoAlwaysMuted => HasCustomMusic || !UsingCustomBackground;

    private readonly ModrinthService _modrinth = new();
    private readonly CurseForgeService _curseforge;
    private readonly ModLoaderInstaller _loaderInstaller;
    private readonly ModpackInstaller _packInstaller;
    private readonly OptiFineService _optiFine = new();
    private readonly FileDownloader _downloader = new();

    /// <summary>远程版本清单缓存</summary>
    private VersionManifest _manifest = new();
    private List<ManifestVersion> _remoteVersions = new();

    /// <summary>XAML 初始化期间挡住控件的初始选择事件</summary>
    private bool _uiReady;

    private List<JavaInfo> _javaList = new();
    private JavaInfo? _java;
    private bool _fillingJavaCombo;   // 正在回填 Java 下拉框，此时 SelectionChanged 不回写配置

    /// <summary>当前生效的账户（离线或微软），启动游戏时用它填充认证参数</summary>
    private AccountInfo _account = new();

    private bool _settingsLoaded;   // 设置页初始化完成前不触发保存
    private long _deactivatedAt;    // 最近一次失去激活的时间（TickCount64），用来区分「点任务栏收起」和「点任务栏还原」

    /// <summary>正在回填「菜单样式」下拉框，此时不弹确认框</summary>
    private bool _syncingMenuStyle;

    /// <summary>正在回填内存控件，此时不回写配置</summary>
    private bool _syncingMemory;

    /// <summary>进度只进不退：回调乱序或换阶段时进度条不会往回跳</summary>
    private sealed class ProgressFloor
    {
        private double _value = -1;

        public bool TryAdvance(double value)
        {
            if (value <= _value) return false;
            _value = value;
            return true;
        }

        public void Reset() => _value = -1;
    }

    private readonly ProgressFloor _gameFloor = new();
    private readonly ProgressFloor _modFloor = new();
    private readonly ProgressFloor _packFloor = new();
    private readonly ProgressFloor _launchFloor = new();

    private CancellationTokenSource? _cts;
    private bool _isPreparing;                 // 正在准备/启动
    private bool _userStoppedGame;             // 本次退出是 Log Out 强杀，不报闪退

    /// <summary>11 月 6 日（不限年份）：SAO 事件日，首页 Log Out 按钮失灵</summary>
    private static bool IsSaoEventDay => DateTime.Now.Month == 11 && DateTime.Now.Day == 6;
    private readonly List<int> _gamePids = new();   // 本启动器拉起的 java 进程

    // 启动过场动画窗口（Assets/videos/link-start.mp4）
    private SplashWindow? _splashWindow;
    private bool _splashPlaying;
    private Task? _splashTask;
    private int _launchIntroToken;              // 每次启动演出一个代号，出错收掉后还没走到开过场的那一拍直接作废
    private TaskCompletionSource? _launchSoundDone;   // 启动音效「剩 2ms」的完成源，出错时要提前放行

    // 游戏窗口监视器：加载窗与游戏窗口抢前台
    private GameWindowWatcher? _gameWindowWatcher;

    private readonly DispatcherTimer _hardwareTimer;
    private readonly DispatcherTimer _greetingTimer;
    private readonly DispatcherTimer _logoTimer;

    // Logo 悬停旋转：角速度从 0 平滑加到正常速度，移开后再平滑减到 0；累计角度保留不归零
    private const double LogoMaxSpeed = 10.0;      // 正常转速（度 / 16ms 帧）
    private const double LogoAccel = 0.2;          // 每帧加速量（约 0.4 秒到正常速度）
    private const double LogoDecel = 0.14;         // 每帧减速量（约 0.6 秒停稳）
    private bool _logoHovered;
    private bool _logoHoldUpright;                 // 右键回正后保持竖直，等鼠标离开 Logo 再恢复悬停旋转
    private double _logoAngle;                     // 累计旋转角度（只在画面显示时取模，记录值不重置）
    private double _logoVelocity;                  // 当前角速度（度 / 16ms 帧）
    private long _logoLastTick;

    private string _currentPage = "home";
    private BackdropColorPicker? _backdropPicker;
    private bool _backdropLogged;
    // SAO 菜单状态：占用百分比与开关标记
    private int _cpuPercent;
    private int _memPercent;
    private bool _saoOpen;
    private double _lastPointerX = 400;   // 最后一次鼠标位置：菜单弹在鼠标旁边
    private double _lastPointerY = 300;
    private bool _menuOpen;               // 旧侧滑菜单的状态（当前停用，代码保留）
    private DateTime _pointerDownAt;      // 按下左键的时刻：判断「下滑」是否在时间窗内
    private long _lastProgressTick;

    // 任务代号：任务开始时 +1，回调里比对，丢弃过期回调
    private int _modTaskToken;
    private int _gameTaskToken;
    private int _launchTaskToken;
    private int _packTaskToken;
    private Point _pointerDownPos;
    private bool _pointerDownValid;      // 只有真实按下过，才允许判定右滑手势
    private DateTime _edgeSince;         // 指针进入左边缘热区的时刻
    private DispatcherTimer? _edgeOpenTimer;   // 贴边停留计时，到点直接开菜单
    private Window? _logWindow;
    private HotkeyHook? _hotkeyHook;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _smoothScrollWatch;
    private int _smoothScrollIdle;   // 连续几轮没扫到新 ScrollViewer，归零判断用

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        ApplyNetworkSettings();   // 代理 / 模组镜像要在任何下载开始之前生效
        _versionManager = new VersionManager(_settings);
        _instanceManager = new InstanceManager(_settings);
        _background = new VideoBackground(BackgroundHost);
        _bgImage = new ImageBackground(BackgroundHost);
        // 列表循环：非循环模式下播完回到 UI 线程切列表下一项（事件来自播放器后台线程）
        _background.MediaEnded += () => DispatcherQueue.TryEnqueue(OnBackgroundVideoEnded);
        _bgMusic.TrackCompleted += () => DispatcherQueue.TryEnqueue(OnBackgroundMusicTrackCompleted);
        _curseforge = new CurseForgeService(_settings);
        _loaderInstaller = new ModLoaderInstaller(_settings);
        _packInstaller = new ModpackInstaller(_settings, _versionManager, _loaderInstaller, _curseforge);

        ConfigureWindow();
        ApplyTheme();
        _ = LoadPackImagesAsync();   // 界面上的图片都从 Assets.pak 里取

        // 问候语每分钟刷新一次
        _greetingTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _greetingTimer.Tick += (_, _) => UpdateGreeting();
        UpdateGreeting();
        _greetingTimer.Start();

        // 硬件占用每秒刷新
        _hardwareTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _hardwareTimer.Tick += (_, _) => UpdateUsages();
        _hardwareTimer.Start();

        // Logo 悬停旋转：定时器逐帧按当前角速度推进，速度由 TickLogoRotation 平滑加 / 减速
        _logoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _logoTimer.Tick += (_, _) => TickLogoRotation();

        // 浮层面板挂到内容区顶层
        if (HomePanel.Parent is Grid contentHost)
        {
            HomePanel.Children.Remove(HexLayer);
            contentHost.Children.Add(HexLayer);
        }

        BuildHexNodes();            // 六边形的六个外围节点（中心那个是 XAML 里的开始游戏按钮）
        ShowPanel("home");
        InitHomeWidgets();
        MenuPanel.Visibility = Visibility.Collapsed;   // 菜单默认隐藏，鼠标移到左边缘才滑出

        // 窗口激活时把焦点拉回界面
        Activated += (_, args) =>
        {
            var active = args.WindowActivationState != WindowActivationState.Deactivated;

            // 背景音随窗口聚焦状态播放（视频与配乐同步）
            _background.SetWindowActive(active);
            _bgMusic.SetWindowActive(active);

            if (!active)
            {
                _deactivatedAt = Environment.TickCount64;

                // 最小化（不是单纯失焦）时把背景视频停掉：这时没人看得见，继续解码白占显存和内存
                if (Win32.IsMinimized(WinRT.Interop.WindowNative.GetWindowHandle(this)))
                    _background.SetPaused(true);

                return;
            }

            // 回到前台：背景视频接着放
            _background.SetPaused(false);

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // 刚收起时跳过还原
            var justMinimized = Environment.TickCount64 - _deactivatedAt < 400;

            // 点任务栏图标还原时补一次还原并抢前台
            if (!justMinimized && Win32.IsMinimized(hwnd))
            {
                Win32.Restore(hwnd);
                Win32.BringToFront(hwnd);
                Log("检测到「已激活但仍是最小化」，已补做还原。");   // 真出问题时 F3 日志里能看到
            }

            // 焦点推后一拍再抢，避开系统还原流程
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!Win32.IsMinimized(hwnd))
                    FocusSink.Focus(FocusState.Programmatic);
            });
        };

        // 低层键盘钩子：窗口在前台时 F3 也能打开日志窗口
        _hotkeyHook = new HotkeyHook(
            () => HotkeyHook.IsForeground(WinRT.Interop.WindowNative.GetWindowHandle(this))
                  || (_logWindow != null && HotkeyHook.IsForeground(WinRT.Interop.WindowNative.GetWindowHandle(_logWindow))),
            () => DispatcherQueue.TryEnqueue(OpenLogWindow));
        Closed += OnWindowClosed;

        // 登录提示有内容时才占位置
        MsLoginHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            MsLoginHint.Visibility = string.IsNullOrWhiteSpace(MsLoginHint.Text)
                ? Visibility.Collapsed
                : Visibility.Visible);

        // 下载页：左侧分类圆列 / 六边形功能菜单
        DlSidebar.Selected += tag => SelectDownloadCategory(tag);

        // 设置页：左侧分类圆列（与下载页同款）
        SettingsSidebar.Selected += tag => ShowSettingsPane(tag);

        _uiReady = true;

        // 版本列表兜底：只要「游戏」面板露出来而还没数据，就自己去拉一次
        // （不管从哪条路径进来的 —— 导航、六边形、插件接管，都不会再停在空列表上）
        DlGamePanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (DlGamePanel.Visibility == Visibility.Visible) _ = ShowVersionsAsync();
        });

        // handledEventsToo = true 注册指针事件
        RootGrid.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(RootGrid_PointerPressed), true);
        RootGrid.AddHandler(UIElement.PointerMovedEvent,
            new PointerEventHandler(RootGrid_PointerMoved), true);
        RootGrid.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler(RootGrid_PointerReleased), true);

        // 启动就按屏幕工作区尺寸创建并最大化，避免「先白色小窗、再拉大」的跳变
        try
        {
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            AppWindow.Resize(new SizeInt32(area.WorkArea.Width, area.WorkArea.Height));

            if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.IsMaximizable)
                presenter.Maximize();
        }
        catch
        {
            try { AppWindow.ResizeClient(new SizeInt32(1180, 720)); } catch { }
        }

        RootGrid.Loaded += (_, _) =>
        {
            StartLaunchRingAnimation();   // 元素进入可视化树后再启动动画，避免 Storyboard 空跑

            // 窗口尺寸已经在构造函数里按工作区设好并最大化，这里不再改尺寸

            LoadHardwareInfo();
            UpdateUsages();
            SetupBackground();
            RefreshInstances();
            _gameUiReady = true;   // 界面就绪后再允许版本 / 加载器下拉的联动

            // Java / 设置页这些不在首屏的重活排到下一帧：先把窗口画出来，再回填这些控件
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshJava();
                InitSettingsUi();
            });

            // 预热菜单音效：延迟到界面稳定后再建播放器，避免第一次开菜单时卡一下
            var warm = DispatcherQueue.CreateTimer();
            warm.Interval = TimeSpan.FromMilliseconds(1200);
            warm.IsRepeating = false;
            warm.Tick += (_, _) =>
            {
                if (UseSaoMenu)
                    SaoSound.WarmUp(SaoSound.Kind.Open, SaoSound.Kind.Close, SaoSound.Kind.Sub, SaoSound.Kind.Select);
                else
                    SaoSound.WarmUp(SaoSound.Kind.MenuOpen, SaoSound.Kind.MenuClose, SaoSound.Kind.Select);
            };
            warm.Start();

            // 后台预取版本列表：界面稳下来后静默拉一次，等用户点进「游戏」分类时列表已经在，
            // 不用再手点刷新；万一这次失败，进页面时 EnsureManifestAsync 会再拉一遍
            var prefetch = DispatcherQueue.CreateTimer();
            prefetch.Interval = TimeSpan.FromMilliseconds(2500);
            prefetch.IsRepeating = false;
            prefetch.Tick += (_, _) =>
            {
                if (_remoteVersions.Count == 0) _ = LoadManifestAsync(silent: true);
            };
            prefetch.Start();

            // 给所有 Card 卡片挂点触反馈
            GlassRuntime.Attach(RootGrid);

            // 滚动列表平滑滚动：起表扫描整棵树，把列表内部懒创建的 ScrollViewer 接管过来
            StartSmoothScrollWatch();

            RefreshAccount();

            // 彗星账户：读本地会话并走一次 me，后台改名 / 换皮肤下次启动就生效
            _ = RestoreCometAccountAsync();

            // Jigsaw 插件系统：界面就绪后加载 JigsawAPI 目录（--no-plugins 或按住 Shift 跳过）
            if (PluginsDisabledByUser())
            {
                Log("安全模式：已跳过插件加载（--no-plugins 或按住 Shift 启动）");
            }
            else
            {
                // 有插件注册 / 注销菜单样式时，把设置页下拉重建一次
                JigsawHost.Instance.MenuStylesChanged += () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (_settingsLoaded) SyncMenuStyleCombo();
                });

                JigsawHost.Instance.Start(this, RootGrid, _shell ??= BuildShell(), _settings,
                    tag =>
                    {
                        if (!PageTags.Contains(tag) && !JigsawHost.Instance.HasPage(tag)) return false;
                        ShowPanel(tag);
                        return true;
                    },
                    _currentPage);
            }

            // 启动时不再弹「没有账户」：留到用户点「Link Start」时再提示并跳账户页
            FocusSink.Focus(FocusState.Programmatic);
            _ = RefreshMicrosoftTokenIfNeededAsync();

            // 背景取色：按钮流光跟随背景主色
            _backdropPicker = new BackdropColorPicker(
                WinRT.Interop.WindowNative.GetWindowHandle(this), ApplyBackdropColor, Log);

            // 把 SAO 菜单的动作接到主窗口功能上
            SaoMenuHost.Navigate += tag =>
            {
                // 设置菜单里的分类子项：__settings__<pane>
                const string settingsPrefix = "__settings__";
                // 下载菜单里的分类子项：__dl__<分类>
                const string downloadPrefix = "__dl__";
                if (tag.StartsWith(settingsPrefix, StringComparison.Ordinal))
                {
                    var pane = tag[settingsPrefix.Length..];
                    ShowPanel("settings");
                    ShowSettingsPane(pane);
                    Log("菜单：切换到 设置 · " + SettingsPaneName(pane));
                }
                else if (tag.StartsWith(downloadPrefix, StringComparison.Ordinal))
                {
                    var category = tag[downloadPrefix.Length..];
                    ShowPanel("download");
                    SelectDownloadCategory(category);
                    Log("菜单：切换到 下载 · " + CategoryName(category));
                }
                else
                {
                    ShowPanel(tag);
                    Log("菜单：切换到 " + PageName(tag));
                }

                CloseSaoMenu();
            };
            // 菜单里点实例直接切换，不跳实例页；菜单留着，方便连着换
            SaoMenuHost.SwitchInstance += index => SwitchInstanceByIndex(index);
            // 菜单里点账户直接切换，不跳账户页；菜单留着，方便连着换
            SaoMenuHost.SwitchAccount += index => SelectAccount(index);
            SaoMenuHost.ToggleTheme += () => DarkMode_Click(this, new RoutedEventArgs());
            SaoMenuHost.RequestClose += CloseSaoMenu;
            // 圆列最上面的 Link Start：关掉菜单，直接走主页那套启动流程（含取消 / 关闭游戏的状态判断）
            SaoMenuHost.LinkStart += () =>
            {
                CloseSaoMenu();
                Log("菜单：Link Start 启动游戏");
                Launch_Click(this, new RoutedEventArgs());
            };

            // 电源子菜单：Log Out / Link Start、关闭系统、重启系统、关闭启动器
            SaoMenuHost.PowerAction += kind =>
            {
                switch (kind)
                {
                    case "game":
                        CloseSaoMenu();
                        if (_gamePids.Count > 0)
                        {
                            CloseGame();
                            Log("菜单：Log Out，已强制关闭所有游戏实例。");
                        }
                        else
                        {
                            Log("菜单：Link Start 启动游戏。");
                            Launch_Click(this, new RoutedEventArgs());
                        }
                        break;

                    case "shutdown":
                        CloseSaoMenu();
                        Log("菜单：关闭 NERvGear（关机）。");
                        Process.Start("shutdown", "/s /t 0");
                        break;

                    case "restart":
                        CloseSaoMenu();
                        Log("菜单：重启 NERvGear（重启）。");
                        Process.Start("shutdown", "/r /t 0");
                        break;

                    case "quit":
                        Log("菜单：关闭 Comet World。");
                        Application.Current.Exit();
                        break;
                }
            };

        };
    }

    /// <summary>界面上的静态图（标题栏图标、左上角 logo、关于页三张）都从 Assets.pak 里解码，软件目录里没有散图</summary>
    private async Task LoadPackImagesAsync()
    {
        TitleBarIcon.Source = await AssetPack.ImageAsync("app.ico");
        LogoImage.Source = await AssetPack.ImageAsync("logo-icon.png");
        QiongImage.ImageSource = await AssetPack.ImageAsync("qiong.png");
        AboutAppIcon.Source = await AssetPack.ImageAsync("app.ico");
        StudioLogoImage.ImageSource = await AssetPack.ImageAsync("studio-logo.png");
    }

    // ===== 窗口与外观 =====
    private void ConfigureWindow()
    {
        Title = "Comet World";

        // 任务栏 / 窗口图标取资源包里的 app.ico（SetIcon 只吃文件路径，所以解一份到 %TEMP%）
        try
        {
            var iconPath = AssetPack.FilePath("app.ico");
            if (!string.IsNullOrEmpty(iconPath)) AppWindow.SetIcon(iconPath);
        }
        catch
        {
            // 设置图标失败时忽略
        }

        try
        {
            // 自绘标题栏，与启动器共用背景
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
        }
        catch
        {
            // 不支持自绘标题栏时用默认标题栏
        }

        try
        {
            if (MicaController.IsSupported())
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch
        {
            // 不支持时使用透明背景
        }
    }

    // ===== 全屏 =====
    /// <summary>当前是否处于「无边框假全屏」</summary>
    private bool _borderlessFullScreen;

    /// <summary>
    /// 最大化主窗口。必须走 OverlappedPresenter：Win32 的 ShowWindow(SW_MAXIMIZE) 只改 HWND 状态，
    /// WinUI 的 presenter 仍认为窗口是「还原」状态，切到别的程序再切回来就按还原尺寸重排，
    /// 表现出来就是「窗口自己变小了」。
    /// </summary>
    private void MaximizeWindow()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                if (!presenter.IsMaximizable) presenter.IsMaximizable = true;
                presenter.Maximize();
                return;
            }
        }
        catch
        {
            // 掉到下面的 Win32 兜底
        }

        try { Win32.Maximize(Hwnd); } catch { /* 忽略 */ }
    }



    /// <summary>铺满整块屏幕（去边框 / 标题栏 + 置顶）</summary>
    private void EnterFullScreen()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Restore();      // 必须先退出最大化，否则后面的尺寸设置会被系统忽略
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
            }

            var rect = Win32.GetMonitorRect(Hwnd);
            Win32.SetWindowRect(Hwnd, rect.Left, rect.Top,
                rect.Right - rect.Left, rect.Bottom - rect.Top);

            _borderlessFullScreen = true;

            // 把窗口提到任务栏之上
            Win32.SetTopMost(Hwnd, true);
        }
        catch
        {
            // 不支持无边框全屏时保持当前状态
        }
    }

    private void ExitFullScreen()
    {
        try { Win32.SetTopMost(Hwnd, false); } catch { /* 忽略 */ }

        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(true, true);
                presenter.IsResizable = true;
                presenter.IsMaximizable = true;
            }

            _borderlessFullScreen = false;
            MaximizeWindow();     // 收工后回到「最大化窗口」，有标题栏、能拖动
        }
        catch
        {
            // 切不回去就保持现状
        }
    }

    private bool IsFullScreen => _borderlessFullScreen;

    /// <summary>F11 在全屏 / 最大化窗口之间切换</summary>
    private void FullScreenHotkey_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_splashPlaying) return;      // 过场动画期间不给退

        if (IsFullScreen) ExitFullScreen();
        else EnterFullScreen();

        Log(IsFullScreen ? "已切换到全屏。" : "已退出全屏。");
    }

    private void ApplyTheme()
    {
        RootGrid.RequestedTheme = _settings.DarkMode ? ElementTheme.Dark : ElementTheme.Light;
        DarkModeGlyph.Glyph = _settings.DarkMode ? "\uE706" : "\uE708";   // 太阳 / 月亮

        // 玻璃罩染颜色跟随主题
        GlassRuntime.Apply(_settings.GlassMode, _settings.DarkMode);

        // 系统标题栏按钮颜色跟随主题
        try
        {
            var tb = AppWindow.TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            if (_settings.DarkMode)
            {
                tb.ButtonForegroundColor = Colors.White;
                tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
                tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
                tb.ButtonHoverForegroundColor = Colors.White;
                tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
                tb.ButtonPressedForegroundColor = Colors.White;
            }
            else
            {
                tb.ButtonForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x1E, 0x2A, 0x44);
                tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0x99, 0x1E, 0x2A, 0x44);
                tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x14, 0x1E, 0x2A, 0x44);
                tb.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x1E, 0x2A, 0x44);
                tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0x24, 0x1E, 0x2A, 0x44);
                tb.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x1E, 0x2A, 0x44);
            }
        }
        catch
        {
            // 不支持自定义标题栏按钮颜色时忽略
        }
    }

    private void DarkMode_Click(object sender, RoutedEventArgs e)
    {
        _settings.DarkMode = !_settings.DarkMode;
        _settings.Save();
        ApplyTheme();
        DarkModeBox.IsChecked = _settings.DarkMode;   // 设置页里的开关跟着一起变
        if (_settingsLoaded) RefreshAccountList();    // 账户行的颜色是按主题取的，换主题要重画
        Log(_settings.DarkMode ? "已切换到深色模式。" : "已切换到浅色模式。");
    }

    // ===== 动态背景 =====
    private void SetupBackground()
    {
        // 内置背景 / 配乐都从 Assets.pak 解到 %TEMP% 再播（软件目录里看不到这些文件）
        var builtinVideo = AssetPack.FilePath("videos/background.mp4") ?? "";
        var builtinMusic = AssetPack.FilePath("music/background.mp3");

        // 设置里指定了别的背景（视频或图片）时覆盖内置视频
        var custom = UsingCustomBackground;
        var path = custom ? _settings.BackgroundVideo : builtinVideo;
        var volume = _settings.BackgroundVolume / 100.0;

        // 音乐列表循环开启时播完一轮不自动重播，由 TrackCompleted 接管切下一首
        _bgMusic.SetLooping(!_settings.BackgroundMusicLoopList);

        // 音乐源：用户自己选的优先，没选就用内置 background.mp3
        var musicIsCustom = HasCustomMusic;
        var music = musicIsCustom ? CustomMusicPath : builtinMusic;
        var musicName = musicIsCustom ? Path.GetFileName(music) : "background.mp3";

        // 图片背景本身没声音；配了自定义音乐就放音乐，否则彻底安静、静音开关收起来
        if (custom && IsImageBackground(path))
        {
            _defaultBackgroundPairedWithDefaultMusic = false;
            _background.Detach();

            if (!musicIsCustom)
            {
                _bgMusic.Stop();
                UpdateBackgroundAudioUi(true);
            }
            else
            {
                UpdateBackgroundAudioUi(false);
                _bgMusic.SetVolume(volume);
                _bgMusic.SetMuted(_settings.BackgroundMuted);
                _bgMusic.Play(music);
            }

            if (_bgImage.SetImage(path))
                Log("已启用图片背景：" + Path.GetFileName(path) + (musicIsCustom ? $"，配乐 {musicName}" : ""));
            else
                Log("图片背景加载失败，使用渐变背景：" + Path.GetFileName(path));

            return;
        }

        _bgImage.Detach();
        UpdateBackgroundAudioUi(false);

        // 视频静音规则见 VideoAlwaysMuted：有自定义音乐就一律静音，声音交给音乐
        var videoMuted = VideoAlwaysMuted;
        _background.SetVolume(videoMuted ? 0 : volume);
        _background.SetMuted(videoMuted || _settings.BackgroundMuted);

        var playing = _background.SetVideo(path);

        // 默认背景是 28 秒循环短片，默认配乐 background.mp3 却有三十分钟：
        // 列表循环时若按短片播完就切，配乐还没放完背景就被换走，观感像默认背景没播完。
        // 仅「默认背景 + 默认配乐」时让短片自己循环，等配乐完整播完一轮再由 OnBackgroundMusicTrackCompleted 切到下一个背景；
        // 自定义背景 / 自定义音乐保持原来的按视频播完切换。
        _defaultBackgroundPairedWithDefaultMusic = !custom && !musicIsCustom && playing && File.Exists(music);
        _background.SetLooping(!_settings.BackgroundVideoLoopList || _defaultBackgroundPairedWithDefaultMusic);

        if (!playing)
            Log("未找到内置动态背景 Assets/videos/background.mp4，使用渐变背景。");
        else if (_settings.BackgroundMuted)
            Log("已启用动态背景：" + Path.GetFileName(path) + "（静音）");
        else if (videoMuted)
            Log("已启用动态背景：" + Path.GetFileName(path) + $"，视频原声已静音，配乐 {musicName}");
        else
            Log("已启用动态背景：" + Path.GetFileName(path) + $"（视频自带声音，音量 {_settings.BackgroundVolume}%）");

        // 自定义音乐跟着背景一直放（视频没起来也有声）；
        // 内置配乐只在「内置视频 + 播放成功」时放，自定义视频没配音乐时保持安静
        if (!musicIsCustom && (custom || !playing))
        {
            _bgMusic.Stop();
            return;
        }

        _bgMusic.SetVolume(volume);
        _bgMusic.SetMuted(_settings.BackgroundMuted);
        _bgMusic.Play(music);
    }

    /// <summary>当前背景完全没有声音（图片背景且没配音乐）时，静音开关就没意义，收起来</summary>
    private void UpdateBackgroundAudioUi(bool noSoundAtAll)
    {
        if (BgMuteBox == null) return;
        BgMuteBox.Visibility = noSoundAtAll ? Visibility.Collapsed : Visibility.Visible;
    }

    // ===== 自定义背景（图片 / 视频） =====

    /// <summary>正在回填背景列表，此时不切换背景</summary>
    private bool _syncingBackgroundVideo;

    /// <summary>背景目录（图片和视频共用这一个）：软件目录下的 videos，丢进来就能被列表认出来</summary>
    private static string BackgroundVideoDir => Path.Combine(AppContext.BaseDirectory, "videos");

    /// <summary>自定义背景音乐目录：选进来的音频复制到这里，删掉软件目录也不会弄丢用户原文件</summary>
    private static string MusicDir => Path.Combine(AppContext.BaseDirectory, "music");

    private static readonly string[] BackgroundVideoExtensions =
        { ".mp4", ".mkv", ".mov", ".webm", ".wmv", ".avi", ".m4v" };

    /// <summary>能当背景的图片格式（跟着 Windows 自带的解码器走）</summary>
    private static readonly string[] BackgroundImageExtensions =
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };

    /// <summary>能当背景音乐的音频格式（MediaPlayer 自带解码器覆盖的范围）</summary>
    private static readonly string[] BackgroundMusicExtensions =
        { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".wma" };

    private static readonly string[] BackgroundMediaExtensions =
        BackgroundVideoExtensions.Concat(BackgroundImageExtensions).ToArray();

    /// <summary>这个背景文件是静态图片（而不是视频）</summary>
    private static bool IsImageBackground(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        BackgroundImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>只扫背景目录里的图片和视频（内置 background.mp4 不在这目录里，天然排除）</summary>
    private static List<string> FindBackgroundMedia()
    {
        var list = new List<string>();
        var builtin = AssetPack.FilePath("videos/background.mp4") ?? "";

        try
        {
            if (Directory.Exists(BackgroundVideoDir))
            {
                foreach (var file in Directory.EnumerateFiles(BackgroundVideoDir))
                {
                    if (!BackgroundMediaExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                        continue;
                    if (string.Equals(file, builtin, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(file);
                }
            }
        }
        catch
        {
            // 目录没权限就跳过，别为换个背景把设置页拖垮
        }

        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    /// <summary>把找到的视频列到设置页：第一项固定是内置背景，其余点一下立刻切换</summary>
    private void RefreshBackgroundVideoList()
    {
        if (BgVideoListBox == null) return;

        var videos = FindBackgroundMedia();
        var current = _settings.BackgroundVideo;

        // 上次选的文件被删了：把配置清干净，别留个指向空文件的死路
        if (current.Length > 0 && !File.Exists(current))
        {
            current = "";
            _settings.BackgroundVideo = "";
            _settings.Save();
        }

        _syncingBackgroundVideo = true;
        try
        {
            BgVideoListBox.Items.Clear();

            var builtin = new ListBoxItem { Content = "内置背景（默认）", Tag = "" };
            BgVideoListBox.Items.Add(builtin);      // 第一项永远在，换回默认不用手动清路径

            ListBoxItem? selected = builtin;

            foreach (var file in videos)
            {
                var item = new ListBoxItem { Content = BuildVideoRow(file), Tag = file };
                BgVideoListBox.Items.Add(item);

                if (string.Equals(file, current, StringComparison.OrdinalIgnoreCase)) selected = item;
            }

            BgVideoListBox.SelectedItem = selected;
        }
        finally
        {
            _syncingBackgroundVideo = false;
        }

        // 列表刷完顺手同步静音开关的显隐（图片背景且没配音乐才算完全没声音）
        UpdateBackgroundAudioUi(IsImageBackground(_settings.BackgroundVideo) && !HasCustomMusic);
    }

    private static string VideoSizeText(string path)
    {
        try { return PickerHelper.FormatSize(new FileInfo(path).Length); }
        catch { return ""; }        // 列表刷出来之后文件被删了也不至于显示个尺寸异常
    }

    /// <summary>列表行：文件名 + 大小 + 删除按钮（内置背景那行不建行，没有删除入口）</summary>
    private FrameworkElement BuildVideoRow(string file)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = Path.GetFileNameWithoutExtension(file) + "    " + VideoSizeText(file),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var delete = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            Tag = file,
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(15),
            VerticalAlignment = VerticalAlignment.Center
        };

        if (Application.Current.Resources.TryGetValue("GhostButton", out var style) && style is Style ghost)
            delete.Style = ghost;

        // 点删除时别让 ListBox 顺手选中这一行，否则会先切到马上要删的视频再切回来
        delete.PointerPressed += (_, e) => e.Handled = true;
        delete.Click += BgVideoDelete_Click;
        ToolTipService.SetToolTip(delete, "删除这个背景（文件一起删掉）");

        Grid.SetColumn(delete, 1);
        row.Children.Add(label);
        row.Children.Add(delete);
        return row;
    }

    /// <summary>添加背景：选图片或视频 → 复制进软件目录的 videos → 列表刷新并直接切过去</summary>
    private async void BgVideoAdd_Click(object sender, RoutedEventArgs e)
    {
        Log("添加背景：打开文件选择框…");

        // 走 Win32 的 comdlg32：WinRT 的 FileOpenPicker 在非打包/提权环境下经常直接失败
        var path = PickerHelper.PickFileWin32(Hwnd, "选择背景图片或视频",
            "图片和视频\0*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff;*.mp4;*.mkv;*.mov;*.webm;*.wmv;*.avi;*.m4v\0" +
            "图片文件\0*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff\0" +
            "视频文件\0*.mp4;*.mkv;*.mov;*.webm;*.wmv;*.avi;*.m4v\0" +
            "所有文件\0*.*\0");

        if (string.IsNullOrWhiteSpace(path))
        {
            Log("添加背景：没有选择文件。");

            // 选择器自己报错时直接弹出来，别让用户只看到「点了没反应」
            if (PickerHelper.LastError is { Length: > 0 } error)
                await ShowMessageAsync("打开文件选择框失败：" + error);

            return;
        }

        Log("添加背景：已选中 " + path);

        try
        {
            // 已经是 videos 里的文件就不用再复制一份
            var target = path;
            if (!string.Equals(Path.GetDirectoryName(path), BackgroundVideoDir, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(BackgroundVideoDir);
                target = UniqueFileTarget(Path.Combine(BackgroundVideoDir, Path.GetFileName(path)));
                File.Copy(path, target);
            }

            _settings.BackgroundVideo = target;
            _settings.Save();

            RefreshBackgroundVideoList();
            SetupBackground();
            Log((IsImageBackground(target) ? "已添加并切换到图片背景：" : "已添加并切换到背景视频：")
                + Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            Log("添加背景失败：" + ex.Message);
            await ShowMessageAsync("添加失败：" + ex.Message);
        }
    }

    /// <summary>同名文件已存在时加 (1)、(2)，不覆盖用户原来的文件</summary>
    private static string UniqueFileTarget(string target)
    {
        if (!File.Exists(target)) return target;

        var dir = Path.GetDirectoryName(target) ?? "";
        var name = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);

        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(dir, $"{name} ({Guid.NewGuid():N}){ext}");
    }

    // ===== 自定义背景音乐（和自定义背景同一套列表交互） =====

    /// <summary>正在回填音乐列表，此时不切换音乐</summary>
    private bool _syncingBackgroundMusic;

    /// <summary>只扫 music 目录里的音频（内置 background.mp3 在临时目录，天然排除）</summary>
    private static List<string> FindMusicFiles()
    {
        var list = new List<string>();

        try
        {
            if (Directory.Exists(MusicDir))
            {
                foreach (var file in Directory.EnumerateFiles(MusicDir))
                {
                    if (!BackgroundMusicExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                        continue;
                    list.Add(file);
                }
            }
        }
        catch
        {
            // 目录被占用 / 无权限时按空列表处理
        }

        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    /// <summary>把找到的音乐列到设置页：第一项固定是内置配乐，其余点一下立刻切换</summary>
    private void RefreshBackgroundMusicList()
    {
        if (BgMusicListBox == null) return;

        var tracks = FindMusicFiles();
        var current = _settings.BackgroundMusic;

        // 上次选的文件被删了：把配置清干净，别留个指向空文件的死路
        if (current.Length > 0 && !File.Exists(current))
        {
            current = "";
            _settings.BackgroundMusic = "";
            _settings.Save();
        }

        _syncingBackgroundMusic = true;
        try
        {
            BgMusicListBox.Items.Clear();

            var builtin = new ListBoxItem { Content = "默认", Tag = "" };
            BgMusicListBox.Items.Add(builtin);      // 第一项永远在，换回默认不用手动清路径

            ListBoxItem? selected = builtin;

            foreach (var file in tracks)
            {
                var item = new ListBoxItem { Content = BuildMusicRow(file), Tag = file };
                BgMusicListBox.Items.Add(item);

                if (string.Equals(file, current, StringComparison.OrdinalIgnoreCase)) selected = item;
            }

            BgMusicListBox.SelectedItem = selected;
        }
        finally
        {
            _syncingBackgroundMusic = false;
        }

        UpdateBackgroundAudioUi(IsImageBackground(_settings.BackgroundVideo) && !HasCustomMusic);
    }

    /// <summary>音乐列表行：文件名 + 大小 + 删除按钮（内置音乐那行没有删除入口）</summary>
    private FrameworkElement BuildMusicRow(string file)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = Path.GetFileNameWithoutExtension(file) + "    " + VideoSizeText(file),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var delete = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            Tag = file,
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(15),
            VerticalAlignment = VerticalAlignment.Center
        };

        if (Application.Current.Resources.TryGetValue("GhostButton", out var style) && style is Style ghost)
            delete.Style = ghost;

        // 点删除时别让列表顺手选中这一行，否则会先切到马上要删的音乐再切回来
        delete.PointerPressed += (_, e) => e.Handled = true;
        delete.Click += BgMusicDelete_Click;
        ToolTipService.SetToolTip(delete, "删除这首音乐（文件一起删掉）");

        Grid.SetColumn(delete, 1);
        row.Children.Add(label);
        row.Children.Add(delete);
        return row;
    }

    /// <summary>添加音乐：选音频 → 复制进软件目录的 music → 列表刷新并直接切过去</summary>
    private async void BgMusicAdd_Click(object sender, RoutedEventArgs e)
    {
        var path = PickerHelper.PickFileWin32(Hwnd, "选择背景音乐",
            "音频文件\0*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.wma\0所有文件\0*.*\0");

        if (string.IsNullOrWhiteSpace(path))
        {
            if (PickerHelper.LastError is { Length: > 0 } error)
                await ShowMessageAsync("打开文件选择框失败：" + error);
            return;
        }

        try
        {
            // 已经是 music 目录里的文件就不用再复制一份
            var target = path;
            if (!string.Equals(Path.GetDirectoryName(path), MusicDir, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(MusicDir);
                target = UniqueFileTarget(Path.Combine(MusicDir, Path.GetFileName(path)));
                File.Copy(path, target);
            }

            _settings.BackgroundMusic = target;
            _settings.Save();

            RefreshBackgroundMusicList();
            SetupBackground();
            Log("已添加并切换背景音乐：" + Path.GetFileName(target) + "（视频原声已静音）");
        }
        catch (Exception ex)
        {
            Log("添加背景音乐失败：" + ex.Message);
            await ShowMessageAsync("添加失败：" + ex.Message);
        }
    }

    private void BgMusicRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshBackgroundMusicList();
        Log($"已刷新音乐列表（{FindMusicFiles().Count} 首）。");
    }

    /// <summary>点列表里的音乐：立刻切换并记住，第一项是内置配乐</summary>
    private void BgMusic_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingBackgroundMusic || !_settingsLoaded) return;
        if (BgMusicListBox.SelectedItem is not ListBoxItem { Tag: string path }) return;
        if (string.Equals(path, _settings.BackgroundMusic, StringComparison.OrdinalIgnoreCase)) return;

        _settings.BackgroundMusic = path;
        _settings.Save();

        SetupBackground();
        Log(path.Length == 0
            ? "背景音乐已切回内置 background.mp3。"
            : "背景音乐已切换：" + Path.GetFileName(path) + "（视频原声静音）");
    }

    /// <summary>删除某首自定义音乐（内置音乐没有删除入口，走不到这里）</summary>
    private async void BgMusicDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;

        var name = Path.GetFileName(path);
        var ok = await ConfirmAsync("删除背景音乐", $"确定删除「{name}」吗？", "删除");
        if (!ok) return;

        // 正在放的就是它：先切回内置音乐，把播放器手里的文件句柄放开再删
        if (string.Equals(_settings.BackgroundMusic, path, StringComparison.OrdinalIgnoreCase))
        {
            _settings.BackgroundMusic = "";
            _settings.Save();
            SetupBackground();
        }

        try
        {
            for (var attempt = 0; attempt < 5 && File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    await Task.Delay(150);   // 播放器刚放手，稍等再试
                }
            }

            Log("已删除背景音乐：" + name);
        }
        catch (Exception ex)
        {
            Log("删除背景音乐失败：" + ex.Message);
            await ShowMessageAsync("删除失败：" + ex.Message);
        }

        RefreshBackgroundMusicList();
    }

    /// <summary>删除某个自定义背景（内置背景没有删除入口，走不到这里）</summary>
    private async void BgVideoDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;

        var name = Path.GetFileName(path);
        var ok = await ConfirmAsync("删除背景", $"确定删除「{name}」吗？", "删除");
        if (!ok) return;

        // 正在放的就是它：先切回内置背景，把播放器手里的文件句柄放开再删
        if (string.Equals(_settings.BackgroundVideo, path, StringComparison.OrdinalIgnoreCase))
        {
            _settings.BackgroundVideo = "";
            _settings.Save();
            SetupBackground();
        }

        try
        {
            for (var attempt = 0; attempt < 5 && File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    await Task.Delay(150);   // 播放器刚放手，稍等再试
                }
            }

            Log("已删除背景：" + name);
        }
        catch (Exception ex)
        {
            Log("删除背景失败：" + ex.Message);
            await ShowMessageAsync("删除失败：" + ex.Message);
        }

        RefreshBackgroundVideoList();
    }

    /// <summary>点列表里的视频：立刻换背景并记住，下次启动还用这个</summary>
    private void BgVideo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingBackgroundVideo || !_settingsLoaded) return;
        if (BgVideoListBox.SelectedItem is not ListBoxItem { Tag: string path }) return;
        if (string.Equals(path, _settings.BackgroundVideo, StringComparison.OrdinalIgnoreCase)) return;

        _settings.BackgroundVideo = path;
        _settings.Save();
        SetupBackground();
        Log(path.Length == 0
            ? "动态背景已切回内置视频。"
            : (IsImageBackground(path) ? "动态背景已切换为图片：" : "动态背景已切换：") + Path.GetFileName(path));
    }

    private void BgVideoRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshBackgroundVideoList();
        Log($"已刷新背景列表（{FindBackgroundMedia().Count} 个）。");
    }

    // ===== 列表循环（背景列表 / 音乐列表） =====

    /// <summary>背景列表循环候选：内置背景 + 自定义视频（图片没有“播完”，不参与自动轮换）</summary>
    private List<string> BuildBackgroundCycleList()
    {
        var list = new List<string> { "" };
        list.AddRange(FindBackgroundMedia().Where(f => !IsImageBackground(f)));
        return list;
    }

    /// <summary>音乐列表循环候选：内置配乐只在用内置背景时才播得到，自定义背景时跳过</summary>
    private List<string> BuildMusicCycleList(bool usingCustomBackground)
    {
        var list = new List<string>();
        if (!usingCustomBackground) list.Add("");
        list.AddRange(FindMusicFiles());
        return list;
    }

    private void BgVideoLoop_Click(object sender, RoutedEventArgs e)
    {
        _settings.BackgroundVideoLoopList = !_settings.BackgroundVideoLoopList;
        _settings.Save();
        UpdateBackgroundLoopUi();
        ApplyBackgroundLooping();
        Log("背景列表循环：" + (_settings.BackgroundVideoLoopList ? "开" : "关"));
    }

    private void BgMusicLoop_Click(object sender, RoutedEventArgs e)
    {
        _settings.BackgroundMusicLoopList = !_settings.BackgroundMusicLoopList;
        _settings.Save();
        UpdateBackgroundLoopUi();
        ApplyBackgroundLooping();
        Log("音乐列表循环：" + (_settings.BackgroundMusicLoopList ? "开" : "关"));
    }

    /// <summary>把列表循环开关同步给播放器（不重启当前正在播的内容）</summary>
    private void ApplyBackgroundLooping()
    {
        // 仅默认背景 + 默认配乐期间始终循环短片，背景切换时机由配乐播完一轮决定
        _background.SetLooping(!_settings.BackgroundVideoLoopList || _defaultBackgroundPairedWithDefaultMusic);
        _bgMusic.SetLooping(!_settings.BackgroundMusicLoopList);
    }

    /// <summary>两个圆形开关按钮的视觉状态：开 = 主题蓝底，关 = 玻璃底</summary>
    private void UpdateBackgroundLoopUi()
    {
        ApplyLoopButtonStyle(BgVideoLoopBtn, _settings.BackgroundVideoLoopList, "背景列表循环");
        ApplyLoopButtonStyle(BgMusicLoopBtn, _settings.BackgroundMusicLoopList, "音乐列表循环");
    }

    private static void ApplyLoopButtonStyle(Button button, bool on, string label)
    {
        if (button == null) return;

        var key = on ? "PrimaryButton" : "GhostButton";
        if (Application.Current.Resources.TryGetValue(key, out var res) && res is Style style)
        {
            button.Style = style;
            // 样式带的圆角 / 内边距压回去，保证是正圆
            button.Width = 34;
            button.Height = 34;
            button.Padding = new Thickness(0);
            button.CornerRadius = new CornerRadius(17);
        }
        ToolTipService.SetToolTip(button, label + (on ? "：开（点击关闭）" : "：关（点击开启）"));
    }

    /// <summary>背景视频播完：列表循环开启时切到背景列表下一项（图片背景不自动轮换）</summary>
    private void OnBackgroundVideoEnded()
    {
        if (!_settings.BackgroundVideoLoopList) return;

        var list = BuildBackgroundCycleList();
        var current = _settings.BackgroundVideo ?? "";
        var index = list.FindIndex(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
        var next = list[(index + 1) % list.Count];

        _settings.BackgroundVideo = next;
        _settings.Save();
        RefreshBackgroundVideoList();
        SetupBackground();
        Log(next.Length == 0
            ? "背景列表循环：已切到内置背景。"
            : "背景列表循环：已切到 " + Path.GetFileName(next));
    }

    /// <summary>
    /// 背景音乐完整播完一轮：按两个列表循环开关推进。
    /// 仅「默认背景 + 默认配乐」的轮换跟着配乐走——配乐没播完不切背景；
    /// 自定义背景 / 自定义音乐仍按各自原来的时机切换。
    /// </summary>
    private void OnBackgroundMusicTrackCompleted()
    {
        var rotateMusic = _settings.BackgroundMusicLoopList;
        var rotateBackground = _settings.BackgroundVideoLoopList && _defaultBackgroundPairedWithDefaultMusic;
        if (!rotateMusic && !rotateBackground) return;

        var logs = new List<string>();
        var backgroundChanged = false;
        var musicChanged = false;

        if (rotateBackground)
        {
            var list = BuildBackgroundCycleList();
            if (list.Count > 0)
            {
                var current = _settings.BackgroundVideo ?? "";
                var index = list.FindIndex(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
                var next = list[(index + 1) % list.Count];

                _settings.BackgroundVideo = next;
                backgroundChanged = true;
                logs.Add(next.Length == 0
                    ? "背景列表循环：默认背景配乐播完，已切到内置背景。"
                    : "背景列表循环：默认背景配乐播完，已切到 " + Path.GetFileName(next));
            }
        }

        if (rotateMusic)
        {
            // 按切换后的背景判断内置配乐还算不算数（自定义视频下内置配乐不播）
            var list = BuildMusicCycleList(UsingCustomBackground);
            if (list.Count > 0)
            {
                var current = _settings.BackgroundMusic ?? "";
                var index = list.FindIndex(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
                var next = list[(index + 1) % list.Count];

                _bgMusic.Stop();          // 已播完的播放器先释放，下一首重新建播放器从头播
                _settings.BackgroundMusic = next;
                musicChanged = true;
                logs.Add(next.Length == 0
                    ? "音乐列表循环：已切到默认音乐。"
                    : "音乐列表循环：已切到 " + Path.GetFileName(next));
            }
        }

        if (!backgroundChanged && !musicChanged) return;

        _settings.Save();
        if (backgroundChanged) RefreshBackgroundVideoList();
        if (musicChanged) RefreshBackgroundMusicList();
        SetupBackground();
        foreach (var line in logs) Log(line);
    }

    // ===== 顶部状态栏 =====
    private void UpdateGreeting()
    {
        var accountName = _settings.CurrentAccount?.Name;
        var name = string.IsNullOrWhiteSpace(accountName) ? "玩家" : accountName.Trim();
        var h = DateTime.Now.Hour;
        var prefix = h switch
        {
            >= 5 and < 9 => "早上好",
            >= 9 and < 12 => "上午好",
            >= 12 and < 14 => "中午好",
            >= 14 and < 18 => "下午好",
            >= 18 and < 23 => "晚上好",
            _ => "夜深了"
        };
        // 没有账户就不带名字
        GreetingLabel.Text = name.Length == 0
            ? (h >= 23 || h < 5 ? "夜深了，注意休息" : prefix)
            : (h >= 23 || h < 5 ? $"夜深了，注意休息 · {name}" : $"{prefix}，{name}");
    }

    private void LoadHardwareInfo()
    {
        try
        {
            CpuModelLabel.Text = "处理器：" + HardwareMonitor.GetCpuModel();

            var (gpuName, vram) = HardwareMonitor.GetGpu();
            GpuLabel.Text = vram > 0
                ? $"显卡：{gpuName}（{vram:F0} GB 显存）"
                : "显卡：" + gpuName;

            var (w, h, hz) = HardwareMonitor.GetDisplay();
            DisplayLabel.Text = w > 0
                ? $"显示：{w} × {h}" + (hz > 0 ? $" @ {hz}Hz" : "")
                : "显示：检测失败";
        }
        catch
        {
            // 忽略读取失败
        }
    }

    private void UpdateUsages()
    {
        try
        {
            var cpu = HardwareMonitor.GetCpuUsage();
            var (used, total, _) = HardwareMonitor.GetMemory();
            _cpuPercent = (int)Math.Round(cpu);
            _memPercent = total > 0 ? (int)Math.Round(used / total * 100) : 0;

            // SAO 菜单下这行隐藏，不必每秒拼字符串
            if (CpuMemLabel.Visibility == Visibility.Visible)
                CpuMemLabel.Text = $"CPU占用率 {cpu:F0}%　内存占用 {used:F1} / {total:F1} GB";

            // 设置页停在「游戏」栏时刷新内存用量条
            if (SettingsPaneGame.Visibility == Visibility.Visible)
                UpdateMemoryUsage(used, total, _memPercent);

            RefreshHomeWidgets();

            // 跨到 11 月 6 日：显示 Log Out 时按钮失灵，Link Start 照常
            if (IsSaoEventDay) LinkStartButton.IsEnabled = _gamePids.Count == 0;

            if (SaoMenuHost.IsOpen)
            {
                SaoMenuHost.UpdateStats(_cpuPercent, _memPercent);
                SaoMenuHost.SetGameRunning(_gamePids.Count > 0);   // 游戏自己退出了，电源项也要跟着变
            }

            JigsawHost.Instance.NotifyTick();
        }
        catch
        {
            // 读取失败时保留上一次数值
        }
    }

    // ===== Logo：悬停平滑加速旋转 / 移开平滑减速停转（保留角度） / 左键单击清理内存 / 右键回正 =====
    private void Logo_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_logoHoldUpright) return;   // 右键回正后先保持竖直，鼠标移开再重新悬停旋转

        _logoHovered = true;
        if (!_logoTimer.IsEnabled)
        {
            _logoLastTick = Environment.TickCount64;
            _logoTimer.Start();
        }
    }

    private void Logo_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 不立刻重置角度、也不立刻停表：让 TickLogoRotation 按减速曲线把速度降到 0
        _logoHovered = false;
        if (_logoHoldUpright)
        {
            _logoHoldUpright = false;
            _logoTimer.Stop();
            _logoVelocity = 0;
            _logoLastTick = 0;
        }
    }

    /// <summary>右键点击 Logo：方向回正到 0°，停转并在鼠标移开前保持竖直</summary>
    private void Logo_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        _logoHoldUpright = true;
        _logoHovered = false;
        _logoVelocity = 0;
        _logoAngle = 0;
        _logoLastTick = 0;
        _logoTimer.Stop();

        var visual = ElementCompositionPreview.GetElementVisual(LogoHost);
        visual.CenterPoint = new Vector3(31f, 31f, 0f);
        visual.RotationAngleInDegrees = 0f;
    }

    private void TickLogoRotation()
    {
        var now = Environment.TickCount64;
        var frames = _logoLastTick == 0
            ? 1.0
            : Math.Clamp((now - _logoLastTick) / 16.0, 0.25, 3.0);
        _logoLastTick = now;

        if (_logoHovered)
            _logoVelocity = Math.Min(LogoMaxSpeed, _logoVelocity + LogoAccel * frames);
        else
            _logoVelocity = Math.Max(0, _logoVelocity - LogoDecel * frames);

        // 鼠标已移开且完全停稳：停表，当前角度留在画面上，不恢复原位
        if (!_logoHovered && _logoVelocity <= 0)
        {
            _logoTimer.Stop();
            return;
        }

        _logoAngle = (_logoAngle + _logoVelocity * frames) % 360.0;
        var visual = ElementCompositionPreview.GetElementVisual(LogoHost);
        visual.CenterPoint = new Vector3(31f, 31f, 0f);
        visual.RotationAngleInDegrees = (float)_logoAngle;
    }

    private async void Logo_Tapped(object sender, TappedRoutedEventArgs e)
    {
        await CleanMemoryAsync();
    }

    private async Task CleanMemoryAsync()
    {
        if (MemoryCleaner.IsElevated)
        {
            // 清理放到后台线程执行
            var freed = await Task.Run(() => MemoryCleaner.Clean());
            Log($"内存清理完成，释放约 {freed} MB。");
            ProgressLabel.Text = $"内存已释放 {freed} MB";
            return;
        }

        // 非管理员：拉起带 --clean-memory 的管理员子进程
        ProgressLabel.Text = "请求管理员权限清理内存…";
        if (!MemoryCleaner.StartElevatedClean(out var error))
        {
            Log("内存清理取消或失败：" + (error ?? "未知原因"));
            ProgressLabel.Text = "内存清理已取消";
            return;
        }

        var resultFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CometWorld", "clean-result.txt");
        try { File.Delete(resultFile); } catch { /* 忽略清理旧结果失败 */ }

        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(200);
            if (!File.Exists(resultFile)) continue;
            var text = await File.ReadAllTextAsync(resultFile);
            Log($"内存清理完成，释放约 {text} MB。");
            ProgressLabel.Text = $"内存已释放 {text} MB";
            return;
        }
        Log("内存清理超时，未取得结果。");
    }

    // ===== 侧滑菜单：贴边悬停 / 右滑打开，点导航项或 ESC 收起 =====
    private const double MenuWidth = 256;

    /// <summary>菜单样式由设置页切换（SAO 菜单 / 侧滑菜单），这里统一取值</summary>
    private bool UseSaoMenu => _settings.UseSaoMenu;

    // SAO 菜单呼出手势：向下滑 250px，666ms 内完成
    private const double SlideDownDistance = 250;
    private static readonly TimeSpan SlideDownWindow = TimeSpan.FromMilliseconds(666);

    private const double HoverEdgeWidth = 28;              // 悬停触发热区
    private const double DragMinDistance = 40;             // 右滑被识别所需的最小水平位移
    private const double TitleBarGuard = 48;               // 标题栏高度内不判定手势（那里是拖窗口）
    private static readonly TimeSpan HoverOpenDelay = TimeSpan.FromMilliseconds(90);   // 贴边多久才打开

    private void EdgeZone_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_menuOpen) return;
        _edgeSince = DateTime.Now;    // 进入热区开始计时

        // 贴边停留即开：不依赖后续 PointerMoved，鼠标停在边缘不动也能触发
        _edgeOpenTimer ??= new DispatcherTimer { Interval = HoverOpenDelay };
        _edgeOpenTimer.Tick -= EdgeOpenTimer_Tick;
        _edgeOpenTimer.Tick += EdgeOpenTimer_Tick;
        _edgeOpenTimer.Start();
    }

    private void EdgeZone_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _edgeOpenTimer?.Stop();
        _edgeSince = default;
    }

    private void EdgeOpenTimer_Tick(object? sender, object e)
    {
        _edgeOpenTimer?.Stop();
        OpenMenu();
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(RootGrid).Position;
        _pointerDownPos = pos;
        _pointerDownAt = DateTime.Now;

        // 输入控件与标题栏上的拖动不算菜单手势
        _pointerDownValid = pos.Y > TitleBarGuard && !IsInputControl(e.OriginalSource);

        // 点菜单外空白处收起，并作废本次按下
        if (_menuOpen && pos.X > MenuWidth)
        {
            CloseMenu();
            _pointerDownValid = false;
        }

        StartHomePressWatch(e, pos);
    }

    private void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_homePressTimer is { IsEnabled: true })
        {
            var p = e.GetCurrentPoint(RootGrid);
            WidgetTrace($"release id={e.Pointer.PointerId} expect={_homePressPointerId} type={e.Pointer.PointerDeviceType} " +
                        $"x={p.Position.X:F0} y={p.Position.Y:F0} contact={p.IsInContact}");
            if (e.Pointer.PointerId != _homePressPointerId) return;
            WidgetTrace("cancel-release");
        }
        _homePressTimer?.Stop();
    }

    /// <summary>从事件源向上找：是否落在自带拖动语义的输入控件上</summary>
    private static bool IsInputControl(object? src)
    {
        if (src is not DependencyObject d) return false;

        for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is TextBox or PasswordBox or RichEditBox or Slider or ComboBox or NumberBox
                or Microsoft.UI.Xaml.Controls.Primitives.ScrollBar
                or Microsoft.UI.Xaml.Controls.Primitives.Thumb
                or Microsoft.UI.Xaml.Controls.Primitives.RepeatButton)
                return true;
        }
        return false;
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(RootGrid);
        var x = pt.Position.X;
        var y = pt.Position.Y;
        var now = DateTime.Now;
        _lastPointerX = x;
        _lastPointerY = y;

        // 松手后手势失效
        if (!e.Pointer.IsInContact) _pointerDownValid = false;

        // 长按期间指针一移动就取消（拖动是别的交互）
        if (_homePressTimer is { IsEnabled: true } && e.Pointer.PointerId == _homePressPointerId &&
            (Math.Abs(x - _homePressOrigin.X) > 10 || Math.Abs(y - _homePressOrigin.Y) > 10))
        {
            WidgetTrace($"cancel-move dx={x - _homePressOrigin.X:F0} dy={y - _homePressOrigin.Y:F0}");
            _homePressTimer.Stop();
        }

        // 1) SAO 菜单手势：按住左键向下拽，向下位移需大于水平位移
        if (UseSaoMenu && !_saoOpen && _pointerDownValid && e.Pointer.IsInContact)
        {
            var downDy = y - _pointerDownPos.Y;
            var dxAbs = Math.Abs(x - _pointerDownPos.X);

            if (downDy >= SlideDownDistance && downDy > dxAbs && now - _pointerDownAt <= SlideDownWindow)
            {
                _pointerDownValid = false;   // 一次按下只开一次
                OpenSaoMenu();
                return;
            }
        }

        // 2) 侧滑菜单打开后不跟随指针，收起只靠导航项或 ESC
        if (_menuOpen) return;

        // 按住左键右滑打开侧滑菜单
        if (_pointerDownValid && e.Pointer.IsInContact)
        {
            var dx = x - _pointerDownPos.X;
            var dy = Math.Abs(y - _pointerDownPos.Y);

            if (dx >= DragMinDistance && dx > dy)
            {
                _pointerDownValid = false;   // 一次按下只开一次，避免拖着拖着反复开合
                OpenMenu();
                return;
            }
        }

        // 贴边悬停超过 HoverOpenDelay 才打开（按下拖动时不算悬停，避免拖滚动条误触）
        if (!e.Pointer.IsInContact && x <= HoverEdgeWidth)
        {
            if (_edgeSince == default) { _edgeSince = now; return; }
            if (now - _edgeSince >= HoverOpenDelay) OpenMenu();
        }
        else
        {
            _edgeSince = default;
        }
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _edgeSince = default;
        _pointerDownValid = false;
        // 指针离开窗口不收起菜单
    }

    // ===== 侧滑菜单：右滑 / 贴边打开，点导航项或 ESC 收起 =====
    private void OpenMenu()
    {
        if (UseSaoMenu || _menuOpen) return;
        _menuOpen = true;
        _edgeSince = default;

        SaoSound.Play(SaoSound.Kind.MenuOpen);   // 先起声音再起动画，别等动画跑完才响

        // 插件接管了菜单：显示插件那套，旧侧滑菜单保持隐藏
        if (JigsawHost.Instance.ShowCustomMenu(true)) return;

        MenuPanel.Visibility = Visibility.Visible;
        MenuTranslate.X = -MenuWidth;
        AnimateMenu(0);
    }

    private void CloseMenu()
    {
        if (!_menuOpen) return;
        _menuOpen = false;

        SaoSound.Play(SaoSound.Kind.MenuClose);   // 先起声音再起动画，别等动画跑完才响

        if (JigsawHost.Instance.ShowCustomMenu(false)) return;

        AnimateMenu(-MenuWidth, hideAfter: true);
    }

    // ===== SAO 菜单：按住左键下滑打开，ESC 或点空白处关闭 =====
    private void OpenSaoMenu()
    {
        if (!UseSaoMenu || _saoOpen) return;
        _saoOpen = true;

        // 插件接管了菜单：显示插件那套界面，内置 SAO 菜单保持隐藏
        if (JigsawHost.Instance.ShowCustomMenu(true)) return;

        var items = InstanceList.ItemsSource as List<Instance> ?? new List<Instance>();
        var current = InstanceList.SelectedItem as Instance;
        SaoMenuHost.SetInstances(items.Select(i => i.DisplayName),
            current == null ? -1 : items.IndexOf(current));
        // 外置账户后面缀站名：两个皮肤站有同名角色时菜单里能分清
        SaoMenuHost.SetAccounts(_settings.Accounts.Select(a => a.Name + ExternalServerSuffix(a)),
            _settings.SelectedAccountIndex);
        SaoMenuHost.SetGameRunning(_gamePids.Count > 0);   // 电源第一项是 Log Out 还是 Link Start
        SaoMenuHost.DarkMode = _settings.DarkMode;

        // 实例管理是「游戏实例」的下级页面，菜单里仍点亮那一个圆
        SaoMenuHost.Show(_currentPage == "instance" ? "launch" : _currentPage,
            MenuAccountLabel.Text, MenuAccountTypeLabel.Text,
            MenuAvatarText.Text, _cpuPercent, _memPercent, _lastPointerX, _lastPointerY,
            _account?.IsMicrosoft == true, _account?.Uuid ?? "", _settings.SkinPath,
            _account?.AccessToken ?? "", PlayTimeLabel(),
            _account?.IsExternal == true ? _account.ServerUrl : "",
            _account?.IsComet == true);
    }

    private void CloseSaoMenu()
    {
        if (!_saoOpen) return;
        _saoOpen = false;

        // 插件接管了菜单就收插件那套；没人接管才收内置菜单
        if (JigsawHost.Instance.ShowCustomMenu(false)) return;

        SaoMenuHost.Hide();
    }

    /// <summary>
    /// 插件接管菜单时由宿主回调，保持两套「菜单开着」的标志一致。
    /// 两种菜单样式下都可能是插件菜单，只同步一个会漏掉另一个。
    /// </summary>
    public void SyncMenuFlag(bool open)
    {
        _saoOpen = open;
        _menuOpen = open;
    }

    /// <summary>菜单里切换游戏实例（按下标，来自 SAO 菜单的「游戏列表」子项）</summary>
    private void SwitchInstanceByIndex(int index)
    {
        var items = InstanceList.ItemsSource as List<Instance>;
        if (items == null || index < 0 || index >= items.Count) return;
        SelectInstance(items[index]);
    }

    private void AnimateMenu(double to, bool hideAfter = false)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, MenuTranslate);
        Storyboard.SetTargetProperty(anim, "X");
        var sb = new Storyboard();
        sb.Children.Add(anim);
        if (hideAfter)
            sb.Completed += (_, _) => MenuPanel.Visibility = Visibility.Collapsed;
        sb.Begin();
    }

    private void MenuNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (tag == _currentPage) return;
        ShowPanel(tag);
        CloseMenu();
    }

    // ===== 游戏列表：菜单里快速切换当前实例 =====
    private void MenuGameList_Click(object sender, RoutedEventArgs e)
    {
        var items = InstanceList.ItemsSource as List<Instance> ?? new List<Instance>();
        var current = InstanceList.SelectedItem as Instance;

        var flyout = new MenuFlyout();
        if (items.Count == 0)
        {
            flyout.Items.Add(new MenuFlyoutItem { Text = "暂无游戏实例", IsEnabled = false });
        }
        else
        {
            foreach (var inst in items)
            {
                var item = new MenuFlyoutItem
                {
                    Text = (inst == current ? "✓  " : "　  ") + inst.DisplayName
                };
                var captured = inst;
                item.Click += (_, _) =>
                {
                    SelectInstance(captured);
                    CloseMenu();
                };
                flyout.Items.Add(item);
            }
        }

        flyout.ShowAt(MenuGameListButton);
    }

    private void SelectInstance(Instance inst)
    {
        var items = InstanceList.ItemsSource as List<Instance>;
        if (items == null || !items.Contains(inst)) return;
        InstanceList.SelectedItem = inst;
        Log("已切换实例：" + inst.DisplayName);
    }

    // ===== 首页小组件 =====
    private static readonly (string Key, string Name, double Width, double Height)[] WidgetCatalog =
    {
        ("clock", "时钟", 216, 112),
        ("hardware", "系统占用", 240, 132),
        ("gpu", "显卡", 288, 104),
        ("account", "当前账户", 216, 104),
        ("playtime", "游玩时长", 216, 104),
        ("version", "启动器版本", 216, 96),
    };

    private sealed class WidgetCard
    {
        public Models.HomeWidget Model = null!;
        public Grid Root = null!;
        public Border Frame = null!;
        public TextBlock Body = null!;
        public TextBlock Detail = null!;
        public Button Remove = null!;
    }

    private readonly List<WidgetCard> _widgetCards = new();
    private bool _homeEditMode;
    private DispatcherTimer? _homePressTimer;
    private Point _homePressOrigin;
    private uint _homePressPointerId;    // 只认发起长按的那根指针，别的指针事件一律忽略
    private WidgetCard? _dragCard;
    private Point _dragOrigin;
    private double _dragCardX;
    private double _dragCardY;
    private string? _gpuNameCache;
    private double _gpuVramCache;

    /// <summary>初始化首页小组件（默认没有）</summary>
    private void InitHomeWidgets()
    {
        HomeWidgetCanvas.SizeChanged += (_, _) => ClampWidgetsIntoCanvas();
        BuildWidgetCards();
        RefreshHomeWidgets();
    }

    /// <summary>按配置重建全部小组件卡片</summary>
    private void BuildWidgetCards()
    {
        HomeWidgetCanvas.Children.Clear();
        _widgetCards.Clear();

        foreach (var model in _settings.HomeWidgets)
        {
            var spec = WidgetCatalog.FirstOrDefault(w => w.Key == model.Type);
            if (string.IsNullOrEmpty(spec.Key)) continue;

            var title = new TextBlock
            {
                Text = spec.Name,
                FontSize = 12,
                Foreground = ThemeBrush("TextSecondaryBrush"),
            };

            var body = new TextBlock
            {
                FontSize = model.Type is "gpu" or "version" ? 15 : 22,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrush("TextPrimaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var detail = new TextBlock
            {
                FontSize = 12,
                Foreground = ThemeBrush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };

            var content = new StackPanel();
            content.Children.Add(title);
            content.Children.Add(body);
            content.Children.Add(detail);

            var frame = new Border
            {
                Style = (Style)Application.Current.Resources["Card"],
                Padding = new Thickness(14, 12, 30, 12),
                Child = content,
            };

            var remove = new Button
            {
                Content = "✕",
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                FontSize = 11,
                Background = ThemeBrush("BgHoverBrush"),
                Foreground = ThemeBrush("TextSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 8, 8, 0),
                Visibility = Visibility.Collapsed,
            };

            var root = new Grid { Width = spec.Width, Height = spec.Height };
            root.Children.Add(frame);
            root.Children.Add(remove);

            var card = new WidgetCard
            {
                Model = model,
                Root = root,
                Frame = frame,
                Body = body,
                Detail = detail,
                Remove = remove,
            };

            root.Tag = card;
            remove.Click += (_, _) => RemoveWidget(card);
            root.PointerPressed += Widget_PointerPressed;
            root.PointerMoved += Widget_PointerMoved;
            root.PointerReleased += Widget_PointerReleased;
            root.PointerCaptureLost += (_, _) => _dragCard = null;

            Canvas.SetLeft(root, model.X);
            Canvas.SetTop(root, model.Y);
            HomeWidgetCanvas.Children.Add(root);
            _widgetCards.Add(card);
        }

        ApplyEditVisuals();
        ClampWidgetsIntoCanvas();
    }

    /// <summary>刷新小组件里的实时内容</summary>
    private void RefreshHomeWidgets()
    {
        if (_widgetCards.Count == 0 || HomePanel.Visibility != Visibility.Visible) return;

        foreach (var card in _widgetCards)
        {
            switch (card.Model.Type)
            {
                case "clock":
                    var now = DateTime.Now;
                    card.Body.Text = now.ToString("HH:mm");
                    card.Detail.Text = now.ToString("M月d日 dddd");
                    break;

                case "hardware":
                    card.Body.Text = $"CPU {_cpuPercent}%";
                    try
                    {
                        var (used, total, _) = HardwareMonitor.GetMemory();
                        card.Detail.Text = total > 0
                            ? $"内存 {_memPercent}%（{used:F1} / {total:F1} GB）"
                            : $"内存 {_memPercent}%";
                    }
                    catch
                    {
                        card.Detail.Text = $"内存 {_memPercent}%";
                    }
                    break;

                case "gpu":
                    if (_gpuNameCache == null)
                    {
                        var gpu = HardwareMonitor.GetGpu();
                        _gpuNameCache = gpu.Name;
                        _gpuVramCache = gpu.VramGB;
                    }
                    card.Body.Text = _gpuNameCache;
                    card.Detail.Text = _gpuVramCache > 0 ? $"{_gpuVramCache:F0} GB 显存" : "";
                    break;

                case "account":
                    var account = _settings.CurrentAccount;
                    card.Body.Text = string.IsNullOrWhiteSpace(account?.Name) ? "未登录" : account!.Name;
                    card.Detail.Text = string.IsNullOrWhiteSpace(account?.Name)
                        ? "去「账户」页添加"
                        : AccountTypeLabel(account!);
                    break;

                case "playtime":
                    try
                    {
                        var acc = _settings.CurrentAccount;
                        var key = PlayTimeTracker.KeyOf(acc?.IsMicrosoft == true, acc?.Uuid ?? "", acc?.Name ?? "");
                        card.Body.Text = FormatPlayTime(PlayTimeTracker.Total(key));
                        card.Detail.Text = acc?.Name ?? "";
                    }
                    catch
                    {
                        card.Body.Text = "--";
                    }
                    break;

                case "version":
                    card.Body.Text = "Comet World";
                    card.Detail.Text = AppInfo.Version;
                    break;
            }
        }
    }

    private static string FormatPlayTime(TimeSpan span)
    {
        if (span.TotalMinutes < 1) return "还没玩过";
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours} 小时 {span.Minutes} 分"
            : $"{(int)span.TotalMinutes} 分钟";
    }

    /// <summary>把越界的卡片拉回画布内（窗口缩小后调用）</summary>
    private void ClampWidgetsIntoCanvas()
    {
        var maxX = HomeWidgetCanvas.ActualWidth;
        var maxY = HomeWidgetCanvas.ActualHeight;
        if (maxX <= 0 || maxY <= 0) return;

        foreach (var card in _widgetCards)
        {
            var x = Math.Clamp(card.Model.X, 0, Math.Max(0, maxX - card.Root.Width));
            var y = Math.Clamp(card.Model.Y, 0, Math.Max(0, maxY - card.Root.Height));
            card.Model.X = x;
            card.Model.Y = y;
            Canvas.SetLeft(card.Root, x);
            Canvas.SetTop(card.Root, y);
        }
    }

    private static string WidgetName(string type) =>
        WidgetCatalog.FirstOrDefault(w => w.Key == type).Name ?? type;

    /// <summary>把当前编辑状态同步到卡片：虚线高亮 + 右上角删除按钮</summary>
    private void ApplyEditVisuals()
    {
        WidgetEditHint.Text = _widgetCards.Count == 0
            ? "还没有小组件，点右边「+ 添加小组件」添加"
            : "拖动调整位置，点 ✕ 删除小组件";

        foreach (var card in _widgetCards)
        {
            card.Remove.Visibility = _homeEditMode ? Visibility.Visible : Visibility.Collapsed;

            if (_homeEditMode)
            {
                card.Frame.BorderBrush = ThemeBrush("BorderHoverBrush");
                card.Frame.BorderThickness = new Thickness(2);
            }
            else
            {
                card.Frame.ClearValue(Border.BorderBrushProperty);
                card.Frame.ClearValue(Border.BorderThicknessProperty);
            }
        }
    }

    private void EnterHomeEditMode()
    {
        WidgetTrace($"enter-edit page={_currentPage} edit={_homeEditMode}");
        if (_homeEditMode || _currentPage != "home") return;

        _homeEditMode = true;
        WidgetEditBar.Visibility = Visibility.Visible;
        ApplyEditVisuals();
        Log("进入小组件编辑模式。");
    }

    private void ExitHomeEditMode()
    {
        if (!_homeEditMode) return;

        _homeEditMode = false;
        WidgetEditBar.Visibility = Visibility.Collapsed;
        WidgetPickerPanel.Visibility = Visibility.Collapsed;
        ApplyEditVisuals();
        _settings.Save();
    }

    private void WidgetEditDone_Click(object sender, RoutedEventArgs e) => ExitHomeEditMode();

    private void WidgetAdd_Click(object sender, RoutedEventArgs e)
    {
        WidgetPickerList.Children.Clear();

        if (WidgetPickerPanel.Visibility == Visibility.Visible)
        {
            WidgetPickerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var spec in WidgetCatalog)
        {
            var btn = new Button
            {
                Content = spec.Name,
                Style = (Style)Application.Current.Resources["GhostButton"],
                FontSize = 12,
                Padding = new Thickness(12, 6, 12, 6),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            btn.Click += (_, _) => AddWidget(spec.Key);
            WidgetPickerList.Children.Add(btn);
        }

        WidgetPickerPanel.Visibility = Visibility.Visible;
    }

    private void AddWidget(string type)
    {
        var (x, y) = FindFreeSpot(type);
        _settings.HomeWidgets.Add(new Models.HomeWidget { Type = type, X = x, Y = y });
        _settings.Save();

        BuildWidgetCards();
        RefreshHomeWidgets();
        WidgetPickerPanel.Visibility = Visibility.Collapsed;
        Log($"已添加小组件：{WidgetName(type)}");
    }

    /// <summary>从上到下找一块没被占用的位置</summary>
    private (double X, double Y) FindFreeSpot(string type)
    {
        var spec = WidgetCatalog.First(w => w.Key == type);
        double x = 24, y = 20;
        var bottom = Math.Max(320, HomeWidgetCanvas.ActualHeight - spec.Height);

        for (var guard = 0; guard < 60; guard++)
        {
            var overlap = _settings.HomeWidgets.Any(w =>
            {
                var other = WidgetCatalog.FirstOrDefault(c => c.Key == w.Type);
                if (string.IsNullOrEmpty(other.Key)) return false;
                return x < w.X + other.Width && x + spec.Width > w.X
                       && y < w.Y + other.Height && y + spec.Height > w.Y;
            });

            if (!overlap) break;

            y += spec.Height + 12;
            if (y <= bottom) continue;
            y = 20;
            x += spec.Width + 12;
        }

        return (x, y);
    }

    private void RemoveWidget(WidgetCard card)
    {
        _settings.HomeWidgets.Remove(card.Model);
        _settings.Save();

        BuildWidgetCards();
        RefreshHomeWidgets();
        Log($"已移除小组件：{WidgetName(card.Model.Type)}");
    }

    private void Widget_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_homeEditMode) return;
        if (sender is not Grid { Tag: WidgetCard card }) return;

        _dragCard = card;
        _dragOrigin = e.GetCurrentPoint(HomeWidgetCanvas).Position;
        _dragCardX = card.Model.X;
        _dragCardY = card.Model.Y;
        card.Root.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Widget_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragCard == null || !_homeEditMode) return;

        var point = e.GetCurrentPoint(HomeWidgetCanvas);
        if (!point.Properties.IsLeftButtonPressed) return;

        var x = _dragCardX + (point.Position.X - _dragOrigin.X);
        var y = _dragCardY + (point.Position.Y - _dragOrigin.Y);
        x = Math.Clamp(x, 0, Math.Max(0, HomeWidgetCanvas.ActualWidth - _dragCard.Root.Width));
        y = Math.Clamp(y, 0, Math.Max(0, HomeWidgetCanvas.ActualHeight - _dragCard.Root.Height));

        _dragCard.Model.X = x;
        _dragCard.Model.Y = y;
        Canvas.SetLeft(_dragCard.Root, x);
        Canvas.SetTop(_dragCard.Root, y);
        e.Handled = true;
    }

    private void Widget_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragCard == null) return;

        _dragCard.Root.ReleasePointerCapture(e.Pointer);
        _dragCard = null;
        _settings.Save();
        e.Handled = true;
    }

    /// <summary>按下后不动满 600ms 进入编辑模式；一动就取消</summary>
    private void StartHomePressWatch(PointerRoutedEventArgs e, Point pos)
    {
        // 只在「点中真正的输入/按钮控件」时放弃长按；ScrollViewer 之类的容器不算
        var interactive = FindInteractiveControl(e.OriginalSource);
        var left = e.GetCurrentPoint(RootGrid).Properties.IsLeftButtonPressed;
        WidgetTrace($"press x={pos.X:F0} y={pos.Y:F0} page={_currentPage} edit={_homeEditMode} " +
                    $"interactive={interactive ?? "none"} left={left} src={DescribeSourceChain(e.OriginalSource)}");

        if (_homeEditMode || _currentPage != "home") return;
        if (pos.Y <= TitleBarGuard) return;
        if (interactive != null) return;

        _homePressOrigin = pos;
        _homePressPointerId = e.Pointer.PointerId;
        _homePressTimer ??= CreateHomePressTimer();
        _homePressTimer.Stop();
        _homePressTimer.Start();
        WidgetTrace($"start-timer id={_homePressPointerId}");
    }

    /// <summary>长按调试开关（开启时写 %TEMP%\comet-widget-trace.txt）</summary>
    private static readonly bool WidgetDebugTrace = false;

    private static void WidgetTrace(string message)
    {
        if (!WidgetDebugTrace) return;

        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "comet-widget-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 调试输出失败忽略
        }
    }

    private DispatcherTimer CreateHomePressTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            WidgetTrace("tick");
            EnterHomeEditMode();
            _pointerDownValid = false;   // 长按已生效，本次按下不再触发侧滑菜单
        };
        return timer;
    }

    /// <summary>
    /// 从事件源向上找自带点击手势的控件：命中返回类型名，否则返回 null。
    /// </summary>
    private static string? FindInteractiveControl(object? source)
    {
        if (source is not DependencyObject d) return null;

        try
        {
            for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is Button or TextBox or PasswordBox or RichEditBox or ComboBox or Slider or NumberBox
                    or ToggleSwitch or CheckBox or RadioButton or HyperlinkButton)
                {
                    return cur.GetType().Name;
                }
            }
        }
        catch
        {
            // 不在可视化树里的元素（如 Run）：当普通区域处理
        }

        return null;
    }

    /// <summary>事件源向上 5 层类型名，排查命中测试用</summary>
    private static string DescribeSourceChain(object? source)
    {
        if (source is not DependencyObject d) return source?.GetType().Name ?? "null";

        var names = new List<string>();
        try
        {
            for (var cur = d; cur != null && names.Count < 5; cur = VisualTreeHelper.GetParent(cur))
            {
                names.Add(cur.GetType().Name);
            }
        }
        catch
        {
            names.Add("?");
        }

        return string.Join(">", names);
    }

    // ===== 页面切换 =====
    private void ShowPanel(string tag)
    {
        StartSmoothScrollWatch();   // 切页新露出的列表可能才刚建出内部 ScrollViewer，切回快扫尽快接管

        // 插件接管了导航就交给插件处理
        if (JigsawHost.Instance.TryInterceptNavigation(tag))
        {
            _currentPage = tag;
            JigsawHost.Instance.SetCurrentPage(tag);
            return;
        }

        // 插件注册的页面：内容区里单独一块，切过去时把六个内置页面全部收起
        if (!PageTags.Contains(tag))
        {
            if (!JigsawHost.Instance.TryShowPage(tag)) return;

            _currentPage = tag;
            HideBuiltinPanels();
            ExitHomeEditMode();
            JigsawHost.Instance.SetCurrentPage(tag);
            return;
        }

        JigsawHost.Instance.HidePluginPages();

        // 面板开着时（从左侧菜单切页）：先把搬进浮层的功能页还回内容区
        if (_hexFeaturePage != null)
        {
            RestoreFeaturePage();
            HexLayer.Visibility = Visibility.Collapsed;
            _hexClosing = false;
        }

        // 实例管理页需要先绑定一个实例：从命令 / 插件跳进来时按当前选中项兜底
        if (tag == "instance" && _instTarget == null)
        {
            var fallback = InstanceList.SelectedItem as Instance
                           ?? (InstanceList.ItemsSource as List<Instance>)?.FirstOrDefault();
            if (fallback == null)
            {
                Log("没有可管理的实例，先创建一个实例再进实例管理。");
                return;
            }

            _instTarget = _instanceManager.Load(fallback.Name) ?? fallback;
            InitInstNav();
            _instUiReady = false;
            try { RefreshInstManage(); }
            finally { _instUiReady = true; }
            InstNav.SetActive("game");
            ShowInstPane("game");
        }

        _currentPage = tag;

        HomePanel.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        LaunchPanel.Visibility = tag == "launch" ? Visibility.Visible : Visibility.Collapsed;
        InstanceManagePage.Visibility = tag == "instance" ? Visibility.Visible : Visibility.Collapsed;
        DownloadPage.Visibility = tag == "download" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        AccountPage.Visibility = tag == "account" ? Visibility.Visible : Visibility.Collapsed;
        SavesPage.Visibility = tag == "saves" ? Visibility.Visible : Visibility.Collapsed;
        OnlinePage.Visibility = tag == "online" ? Visibility.Visible : Visibility.Collapsed;

        if (tag != "home") ExitHomeEditMode();
        else RefreshHomeWidgets();

        if (tag == "download") EnterDownloadPage();
        if (tag == "settings")
        {
            SyncMenuStyleCombo();        // 每次进设置页都按配置回显，避免和实际样式不一致
            SettingsSidebar.PlayOpen();  // 左侧圆列从上方落下（和下载页同一套入场）
        }
        if (tag == "saves") RefreshSaves();            // 存档页每次进来都重新扫一遍实例的 saves 目录
        if (tag == "launch") SyncInstanceRadios();     // 从实例管理回来时圆点要还是选中那个
        if (tag == "online") EnterOnlinePage();
        else LeaveOnlinePage();

        // 六边形菜单在下载页：进去时等布局跑完再按真实尺寸排一次
        if (tag == "download") DispatcherQueue.TryEnqueue(LayoutHexNodes);

        // 菜单里不显示当前页面对应的按钮
        MenuHomeButton.Visibility = tag == "home" ? Visibility.Collapsed : Visibility.Visible;
        MenuLaunchButton.Visibility = tag == "launch" ? Visibility.Collapsed : Visibility.Visible;
        MenuDownloadButton.Visibility = tag == "download" ? Visibility.Collapsed : Visibility.Visible;
        MenuSettingsButton.Visibility = tag == "settings" ? Visibility.Collapsed : Visibility.Visible;
        MenuOnlineButton.Visibility = tag == "online" ? Visibility.Collapsed : Visibility.Visible;

        var panel = tag switch
        {
            "launch" => LaunchPanel,
            "instance" => InstanceManagePage,
            "download" => DownloadPage,
            "settings" => SettingsPage,
            "account" => AccountPage,
            "saves" => SavesPage,
            "online" => OnlinePage,
            _ => HomePanel
        };
        SlideIn(panel);

        JigsawHost.Instance.SetCurrentPage(tag);
        ReleaseUiGarbage();     // 切页后回收一次 UI 垃圾（WinUI 的渲染 / 文本缓存只有 GC 跑过才释放）
    }

    /// <summary>
    /// 滚动列表平滑滚动（全局默认，无需逐列表配置）：ListView / ListBox 内部的 ScrollViewer 由模板
    /// 懒创建、无法直接换成 SmoothScrollView，于是用一个常驻定时器周期扫描整棵可视化树，把新出现的
    /// ScrollViewer 逐个交给 SmoothScroll 接管（幂等）。有新增列表时 300ms 快扫，连续几轮没发现
    /// 新列表就降到 2 秒慢扫兜底——所以以后任何时刻加入的列表（切页、代码动态生成、插件）都会自动
    /// 生效，不用再手动给单个列表挂东西。
    /// </summary>
    private void StartSmoothScrollWatch()
    {
        if (_smoothScrollWatch == null)
        {
            _smoothScrollWatch = DispatcherQueue.CreateTimer();
            _smoothScrollWatch.IsRepeating = true;
            _smoothScrollWatch.Tick += (_, _) =>
            {
                if (CometLauncher.Controls.SmoothScroll.AttachAll(RootGrid) > 0)
                {
                    _smoothScrollIdle = 0;
                    _smoothScrollWatch!.Interval = TimeSpan.FromMilliseconds(300);
                }
                else if (++_smoothScrollIdle >= 4)
                {
                    _smoothScrollWatch!.Interval = TimeSpan.FromMilliseconds(2000);
                }
            };
        }

        _smoothScrollIdle = 0;
        _smoothScrollWatch.Interval = TimeSpan.FromMilliseconds(300);
        if (!_smoothScrollWatch.IsRunning) _smoothScrollWatch.Start();
    }

    private DateTime _lastUiGc;

    /// <summary>
    /// 切页后丢一批 UI 垃圾，限速 2 秒一次。WinUI 3 的渲染缓存、文本排版缓存、图片解码缓存
    /// 都要等托管 GC 跑过才真正释放；来回切页时这些只在内存里越攒越多，看着就像「每切一次涨一点」。
    /// 后台非阻塞回收，不卡界面。
    /// </summary>
    private void ReleaseUiGarbage()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastUiGc).TotalSeconds < 2) return;
        _lastUiGc = now;

        _ = Task.Run(() =>
        {
            try { GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false); }
            catch { /* 回收失败无所谓 */ }
        });
    }

    /// <summary>收起六个内置页面（切到插件页面时用）</summary>
    private void HideBuiltinPanels()
    {
        HomePanel.Visibility = Visibility.Collapsed;
        LaunchPanel.Visibility = Visibility.Collapsed;
        InstanceManagePage.Visibility = Visibility.Collapsed;
        DownloadPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        AccountPage.Visibility = Visibility.Collapsed;
        SavesPage.Visibility = Visibility.Collapsed;
        OnlinePage.Visibility = Visibility.Collapsed;
    }

    /// <summary>页面 tag → 中文名（日志用）</summary>
    private static string PageName(string tag) => tag switch
    {
        "launch" => "游戏实例",
        "instance" => "实例管理",
        "download" => "下载",
        "settings" => "设置",
        "account" => "账户",
        "saves" => "存档",
        "online" => "联机",
        _ => "主页"
    };

    // ===== 六边形分类菜单（下载页）：中心「游戏」，外圈六个下载分类，每块下面一行讲解 =====
    private const double HexNodeSize = 136;
    private const double HexCaptionHeight = 26;   // 六边形下方那行讲解占的高度
    private const double HexRingScale = 0.86;

    /// <summary>一个六边形节点：key 决定点开哪个功能</summary>
    private sealed class HexNode
    {
        public string Key = "";
        public FrameworkElement Root = null!;
        public CompositeTransform Tf = null!;
    }

    private readonly List<HexNode> _hexNodes = new();
    private ShPath? _hexLinks;      // 虚线连线层（外围六边形环）
    private ShEllipse? _hexVignette;  // 六边形区域的暗色底晕，别让视频背景把按钮吃掉
    private Grid? _contentGrid;     // 功能页原来的家：面板收起后要还回去
    private bool _hexBuilt;
    private bool _hexIntroPlayed;
    private bool _hexClosing;       // 面板正在收起：别重复触发
    private bool _hexSwapping;      // 换位特效播放中：期间忽略重复点击

    private string? _hexFeature;            // 当前展开的功能 key
    private FrameworkElement? _hexFeaturePage;
    private int _hexFeatureIndex;

    /// <summary>下载页六边形分类菜单：中间「游戏」，外圈六个下载分类</summary>
    private void BuildHexNodes()
    {
        if (_hexBuilt) return;
        _hexBuilt = true;

        _contentGrid = HomePanel.Parent as Grid;

        // 背景晕：把六边形区域从背景里衬出来
        _hexVignette = new ShEllipse
        {
            IsHitTestVisible = false,
            Fill = BuildHexVignetteBrush()
        };
        Canvas.SetZIndex(_hexVignette, -1);
        DlHexStage.Children.Add(_hexVignette);

        // 虚线连线层：随布局重建六边形环
        _hexLinks = new ShPath
        {
            Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 4 },
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(_hexLinks, 0);
        DlHexStage.Children.Add(_hexLinks);

        var style = (Style)Application.Current.Resources["HexNodeButtonStyle"];
        var defs = new (string Key, string Label, string Glyph, string Desc)[]
        {
            ("mod",          "模组",       "\uE8F1", "给游戏加内容的扩展"),  // 正上
            ("modpack",      "整合包",     "\uE8B7", "别人配好的一整套"),    // 右上
            ("resourcepack", "资源包",     "\uE8B9", "换材质与贴图外观"),    // 右下
            ("shader",       "光影",       "\uE706", "改变光照与画质"),      // 正下
            ("map",          "地图",       "\uE707", "现成的世界与关卡"),    // 左下
            ("loader",       "模组加载器", "\uE7B8", "让模组跑起来的环境"),  // 左上
            ("game",         "游戏",       "\uE7FC", "安装与管理游戏版本")   // 中心
        };

        for (var i = 0; i < defs.Length; i++)
        {
            var isCenter = i == defs.Length - 1;
            var wrapHeight = HexNodeSize + HexCaptionHeight;

            var btn = new Button
            {
                Width = HexNodeSize,
                Height = HexNodeSize,
                VerticalAlignment = VerticalAlignment.Top,
                Style = style,
                Background = new SolidColorBrush(isCenter
                    ? Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xAF, 0x12)   // 中心「游戏」：和菜单 / Link Start 同一个琥珀橙
                    : Windows.UI.Color.FromArgb(0xE6, 0x0D, 0x15, 0x24)),
                BorderBrush = new SolidColorBrush(isCenter
                    ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xD4, 0x79)   // 同 Link Start 的浅琥珀描边
                    : Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                Content = BuildHexNodeContent(defs[i].Glyph, defs[i].Label)
            };

            // 节点下方的说明文字，随节点一起换位缩放
            var caption = new TextBlock
            {
                Text = defs[i].Desc,
                Width = HexNodeSize - 8,
                Margin = new Thickness(0, 6, 0, 0),
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Bottom,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF))
            };

            var wrap = new Grid { Width = HexNodeSize, Height = wrapHeight };
            wrap.Children.Add(btn);
            wrap.Children.Add(caption);

            var tf = new CompositeTransform();
            // 缩放中心对齐六边形中心
            wrap.RenderTransformOrigin = new Point(0.5, HexNodeSize / 2 / wrapHeight);
            wrap.RenderTransform = tf;
            Canvas.SetLeft(wrap, 0);
            Canvas.SetTop(wrap, 0);
            Canvas.SetZIndex(wrap, 10);

            var node = new HexNode { Key = defs[i].Key, Root = wrap, Tf = tf };

            btn.Tag = node;
            btn.Click += HexNode_Click;
            _hexNodes.Add(node);
            DlHexStage.Children.Add(wrap);
        }
    }

    private static StackPanel BuildHexNodeContent(string glyph, string label) => new()
    {
        Spacing = 4,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 22, Foreground = new SolidColorBrush(Colors.White) },
            new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center
            }
        }
    };

    /// <summary>环形半径，跟随下载页内容区尺寸</summary>
    private double HexRadius()
    {
        var w = DlHexStage.ActualWidth;
        var h = DlHexStage.ActualHeight;
        if (w < 10 || h < 10) return 0;
        return Math.Clamp(Math.Min(w, h) * 0.33, 140, 220);
    }

    private Point HexSlotCenter(int slot)
    {
        var cx = DlHexStage.ActualWidth / 2;
        var cy = DlHexStage.ActualHeight / 2;

        // 负位次 = 中心节点（「游戏」）
        if (slot < 0) return new Point(cx, cy);

        // 位次 0 = 正上方（-90°），顺时针每 60° 一个点：右上 / 右下 / 正下 / 左下 / 左上
        var angle = (-90 + slot * 60) * Math.PI / 180.0;
        var r = HexRadius();
        return new Point(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
    }

    /// <summary>节点的左上角坐标（靠 CompositeTransform 平移）</summary>
    private Point HexSlotTopLeft(int slot)
    {
        var c = HexSlotCenter(slot);
        return new Point(c.X - HexNodeSize / 2, c.Y - HexNodeSize / 2);
    }

    private void DlHexStage_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutHexNodes();

    private void LayoutHexNodes()
    {
        if (!_hexBuilt) return;
        if (DlHexStage.ActualWidth < 10 || DlHexStage.ActualHeight < 10) return;

        // 最后一个节点是中心「游戏」，其余按位次排在环上
        for (var i = 0; i < _hexNodes.Count; i++)
            SnapNode(_hexNodes[i], i == _hexNodes.Count - 1 ? -1 : i);

        UpdateHexLinks();

        // 底晕直径约为环半径的 3.2 倍
        if (_hexVignette != null)
        {
            var d = HexRadius() * 3.2;
            _hexVignette.Width = d;
            _hexVignette.Height = d;
            Canvas.SetLeft(_hexVignette, DlHexStage.ActualWidth / 2 - d / 2);
            Canvas.SetTop(_hexVignette, DlHexStage.ActualHeight / 2 - d / 2);
        }

        // 尺寸交给 XAML 的 Stretch + Margin + MaxWidth/MaxHeight

        // 摆好位置后让节点依次淡入
        if (!_hexIntroPlayed)
        {
            _hexIntroPlayed = true;
            PlayHexIntro();
        }
    }

    private void PlayHexIntro()
    {
        for (var i = 0; i < _hexNodes.Count; i++)
        {
            var node = _hexNodes[i];
            node.Root.Opacity = 0;

            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(260),
                BeginTime = TimeSpan.FromMilliseconds(50 * i),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, node.Root);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(fade);
            sb.Begin();
        }
    }

    /// <summary>六边形区域的暗色底晕：中间深、边缘透明</summary>
    private static RadialGradientBrush BuildHexVignetteBrush()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = Windows.UI.Color.FromArgb(0xD9, 0x07, 0x0C, 0x15)
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0.55,
            Color = Windows.UI.Color.FromArgb(0x8C, 0x0A, 0x11, 0x20)
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = Windows.UI.Color.FromArgb(0x00, 0x0A, 0x11, 0x20)
        });
        return brush;
    }

    /// <summary>虚线连线：穿过六个节点的正六边形环</summary>
    private void UpdateHexLinks()
    {
        if (_hexLinks == null) return;
        if (DlHexStage.ActualWidth < 10 || DlHexStage.ActualHeight < 10) return;

        var geo = new PathGeometry();
        var ring = new PathFigure { StartPoint = HexSlotCenter(0), IsClosed = true };
        for (var i = 1; i < 6; i++) ring.Segments.Add(new LineSegment { Point = HexSlotCenter(i) });
        geo.Figures.Add(ring);
        _hexLinks.Data = geo;
    }

    /// <summary>把节点直接摆到某个位次（负位次 = 中心，不缩小）</summary>
    private void SnapNode(HexNode node, int slot)
    {
        var p = HexSlotTopLeft(slot);
        node.Tf.TranslateX = p.X;
        node.Tf.TranslateY = p.Y;

        var scale = slot < 0 ? 1.0 : HexRingScale;
        node.Tf.ScaleX = scale;
        node.Tf.ScaleY = scale;
    }

    /// <summary>点分类节点：先播「换位」特效（被点的飞到中心、中心那个换到它的位置），再切分类</summary>
    private void HexNode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not HexNode node) return;
        if (_hexSwapping) return;                   // 特效期间不响应重复点击

        // 模组加载器暂无独立页面，只写日志
        if (node.Key == "loader")
        {
            Log("六边形「模组加载器」暂未接入页面");
            return;
        }

        _hexSwapping = true;

        var index = _hexNodes.IndexOf(node);
        var center = _hexNodes[^1];

        void Switch()
        {
            SelectDownloadCategory(node.Key);
            Log("下载分类 → " + CategoryName(node.Key));

            // 复位：下次唤出时位置仍是原样
            SnapNode(node, index);
            SnapNode(center, -1);
            _hexSwapping = false;
        }

        // 点中心的「游戏」时直接淡出
        if (index < 0 || ReferenceEquals(node, center))
        {
            FadeOutHexStage(Switch);
            return;
        }

        PlayHexSwap(node, center, index, () => FadeOutHexStage(Switch));
    }

    /// <summary>换位特效：被点的环上节点飞到中心放大，中心节点换到它原来的位置缩小</summary>
    private void PlayHexSwap(HexNode clicked, HexNode center, int index, Action done)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var dur = TimeSpan.FromMilliseconds(260);

        var ringFrom = HexSlotTopLeft(index);
        var centerFrom = HexSlotTopLeft(-1);
        var ringTo = HexSlotTopLeft(-1);
        var centerTo = HexSlotTopLeft(index);

        var sb = new Storyboard();

        AddHexDouble(sb, clicked.Tf, "TranslateX", ringTo.X, dur, ease, ringFrom.X);
        AddHexDouble(sb, clicked.Tf, "TranslateY", ringTo.Y, dur, ease, ringFrom.Y);
        AddHexDouble(sb, clicked.Tf, "ScaleX", 1.0, dur, ease, HexRingScale);
        AddHexDouble(sb, clicked.Tf, "ScaleY", 1.0, dur, ease, HexRingScale);

        AddHexDouble(sb, center.Tf, "TranslateX", centerTo.X, dur, ease, centerFrom.X);
        AddHexDouble(sb, center.Tf, "TranslateY", centerTo.Y, dur, ease, centerFrom.Y);
        AddHexDouble(sb, center.Tf, "ScaleX", HexRingScale, dur, ease, 1.0);
        AddHexDouble(sb, center.Tf, "ScaleY", HexRingScale, dur, ease, 1.0);

        sb.Completed += (_, _) =>
        {
            // 先把终点写回基础值再 Stop
            clicked.Tf.TranslateX = ringTo.X;
            clicked.Tf.TranslateY = ringTo.Y;
            clicked.Tf.ScaleX = 1.0;
            clicked.Tf.ScaleY = 1.0;
            center.Tf.TranslateX = centerTo.X;
            center.Tf.TranslateY = centerTo.Y;
            center.Tf.ScaleX = HexRingScale;
            center.Tf.ScaleY = HexRingScale;

            sb.Stop();
            done();
        };
        sb.Begin();
    }

    /// <summary>切页前把六边形整块淡出</summary>
    private void FadeOutHexStage(Action done)
    {
        var sb = new Storyboard();
        AddHexDouble(sb, DlHexStage, "Opacity", 0,
            TimeSpan.FromMilliseconds(110), new QuadraticEase { EasingMode = EasingMode.EaseIn }, 1);

        sb.Completed += (_, _) =>
        {
            sb.Stop();
            DlHexStage.Opacity = 0;    // Stop 会回到基础值，先压住，免得闪一下
            done();                    // 里面会把它 Collapse
            DlHexStage.Opacity = 1;    // 复位：下次唤回菜单时是不透明的
        };
        sb.Begin();
    }

    private static void AddHexDouble(Storyboard sb, DependencyObject target, string path,
        double to, TimeSpan dur, EasingFunctionBase ease, double? from = null)
    {
        var anim = new DoubleAnimation { To = to, Duration = dur, EasingFunction = ease };
        if (from.HasValue) anim.From = from.Value;
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, path);
        sb.Children.Add(anim);
    }

    // ===== 中心功能面板：把功能页搬进浮层 =====

    private FrameworkElement? PageForFeature(string key) => key switch
    {
        "mods" or "packs" => DownloadPage,
        "saves" => SavesPage,
        "versions" => LaunchPanel,
        "skin" => AccountPage,      // 皮肤卡片已删除，旧映射仍指向账户页
        "settings" => SettingsPage,
        _ => null
    };

    private static string FeatureTitle(string key) => key switch
    {
        "mods" => "模组管理",
        "packs" => "资源包管理",
        "saves" => "存档管理",
        "versions" => "版本设置",
        "skin" => "皮肤设置",
        "settings" => "全局设置",
        _ => ""
    };

    /// <summary>进面板前把页面状态摆好（分类、存档扫描、设置回显）</summary>
    private void PrepareFeaturePage(string key)
    {
        switch (key)
        {
            case "mods":
                _category = "mod";
                EnterDownloadPage();
                SelectDownloadCategory("mod");
                break;

            case "packs":
                _category = "resourcepack";
                EnterDownloadPage();
                SelectDownloadCategory("resourcepack");
                break;

            case "saves":
                RefreshSaves();
                break;

            case "settings":
                SyncMenuStyleCombo();
                break;
        }
    }

    /// <summary>六边形到位后：把功能页搬进圆角浮层，放大淡入</summary>
    private void OpenHexPanel(string key)
    {
        var page = PageForFeature(key);
        if (page == null || _hexFeaturePage != null) return;

        if (page.Parent is Panel parent)
        {
            _hexFeatureIndex = parent.Children.IndexOf(page);
            parent.Children.Remove(page);
        }

        HexPanelContent.Children.Add(page);
        page.Visibility = Visibility.Visible;

        _hexFeature = key;
        _hexFeaturePage = page;
        HexPanelTitle.Text = FeatureTitle(key);
        _hexClosing = false;

        HexLayer.Visibility = Visibility.Visible;
        PlayHexPanelIn();

        // 页面先进可视化树再初始化，入场动画才可见
        PrepareFeaturePage(key);
        Log("六边形主页 · 展开「" + FeatureTitle(key) + "」");
    }

    private void PlayHexPanelIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(230);

        HexPanelScale.ScaleX = 0.94;
        HexPanelScale.ScaleY = 0.94;
        HexPanel.Opacity = 0;
        HexScrim.Opacity = 0;

        var sb = new Storyboard();
        AddHexDouble(sb, HexPanelScale, "ScaleX", 1, dur, ease, 0.94);
        AddHexDouble(sb, HexPanelScale, "ScaleY", 1, dur, ease, 0.94);
        AddHexDouble(sb, HexPanel, "Opacity", 1, dur, ease, 0);
        AddHexDouble(sb, HexScrim, "Opacity", 0.55, dur, ease, 0);
        sb.Begin();
    }

    private void PlayHexPanelOut(Action done)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(160);

        var sb = new Storyboard();
        AddHexDouble(sb, HexPanelScale, "ScaleX", 0.94, dur, ease, 1);
        AddHexDouble(sb, HexPanelScale, "ScaleY", 0.94, dur, ease, 1);
        AddHexDouble(sb, HexPanel, "Opacity", 0, dur, ease, 1);
        AddHexDouble(sb, HexScrim, "Opacity", 0, dur, ease, 0.55);
        sb.Completed += (_, _) =>
        {
            sb.Stop();
            done();
        };
        sb.Begin();
    }

    /// <summary>面板内容用合成层的圆角裁剪</summary>
    private void HexPanelContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(HexPanelContent);
            var compositor = visual.Compositor;
            var geo = compositor.CreateRoundedRectangleGeometry();
            geo.CornerRadius = new Vector2(12, 12);
            geo.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
            visual.Clip = compositor.CreateGeometricClip(geo);
        }
        catch
        {
            // 不支持几何裁剪时忽略
        }
    }

    private void HexPanelClose_Click(object sender, RoutedEventArgs e) => CloseHexPanel();

    private void HexScrim_Tapped(object sender, TappedRoutedEventArgs e) => CloseHexPanel();

    /// <summary>关闭面板：面板先缩回淡出，然后六边形反向换位复位</summary>
    private void CloseHexPanel()
    {
        if (_hexFeaturePage == null || _hexClosing) return;
        _hexClosing = true;

        PlayHexPanelOut(() =>
        {
            RestoreFeaturePage();
            HexLayer.Visibility = Visibility.Collapsed;
            _hexClosing = false;

            // 下载页被搬进浮层时，关闭后要放回可见状态
            if (_currentPage == "download") DownloadPage.Visibility = Visibility.Visible;
        });
    }

    /// <summary>把功能页还回内容区（本层不负责显隐，由调用方决定）</summary>
    private void RestoreFeaturePage()
    {
        var page = _hexFeaturePage;
        _hexFeaturePage = null;
        _hexFeature = null;
        HexPanelContent.Children.Clear();
        if (page == null) return;

        page.Visibility = Visibility.Collapsed;
        if (_contentGrid != null)
        {
            var idx = Math.Clamp(_hexFeatureIndex, 0, _contentGrid.Children.Count);
            _contentGrid.Children.Insert(idx, page);
        }
    }

    // ===== 存档页 =====
    private void RefreshSaves()
    {
        var inst = InstanceList.SelectedItem as Instance
                   ?? (InstanceList.ItemsSource as List<Instance>)?.FirstOrDefault();

        if (inst == null)
        {
            SavesHint.Text = "还没有游戏实例，先在「版本设置」里建一个。";
            SavesList.ItemsSource = null;
            SavesEmpty.Text = "没有可用的实例。";
            SavesEmpty.Visibility = Visibility.Visible;
            return;
        }

        var dir = Path.Combine(_instanceManager.GetGameDir(inst.Name), "saves");
        SavesHint.Text = $"实例「{inst.DisplayName}」的存档目录：{dir}";

        var list = new List<SaveEntry>();
        string[] subDirs;
        try
        {
            subDirs = Directory.Exists(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>();
        }
        catch
        {
            subDirs = Array.Empty<string>();
        }

        foreach (var d in subDirs)
        {
            try
            {
                var info = new DirectoryInfo(d);
                list.Add(new SaveEntry
                {
                    Name = info.Name,
                    Dir = d,
                    Info = $"最近修改 {info.LastWriteTime:yyyy-MM-dd HH:mm}",
                    Ticks = info.LastWriteTime.Ticks
                });
            }
            catch
            {
                // 目录被占用或权限不足时跳过
            }
        }

        list = list.OrderByDescending(x => x.Ticks).ToList();
        SavesList.ItemsSource = list;

        SavesEmpty.Text = Directory.Exists(dir)
            ? "这个实例还没有存档，进游戏建一个世界就会出现在这里。"
            : "存档目录还不存在，第一次启动这个实例后会自动创建。";
        SavesEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        JigsawHost.Instance.NotifyHostRefreshed("saves");
    }

    private void SavesOpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var inst = InstanceList.SelectedItem as Instance
                   ?? (InstanceList.ItemsSource as List<Instance>)?.FirstOrDefault();
        if (inst == null) return;

        var dir = Path.Combine(_instanceManager.GetGameDir(inst.Name), "saves");
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("打开存档目录失败：" + ex.Message);
        }
    }

    private void SaveOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string dir) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("打开存档失败：" + ex.Message);
        }
    }

    /// <summary>菜单顶部账户区 → 打开账户页</summary>
    private void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel("account");
        CloseMenu();
    }

    /// <summary>Link Start 按钮边缘的流光：两条渐变光弧反向绕圈 + 外圈呼吸光晕</summary>
    private void StartLaunchRingAnimation()
    {
        // 位移量等于虚线周期，走完正好接上
        StartDashRun(LaunchRing, -183, TimeSpan.FromSeconds(2.4));   // 主光弧
        StartDashRun(LaunchRing2, 298, TimeSpan.FromSeconds(3.2));   // 副光弧，反向更慢

        var breathe = new DoubleAnimation
        {
            From = 0.10,
            To = 0.28,
            Duration = TimeSpan.FromSeconds(1.8),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(breathe, LaunchHalo);
        Storyboard.SetTargetProperty(breathe, "Opacity");

        var halo = new Storyboard();
        halo.Children.Add(breathe);
        halo.Begin();
    }

    private static void StartDashRun(Microsoft.UI.Xaml.Shapes.Rectangle ring, double to, TimeSpan duration)    {
        var run = new DoubleAnimation
        {
            From = 0,
            To = to,
            Duration = duration,
            RepeatBehavior = RepeatBehavior.Forever,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(run, ring);
        Storyboard.SetTargetProperty(run, "StrokeDashOffset");

        var sb = new Storyboard();
        sb.Children.Add(run);
        sb.Begin();
    }

    /// <summary>背景主色变化后平滑过渡到光弧与光晕</summary>
    private void ApplyBackdropColor(Windows.UI.Color color)
    {
        if (!_backdropLogged)   // 只在第一次取到色时记一条，方便在 F3 日志里确认取色是否真的生效
        {
            _backdropLogged = true;
            Log($"背景取色已启用，当前主色 #{color.R:X2}{color.G:X2}{color.B:X2}");
        }

        // 直接赋值颜色
        RingStopCore.Color = color;
        RingStopHot.Color = Lighter(color, 0.45f);
        Ring2StopCore.Color = Lighter(color, 0.25f);
        HaloBrush.Color = color;

        // 把主色染进玻璃边缘的色散
        GlassRuntime.SetAccentColor(color);
    }

    /// <summary>把取到的主色往白色方向提一档，作为光弧的高光色</summary>
    private static Windows.UI.Color Lighter(Windows.UI.Color c, float k)
    {
        byte Up(byte v) => (byte)Math.Clamp(v + (255 - v) * k, 0, 255);
        return Windows.UI.Color.FromArgb(255, Up(c.R), Up(c.G), Up(c.B));
    }

    private void SlideIn(UIElement panel)
    {
        var tf = new TranslateTransform { X = 36 };
        panel.RenderTransform = tf;

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, panel);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation
        {
            From = 36,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, tf);
        Storyboard.SetTargetProperty(slide, "X");

        var sb = new Storyboard();
        sb.Children.Add(fade);
        sb.Children.Add(slide);
        sb.Begin();
    }

    // ===== 账户 =====

    /// <summary>重建账户列表期间忽略单选按钮回调</summary>
    private bool _rebuildingAccountList;

    /// <summary>正在刷新某个账户的远端资料，防止连点</summary>
    private bool _accountRefreshing;

    /// <summary>新建离线账户：名称由用户输入</summary>
    private async void AddOfflineAccount_Click(object sender, RoutedEventArgs e)
    {
        var name = await PromptAsync("添加离线账户", "输入玩家名称（1~16 个字符，不能有空格）：", "");
        if (name == null) return;                 // 取消

        var problem = ValidateOfflineName(name, null);
        if (problem != null)
        {
            await ShowMessageAsync(problem);
            return;
        }

        name = name.Trim();
        _settings.AddOrUpdateAccount(AppSettings.MakeOfflineAccount(name));
        _settings.Save();
        RefreshAccount();
        Log($"已添加离线账户：{name}");
    }

    /// <summary>账户类型的中文名</summary>
    private static string AccountTypeLabel(AccountInfo account) =>
        account.IsMicrosoft ? "微软账户"
        : account.IsExternal ? "外置账户"
        : account.IsComet ? "彗星账户"
        : "离线账户";

    /// <summary>外置账户后面缀上皮肤站名字（预置的用简称，自建的用域名）</summary>
    private static string ExternalServerSuffix(AccountInfo account)
    {
        if (!account.IsExternal || account.ServerUrl.Length == 0) return "";

        var preset = YggdrasilService.Presets.FirstOrDefault(
            p => string.Equals(p.ApiRoot, account.ServerUrl, StringComparison.OrdinalIgnoreCase));
        if (preset.Name is { Length: > 0 }) return " · " + preset.Name;

        try { return " · " + new Uri(account.ServerUrl).Host; } catch { return ""; }
    }

    // ===== 外置登录（Yggdrasil / authlib-injector） =====

    /// <summary>点皮肤站卡片：Tag 是 Yggdrasil API 根，空 = 其他皮肤站（要手填地址）</summary>
    private async void SkinStationLogin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        await ExternalLoginAsync(null, button.Tag as string ?? "");
    }

    /// <summary>皮肤站显示名：预置的用简称，自建的用域名</summary>
    private static string StationName(string apiRoot)
    {
        var preset = YggdrasilService.Presets.FirstOrDefault(
            p => string.Equals(p.ApiRoot, apiRoot, StringComparison.OrdinalIgnoreCase));
        if (preset.Name is { Length: > 0 }) return preset.Name;

        try { return new Uri(apiRoot).Host; } catch { return "皮肤站"; }
    }

    /// <param name="renew">重新登录已有账户：服务器与用户名预填，只需再输密码</param>
    /// <param name="presetApi">已经选好的皮肤站 API 根；空表示「其他皮肤站」，要手填地址</param>
    private async Task ExternalLoginAsync(AccountInfo? renew, string presetApi = "")
    {
        var apiRoot = presetApi.Length > 0 ? presetApi : renew?.ServerUrl ?? "";
        var known = apiRoot.Length > 0;

        var urlBox = new TextBox { Text = apiRoot, PlaceholderText = "https://皮肤站域名/api/yggdrasil" };
        var userBox = new TextBox { Text = renew?.Name ?? "", PlaceholderText = "皮肤站邮箱（不是角色名）" };
        var passBox = new PasswordBox { PlaceholderText = "皮肤站密码" };

        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };

        if (known)
        {
            // 站点已经定了，这里只问账号密码
            panel.Children.Add(new TextBlock { Text = "登录到 " + StationName(apiRoot), FontSize = 13 });
        }
        else
        {
            panel.Children.Add(new TextBlock { Text = "皮肤站 API 地址", FontSize = 12 });
            panel.Children.Add(urlBox);
            panel.Children.Add(new TextBlock
            {
                Text = "例：LittleSkin 填 https://littleskin.cn/api/yggdrasil",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7
            });
        }

        panel.Children.Add(new TextBlock { Text = "邮箱 / 用户名", FontSize = 12 });
        panel.Children.Add(userBox);
        panel.Children.Add(new TextBlock { Text = "密码", FontSize = 12 });
        panel.Children.Add(passBox);

        var dialog = new ContentDialog
        {
            Title = renew != null ? "重新登录外置账户" : known ? "登录 " + StationName(apiRoot) : "外置登录",
            Content = panel,
            PrimaryButtonText = "登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var account = userBox.Text.Trim();
        var password = passBox.Password;
        if (account.Length == 0 || password.Length == 0)
        {
            await ShowMessageAsync("邮箱 / 用户名和密码都要填。");
            return;
        }

        try
        {
            var input = known ? apiRoot : urlBox.Text.Trim();
            Log("外置登录：正在连接 " + input);
            var resolved = await YggdrasilService.ResolveApiRootAsync(input, CancellationToken.None);
            var result = await YggdrasilService.LoginAsync(resolved, account, password, CancellationToken.None);

            // 外置账户的 clientToken 复用 RefreshToken 字段存
            var info = new AccountInfo
            {
                Type = "外置",
                Name = result.Name,
                Uuid = result.Uuid,
                AccessToken = result.AccessToken,
                RefreshToken = result.ClientToken,
                ServerUrl = resolved
            };

            _settings.AddOrUpdateAccount(info);
            _settings.Save();
            RefreshAccount();
            Log($"外置登录成功：{result.Name}（{resolved}）");
        }
        catch (Exception ex)
        {
            Log("外置登录失败：" + ex.Message);
            await ShowMessageAsync("外置登录失败：\n" + ex.Message);
        }
    }

    // ===== 彗星账户（官网账号，登录后就是账户列表里一个能进游戏的账户） =====

    private async void CometAccount_Click(object sender, RoutedEventArgs e) => await CometAccountLoginAsync(null);

    /// <summary>
    /// 彗星账户的游戏名（也是查皮肤用的玩家名）：
    /// ① 服务端下发的 mc_name，即皮肤站 /skinapi 用的名字，永远优先；
    /// ② 昵称本身符合 MC 名规则时可用（纯英文昵称的用户）；
    /// ③ 兜底才用账号名过滤成 ASCII（QQ 号 / 邮箱前缀），保持原有行为。
    /// </summary>
    private static string PickCometPlayerName(CometSession session)
    {
        if (IsValidMcName(session.PlayerName)) return session.PlayerName.Trim();
        if (IsValidMcName(session.Nickname)) return session.Nickname.Trim();

        var candidate = (session.Username ?? "").Trim();
        var at = candidate.IndexOf('@');
        if (at > 0) candidate = candidate[..at];

        var clean = new string(candidate.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
        if (clean.Length > 16) clean = clean[..16];
        return clean.Length >= 3 ? clean : "";
    }

    /// <summary>MC ID 规则：3-16 位 ASCII 字母 / 数字 / 下划线（中文昵称会被拒绝）</summary>
    private static bool IsValidMcName(string text)
    {
        var trimmed = (text ?? "").Trim();
        return trimmed.Length is >= 3 and <= 16
               && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    /// <summary>彗星账户登录 / 注册：成功后写进账户列表，之后和离线账户一样点启动就进游戏</summary>
    private async Task CometAccountLoginAsync(AccountInfo? renew)
    {
        var modeBox = new ComboBox
        {
            ItemsSource = new[] { "登录", "注册" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var accountBox = new TextBox { Text = renew?.Name ?? "", PlaceholderText = "QQ 号或邮箱" };
        var passwordBox = new PasswordBox { PlaceholderText = "密码（至少 6 位）" };
        var nicknameBox = new TextBox { PlaceholderText = "昵称（可留空，默认同账号）" };
        var codeBox = new TextBox { PlaceholderText = "邮箱验证码", Width = 180 };
        var sendButton = new Button
        {
            Content = "获取验证码",
            Padding = new Thickness(12, 6, 12, 6),
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var registerPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        registerPanel.Children.Add(new TextBlock { Text = "昵称", FontSize = 12 });
        registerPanel.Children.Add(nicknameBox);
        registerPanel.Children.Add(new TextBlock
        {
            Text = "邮箱验证码（用 QQ 号注册也要填自己的邮箱收码）",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
        var codeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        codeRow.Children.Add(codeBox);
        codeRow.Children.Add(sendButton);
        registerPanel.Children.Add(codeRow);

        // 报错必须显示在对话框里：SAO 提示框在 RootGrid 内，会被 ContentDialog 的弹层盖住看不见
        var inlineBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Severity = InfoBarSeverity.Error
        };

        void ShowInline(string message, bool error = true)
        {
            inlineBar.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Success;
            inlineBar.Message = message;
            inlineBar.IsOpen = true;
        }

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(inlineBar);
        panel.Children.Add(modeBox);
        panel.Children.Add(new TextBlock { Text = "账号", FontSize = 12 });
        panel.Children.Add(accountBox);
        panel.Children.Add(new TextBlock { Text = "密码", FontSize = 12 });
        panel.Children.Add(passwordBox);
        panel.Children.Add(registerPanel);

        modeBox.SelectionChanged += (_, _) =>
            registerPanel.Visibility = modeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

        sendButton.Click += async (_, _) =>
        {
            var account = accountBox.Text.Trim();
            if (account.Length == 0)
            {
                ShowInline("先填账号。");
                return;
            }

            sendButton.IsEnabled = false;
            try
            {
                var (ok, msg) = await CometAccountService.SendCodeAsync(account, CancellationToken.None);
                Log("彗星账户验证码：" + msg);
                ShowInline(msg, ok);
                if (!ok) return;

                for (var seconds = 60; seconds > 0; seconds--)
                {
                    sendButton.Content = $"{seconds}s";
                    await Task.Delay(1000);
                }
            }
            catch (Exception ex)
            {
                ShowInline("发送验证码失败：" + ex.Message);
            }
            finally
            {
                sendButton.Content = "获取验证码";
                sendButton.IsEnabled = true;
            }
        };

        var dialog = new ContentDialog
        {
            Title = renew != null ? "重新登录彗星账户" : "彗星账户",
            Content = panel,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        var successMessage = "";

        // 校验 / 请求失败一律留在框里显示，不关框（原来先关框再弹 SAO 提示，被对话框盖住）
        async Task<bool> SubmitAsync()
        {
            var acc = accountBox.Text.Trim();
            var pwd = passwordBox.Password;
            if (acc.Length == 0 || pwd.Length == 0)
            {
                ShowInline("账号和密码都要填。");
                return false;
            }

            var registering = modeBox.SelectedIndex == 1;
            try
            {
                var (ok, msg) = registering
                    ? await CometAccountService.RegisterAsync(acc, pwd, codeBox.Text.Trim(), nicknameBox.Text.Trim(),
                        CancellationToken.None)
                    : await CometAccountService.LoginAsync(acc, pwd, CancellationToken.None);

                Log($"彗星账户{(registering ? "注册" : "登录")}{(ok ? "成功" : "失败")}：{msg}");
                if (!ok)
                {
                    ShowInline(msg);
                    return false;
                }

                var session = CometAccountService.Current;
                if (session == null)
                {
                    ShowInline("登录成功了，但没拿到账号信息，请重试。");
                    return false;
                }

                var playerName = PickCometPlayerName(session);
                if (playerName.Length == 0)
                {
                    ShowInline("服务端还没给这个账号分配游戏名。\n"
                        + "稍后重试，或到官网个人中心确认账号状态。");
                    return false;
                }

                // 已经有彗星账户就直接更新它：只换名字和令牌，UUID 保持原样
                // （离线存档按 UUID 存，改了 UUID 老进度就找不到了）
                // 按游戏名认领：同一个账号重新登录只更新它自己，不会把别的彗星账户顶掉
                var existing = renew ?? _settings.Accounts.FirstOrDefault(a => a.IsComet &&
                    string.Equals(a.Name, playerName, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    var oldName = existing.Name;
                    existing.Name = playerName;
                    existing.AccessToken = session.Token;
                    existing.RefreshToken = session.Token;
                    if (string.IsNullOrWhiteSpace(existing.Uuid))
                        existing.Uuid = OfflineAccount.GetOfflineUuid(playerName);

                    _settings.Save();
                    RefreshAccount();

                    if (!string.Equals(oldName, playerName, StringComparison.Ordinal))
                        Log($"彗星账户游戏名已同步：{oldName} → {playerName}（UUID 未变）");
                }
                else
                {
                    // 第一次登录：彗星账户本质是「带身份校验的离线账户」，UUID 按游戏名算
                    var info = new AccountInfo
                    {
                        Type = "彗星",
                        Name = playerName,
                        Uuid = OfflineAccount.GetOfflineUuid(playerName),
                        AccessToken = session.Token,
                        RefreshToken = session.Token
                    };

                    _settings.AddOrUpdateAccount(info);
                    _settings.Save();
                    RefreshAccount();
                }

                Log($"彗星账户已加入账户列表：{playerName}"
                    + (session.Nickname.Length > 0 ? $"（昵称 {session.Nickname}）" : "")
                    + $"（接口 {CometAccountService.CurrentEndpoint}）");

                var kicked = session.Kicked.Count > 0
                    ? "\n\n该账号最多同时在线 3 台设备，已自动退出：" + string.Join("、", session.Kicked)
                    : "";
                successMessage = msg + "\n\n游戏内名字：" + playerName + kicked;
                return true;
            }
            catch (Exception ex)
            {
                Log("彗星账户请求失败：" + ex.Message);
                ShowInline("请求失败：" + ex.Message);
                return false;
            }
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;

            try
            {
                inlineBar.IsOpen = false;
                args.Cancel = !await SubmitAsync();   // 失败就别关框，让用户看着错误改
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (successMessage.Length > 0) await ShowMessageAsync(successMessage);
    }

    /// <summary>把彗星会话切到这个账户；本机没有它的登录态就返回 false</summary>
    private static bool EnsureCometSession(AccountInfo account)
    {
        if (account.AccessToken.Length == 0) return false;

        CometAccountService.Load();
        if (CometAccountService.Current is { } current &&
            string.Equals(current.Token, account.AccessToken, StringComparison.Ordinal))
        {
            return true;
        }

        return CometAccountService.Activate(account.AccessToken);
    }

    /// <summary>彗星登录态失效：只清这个账户的 token，UUID 与名字保留</summary>
    private void DropCometAccount(AccountInfo account)
    {
        account.AccessToken = "";
        account.RefreshToken = "";
        _settings.Save();
        RefreshAccount();
    }

    /// <summary>
    /// 启动时恢复彗星账户：读本地会话 → 走一次 me → 把昵称 / 游戏名 / 头像同步到本地。
    /// 「后台改了名、换了皮肤，启动器永远不知道」就是缺这一步。
    /// </summary>
    private async Task RestoreCometAccountAsync()
    {
        // 多账户：优先校验当前选中的彗星账户，没选中就退到第一个彗星账户
        var selected = _settings.Accounts.ElementAtOrDefault(_settings.SelectedAccountIndex);
        var account = selected is { IsComet: true } ? selected : _settings.Accounts.FirstOrDefault(a => a.IsComet);
        if (account == null) return;

        if (!EnsureCometSession(account)) return;

        try
        {
            var (ok, code, message) = await CometAccountService.RefreshAsync(CancellationToken.None);
            if (!ok)
            {
                // 服务端 v1.4：封禁主判定是 code 5（已被吊销 token 时后续请求会变 code 10），msg 关键字只作兜底
            var banned = code == 5 || (code > 0 && (message.Contains("封禁") || message.Contains("封号") || message.Contains("申诉")));

                if (code == 10 || banned)
                {
                    DropCometAccount(account);
                    Log(banned
                        ? $"彗星账户已被封禁：{account.Name} —— {message}"
                        : "彗星账户登录已失效（token 过期或被踢下线），请点「重新登录彗星账户」");
                    if (banned) await ShowMessageAsync("这个彗星账户已经被封禁：\n" + message);
                }
                else
                {
                    // 网络 / 服务端异常：保留本地数据，别把用户踢下线
                    Log("彗星账户资料刷新失败：" + message);
                }

                return;
            }
        }
        catch (Exception ex)
        {
            Log("彗星账户资料刷新出错：" + ex.Message);
            return;
        }

        if (CometAccountService.Current is not { } fresh) return;

        account.AccessToken = fresh.Token;
        account.RefreshToken = fresh.Token;

        // 游戏名以服务端 mc_name 为准；UUID 保持不变，免得好好的存档找不到
        var playerName = PickCometPlayerName(fresh);
        if (playerName.Length > 0 && !string.Equals(playerName, account.Name, StringComparison.Ordinal))
        {
            Log($"彗星账户游戏名已同步：{account.Name} → {playerName}（UUID 未变）");
            account.Name = playerName;
        }

        _settings.Save();
        RefreshAccount();

        Log($"彗星账户已同步：昵称 {(fresh.Nickname.Length > 0 ? fresh.Nickname : "（未设置）")}，"
            + $"游戏名 {account.Name}");
    }

    /// <summary>设备管理：列出该账号的在线设备，可以踢掉不认识的机器</summary>
    private async Task CometDevicesAsync(AccountInfo account)
    {
        if (!EnsureCometSession(account))
        {
            await ShowMessageAsync("这个彗星账户的登录令牌不在本机了，先点「重新登录彗星账户」再管理设备。");
            return;
        }

        var hint = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextSecondaryBrush")
        };
        var list = new StackPanel { Spacing = 8 };

        var panel = new StackPanel { Spacing = 12, MinWidth = 460 };
        panel.Children.Add(hint);
        panel.Children.Add(list);

        async Task ReloadAsync()
        {
            hint.Text = "正在读取设备列表…";
            list.Children.Clear();

            var (devices, max, message) = await CometAccountService.GetDevicesAsync(CancellationToken.None);
            if (message.Length > 0)
            {
                hint.Text = message;
                return;
            }

            hint.Text = $"最多同时在线 {max} 台。第 {max + 1} 台登录时会自动踢掉最久没活动的那台。";

            foreach (var device in devices)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // 服务端可能没拿到设备名 / 系统（老客户端没上报），空值给个明确的兜底文案
                var deviceLabel = (device.Name.Length > 0 ? device.Name : "未上报设备名") + (device.Current ? "（本机）" : "");
                var deviceOs = device.Os.Length > 0 ? device.Os : "未上报系统";
                var deviceIp = device.Ip.Length > 0 ? device.Ip : "未知 IP";
                var deviceSeen = device.LastSeen.Length > 0 ? device.LastSeen : "—";

                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock
                {
                    Text = deviceLabel,
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = ThemeBrush("TextPrimaryBrush")
                });
                info.Children.Add(new TextBlock
                {
                    Text = $"{deviceOs}  ·  {deviceIp}  ·  最后活跃 {deviceSeen}",
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeBrush("TextSecondaryBrush")
                });
                row.Children.Add(info);

                if (!device.Current)
                {
                    var kick = new Button
                    {
                        Content = "踢出",
                        Padding = new Thickness(12, 4, 12, 4),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    kick.Click += async (_, _) =>
                    {
                        var (ok, msg) = await CometAccountService.KickAsync(device, CancellationToken.None);
                        Log("彗星账户设备管理：" + msg);

                        // 对话框开着的时候 SAO 提示框会被盖住，错误直接写进对话框的说明行
                        if (ok) await ReloadAsync();
                        else hint.Text = "踢设备失败：" + msg;
                    };
                    Grid.SetColumn(kick, 1);
                    row.Children.Add(kick);
                }

                list.Children.Add(row);
            }
        }

        _ = ReloadAsync();

        var dialog = new ContentDialog
        {
            Title = "设备管理",
            Content = panel,
            PrimaryButtonText = "关闭",
            XamlRoot = RootGrid.XamlRoot
        };

        await dialog.ShowAsync();
    }

    /// <summary>离线名检查：非空、≤16、无空格、不与已有离线账户重名</summary>
    private string? ValidateOfflineName(string raw, AccountInfo? self)
    {
        var name = (raw ?? "").Trim();
        if (name.Length == 0) return "名称不能为空。";
        if (name.Length > 16) return "名称最长 16 个字符。";
        if (name.Any(char.IsWhiteSpace)) return "名称里不能有空格。";

        var dup = _settings.Accounts.Any(a =>
            !ReferenceEquals(a, self) && !a.IsMicrosoft && !a.IsExternal && !a.IsComet &&
            string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

        return dup ? "已经有同名离线账户了。" : null;
    }

    /// <summary>点账户行左边的圆点：切换当前使用的账户</summary>
    private void SelectAccount(int index)
    {
        if (_rebuildingAccountList) return;
        if (index < 0 || index >= _settings.Accounts.Count) return;
        if (_settings.SelectedAccountIndex == index) return;

        var target = _settings.Accounts[index];

        _settings.SelectedAccountIndex = index;
        _settings.Save();
        RefreshAccount();
        Log("已切换账户：" + target.Name);

        // 彗星账户各自一把 token：切过去时必须激活对应会话，
        // 否则设备管理 / 改名 / 刷新会用上一个账户的身份（表现就是「登一个顶一个」）
        if (!target.IsComet) return;

        if (target.AccessToken.Length > 0 && !EnsureCometSession(target))
        {
            Log($"彗星账户 {target.Name} 的本机登录已失效，需要重新登录");
        }

        // 切过去顺手校一次 me：后台改名 / 换皮肤这次就能同步
        _ = RestoreCometAccountAsync();
    }

    /// <summary>
    /// 彗星账户改名：服务端 v1.4 起免邮箱验证码，填新名字直接确认（频率由服务端限制）。
    /// 改名成功后服务端会把皮肤绑定迁到新名字，这里重新拉一次 me，本地只换名字不换 UUID。
    /// </summary>
    private async Task CometRenameAsync(AccountInfo account)
    {
        if (!EnsureCometSession(account))
        {
            await ShowMessageAsync("这个彗星账户的登录令牌不在本机了，先点「重新登录彗星账户」再改名。");
            return;
        }

        var input = await PromptAsync("修改游戏名",
            $"新的游戏名（3–16 位字母 / 数字 / 下划线，24 小时内最多改 5 次）：\n当前游戏名：{account.Name}", account.Name);
        if (input == null) return;

        var problem = CometAccountService.ValidateMcName(input);
        if (problem != null)
        {
            await ShowMessageAsync(problem);
            return;
        }

        var newName = input.Trim();
        if (string.Equals(newName, account.Name, StringComparison.Ordinal))
        {
            await ShowMessageAsync("新游戏名和当前的一样，不用改。");
            return;
        }

        // 服务端 v1.4 起改名免验证码：新名字直接提交，格式 / 撞名 / 24 小时 5 次由服务端把关
        var (ok, message, finalName, skinMigrated) =
            await CometAccountService.SetMcNameAsync(newName, null, CancellationToken.None);
        Log("彗星账户改名：" + message);
        if (!ok)
        {
            await ShowMessageAsync(message);
            return;
        }

        // 服务端已把皮肤绑定迁到新名字：重新拉一次 me（昵称 / 头像 / 设备也可能变）
        await CometAccountService.RefreshAsync(CancellationToken.None);

        var oldName = account.Name;
        if (finalName.Length > 0 && !string.Equals(finalName, oldName, StringComparison.Ordinal))
        {
            account.Name = finalName;      // UUID 保持原样，离线存档还找得到
            _settings.Save();
            Log($"彗星账户游戏名已同步：{oldName} → {finalName}（UUID 未变）");
        }

        RefreshAccount();

        var skinNote = skinMigrated
            ? "皮肤绑定已跟着迁到新名字，下次打开菜单（或重启启动器）皮肤预览就是新的了。"
            : "这个账号本来没有绑定皮肤，去官网个人中心绑一张就会显示。";

        await ShowMessageAsync($"游戏名已改成 {account.Name}。\n{skinNote}");
    }

    private async Task RenameAccountAsync(int index)
    {
        if (index < 0 || index >= _settings.Accounts.Count) return;
        var acc = _settings.Accounts[index];

        if (acc.IsComet)
        {
            await CometRenameAsync(acc);
            return;
        }

        if (acc.IsMicrosoft || acc.IsExternal)
        {
            await ShowMessageAsync(acc.IsMicrosoft
                ? "微软账户的名称由官方档案决定，不能在这里改。"
                : "外置账户的名称由皮肤站档案决定，不能在这里改。");
            return;
        }

        var name = await PromptAsync("重命名离线账户", "新的玩家名称：", acc.Name);
        if (name == null) return;

        var problem = ValidateOfflineName(name, acc);
        if (problem != null)
        {
            await ShowMessageAsync(problem);
            return;
        }

        // 改名后重建账户对象（UUID 与名称对应）
        _settings.Accounts[index] = AppSettings.MakeOfflineAccount(name.Trim());
        _settings.Save();
        RefreshAccount();
        Log($"离线账户已重命名：{acc.Name} → {name.Trim()}");
    }

    /// <summary>复制离线账户：名字自动追加 _2 / _3 …（Minecraft 名称有 16 字符上限）</summary>
    private void CloneAccount(int index)
    {
        if (index < 0 || index >= _settings.Accounts.Count) return;
        var src = _settings.Accounts[index];

        // 微软 / 外置 / 彗星账户不支持复制（名字和令牌都由各自的服务端决定）
        if (src.IsMicrosoft || src.IsExternal || src.IsComet) return;

        var copy = AppSettings.MakeOfflineAccount(UniqueOfflineName(src.Name));
        _settings.AddOrUpdateAccount(copy);
        _settings.Save();
        RefreshAccount();
        Log("已复制离线账户：" + copy.Name);
    }

    private string UniqueOfflineName(string baseName)
    {
        baseName = string.IsNullOrEmpty(baseName) ? "Player" : baseName;

        for (var i = 2; i < 100; i++)
        {
            var suffix = "_" + i;
            var head = baseName.Length + suffix.Length > 16
                ? baseName[..Math.Max(1, 16 - suffix.Length)]
                : baseName;
            var candidate = head + suffix;
            if (_settings.Accounts.All(a => !string.Equals(a.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return baseName;
    }

    // ===== 刷新账户数据（账户行右侧按钮） =====

    /// <summary>
    /// 刷新一行账户的远端资料：续期令牌、重新读取名字 / 头像 / 皮肤。
    /// 离线账户是纯本地的，界面上不显示这个按钮。
    /// </summary>
    private async Task RefreshAccountDataAsync(AccountInfo account, int index)
    {
        if (_accountRefreshing) return;
        if (!account.IsMicrosoft && !account.IsExternal && !account.IsComet) return;
        if (index < 0 || index >= _settings.Accounts.Count) return;

        _accountRefreshing = true;
        var log = new Progress<string>(Log);
        try
        {
            if (account.IsMicrosoft)
                await RefreshMicrosoftAccountAsync(account, index, log);
            else if (account.IsExternal)
                await RefreshExternalAccountAsync(account);
            else
                await RefreshCometAccountAsync(account);
        }
        catch (Exception ex)
        {
            Log("刷新账户数据失败：" + ex.Message);
            await ShowMessageAsync("刷新账户数据失败：\n" + ex.Message);
        }
        finally
        {
            _accountRefreshing = false;
        }
    }

    /// <summary>微软账户：刷新令牌换新 access token，并重新读一遍档案（名字 / 皮肤）</summary>
    private async Task RefreshMicrosoftAccountAsync(AccountInfo account, int index, IProgress<string> log)
    {
        if (!_settings.HasMicrosoftClientId)
        {
            await ShowMessageAsync("刷新账户数据：\n还没填微软登录的 Client ID，先去设置页填好再刷新。");
            return;
        }

        if (string.IsNullOrEmpty(account.RefreshToken))
        {
            await ShowMessageAsync("刷新账户数据：\n这个微软账户没保存刷新令牌，点「重新登录微软账户」再试。");
            return;
        }

        Log("正在刷新微软账户数据：" + account.Name);
        var access = await MicrosoftAuth.RefreshMicrosoftTokenAsync(
            _settings.EffectiveMicrosoftClientId, account.RefreshToken, CancellationToken.None);
        var fresh = await MicrosoftAuth.LoginWithMicrosoftAsync(access, account.RefreshToken, log,
            CancellationToken.None);

        var old = account.Name;
        _settings.Accounts[index] = fresh;
        _settings.Save();
        RefreshAccount();

        Log($"微软账户数据已刷新：{old} → {fresh.Name}");
        await ShowMessageAsync("刷新完成\n\n" + (old == fresh.Name
            ? $"微软账户：{fresh.Name}\n令牌已续期，资料已重新读取。"
            : $"微软账户已改名：{old} → {fresh.Name}\n令牌与资料都已同步。"));
    }

    /// <summary>外置账户：令牌失效就续期，再按 UUID 读回角色最新名字，皮肤跟着重取</summary>
    private async Task RefreshExternalAccountAsync(AccountInfo account)
    {
        if (string.IsNullOrWhiteSpace(account.ServerUrl) || string.IsNullOrEmpty(account.AccessToken))
        {
            await ShowMessageAsync("刷新账户数据：\n这个外置账户缺少服务器地址或令牌，请重新登录一次。");
            return;
        }

        Log($"正在刷新外置账户数据：{account.Name}（{StationName(account.ServerUrl)}）");

        if (!await YggdrasilService.ValidateAsync(account.ServerUrl, account.AccessToken, account.RefreshToken,
                CancellationToken.None))
        {
            Log("外置令牌已失效，正在续期…");
            var (newAccess, newClient) = await YggdrasilService.RefreshAsync(account.ServerUrl,
                account.AccessToken, account.RefreshToken, CancellationToken.None);
            account.AccessToken = newAccess;
            account.RefreshToken = newClient;
            Log("外置令牌已续期。");
        }

        var renamed = "";
        var latest = await YggdrasilService.GetProfileNameAsync(account.ServerUrl, account.Uuid,
            CancellationToken.None);

        if (latest.Length > 0 && !string.Equals(latest, account.Name, StringComparison.Ordinal))
        {
            var old = account.Name;
            if (ExternalNameTaken(account, latest))
            {
                Log($"皮肤站角色名已变成 {latest}，但列表里已有同名账户，先保留旧名字。");
            }
            else
            {
                account.Name = latest;
                renamed = $"\n角色已改名：{old} → {latest}";
                Log($"外置角色改名：{old} → {latest}");
            }
        }

        account.ExpiresAt = DateTime.Now.AddHours(24);
        _settings.Save();
        RefreshAccount();

        await ShowMessageAsync("刷新完成\n\n"
            + $"外置账户：{account.Name}（{StationName(account.ServerUrl)}）\n令牌已确认可用，皮肤已重新读取。{renamed}");
    }

    /// <summary>同一皮肤站下是否已有同名账户（改名会撞车时不动）</summary>
    private bool ExternalNameTaken(AccountInfo account, string name) =>
        _settings.Accounts.Any(a => !ReferenceEquals(a, account) && a.IsExternal
            && string.Equals(a.ServerUrl, account.ServerUrl, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>彗星账户：重新走一次 me 校验，把昵称 / 头像 / 角色同步到本地</summary>
    private async Task RefreshCometAccountAsync(AccountInfo account)
    {
        if (!EnsureCometSession(account))
        {
            await ShowMessageAsync("刷新账户数据：\n"
                + "本机没有这个彗星账户的登录令牌，先点「重新登录彗星账户」再刷新。");
            return;
        }

        Log("正在刷新彗星账户数据：" + account.Name);
        var (ok, code, message) = await CometAccountService.RefreshAsync(CancellationToken.None);
        if (!ok)
        {
            // 服务端 v1.4：封禁主判定是 code 5（已被吊销 token 时后续请求会变 code 10），msg 关键字只作兜底
            var banned = code == 5 || (code > 0 && (message.Contains("封禁") || message.Contains("封号") || message.Contains("申诉")));
            if (code == 10 || banned) DropCometAccount(account);

            await ShowMessageAsync("刷新账户数据：\n" + message);
            return;
        }

        if (CometAccountService.Current is not { } session) return;

        // 会话里的令牌可能在刷新过程中被更新
        account.AccessToken = session.Token;
        account.RefreshToken = session.Token;

        // 游戏名跟着服务端 mc_name 走；UUID 保持不变，老存档不会丢
        var playerName = PickCometPlayerName(session);
        var renamed = false;
        if (playerName.Length > 0 && !string.Equals(playerName, account.Name, StringComparison.Ordinal))
        {
            Log($"彗星账户游戏名已同步：{account.Name} → {playerName}（UUID 未变）");
            account.Name = playerName;
            renamed = true;
        }

        _settings.Save();
        RefreshAccount();

        var nickname = session.Nickname.Length > 0 ? session.Nickname : "（没设置）";
        Log($"彗星账户数据已刷新：昵称 {nickname}，游戏名 {account.Name}");
        await ShowMessageAsync("刷新完成\n\n"
            + $"彗星账户资料已刷新。\n昵称：{nickname}\n游戏内名字：{account.Name}"
            + (renamed ? "（已按服务端同步）" : "")
            + "\n\n皮肤站按这个游戏名存皮肤；游戏内真正显示还需要整合包装 CustomSkinLoader。");
    }

    private async Task RemoveAccountAsync(int index)
    {
        if (index < 0 || index >= _settings.Accounts.Count) return;
        var acc = _settings.Accounts[index];

        var ok = await ConfirmAsync("删除账户",
            $"从列表里删除「{acc.Name}」？\n只会不再保存这个账户，存档和游戏文件都不受影响。", "删除");
        if (!ok) return;

        _settings.Accounts.RemoveAt(index);
        _settings.SelectedAccountIndex = _settings.Accounts.Count == 0
            ? 0
            : Math.Clamp(_settings.SelectedAccountIndex, 0, _settings.Accounts.Count - 1);
        _settings.Save();
        RefreshAccount();
        Log("已删除账户：" + acc.Name);
    }

    private void RefreshAccount() => RefreshAccountCore();

    /// <summary>把当前账户同步到界面：主页名称框、侧边菜单、账户页摘要与账户列表</summary>
    private void RefreshAccountCore()
    {
        var current = _settings.CurrentAccount;
        _account = current ?? new AccountInfo();

        var name = _account.Name ?? "";

        if (string.IsNullOrEmpty(name))
        {
            _account = new AccountInfo();
            MenuAccountLabel.Text = "";
            MenuAccountTypeLabel.Text = "";
            MenuAvatarText.Text = "";
        }
        else
        {
            var type = AccountTypeLabel(_account);
            MenuAccountLabel.Text = name;
            MenuAccountTypeLabel.Text = type;
            MenuAvatarText.Text = char.ToUpperInvariant(name[0]).ToString();
        }

        UpdateGreeting();
        RefreshAccountList();
    }

    /// <summary>重建右侧账户列表</summary>
    private void RefreshAccountList()
    {
        _rebuildingAccountList = true;
        try
        {
            AccountListHost.Children.Clear();

            AccountEmptyHint.Visibility = _settings.Accounts.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            for (var i = 0; i < _settings.Accounts.Count; i++)
                AccountListHost.Children.Add(BuildAccountRow(_settings.Accounts[i], i));
        }
        finally
        {
            _rebuildingAccountList = false;
        }

        JigsawHost.Instance.NotifyHostRefreshed("account");
    }

    /// <summary>
    /// 账户行显示的名字：彗星账户优先显示昵称（可中文），其余账户就用账户名。
    /// 游戏名 / 查皮肤仍然只用 account.Name（= mc_name），两者不能混。
    /// </summary>
    private static string AccountDisplayName(AccountInfo account)
    {
        if (!account.IsComet) return account.Name;

        if (CometAccountService.Current is { } session &&
            string.Equals(session.Token, account.AccessToken, StringComparison.Ordinal))
        {
            var nickname = session.Nickname.Trim();
            if (nickname.Length > 0) return nickname;
        }

        return account.Name;
    }

    /// <summary>一行账户：选中圆点 + 头像 + 名称/类型 + 右侧操作按钮（改名 / 复制 / 删除）</summary>
    private FrameworkElement BuildAccountRow(AccountInfo account, int index)
    {
        var radio = new RadioButton
        {
            GroupName = "CometAccounts",
            IsChecked = index == _settings.SelectedAccountIndex,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        radio.Checked += (_, _) => SelectAccount(index);

        var display = string.IsNullOrEmpty(account.Name) ? "?" : account.Name;

        var avatar = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            Background = ThemeBrush("BgHoverBrush"),
            Child = new TextBlock
            {
                Text = char.ToUpperInvariant(display[0]).ToString(),
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrush("TextPrimaryBrush")
            }
        };

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = AccountDisplayName(account),
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeBrush("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        // 彗星账户的昵称可以是中文，而游戏名必须是 ASCII —— 两个不一样时把游戏名写在副标题里
        var subtitle = AccountTypeLabel(account) + ExternalServerSuffix(account);
        if (account.IsComet &&
            !string.Equals(AccountDisplayName(account), account.Name, StringComparison.Ordinal))
        {
            subtitle += " · 游戏名 " + account.Name;
        }

        info.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 刷新账户数据：续期令牌 + 重新读名字 / 头像 / 皮肤；离线账户没有远端数据，不给这个按钮
        if (account.IsMicrosoft || account.IsExternal || account.IsComet)
            actions.Children.Add(AccountActionButton("\uE117", "刷新账户数据",
                () => _ = RefreshAccountDataAsync(account, index)));

        if (account.IsMicrosoft)
            actions.Children.Add(AccountActionButton("\uE72C", "重新登录微软账户",
                () => MicrosoftLoginButton_Click(this, new RoutedEventArgs())));
        else if (account.IsExternal)
            actions.Children.Add(AccountActionButton("\uE72C", "重新登录外置账户",
                () => _ = ExternalLoginAsync(account, account.ServerUrl)));
        else if (account.IsComet)
        {
            actions.Children.Add(AccountActionButton("\uE72C", "重新登录彗星账户",
                () => _ = CometAccountLoginAsync(account)));
            actions.Children.Add(AccountActionButton("\uE70F", "修改游戏名",
                () => _ = CometRenameAsync(account)));
            actions.Children.Add(AccountActionButton("\uE9D9", "设备管理",
                () => _ = CometDevicesAsync(account)));
        }
        else
        {
            actions.Children.Add(AccountActionButton("\uE70F", "重命名",
                () => _ = RenameAccountAsync(index)));
            actions.Children.Add(AccountActionButton("\uE8C8", "复制账户",
                () => CloneAccount(index)));
        }

        actions.Children.Add(AccountActionButton("\uE74D", "删除账户",
            () => _ = RemoveAccountAsync(index)));

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(radio, 0);
        Grid.SetColumn(avatar, 1);
        Grid.SetColumn(info, 2);
        Grid.SetColumn(actions, 3);
        grid.Children.Add(radio);
        grid.Children.Add(avatar);
        grid.Children.Add(info);
        grid.Children.Add(actions);

        var row = new Border
        {
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid
        };

        if (Application.Current.Resources.TryGetValue("Card", out var cardStyle) && cardStyle is Style style)
            row.Style = style;
        else
            row.BorderThickness = new Thickness(1);

        return row;
    }

    private Button AccountActionButton(string glyph, string tip, Action onClick)
    {
        var button = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(17),   // 圆形按钮：圆角取边长一半
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                Foreground = ThemeBrush("TextSecondaryBrush")
            }
        };

        ToolTipService.SetToolTip(button, tip);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>代码里造控件时按当前主题取刷子</summary>
    private Brush ThemeBrush(string key)
    {
        var themeKey = RootGrid.ActualTheme == ElementTheme.Dark ? "Dark" : "Light";

        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var dict) &&
            dict is ResourceDictionary rd && rd.TryGetValue(key, out var value) && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Colors.Gray);
    }
    // ===== 实例 =====
    private void RefreshInstances()
    {
        var list = _instanceManager.Scan();

        // 刷新（改名 / 换图标 / 删除）后尽量留在原来那个实例上，不要跳回第一个
        var keepName = (InstanceList.SelectedItem as Instance)?.Name;
        var selected = 0;
        if (!string.IsNullOrEmpty(keepName))
        {
            var found = list.FindIndex(x => x.Name == keepName);
            if (found >= 0) selected = found;
        }

        InstanceList.ItemsSource = list;

        // 先定选中项再建行：行里的圆点是按 SelectedIndex 回填的，反了就永远显示"未选中"
        InstanceList.SelectedIndex = list.Count == 0 ? -1 : selected;

        // 按账户列表样式重绘（圆点 + 头像 + 名字/版本 + 右侧按钮）
        InstanceListHost.Children.Clear();
        for (var i = 0; i < list.Count; i++)
            InstanceListHost.Children.Add(BuildInstanceRow(list[i], i));

        SyncInstanceRadios();

        if (list.Count > 0)
        {
            JigsawHost.Instance.NotifyHostRefreshed("instances");
            return;
        }

        // 一个实例都没有时只记日志，不把版本目录伪造成实例
        Log("没有游戏实例。");

        JigsawHost.Instance.NotifyHostRefreshed("instances");
    }

    /// <summary>把每行的选择圆点同步成「当前选中的那一个」，避免列表刷新后看着一个都没选</summary>
    private void SyncInstanceRadios()
    {
        var index = InstanceList.SelectedIndex;

        for (var i = 0; i < InstanceListHost.Children.Count; i++)
        {
            if (InstanceListHost.Children[i] is not Border row) continue;
            if (row.Child is not Grid grid) continue;
            if (grid.Children.Count == 0 || grid.Children[0] is not RadioButton radio) continue;

            radio.IsChecked = i == index;
        }
    }

    /// <summary>一行实例：选择圆点 + 圆形头像 + 名字/版本 + 右侧按钮（实例管理 / 重命名 / 删除），照账户列表样式</summary>
    private FrameworkElement BuildInstanceRow(Instance inst, int index)
    {
        var radio = new RadioButton
        {
            GroupName = "CometInstances",
            IsChecked = index == InstanceList.SelectedIndex,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        radio.Checked += (_, _) => InstanceList.SelectedIndex = index;

        // 圆形图标：有自定义图标用自定义，否则按加载器画（原版 = 草方块）
        var avatarIconFile = string.IsNullOrEmpty(inst.Icon)
            ? null
            : Path.Combine(_instanceManager.GetDir(inst.Name), inst.Icon);
        var avatar = Controls.LoaderIcon.Create(inst.Loader, avatarIconFile, 40);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = inst.DisplayName,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeBrush("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        info.Children.Add(new TextBlock
        {
            Text = inst.VersionId,
            FontSize = 12,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(AccountActionButton("\uE713", "实例管理", () =>
        {
            try
            {
                InstanceList.SelectedIndex = index;
                OpenInstanceManage(inst);
            }
            catch (Exception ex)
            {
                Log("打开实例管理失败：" + ex.Message);
            }
        }));
        actions.Children.Add(AccountActionButton("\uE70F", "重命名",
            () => { InstanceList.SelectedIndex = index; RenameInstance_Click(this, new RoutedEventArgs()); }));
        actions.Children.Add(AccountActionButton("\uE74D", "删除实例",
            () => { InstanceList.SelectedIndex = index; DeleteInstance_Click(this, new RoutedEventArgs()); }));

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(radio, 0);
        Grid.SetColumn(avatar, 1);
        Grid.SetColumn(info, 2);
        Grid.SetColumn(actions, 3);
        grid.Children.Add(radio);
        grid.Children.Add(avatar);
        grid.Children.Add(info);
        grid.Children.Add(actions);

        var row = new Border
        {
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid
        };

        if (Application.Current.Resources.TryGetValue("Card", out var cardStyle) && cardStyle is Style style)
            row.Style = style;
        else
            row.BorderThickness = new Thickness(1);

        return row;
    }

    private void RefreshInstances_Click(object sender, RoutedEventArgs e)
    {
        RefreshInstances();
        Log("已刷新实例列表。");
    }

    private void InstanceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncInstanceRadios();

        if (InstanceList.SelectedItem is not Instance inst) return;

        RefreshMods();
        UpdateIsolationUi();

        var vj = _versionManager.LoadLocal(inst.VersionId);
        if (vj == null) return;

        var required = MinecraftLauncher.GetRequiredJava(vj);
        _java = JavaDetector.GetDefault(_javaList, required);
        ProgressLabel.Text = _java == null
            ? $"实例需要 Java {required}+，未检测到可用运行时"
            : $"实例需要 Java {required}+，已选 {_java.Display}";
    }

    /// <summary>实例行「实例管理」：打开独立的实例管理窗口（左侧导航 + 右侧设置页）</summary>
    private void InstanceManage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Instance inst) return;
        InstanceList.SelectedItem = inst;
        OpenInstanceManage(inst);
    }

    /// <summary>实例设置里指定的 Java：路径不可用时返回 null（回落全局选择）</summary>
    private JavaInfo? ResolveInstanceJava(Instance inst)
    {
        var path = inst.JavaPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        var known = _javaList.FirstOrDefault(j => j.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (known != null) return known;

        // 没在检测列表里（例如手动指定的 javaw.exe）：只要文件在就直接用
        return new JavaInfo { Path = path, Version = "手动指定", MajorVersion = 0, Arch = "64", Vendor = "", ShowPath = true };
    }

    /// <summary>快速游玩（--quickPlay*）是 1.20 才有的参数；快照与更老的版本一律不传</summary>
    private static bool SupportsQuickPlay(string mcVersion)
    {
        var match = System.Text.RegularExpressions.Regex.Match(mcVersion ?? "", @"^1\.(\d+)(?:\.|$)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var minor) && minor >= 20;
    }

    /// <summary>实例行「重命名」</summary>
    private void InstanceRename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Instance inst) return;
        InstanceList.SelectedItem = inst;
        RenameInstance_Click(sender, e);
    }

    /// <summary>实例行「删除」</summary>
    private void InstanceDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Instance inst) return;
        InstanceList.SelectedItem = inst;
        DeleteInstance_Click(sender, e);
    }

    private async void DeleteInstance_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceList.SelectedItem is not Instance inst)
        {
            await ShowMessageAsync("请先在左侧选择一个实例。");
            return;
        }

        var ok = await ConfirmAsync("删除实例",
            $"确定删除「{inst.DisplayName}」吗？\n该实例的存档、模组与配置会一并移除，无法恢复。",
            "删除");
        if (!ok) return;

        try
        {
            var dir = _instanceManager.GetDir(inst.Name);
            if (!Directory.Exists(dir))
            {
                // 实例目录已不存在时不删游戏版本
                await ShowMessageAsync($"「{inst.DisplayName}」的实例目录已不存在，无法删除。");
                RefreshInstances();
                return;
            }

            await Task.Run(() => _instanceManager.Delete(inst.Name));
            CleanNativesIfUnused(inst.VersionId);   // 这版没人用了，natives 也别留着

            Log($"已删除实例：{inst.DisplayName}");
            RefreshInstances();
        }
        catch (Exception ex)
        {
            Log("删除实例失败：" + ex.Message);
            await ShowMessageAsync("删除失败：\n" + ex.Message);
        }
    }

    // ===== 实例的创建 / 重命名 / 复制 =====
    private async void NewInstance_Click(object sender, RoutedEventArgs e)
    {
        var versions = _versionManager.ScanLocal();
        if (versions.Count == 0)
        {
            await ShowMessageAsync("游戏目录里还没有已安装的版本。\n请先到「下载」页安装一个 Minecraft 版本。");
            return;
        }

        var nameBox = new TextBox { PlaceholderText = "例如：我的生存档" };
        var versionCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var v in versions)
            versionCombo.Items.Add(new ComboBoxItem { Content = v.Id, Tag = v.Id });
        if (versionCombo.Items.Count > 0) versionCombo.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "实例名称", FontSize = 13 });
        panel.Children.Add(nameBox);
        panel.Children.Add(new TextBlock { Text = "游戏版本", FontSize = 13 });
        panel.Children.Add(versionCombo);

        var dlg = new ContentDialog
        {
            Title = "新建游戏实例",
            Content = panel,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var name = FileDownloader.SanitizeFileName(nameBox.Text.Trim());
        if (string.IsNullOrWhiteSpace(name))
        {
            await ShowMessageAsync("请输入实例名称。");
            return;
        }
        if (_instanceManager.Load(name) != null)
        {
            await ShowMessageAsync($"已存在名为「{name}」的实例。");
            return;
        }

        var versionId = (versionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? versions[0].Id;

        // 从版本 id 推断原版版本与加载器
        var inst = new Instance
        {
            Name = name,
            McVersion = versionId,
            VersionId = versionId,
            Loader = "",
            LoaderVersion = "",
            CreatedAt = DateTime.Now
        };

        if (versionId.StartsWith("fabric-loader-", StringComparison.OrdinalIgnoreCase))
        {
            inst.Loader = "fabric";
            inst.McVersion = versionId["fabric-loader-".Length..].Split('-').Last();
            inst.LoaderVersion = versionId.Split('-')[2];
        }
        else if (versionId.StartsWith("quilt-loader-", StringComparison.OrdinalIgnoreCase))
        {
            inst.Loader = "quilt";
            inst.McVersion = versionId["quilt-loader-".Length..].Split('-').Last();
            inst.LoaderVersion = versionId.Split('-')[2];
        }
        else if (versionId.Contains("-forge-", StringComparison.OrdinalIgnoreCase))
        {
            inst.Loader = versionId.StartsWith("neoforge", StringComparison.OrdinalIgnoreCase) ? "neoforge" : "forge";
            var parts = versionId.Split('-');
            inst.McVersion = parts.First();
            inst.LoaderVersion = parts.Last();
        }

        _instanceManager.Save(inst);
        Log($"已创建实例：{inst.DisplayName}");
        RefreshInstances();
        ShowPanel("launch");
    }

    private async void RenameInstance_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceList.SelectedItem is not Instance inst)
        {
            await ShowMessageAsync("请先选择一个实例。");
            return;
        }

        var newName = await PromptAsync("重命名实例", "输入新的实例名称：", inst.Name);
        if (string.IsNullOrWhiteSpace(newName)) return;

        var safe = FileDownloader.SanitizeFileName(newName!);
        if (safe == inst.Name) return;
        if (_instanceManager.Load(safe) != null)
        {
            await ShowMessageAsync($"已存在名为「{safe}」的实例。");
            return;
        }

        try
        {
            var oldDir = _instanceManager.GetDir(inst.Name);
            var newDir = _instanceManager.GetDir(safe);
            if (Directory.Exists(oldDir))
                await Task.Run(() => Directory.Move(oldDir, newDir));

            inst.Name = safe;
            _instanceManager.Save(inst);
            Log($"实例已重命名为：{safe}");
            RefreshInstances();
        }
        catch (Exception ex)
        {
            Log("重命名失败：" + ex.Message);
            await ShowMessageAsync("重命名失败：\n" + ex.Message);
        }
    }

    private async void CopyInstance_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceList.SelectedItem is not Instance inst)
        {
            await ShowMessageAsync("请先选择一个实例。");
            return;
        }

        var newName = await PromptAsync("复制实例", "输入副本的名称：", inst.Name + "-副本");
        if (string.IsNullOrWhiteSpace(newName)) return;

        var safe = FileDownloader.SanitizeFileName(newName!);
        if (_instanceManager.Load(safe) != null)
        {
            await ShowMessageAsync($"已存在名为「{safe}」的实例。");
            return;
        }

        try
        {
            var src = _instanceManager.GetDir(inst.Name);
            if (Directory.Exists(src))
                await Task.Run(() => PickerHelper.CopyDirectory(src, _instanceManager.GetDir(safe)));

            var copy = new Instance
            {
                Name = safe,
                McVersion = inst.McVersion,
                Loader = inst.Loader,
                LoaderVersion = inst.LoaderVersion,
                VersionId = inst.VersionId,
                CreatedAt = DateTime.Now,

                // 实例级设置一起复制，副本不该回退到全局默认值
                Isolation = inst.Isolation,
                Preset = inst.Preset,
                Icon = inst.Icon,
                JavaPath = inst.JavaPath,
                MemoryMB = inst.MemoryMB,
                WindowType = inst.WindowType,
                QuickPlayTarget = inst.QuickPlayTarget,
                GameDirOverride = inst.GameDirOverride,
                JvmArgs = inst.JvmArgs,
                EnvironmentVariables = inst.EnvironmentVariables,
                ProcessPriority = inst.ProcessPriority,
                LauncherVisibility = inst.LauncherVisibility,
                AutoSwitchLanguage = inst.AutoSwitchLanguage,
                CheckFileIntegrity = inst.CheckFileIntegrity,
                UseJavaExe = inst.UseJavaExe,
                SkipJavaCheck = inst.SkipJavaCheck
            };
            _instanceManager.Save(copy);
            Log($"已复制实例：{copy.DisplayName}");
            RefreshInstances();
        }
        catch (Exception ex)
        {
            Log("复制实例失败：" + ex.Message);
            await ShowMessageAsync("复制失败：\n" + ex.Message);
        }
    }

    private void OpenInstanceDir_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceList.SelectedItem is not Instance inst) return;
        var dir = _instanceManager.GetGameDir(inst.Name);
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        PickerHelper.OpenInExplorer(dir);
    }

    private void OpenModsDir_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceList.SelectedItem is not Instance inst) return;
        var dir = _instanceManager.GetModsDir(inst.Name);
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        PickerHelper.OpenInExplorer(dir);
    }

    // ===== 模组管理已迁移到独立窗口 InstanceManageWindow =====
    /// <summary>模组列表已改到独立的实例管理窗口维护，这里留空以兼容旧调用点</summary>
    private void RefreshMods()
    {
    }

    private void RefreshMods_Click(object sender, RoutedEventArgs e)
    {
        Log("模组管理请在实例管理窗口操作。");
    }

    /// <summary>简单的文本输入对话框，取消返回 null</summary>
    private async Task<string?> PromptAsync(string title, string message, string defaultText)
    {
        try
        {
            var box = new TextBox { Text = defaultText };
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(box);

            var dlg = new ContentDialog
            {
                Title = title,
                Content = panel,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };

            return await dlg.ShowAsync() == ContentDialogResult.Primary ? box.Text.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    // ===== Java =====
    private void RefreshJava()
    {
        _javaList = JavaDetector.DetectAll();
        var savedPath = _settings.JavaPath ?? "";

        // 手动选择的 Java 可能不被检测列表收录：把它补回下拉；检测到了也按手动标记显示文件路径
        if (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath))
        {
            var match = _javaList.FirstOrDefault(j => string.Equals(j.Path, savedPath, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                // 存过但检测不到的路径按手动指定处理，这样用户可以把它从下拉里删掉
                _settings.JavaPathManual = true;
                match = new JavaInfo
                {
                    Path = savedPath,
                    Version = "手动指定",
                    MajorVersion = 0,
                    ShowPath = true,
                    IsManual = true
                };
                _javaList.Insert(0, match);
            }
            else if (_settings.JavaPathManual)
            {
                match.ShowPath = true;
                match.IsManual = true;
            }
        }

        if (_javaList.Count == 0)
        {
            _java = null;
            _settings.JavaPath = "";
            _settings.JavaPathManual = false;
            Log("未检测到 Java 运行时，请先安装 Java 后再启动游戏。");
            FillJavaCombo();
            return;
        }

        var savedMatch = !string.IsNullOrEmpty(savedPath)
            ? _javaList.FirstOrDefault(j => string.Equals(j.Path, savedPath, StringComparison.OrdinalIgnoreCase))
            : null;
        _java = savedMatch ?? JavaDetector.GetDefault(_javaList);
        if (!ReferenceEquals(_java, savedMatch)) _settings.JavaPathManual = false;
        _settings.JavaPath = _java?.Path ?? "";
        FillJavaCombo();
    }

    /// <summary>把检测到的 Java 列表填到设置页下拉框，并选中当前使用的运行时</summary>
    private void FillJavaCombo()
    {
        _fillingJavaCombo = true;
        try
        {
            var selected = _java != null && _javaList.Contains(_java) ? _java : _javaList.FirstOrDefault();
            JavaCombo.ItemsSource = null;
            JavaCombo.ItemsSource = _javaList;
            JavaCombo.SelectedItem = selected;
        }
        finally
        {
            _fillingJavaCombo = false;
        }
    }

    /// <summary>
    /// 删除按钮只在“展开的下拉列表里的手动运行时”上显示：
    /// 收起的选中框也会套用同一份 DataTemplate，所以靠是否在 ComboBoxItem 里来区分。
    /// </summary>
    private void JavaDeleteButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var isManual = button.DataContext is JavaInfo { IsManual: true };
        button.Visibility = isManual && IsInJavaDropDownItem(button)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static bool IsInJavaDropDownItem(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ComboBoxItem)
                return true;
        return false;
    }

    // ===================== 下载页：游戏版本 =====================
    private void LoadManifest_Click(object sender, RoutedEventArgs e) => _ = LoadManifestAsync();

    /// <summary>正在跑的版本列表请求：同一时刻只跑一个，后来的调用直接等它（静默预取和手动刷新也不会叠）</summary>
    private Task? _manifestTask;

    /// <summary>确保有版本数据：已经有就直接返回，没有才去拉一次</summary>
    private Task EnsureManifestAsync() =>
        _remoteVersions.Count > 0 ? Task.CompletedTask : LoadManifestAsync();

    private Task LoadManifestAsync(bool silent = false)
    {
        // 已经有一个在跑就复用（比如启动时的静默预取还没回来，用户已经点进来了）
        if (_manifestTask is { IsCompleted: false }) return _manifestTask;
        _manifestTask = LoadManifestCoreAsync(silent);
        return _manifestTask;
    }

    /// <summary>面板可见后才真正建列表容器；进来先确保有数据，等一拍布局再重刷一次</summary>
    private async Task ShowVersionsAsync()
    {
        await EnsureManifestAsync();
        if (_remoteVersions.Count == 0) return;

        // ListBox 在快照为 Collapsed 时不生成条目容器，等它真可见了再重刷，
        // 否则数据早就有了却是一片空白 —— 这正是「非得点一下刷新列表才出来」的来源
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyVersionFilter);
    }

    /// <summary>左列状态行：只在加载中 / 失败 / 空结果时露出来，正常时不占位置</summary>
    private void SetVersionListStatus(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            VersionListStatus.Text = "";
            VersionListStatus.Visibility = Visibility.Collapsed;
            return;
        }

        VersionListStatus.Text = message;
        VersionListStatus.Visibility = Visibility.Visible;
    }

    private async Task LoadManifestCoreAsync(bool silent)
    {
        if (!silent) SetVersionListStatus("正在获取版本列表…");
        var log = new Progress<string>(Log);
        try
        {
            _manifest = await _versionManager.GetManifestAsync(log);
            _remoteVersions = _manifest.Versions;
            ApplyVersionFilter();
            GameStatus.Text = "点左边任意版本，右边选加载器后开始下载";
            Log($"版本列表载入完成，共 {_remoteVersions.Count} 个版本。");
        }
        catch (Exception ex)
        {
            // 静默预取失败就不打扰：用户真进到版本页时 EnsureManifestAsync 会再拉一次
            if (!silent) SetVersionListStatus("获取版本列表失败：" + ex.Message);
            Log("获取版本列表失败：" + ex.Message);
        }
    }

    private void VersionFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        ApplyVersionFilter();
    }

    private void ApplyVersionFilter()
    {
        if (!_uiReady) return;
        var tag = (VersionFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "release";
        var keyword = _versionKeyword.Trim();

        IEnumerable<ManifestVersion> list = tag switch
        {
            "release" => _remoteVersions.Where(v => v.Type == "release"),
            "snapshot" => _remoteVersions.Where(v => v.Type == "snapshot"),
            // 愚人节版在官方清单里就是 snapshot，只能按 id 认（见 AprilFoolsVersions）
            "aprilfools" => _remoteVersions.Where(v => AprilFoolsVersions.Is(v.Id)),
            "old" => _remoteVersions.Where(v => v.Type is "old_beta" or "old_alpha"),
            _ => _remoteVersions
        };
        if (keyword.Length > 0)
            list = list.Where(v => v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase));

        // 清单条目上限
        var result = list.Take(1200).ToList();

        RemoteVersionList.ItemsSource = result;

        // 有内容就把状态行收起来；筛选后为空给一句说明（清单本身没拉到时不要覆盖失败原因）
        if (result.Count > 0) SetVersionListStatus(null);
        else if (_remoteVersions.Count > 0) SetVersionListStatus("这个筛选下没有版本");
    }

    /// <summary>选中版本后在同一页右侧显示详情</summary>
    private void RemoteVersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_gameUiReady) return;
        if (SelectedVersion is { } mv) _ = OpenVersionDetailAsync(mv);
    }

    /// <summary>进入版本详情：重建加载器选项（回到上次用过的那个），填好默认实例名</summary>
    private async Task OpenVersionDetailAsync(ManifestVersion mv)
    {
        RemoteVersionList.SelectedItem = mv;   // 后面装哪个版本 / 拉哪个加载器版本，全看这个选中项

        var choices = BuildLoaderChoices();
        DetailLoaderList.ItemsSource = choices;
        var index = choices.FindIndex(x => x.Tag == _lastLoaderTag);

        // 期间挡住 SelectionChanged
        _suppressLoaderChoice = true;
        try { DetailLoaderList.SelectedIndex = index >= 0 ? index : 0; }
        finally { _suppressLoaderChoice = false; }

        // 列表与详情同屏，只替换右半边
        ShowVersionDetail(true);
        GameProgress.Value = 0;
        await ApplyLoaderChoiceAsync();
    }

    /// <summary>右侧面板在「空状态」与「版本详情」之间切换</summary>
    private void ShowVersionDetail(bool show)
    {
        DlVersionDetailView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DlDetailEmpty.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>详情页的加载器选项，默认「不装（纯原版）」</summary>
    private static List<DetailLoaderItem> BuildLoaderChoices() => new()
    {
        new DetailLoaderItem { Tag = "vanilla", Name = "不装（纯原版）", Status = "" },
        new DetailLoaderItem { Tag = "fabric", Name = "Fabric", Status = "" },
        new DetailLoaderItem { Tag = "quilt", Name = "Quilt", Status = "兼容 Fabric 模组" },
        new DetailLoaderItem { Tag = "forge", Name = "Forge", Status = "" },
        new DetailLoaderItem { Tag = "neoforge", Name = "NeoForge", Status = "" },
    };

    private async void DetailLoaderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_gameUiReady || _suppressLoaderChoice) return;
        await ApplyLoaderChoiceAsync();
    }

    /// <summary>详情页换了加载器：实例名 / 面板显隐 / 加载器版本列表都跟着重来一遍</summary>
    private async Task ApplyLoaderChoiceAsync()
    {
        if (DetailLoaderList.SelectedItem is not DetailLoaderItem item) return;
        _lastLoaderTag = item.Tag;

        // 纯原版隐藏加载器版本与 API 模组，高清修复保留可点
        var vanilla = IsVanillaLoader;
        LoaderVersionPanel.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
        // API 模组的勾选项与下拉各自收起
        InstallApiModBox.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
        ApiModCombo.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
        OptiFineHint.Visibility = Visibility.Collapsed;

        // 高清修复始终可勾选，非 Forge 只取消勾选
        var canOptiFine = CurrentLoaderType == "forge";
        InstallOptiFineBox.IsEnabled = true;
        OptiFineHint.Text = "";     // 上一次可能是某条说明，先清干净（这行只在真有问题时才露面）
        if (!canOptiFine)
        {
            InstallOptiFineBox.IsChecked = false;
            OptiFineCombo.Items.Clear();
            OptiFineCombo.IsEnabled = false;
        }

        InstanceNameBox.Text = BuildDefaultInstanceName();
        UpdateSelectedVersionLabel();

        if (vanilla)
        {
            GameStatus.Text = "";
            return;
        }
        await LoadLoaderVersionsAsync();

        // 切到 Forge 时拉一次 OptiFine 列表，没有可用构建则禁用勾选项
        if (canOptiFine) await LoadOptiFineVersionsAsync();
    }

    /// <summary>详情页标题：`26.3 · NeoForge` / `26.3 · 纯原版`</summary>
    private void UpdateSelectedVersionLabel()
    {
        var mc = SelectedVersion?.Id;
        DlDetailTitle.Text = string.IsNullOrWhiteSpace(mc)
            ? "版本详情"
            : IsVanillaLoader
                ? $"{mc} · 纯原版"
                : $"{mc} · {ModLoaderInstaller.DisplayName(CurrentLoaderType)}";
    }

    /// <summary>实例名输入框：只有非法字符才提示（重名会自动加 -2，不再啰嗦）</summary>
    private void InstanceNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_gameUiReady) return;

        var raw = (InstanceNameBox.Text ?? "").Trim();
        var illegal = raw.Length > 0 && raw.Any(Path.GetInvalidFileNameChars().Contains);

        if (!illegal)
        {
            InstanceNameHint.Text = "";
            InstanceNameHint.Visibility = Visibility.Collapsed;
            return;
        }

        InstanceNameHint.Text = @"名字里不能有 \ / : * ? "" < > | 这些字符";
        InstanceNameHint.Visibility = Visibility.Visible;
    }

    private ManifestVersion? SelectedVersion => RemoteVersionList.SelectedItem as ManifestVersion;

    /// <summary>默认实例名：原版就叫版本号，带加载器就 版本-加载器</summary>
    private string BuildDefaultInstanceName()
    {
        var mc = SelectedVersion?.Id ?? "game";
        return IsVanillaLoader ? mc : $"{mc}-{CurrentLoaderType}";
    }

    /// <summary>同名时追加序号</summary>
    private string NextFreeInstanceName(string wanted)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var baseName = new string((wanted ?? "").Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (baseName.Length == 0) baseName = BuildDefaultInstanceName();

        var existing = _instanceManager.Scan().Select(i => i.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(baseName)) return baseName;

        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName}-{i}";
            if (!existing.Contains(candidate)) return candidate;
        }
    }

    /// <summary>一条流程装完：原版 →（可选）加载器 → 建实例 →（可选）API 模组</summary>
    private async void InstallGame_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedVersion is not { } mv)
        {
            await ShowMessageAsync("请先点「获取清单」，然后在左边选一个游戏版本。");
            return;
        }

        var mc = mv.Id;
        var type = CurrentLoaderType;
        var vanilla = IsVanillaLoader;
        var loaderVersion = SelectedTag(LoaderVersionCombo);

        if (!vanilla && string.IsNullOrWhiteSpace(loaderVersion))
        {
            await ShowMessageAsync($"还没选 {ModLoaderInstaller.DisplayName(type)} 的版本。等版本列表加载完再选一个，或者把加载器改成「不装（纯原版）」。");
            return;
        }
        if (!vanilla && _java == null)
        {
            await ShowMessageAsync(type is "forge" or "neoforge"
                ? "安装 Forge / NeoForge 需要 Java，请先安装 Java 并在设置页选择。"
                : "未检测到 Java，请先安装 Java。");
            return;
        }
        if (!vanilla && InstallOptiFineBox.IsChecked == true
            && OptiFineCombo.SelectedItem is not ComboBoxItem { Tag: OptiFineVersion })
        {
            await ShowMessageAsync("勾了「同时安装高清修复」，但 OptiFine 版本列表还是空的。等下拉框有内容再选一个，或者先取消勾选。");
            return;
        }

        // OptiFine 标注 Forge N/A 时照常安装，只在日志里留一条警告
        if (!vanilla && InstallOptiFineBox.IsChecked == true
            && OptiFineCombo.SelectedItem is ComboBoxItem { Tag: OptiFineVersion ofChoice }
            && !ofChoice.HasForgeCompat)
        {
            Log($"OptiFine {ofChoice.Type}_{ofChoice.Patch} 官方标注 Forge N/A"
                + $"（标注为 {(string.IsNullOrWhiteSpace(ofChoice.Forge) ? "空" : ofChoice.Forge)}），"
                + "按你的选择照装；如果启动闪退，先把它从 mods 里删掉再试。");
        }

        InstallGameButton.IsEnabled = false;
        GameProgress.Value = 0;
        var token = ++_gameTaskToken;
        _gameFloor.Reset();

        var log = new Progress<string>(Log);
        var cts = new CancellationTokenSource();

        // 实例名先算好，原版装完才写 instance.json，中途失败删除目录
        var inst = new Instance
        {
            Name = NextFreeInstanceName(InstanceNameBox.Text),
            McVersion = mc,
            Loader = vanilla ? "" : type,
            LoaderVersion = vanilla ? "" : loaderVersion,
            VersionId = mc,
            CreatedAt = DateTime.Now
        };
        InstanceNameBox.Text = inst.Name;
        var instSaved = false;

        try
        {
            // 1. 版本 json（清单里点的那一项）
            if (_versionManager.LoadLocal(mc) == null)
            {
                GameStatus.Text = $"正在获取 Minecraft {mc} 的版本信息…";
                if (_manifest.Versions.Count == 0)
                    _manifest = await Task.Run(() => _versionManager.GetManifestAsync(log));
                var target = _manifest.Versions.FirstOrDefault(v => v.Id == mc) ?? mv;
                await Task.Run(() => _versionManager.DownloadVersionJsonAsync(target, log));
            }

            // 2. 原版本体（加载器的 json 通过 inheritsFrom 依赖它），进度回调需要节流
            var lastVanillaTick = 0L;
            var vanillaLauncher = new MinecraftLauncher(_settings, log, new Progress<double>(p =>
            {
                if (token != _gameTaskToken) return;
                var now = Environment.TickCount64;
                if (p < 100 && now - lastVanillaTick < 120) return;
                lastVanillaTick = now;
                if (!_gameFloor.TryAdvance(p * 0.45)) return;
                GameProgress.Value = p * 0.45;
                GameStatus.Text = $"安装 Minecraft {mc}　{p:F0}%";
            }), cts.Token, _instanceManager.GetGameDir(inst.Name), _instanceManager.GetNativesDir(inst.Name));

            // 安装本体放线程池执行
            await Task.Run(() => vanillaLauncher.InstallAsync(mc));

            // 3. 原版装完立刻落盘：后面加载器装挂了，这个纯原版实例至少是能启动的
            _instanceManager.Save(inst);
            instSaved = true;

            // 4. 加载器（装完会再走一遍原版依赖补齐，同样会刷几千次进度，这里也要节流）
            if (!vanilla)
            {
                GameStatus.Text = $"安装 {ModLoaderInstaller.DisplayName(type)} {loaderVersion}…";
                var lastLoaderTick = 0L;
                var loaderProgress = new Progress<double>(p =>
                {
                    if (token != _gameTaskToken) return;
                    var now = Environment.TickCount64;
                    if (p < 100 && now - lastLoaderTick < 120) return;
                    lastLoaderTick = now;
                    if (!_gameFloor.TryAdvance(45 + p * 0.40)) return;
                    GameProgress.Value = 45 + p * 0.40;
                    GameStatus.Text = $"安装 {ModLoaderInstaller.DisplayName(type)}　{p:F0}%";
                });

                var versionId = await Task.Run(() =>
                    _loaderInstaller.InstallAsync(type, mc, loaderVersion, _java!.Path, log, loaderProgress, cts.Token));

                inst.VersionId = versionId;
                _instanceManager.Save(inst);
                Log($"{inst.DisplayName} 的启动版本：{versionId}");
            }

            // 5. 可选：高清修复 OptiFine，以 Forge 模组的形式装进 mods
            if (!vanilla && type == "forge" && InstallOptiFineBox.IsChecked == true)
            {
                if (OptiFineCombo.SelectedItem is ComboBoxItem { Tag: OptiFineVersion of })
                {
                    try
                    {
                        GameStatus.Text = $"下载高清修复 OptiFine {of.Type}_{of.Patch}…";
                        var ofMods = _instanceManager.GetModsDir(inst.Name);
                        var ofProgress = new Progress<double>(p =>
                        {
                            if (token != _gameTaskToken) return;
                            GameProgress.Value = 85 + p * 0.07;
                        });
                        var dest = await Task.Run(() =>
                            _optiFine.InstallToModsAsync(of, ofMods, ofProgress, log, cts.Token));
                        Log($"高清修复已放进 mods：{Path.GetFileName(dest)}"
                            + (string.IsNullOrWhiteSpace(of.Forge) ? "" : $"（推荐的 {of.Forge}）"));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log($"OptiFine 没下成（不影响启动，需要的话事后手动放进 {inst.Name}\\mods）：{ex.Message}");
                    }
                }
                else
                {
                    Log("勾了「同时安装高清修复」，但没拿到可用的 OptiFine 版本（列表为空或没选），已跳过。");
                }
            }

            // 6. 可选：API 模组，失败只记日志
            if (!vanilla && InstallApiModBox.IsChecked == true)
            {
                if (ApiModCombo.SelectedItem is ComboBoxItem { Tag: DownloadItem api })
                {
                    try
                    {
                        var modsDir = _instanceManager.GetModsDir(inst.Name);
                        Directory.CreateDirectory(modsDir);
                        GameStatus.Text = "下载 API 模组…";
                        var apiProgress = new Progress<double>(p =>
                        {
                            if (token != _gameTaskToken) return;
                            GameProgress.Value = 92 + p * 0.07;
                        });
                        await Task.Run(() => _downloader.DownloadFileAsync(api.Url,
                            Path.Combine(modsDir, api.FileName), api.Sha1, apiProgress, log, cts.Token, probeSources: false));
                        Log($"API 模组已安装：{api.FileName}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log($"API 模组没装成（不影响启动，需要的话事后手动放进 {inst.Name}\\mods）：{ex.Message}");
                    }
                }
                else
                {
                    Log("勾了「同时安装 API 模组」，但没拿到可用的 API 模组版本（列表为空或没选），已跳过。");
                }
            }

            _gameTaskToken++;   // 丢弃队列里残留的进度回调，别把「装好了」刷回百分比
            GameProgress.Value = 100;
            GameStatus.Text = inst.Loader == ""
                ? $"{inst.Name} 装好了，去「游戏实例」页启动"
                : $"{inst.DisplayName} 装好了，去「游戏实例」页启动";
            Log($"安装完成：{inst.Name}（{inst.DisplayName}）");
            RefreshInstances();
        }
        catch (OperationCanceledException)
        {
            _gameTaskToken++;
            RollbackInstall(inst, instSaved);
            GameStatus.Text = "已取消";
        }
        catch (Exception ex)
        {
            _gameTaskToken++;
            RollbackInstall(inst, instSaved);
            GameStatus.Text = "安装失败：" + ex.Message;
            Log("安装失败：" + ex.Message);
            await ShowMessageAsync("安装失败：\n" + ex.Message + "\n\n详细信息在日志窗口（F3）。");
        }
        finally
        {
            InstallGameButton.IsEnabled = true;
        }
    }

    /// <summary>安装没走完时回滚本次新建的实例：删掉目录</summary>
    private void RollbackInstall(Instance inst, bool saved)
    {
        if (!saved) return;
        _instanceManager.Delete(inst.Name);
        Log($"安装没有完成，已回滚实例 {inst.Name}（下好的版本文件仍在 versions 目录，重装时直接复用）。");
    }

    // ===================== 下载页：模组加载器 =====================
    private bool _gameUiReady;   // 界面初始化完成前不触发联动

    /// <summary>详情页上次选过的加载器：换个版本再看详情时默认还停在这个加载器上</summary>
    private string _lastLoaderTag = "vanilla";

    /// <summary>正在代码里改 DetailLoaderList 的选中项，别再让 SelectionChanged 重复干活</summary>
    private bool _suppressLoaderChoice;

    private string CurrentLoaderType =>
        (DetailLoaderList.SelectedItem as DetailLoaderItem)?.Tag ?? "vanilla";

    /// <summary>详情页加载器里选了「不装（纯原版）」</summary>
    private bool IsVanillaLoader => CurrentLoaderType == "vanilla";

    /// <summary>加载器版本请求序号：连点加载器时用来丢弃过期的异步结果</summary>
    private int _loaderVersionRequest;

    /// <summary>按「左边选中的 MC 版本 + 当前加载器」拉可用的加载器版本</summary>
    private async Task LoadLoaderVersionsAsync()
    {
        // 用序号丢弃过期的加载器版本结果
        var token = ++_loaderVersionRequest;
        LoaderVersionCombo.Items.Clear();
        if (IsVanillaLoader) return;

        var mc = SelectedVersion?.Id;
        if (string.IsNullOrWhiteSpace(mc)) return;

        var type = CurrentLoaderType;
        GameStatus.Text = $"正在获取 {mc} 可用的 {ModLoaderInstaller.DisplayName(type)} 版本…";
        SetLoaderRowStatus("获取中…");
        try
        {
            var items = await _loaderInstaller.GetLoaderVersionsAsync(type, mc);
            if (token != _loaderVersionRequest) return;   // 期间又换了加载器/游戏版本

            foreach (var it in items.Take(80))
                LoaderVersionCombo.Items.Add(new ComboBoxItem { Content = it.Display, Tag = it.Version });

            if (LoaderVersionCombo.Items.Count > 0)
            {
                LoaderVersionCombo.SelectedIndex = 0;
                SetLoaderRowStatus($"最新 {items[0].Version}");
                GameStatus.Text = $"{mc} 有 {items.Count} 个 {ModLoaderInstaller.DisplayName(type)} 版本可选";
            }
            else
            {
                SetLoaderRowStatus($"{mc} 没有可用版本");
                GameStatus.Text = $"{mc} 没有可用的 {ModLoaderInstaller.DisplayName(type)} 版本，换个加载器或换个游戏版本。";
            }
            await LoadApiModVersionsAsync();
        }
        catch (Exception ex)
        {
            if (token != _loaderVersionRequest) return;
            SetLoaderRowStatus("获取失败，稍后再试");
            GameStatus.Text = "获取加载器版本失败：" + ex.Message;
            Log("获取加载器版本失败：" + ex.Message);
        }
    }

    /// <summary>把结果写回详情页那一行的右侧状态（"最新 47.2.0" / "没有可用版本" / "获取失败"）</summary>
    private void SetLoaderRowStatus(string text)
    {
        if (DetailLoaderList.SelectedItem is DetailLoaderItem row) row.Status = text;
    }

    private async Task LoadApiModVersionsAsync()
    {
        var type = CurrentLoaderType;
        var mc = SelectedVersion?.Id;
        ApiModCombo.Items.Clear();

        if (InstallApiModBox.IsChecked != true || string.IsNullOrWhiteSpace(mc)) return;
        if (type is not ("fabric" or "quilt"))
        {
            ApiModCombo.IsEnabled = false;
            return;
        }

        ApiModCombo.IsEnabled = true;
        try
        {
            var slug = type == "fabric" ? "fabric-api" : "qsl";
            var items = await _modrinth.GetVersionsAsync(slug, mc, type);
            foreach (var it in items.Take(30))
                ApiModCombo.Items.Add(new ComboBoxItem { Content = it.Display, Tag = it });
            if (ApiModCombo.Items.Count > 0) ApiModCombo.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            Log("获取 API 模组版本失败：" + ex.Message);
        }
    }

    private async void LoaderVersion_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_gameUiReady || IsVanillaLoader) return;
        await LoadApiModVersionsAsync();
    }

    private async void InstallApiMod_Changed(object sender, RoutedEventArgs e)
    {
        if (!_gameUiReady || IsVanillaLoader) return;
        await LoadApiModVersionsAsync();
    }

    /// <summary>高清修复 OptiFine：勾上才去拉版本列表（BMCLAPI 镜像），取消就清空</summary>
    private async void InstallOptiFine_Changed(object sender, RoutedEventArgs e)
    {
        if (!_gameUiReady) return;

        if (InstallOptiFineBox.IsChecked != true)
        {
            OptiFineCombo.Items.Clear();
            OptiFineCombo.IsEnabled = false;
            return;
        }
        await LoadOptiFineVersionsAsync();
    }

    /// <summary>OptiFine 版本请求序号：快速改游戏版本时丢弃过期结果</summary>
    private int _optiFineRequest;

    private async Task LoadOptiFineVersionsAsync()
    {
        var token = ++_optiFineRequest;
        OptiFineCombo.Items.Clear();
        OptiFineCombo.IsEnabled = false;

        var mc = SelectedVersion?.Id;
        if (string.IsNullOrWhiteSpace(mc)) return;
        if (CurrentLoaderType != "forge")
        {
            OptiFineHint.Visibility = Visibility.Collapsed;
            return;
        }

        GameStatus.Text = $"正在获取 {mc} 可用的 OptiFine 版本…";
        try
        {
            var items = await _optiFine.GetVersionsAsync(mc, new Progress<string>(Log));
            if (token != _optiFineRequest) return;   // 期间又换了游戏版本

            foreach (var it in items.Take(40))
                OptiFineCombo.Items.Add(new ComboBoxItem { Content = it.Display, Tag = it });

            if (OptiFineCombo.Items.Count == 0)
            {
                // 列表为空时只解释原因，勾选项保持可点
                OptiFineCombo.IsEnabled = false;
                OptiFineHint.Text = $"{mc} 在下载源上还没有 OptiFine（太新的版本 OptiFine 还没跟上），先取消勾选或稍后再试。";
                OptiFineHint.Visibility = Visibility.Visible;
                GameStatus.Text = $"{mc} 找不到可用的 OptiFine 版本";
                return;
            }

            // 全部标注 Forge N/A 时仍可勾选，面板上注明风险
            if (!items.Any(v => v.HasForgeCompat))
            {
                OptiFineCombo.SelectedIndex = 0;
                OptiFineCombo.IsEnabled = true;
                InstallOptiFineBox.IsEnabled = true;
                OptiFineHint.Text = $"{mc} 的 OptiFine 都标注 Forge N/A（官方没出适配 Forge 的构建），"
                    + "这里仍可勾选安装，但启动可能崩（NoClassDefFoundError: IForgeVertexFormat）。"
                    + "想要稳一点：Fabric 用 Iris + Sodium，或纯原版跑 OptiFine 官方安装器。";
                OptiFineHint.Visibility = Visibility.Visible;
                GameStatus.Text = $"{mc} 的 OptiFine 未标注兼容 Forge，可以装但可能启动崩溃";
                Log($"{mc} 的 {items.Count} 个 OptiFine 全标注 Forge N/A；已按用户要求保留可勾选，装完若闪退请先移除它。");
                return;
            }

            OptiFineCombo.SelectedIndex = 0;
            OptiFineCombo.IsEnabled = true;
            UpdateOptiFineHint();
            var first = items[0];
            GameStatus.Text = first.HasForgeCompat
                ? $"{mc} 有 {items.Count} 个 OptiFine 版本，推荐配 {first.Forge}"
                : $"{mc} 有 {items.Count} 个 OptiFine 版本，但都不兼容 Forge（勾了也会被自动跳过）";
        }
        catch (Exception ex)
        {
            if (token != _optiFineRequest) return;
            GameStatus.Text = "获取 OptiFine 版本失败：" + ex.Message;
            Log("获取 OptiFine 版本失败：" + ex.Message);
        }
    }

    private void OptiFine_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_gameUiReady) return;
        UpdateOptiFineHint();
    }

    /// <summary>在当前面板上说明选中的 OptiFine 能否配 Forge</summary>
    private void UpdateOptiFineHint()
    {
        var of = (OptiFineCombo.SelectedItem as ComboBoxItem)?.Tag as OptiFineVersion;
        if (of == null || of.HasForgeCompat)
        {
            OptiFineHint.Text = "";
            OptiFineHint.Visibility = Visibility.Collapsed;
            return;
        }

        OptiFineHint.Text = "这个 OptiFine 没标注兼容 Forge（Forge N/A）：当前 MC 版本的 Forge 缺它要的 "
            + "IForgeVertexFormat，塞进 mods 启动可能崩（NoClassDefFoundError）。仍然会按你的勾选照装，"
            + "闪退的话先把它从 mods 移除。要稳的光影：Fabric 上用 Iris + Sodium。";
        OptiFineHint.Visibility = Visibility.Visible;
    }


    // ===================== 下载页：分类浏览 =====================
    // 一次取 60 条；滚到底自动续取，「换一批」跳着取，别让推荐永远是开头那一拨
    private const int BrowserPageSize = 60;
    private const int BrowserMaxItems = 600;   // 一个分类下最多堆这么多条，够翻又不会把列表拖慢

    private string _category = "game";      // 左侧当前选中的分类
    private string _browserType = "mod";    // 浏览器当前的项目类型
    private string _browserQuery = "";      // 当前搜索词，空 = 推荐/热门
    private int _browserGen;               // 搜索请求序号：只让最后一次请求改界面
    private string _versionKeyword = "";    // 版本清单关键词（顶部搜索框）
    private bool _syncingGameVersion;       // 正在把游戏版本下拉同步成目标实例的版本

    private readonly ObservableCollection<SearchResultItem> _browserItems = new();  // 列表数据源，续页只往这里追加
    private int _browserBatchOffset;        // 本批的起始偏移（「换一批」改它）
    private int _browserTotal;              // 服务端报告的总条数
    private bool _browserCanPage;           // 还有没有下一批可续
    private bool _browserLoadingMore;       // 正在续页，别重复触发
    private ScrollViewer? _browserScroller; // 列表内部的滚动容器，用来判断滚到底

    private string CurrentSource =>
        (DlSourceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Modrinth";

    private static string SelectedTag(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private static string CategoryName(string tag) => tag switch
    {
        "mod" => "模组",
        "shader" => "光影",
        "modpack" => "整合包",
        "map" => "地图",
        "resourcepack" => "资源包",
        _ => "游戏"
    };

    /// <summary>进入下载页：左侧圆列逐个落下，右侧落在当前分类上</summary>
    private void EnterDownloadPage()
    {
        DlSidebar.SetActive(_category);
        DlSidebar.PlayOpen();

        DlHexStage.Visibility = Visibility.Collapsed;

        // 三个视图都隐藏时按当前分类补一次
        if (DlGamePanel.Visibility != Visibility.Visible
            && DlBrowserView.Visibility != Visibility.Visible
            && DlPackView.Visibility != Visibility.Visible)
        {
            SelectDownloadCategory(_category);
        }
    }

    /// <summary>切分类：换视图，缺数据就顺手拉一次（模组/光影等默认给推荐）</summary>
    private async void SelectDownloadCategory(string tag)
    {
        if (!_uiReady) return;

        _category = tag;
        DlSidebar.SetActive(tag);
        // 换分类时清空上一类的搜索词
        DlSearchBox.Text = "";
        _browserQuery = "";

        var browser = tag is "mod" or "shader" or "resourcepack" or "map";
        DlHexStage.Visibility = Visibility.Collapsed;
        DlBrowserView.Visibility = browser ? Visibility.Visible : Visibility.Collapsed;
        DlGamePanel.Visibility = tag == "game" ? Visibility.Visible : Visibility.Collapsed;

        // 「换一批」只对推荐列表有意义，版本 / 整合包视图里藏掉
        DlShuffleButton.Visibility = browser ? Visibility.Visible : Visibility.Collapsed;

        // 版本列表与详情同屏，进入时显示空状态
        ShowVersionDetail(false);
        RemoteVersionList.SelectedIndex = -1;
        DlPackView.Visibility = tag == "modpack" ? Visibility.Visible : Visibility.Collapsed;

        // 面板标题跟随当前分类
        DlHeaderTitle.Text = CategoryName(tag);

        switch (tag)
        {
            case "game":
                await ShowVersionsAsync();       // 进版本页就自动带出列表，不用再手点刷新
                break;

            case "modpack":
                if (PackResultList.Items.Count == 0) await LoadPackRecommendationsAsync();
                break;

            default:
            {
                var changed = _browserType != tag;
                _browserType = tag;
                _detailType = tag;      // 换分类回到「按当前分类下载」，别残留上一个依赖的项目类型
                FillModTargets();
                DlCategoryCombo.IsEnabled = tag is "mod" or "shader";
                // 地图只有 CurseForge 源，隐藏源下拉
                DlSourceCombo.IsEnabled = tag != "map";
                _browserBatchOffset = 0;    // 换分类回到推荐的第一批
                if (changed || ModResultList.Items.Count == 0)
                    await LoadBrowserAsync("");
                break;
            }
        }
    }

    /// <summary>右上角按钮：六边形开着就切回当前分类，关着就打开六边形</summary>
    private void DlHexToggle_Click(object sender, RoutedEventArgs e)
    {
        if (DlHexStage.Visibility == Visibility.Visible)
        {
            SelectDownloadCategory(_category);
            return;
        }

        ShowDownloadHexMenu();
    }

    /// <summary>收起分类内容，回到六边形分类菜单（右上角按钮和 ESC 都走这里）</summary>
    private void ShowDownloadHexMenu()
    {
        DlBrowserView.Visibility = Visibility.Collapsed;
        DlGamePanel.Visibility = Visibility.Collapsed;
        ShowVersionDetail(false);
        DlPackView.Visibility = Visibility.Collapsed;
        DlHexStage.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(LayoutHexNodes);
    }

    private void DlSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        DlSearch_Click(sender, new RoutedEventArgs());
    }

    /// <summary>顶部搜索框：按当前分类分发（版本 / 整合包 / 模组类）</summary>
    private async void DlSearch_Click(object sender, RoutedEventArgs e)
    {
        var query = (DlSearchBox.Text ?? "").Trim();

        switch (_category)
        {
            case "game":
                _versionKeyword = query;
                await EnsureManifestAsync();
                ApplyVersionFilter();
                break;

            case "modpack":
                await SearchPacksAsync(query);
                break;

            default:
                _browserBatchOffset = 0;   // 新搜索从第一批开始
                await LoadBrowserAsync(query);
                break;
        }
    }

    private async void DlFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _syncingGameVersion) return;
        if (DlBrowserView.Visibility != Visibility.Visible) return;
        _browserBatchOffset = 0;           // 换筛选条件也从第一批开始
        await LoadBrowserAsync(_browserQuery);
    }

    /// <summary>目标实例变化后同步游戏版本与文件列表</summary>
    private void ModTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;

        var inst = FindInstance(SelectedTag(ModTargetCombo));
        if (inst == null) return;

        _syncingGameVersion = true;
        try
        {
            foreach (ComboBoxItem item in DlGameVersionCombo.Items)
                item.IsSelected = (item.Tag as string) == inst.McVersion;
            if (DlGameVersionCombo.SelectedIndex < 0) DlGameVersionCombo.SelectedIndex = 0;
        }
        finally
        {
            _syncingGameVersion = false;
        }

        // 当前选中的项目按新实例的版本 / 加载器重新取一遍文件
        if (ModResultList.SelectedItem != null) ModResult_SelectionChanged(this, null!);
    }

    private Instance? FindInstance(string name) =>
        (InstanceList.ItemsSource as List<Instance>)?.FirstOrDefault(i => i.Name == name);

    /// <summary>
    /// 拉取模组 / 光影 / 资源包 / 地图；append=false 换一批（从 <see cref="_browserBatchOffset"/> 起），
    /// append=true 在现有列表后面续一页。中文关键词先翻成英文。
    /// </summary>
    private async Task LoadBrowserAsync(string query, bool append = false)
    {
        if (append && (_browserLoadingMore || !_browserCanPage)) return;

        // 只让最后一次请求写界面（续页沿用当前代号，不会覆盖新搜索）
        var gen = append ? _browserGen : ++_browserGen;

        var type = _browserType;
        var label = CategoryName(type);
        var keyword = (query ?? "").Trim();
        if (!append) _browserQuery = keyword;

        var english = keyword;
        var translated = false;

        if (keyword.Length > 0 && ModChineseNames.HasChinese(keyword))
        {
            var candidates = ModChineseNames.EnglishCandidates(keyword);
            if (candidates.Count == 0)
            {
                _browserItems.Clear();
                ModResultList.ItemsSource = _browserItems;
                _browserCanPage = false;
                DlListHint.Text = $"没认出「{keyword}」对应的英文关键词，换个英文名试试（比如 sodium / create）";
                ModStatus.Text = "就绪";
                return;
            }

            english = candidates[0];
            translated = english != keyword;
        }

        // 关键词搜索永远从第 0 条开始；推荐位才允许「换一批」跳着取
        if (!append && keyword.Length > 0) _browserBatchOffset = 0;
        var offset = append ? _browserBatchOffset + _browserItems.Count : _browserBatchOffset;

        DlListHint.Text = append
            ? $"{label} · 正在加载更多…"
            : keyword.Length == 0 ? $"正在载入{label}推荐…" : $"正在搜索「{keyword}」…";

        _browserLoadingMore = true;
        try
        {
            var items = new List<SearchResultItem>();
            var total = 0;

            // 地图（以及选了 CurseForge 源的模组/整合包）走 CurseForge：这个接口不分页，一次给全
            var curseForge = type == "map" || (CurrentSource == "CurseForge" && type is "mod" or "modpack");

            if (curseForge)
            {
                if (append) return;

                var list = await _curseforge.SearchAsync(english, modpack: type == "modpack",
                    classId: type == "map" ? CurseForgeService.WorldClassId : null);
                items = list;
                total = list.Count;
            }
            else
            {
                var result = await _modrinth.SearchPageAsync(
                    english, type,
                    gameVersion: SelectedTag(DlGameVersionCombo),
                    category: SelectedTag(DlCategoryCombo),
                    index: string.IsNullOrEmpty(SelectedTag(DlSortCombo)) ? "relevance" : SelectedTag(DlSortCombo),
                    offset: offset,
                    limit: BrowserPageSize);

                items = result.Items;
                total = result.TotalHits;
            }

            if (gen != _browserGen) return;   // 期间又搜了一次，这次结果作废

            if (!append)
            {
                _browserItems.Clear();
                ModResultList.ItemsSource = _browserItems;   // 只绑一次：续页往集合里追加，列表不会整块重建
            }

            foreach (var item in items) _browserItems.Add(item);

            _browserTotal = total;
            _browserCanPage = !curseForge && total > _browserItems.Count && _browserItems.Count < BrowserMaxItems;

            if (!append && _browserItems.Count > 0) ModResultList.SelectedIndex = 0;
            else if (_browserItems.Count == 0)
            {
                ModVersionCombo.Items.Clear();
            }

            var more = _browserCanPage ? "，滚到底自动加载更多" : "";
            var shown = _browserItems.Count;

            DlListHint.Text = keyword.Length == 0
                ? $"{label} · 热门推荐，共 {total} 个（已列出 {shown} 个{more}）"
                : $"{label} · 「{keyword}」共 {total} 个（已列出 {shown} 个{more}）"
                  + (translated ? $"（按 {english} 搜索）" : "");
            ModStatus.Text = shown == 0 ? "没有找到结果" : $"共 {total} 个结果";

            // 列表刚填充时模板可能还没套上，等一拍再挂滚动监听（滚到底的兜底触发）
            DispatcherQueue.TryEnqueue(HookBrowserScroller);
        }
        catch (Exception ex)
        {
            if (gen != _browserGen) return;
            DlListHint.Text = "搜索失败：" + ex.Message;
            ModStatus.Text = "搜索失败：" + ex.Message;
            Log($"{label}搜索失败：" + ex.Message);
        }
        finally
        {
            if (gen == _browserGen) _browserLoadingMore = false;
        }
    }

    /// <summary>「换一批」：无关键词时从随机一页取推荐，别永远只有开头那几十个</summary>
    private async void DlShuffle_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || DlBrowserView.Visibility != Visibility.Visible) return;

        var span = Math.Max(BrowserPageSize, Math.Min(_browserTotal, BrowserMaxItems));
        var steps = Math.Max(1, span / BrowserPageSize);
        _browserBatchOffset = Random.Shared.Next(steps) * BrowserPageSize;

        await LoadBrowserAsync(_browserQuery);
    }

    /// <summary>列表内部 ScrollViewer 出现后挂滚动监听（列表模板里的滚动容器，XAML 拿不到）</summary>
    private void ModResultList_Loaded(object sender, RoutedEventArgs e)
    {
        HookBrowserScroller();
        // 首次 Loaded 时模板可能还没套上，等一拍再找一次
        if (_browserScroller == null) DispatcherQueue.TryEnqueue(HookBrowserScroller);
    }

    private void HookBrowserScroller()
    {
        _browserScroller ??= FindDescendant<ScrollViewer>(ModResultList);
        if (_browserScroller == null) return;

        _browserScroller.ViewChanged -= ModResultScroll_ViewChanged;
        _browserScroller.ViewChanged += ModResultScroll_ViewChanged;
    }

    /// <summary>列表第一次拿到尺寸 = 模板已套上，这时候才找得到内部 ScrollViewer</summary>
    private void ModResultList_SizeChanged(object sender, SizeChangedEventArgs e) => HookBrowserScroller();

    /// <summary>推荐列表滚到底就续下一批</summary>
    private void ModResultScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) return;

        var sv = _browserScroller;
        if (sv == null || !_browserCanPage || _browserLoadingMore) return;
        if (sv.VerticalOffset + sv.ViewportHeight < sv.ExtentHeight - 200) return;

        _ = LoadBrowserAsync(_browserQuery, append: true);
    }

    /// <summary>可视化树里找第一个指定类型的后代（列表模板内的 ScrollViewer 用）</summary>
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } found) return found;
        }
        return null;
    }

    // 图标改成圆形后不再需要 ImageOpened/ImageFailed：圆形靠 Ellipse + ImageBrush 画，
    // 图片没加载出来时自然露出下面的占位符号。

    private async void ModResult_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 从依赖行跳进来时已经自己加载了版本，这次选中只是为了高亮同步，别再请求一遍
        if (_skipNextSelectionLoad)
        {
            _skipNextSelectionLoad = false;
            return;
        }

        if (ModResultList.SelectedItem is not SearchResultItem item) return;

        await ShowProjectVersionsAsync(item);
    }

    /// <summary>把右侧面板切成某个项目的版本列表（列表选中 / 点前置依赖都走这里）</summary>
    private async Task ShowProjectVersionsAsync(SearchResultItem item)
    {
        // 记住这个项目自己的类型：从光影页点进「钠」这种前置时，文件要落到 mods 而不是 shaderpacks
        _detailType = string.IsNullOrEmpty(item.ProjectType) ? _browserType : item.ProjectType;

        ModVersionCombo.Items.Clear();
        ModStatus.Text = "正在获取版本…";

        try
        {
            // 加载器只用于筛选模组，其余分类不按加载器过滤
            var inst = FindInstance(SelectedTag(ModTargetCombo));
            var gv = SelectedTag(DlGameVersionCombo);
            if (string.IsNullOrEmpty(gv)) gv = inst?.McVersion ?? "";
            var loader = _detailType == "mod" ? inst?.Loader ?? "" : "";

            async Task<List<DownloadItem>> Query(string? ver, string? ld)
            {
                var v = string.IsNullOrEmpty(ver) ? null : ver;
                var l = string.IsNullOrEmpty(ld) ? null : ld;
                return item.Source == "Modrinth"
                    ? await _modrinth.GetVersionsAsync(item.Id, v, l)
                    : await _curseforge.GetFilesAsync(item.Id, v, l);
            }

            var files = await Query(gv, loader);
            var relaxed = false;

            // 无版本标注的光影 / 资源包 / 地图退回全部
            if (files.Count == 0 && _detailType != "mod" && (!string.IsNullOrEmpty(gv) || !string.IsNullOrEmpty(loader)))
            {
                files = await Query(null, null);
                relaxed = files.Count > 0;
            }

            foreach (var f in files.Take(40))
                ModVersionCombo.Items.Add(new ComboBoxItem { Content = f.Display, Tag = f });
            if (ModVersionCombo.Items.Count > 0) ModVersionCombo.SelectedIndex = 0;

            var scope = string.Join(" · ", new[]
            {
                gv,
                string.IsNullOrEmpty(loader) ? "" : LoaderCompat.Describe(loader)
            }.Where(s => s.Length > 0));

            ModStatus.Text = files.Count == 0
                ? (relaxed == false && _detailType == "mod" && scope.Length > 0
                    ? $"没有适用于 {scope} 的文件，换个项目或换个目标实例。"
                    : $"这个项目在 {item.Source} 上没有可下载的文件。")
                : relaxed
                    ? $"共 {files.Count} 个版本（没有标注 {scope} 的，已列出全部）"
                    : $"共 {files.Count} 个可下载版本" + (scope.Length > 0 ? $"（{scope}）" : "");
        }
        catch (Exception ex)
        {
            ModStatus.Text = "获取版本失败：" + ex.Message;
            Log("获取模组版本失败：" + ex.Message);
        }
    }

    private int _depToken;   // 依赖请求代号：切版本太快时只认最后一次
    private bool _skipNextSelectionLoad;   // 从依赖跳进来时，选中只为高亮，不用再加载一遍
    private string _detailType = "mod";    // 右侧当前这个项目的类型（下载目录 / 加载器过滤按它走）

    /// <summary>选中下载版本后列出它的前置模组（只有 Modrinth 的版本带依赖信息）</summary>
    private async void ModVersion_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModVersionCombo.SelectedItem is not ComboBoxItem { Tag: DownloadItem file })
        {
            _depToken++;
            ClearDependencyRows();
            return;
        }

        await ShowDependenciesAsync(file);
    }

    private readonly HashSet<string> _failedIconUrls = new();   // 只记前几条，避免一屏图标失败就把日志刷满

    /// <summary>列表图标：图片本身是方的，用合成层椭圆几何裁成圆形（UIElement.Clip 只认矩形）</summary>
    private static void ApplyRoundIconClip(Image image)
    {
        var width = (float)image.ActualWidth;
        var height = (float)image.ActualHeight;
        if (width <= 0 || height <= 0) return;

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(image);
            var compositor = visual.Compositor;
            var radius = Math.Min(width, height) / 2f;
            var ellipse = compositor.CreateEllipseGeometry();
            ellipse.Center = new Vector2(width / 2f, height / 2f);
            ellipse.Radius = new Vector2(radius, radius);
            visual.Clip = compositor.CreateGeometricClip(ellipse);
        }
        catch
        {
            // 不支持几何裁剪的机器上退成方块，图标不会消失
        }
    }

    /// <summary>图片真的画出来后再把底下的占位符号藏掉：图标带透明区域时会把占位符号透出来</summary>
    private static void HideIconPlaceholder(Panel host)
    {
        foreach (var child in host.Children)
            if (child is FontIcon glyph) glyph.Visibility = Visibility.Collapsed;
    }

    /// <summary>图挂了（或容器复用后轮到一张坏图）就把占位符号放回来，别留个空圈</summary>
    private static void ShowIconPlaceholder(Panel host)
    {
        foreach (var child in host.Children)
            if (child is FontIcon glyph) glyph.Visibility = Visibility.Visible;
    }

    /// <summary>装上图标：裁圆 + 判断占位符号该不该藏</summary>
    private static void PrepareIcon(Image image)
    {
        ApplyRoundIconClip(image);

        // 缓存里的位图可能早就解码完了，ImageOpened 不会再触发，得自己看一眼
        if (image.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }
            && image.Parent is Panel host)
        {
            HideIconPlaceholder(host);
        }
    }

    private void ModIcon_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image) PrepareIcon(image);
    }

    private void ModIcon_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Image image) PrepareIcon(image);
    }

    private void ModIcon_ImageOpened(object sender, RoutedEventArgs e)
    {
        if (sender is Image { Parent: Panel host }) HideIconPlaceholder(host);
    }

    private void ModIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is Image { Parent: Panel host }) ShowIconPlaceholder(host);

        // 记下失败地址，用户开 F3 日志就能分清是接口给的图挂了还是网络问题
        if (sender is not Image { DataContext: SearchResultItem item }) return;
        if (item.IconUrl is not { Length: > 0 } url) return;

        if (_failedIconUrls.Count < 5 && _failedIconUrls.Add(url))
            Log($"图标加载失败：{url}");
    }

    private void ClearDependencyRows()
    {
        ModDepRequiredList.Children.Clear();
        ModDepOptionalList.Children.Clear();
        ModDepRequiredBox.Visibility = Visibility.Collapsed;
        ModDepOptionalBox.Visibility = Visibility.Collapsed;
        ModDepHint.Visibility = Visibility.Collapsed;
        ModDepBox.Visibility = Visibility.Collapsed;
    }

    /// <summary>查询期间先给出加载态：面板空着一两秒会被当成「这个模组压根没有前置」</summary>
    private void ShowDependencyLoading()
    {
        ModDepRequiredList.Children.Clear();
        ModDepOptionalList.Children.Clear();
        ModDepRequiredBox.Visibility = Visibility.Collapsed;
        ModDepOptionalBox.Visibility = Visibility.Collapsed;
        ModDepHint.Text = "正在获取前置内容…";
        ModDepHint.Visibility = Visibility.Visible;
        ModDepBox.Visibility = Visibility.Visible;
    }

    /// <summary>按项目 id 批量查依赖信息，再分成「必需 / 可选」两组摆出来</summary>
    private async Task ShowDependenciesAsync(DownloadItem file)
    {
        var token = ++_depToken;
        ClearDependencyRows();

        var deps = file.Dependencies;
        if (deps.Count == 0)
        {
            ModDepHint.Text = "这个版本没有需要另外下载的前置内容。";
            ModDepHint.Visibility = Visibility.Visible;
            ModDepBox.Visibility = Visibility.Visible;
            return;
        }

        ShowDependencyLoading();

        List<SearchResultItem> projects;
        try
        {
            projects = await _modrinth.GetProjectsAsync(deps.Select(d => d.ProjectId).Distinct().ToList());
        }
        catch (Exception ex)
        {
            Log("获取前置模组失败：" + ex.Message);
            if (token == _depToken)
            {
                ModDepHint.Text = "获取前置内容失败（网络或接口无响应），换个版本或稍后再试。";
                ModDepHint.Visibility = Visibility.Visible;
                ModDepBox.Visibility = Visibility.Visible;
            }
            return;
        }

        if (token != _depToken) return;      // 期间又换了版本，这批结果作废

        var map = new Dictionary<string, SearchResultItem>();
        foreach (var p in projects) map[p.Id] = p;

        foreach (var dep in deps)
        {
            if (!map.TryGetValue(dep.ProjectId, out var proj)) continue;

            var row = BuildDependencyRow(proj);
            if (dep.Type == "required") ModDepRequiredList.Children.Add(row);
            else ModDepOptionalList.Children.Add(row);
        }

        var found = ModDepRequiredList.Children.Count + ModDepOptionalList.Children.Count;

        ModDepRequiredBox.Visibility = ModDepRequiredList.Children.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ModDepOptionalBox.Visibility = ModDepOptionalList.Children.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;

        // 查回来了但一个都没认出来 = 这个版本确实没前置，也要说明白，别留个空面板
        ModDepHint.Visibility = found > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (found == 0) ModDepHint.Text = "这个版本没有需要另外下载的前置内容。";
        ModDepBox.Visibility = Visibility.Visible;
    }

    /// <summary>依赖行：圆形图标 + 名称 + 一句简介，整行可点</summary>
    private FrameworkElement BuildDependencyRow(SearchResultItem project)
    {
        // 圆形图标：底圈 + 占位符号 + 图片，图片同样靠合成层椭圆裁剪成圆
        var icon = new Grid
        {
            Width = 26,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.Children.Add(new ShEllipse
        {
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x26, 0x00, 0x00, 0x00))
        });
        icon.Children.Add(new FontIcon { Glyph = "\uE7B8", FontSize = 11, Opacity = 0.55 });

        var picture = new Image
        {
            Source = CometLauncher.Converters.ImageSourceConverter.Resolve(project.IconUrl),
            Stretch = Stretch.UniformToFill
        };
        picture.Loaded += (s, _) =>
        {
            if (s is Image img) PrepareIcon(img);
        };
        picture.ImageOpened += (s, _) =>
        {
            if (s is Image { Parent: Panel host }) HideIconPlaceholder(host);
        };
        picture.ImageFailed += (s, _) =>
        {
            if (s is Image { Parent: Panel host }) ShowIconPlaceholder(host);
        };
        icon.Children.Add(picture);

        var title = new TextBlock
        {
            Text = project.DisplayTitle,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var summary = new TextBlock
        {
            Text = project.SummaryLine,
            FontSize = 11,
            Opacity = 0.7,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var text = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Children.Add(title);
        text.Children.Add(summary);

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(icon);
        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        var button = new Button
        {
            Content = content,
            Tag = project,          // 直接带上项目对象：点开就切右侧版本列表，不再走搜索
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 5, 8, 5)
        };

        if (Application.Current.Resources.TryGetValue("GhostButton", out var style) && style is Style ghost)
            button.Style = ghost;

        button.Click += ModDep_Click;
        ToolTipService.SetToolTip(button, "打开这个模组的下载列表");
        return button;
    }

    /// <summary>点依赖项：直接把右侧换成一个模组的版本列表，不经过搜索框</summary>
    private async void ModDep_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SearchResultItem project }) return;

        // 左侧列表里正好有同一个项目就同步选中（高亮跟着走），没有就清掉旧选中避免看串
        var same = _browserItems.FirstOrDefault(x => x.Id == project.Id || x.Slug == project.Slug);
        if (same != null && !ReferenceEquals(ModResultList.SelectedItem, same))
        {
            _skipNextSelectionLoad = true;      // 版本由下面这次调用加载，别再请求两遍
            ModResultList.SelectedItem = same;
        }
        else if (same == null)
        {
            ModResultList.SelectedItem = null;
        }

        await ShowProjectVersionsAsync(project);

        if (same == null) ModStatus.Text = "（前置依赖）" + ModStatus.Text;
    }

    private async void DownloadMod_Click(object sender, RoutedEventArgs e)
    {
        if (ModVersionCombo.SelectedItem is not ComboBoxItem { Tag: DownloadItem file })
        {
            await ShowMessageAsync("请先搜索模组并选择要下载的版本。");
            return;
        }
        if (ModTargetCombo.SelectedItem is not ComboBoxItem { Tag: string instanceName })
        {
            await ShowMessageAsync("请先选择要安装到的实例。");
            return;
        }

        // 按当前这个项目的类型落到对应目录：mods / shaderpacks / resourcepacks / saves
        var targetDir = _detailType switch
        {
            "shader" => Path.Combine(_instanceManager.GetGameDir(instanceName), "shaderpacks"),
            "resourcepack" => Path.Combine(_instanceManager.GetGameDir(instanceName), "resourcepacks"),
            "map" => Path.Combine(_instanceManager.GetGameDir(instanceName), "saves"),
            _ => _instanceManager.GetModsDir(instanceName)
        };
        var modsDir = targetDir;
        Directory.CreateDirectory(modsDir);

        ModDownloadButton.IsEnabled = false;
        ModProgress.Value = 0;
        ModStatus.Text = "下载中…";

        // 作废旧进度回调的 token
        var token = ++_modTaskToken;
        _modFloor.Reset();

        var log = new Progress<string>(Log);
        var progress = new Progress<double>(p =>
        {
            if (token != _modTaskToken) return;
            if (!_modFloor.TryAdvance(p)) return;   // 换源重下时进度不回头
            ModProgress.Value = p;
            ModStatus.Text = $"下载中 {p:F0}%";
        });

        try
        {
            LogModCdnHint(file.Url);

            var savedPath = Path.Combine(modsDir, file.FileName);
            await _downloader.DownloadFileAsync(file.Url, savedPath, file.Sha1, progress, log, probeSources: false);

            _modTaskToken++;
            ModProgress.Value = 100;

            if (_detailType == "map")
            {
                // 地图包里是整个世界文件夹，MC 只认 saves 下的文件夹，解压完把 zip 删掉
                ModStatus.Text = "正在解压地图…";
                var world = await InstallMapAsync(savedPath, modsDir, log);
                ModStatus.Text = $"已安装地图：{world}";
                RefreshSaves();
            }
            else
            {
                ModStatus.Text = $"已安装到 {instanceName}：{file.FileName}";
                Log($"模组已下载：{modsDir}\\{file.FileName}");
            }
        }
        catch (Exception ex)
        {
            _modTaskToken++;
            ModStatus.Text = DescribeDownloadFailure(ex);
            Log("模组下载失败：" + ex.Message);
        }
        finally
        {
            ModDownloadButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// BMCLAPI 只镜像 Mojang 的游戏文件（版本、库、资源、加载器 maven）；
    /// 模组 / 光影 / 资源包 / 地图走的是 Modrinth、CurseForge 的 CDN，国内大概率很慢 —— 提醒一次。
    /// </summary>
    private void LogModCdnHint(string url)
    {
        if (!string.IsNullOrWhiteSpace(_settings.ModMirror)) return;
        if (_modCdnHintShown) return;

        var cdn = url.Contains("modrinth.com", StringComparison.OrdinalIgnoreCase)
                  || url.Contains("forgecdn.net", StringComparison.OrdinalIgnoreCase);
        if (!cdn) return;

        _modCdnHintShown = true;
        Log("提示：BMCLAPI 只加速 Mojang 的游戏文件，模组/光影/地图来自 Modrinth / CurseForge 的 CDN，国内可能很慢。可在「设置 → 下载源 → 模组镜像」填镜像前缀（例如 https://mod.mcimirror.top）后重试。");
    }

    private bool _modCdnHintShown;

    /// <summary>地图下载下来是 zip：解压成 saves\&lt;世界名&gt; 文件夹，解完把压缩包删掉</summary>
    private async Task<string> InstallMapAsync(string zipPath, string savesDir, IProgress<string> log)
    {
        var name = Path.GetFileNameWithoutExtension(zipPath);
        var target = Path.Combine(savesDir, name);
        for (var i = 2; Directory.Exists(target); i++)
            target = Path.Combine(savesDir, $"{name} ({i})");

        var temp = Path.Combine(savesDir, "." + Guid.NewGuid().ToString("N"));

        await Task.Run(() =>
        {
            Directory.CreateDirectory(temp);

            // 国内地图包的 entry 名常见 GBK，UTF-8 解不了再换 936
            try
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, temp, true);
            }
            catch
            {
                try
                {
                    System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                    System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, temp,
                        System.Text.Encoding.GetEncoding(936), true);
                }
                catch
                {
                    throw new IOException("地图解压失败：压缩包编码无法识别");
                }
            }

            // 包里多套了一层目录（xxx/level.dat）就取里面那层
            var root = temp;
            if (!File.Exists(Path.Combine(temp, "level.dat")))
            {
                var dirs = Directory.GetDirectories(temp);
                if (dirs.Length == 1 && Directory.GetFiles(temp).Length == 0
                    && File.Exists(Path.Combine(dirs[0], "level.dat")))
                {
                    root = dirs[0];
                }
            }

            Directory.Move(root, target);
        });

        try { Directory.Delete(temp, true); } catch { /* 已移走就没了 */ }
        try { File.Delete(zipPath); } catch { /* 删不掉就留着 */ }

        Log($"地图已解压到 saves\\{Path.GetFileName(target)}");
        return Path.GetFileName(target);
    }

    /// <summary>下载失败时按失败类型给出可操作的建议</summary>
    private string DescribeDownloadFailure(Exception ex)
    {
        var msg = ex.Message;
        if (!msg.StartsWith("下载失败", StringComparison.Ordinal))
            msg = "下载失败：" + msg;

        var isNetwork = msg.Contains("连接", StringComparison.Ordinal)
                        || msg.Contains("超时", StringComparison.Ordinal)
                        || msg.Contains("没有收到", StringComparison.Ordinal)
                        || msg.Contains("canceled", StringComparison.OrdinalIgnoreCase);

        if (!isNetwork) return msg;

        var hint = string.IsNullOrWhiteSpace(_settings.HttpProxy)
            ? "当前网络到该 CDN 大概率被阻断（TCP 都连不上，镜像也救不了）：可在「设置 → 下载源」填 HTTP 代理后重试，或把内容源切成 CurseForge 下载同名模组。"
            : "代理已设置但仍失败，先确认代理本身可用（浏览器能否打开同一链接），或换一个镜像。";

        return msg + " ｜ " + hint;
    }

    // ===================== 下载页：整合包 =====================
    /// <summary>整合包页默认给热门推荐（按下载量排）</summary>
    private async Task LoadPackRecommendationsAsync()
    {
        PackListHint.Text = "正在载入热门整合包…";
        try
        {
            var page = await _modrinth.SearchPageAsync("", "modpack", index: "downloads", limit: 12);
            PackResultList.ItemsSource = page.Items;
            if (page.Items.Count > 0) PackResultList.SelectedIndex = 0;
            PackListHint.Text = $"热门整合包 · 共 {page.TotalHits} 个，顶部搜索框支持中英文关键词";
        }
        catch (Exception ex)
        {
            PackListHint.Text = "载入热门整合包失败：" + ex.Message;
            Log("载入热门整合包失败：" + ex.Message);
        }
    }

    private async Task SearchPacksAsync(string keyword)
    {
        if (keyword.Length == 0)
        {
            await LoadPackRecommendationsAsync();
            return;
        }

        PackStatus.Text = "搜索中…";
        try
        {
            var english = keyword;
            if (ModChineseNames.HasChinese(keyword))
            {
                var candidates = ModChineseNames.EnglishCandidates(keyword);
                if (candidates.Count > 0) english = candidates[0];
            }

            var list = CurrentSource == "CurseForge"
                ? await _curseforge.SearchAsync(english, modpack: true)
                : (await _modrinth.SearchPageAsync(english, "modpack",
                    index: string.IsNullOrEmpty(SelectedTag(DlSortCombo)) ? "relevance" : SelectedTag(DlSortCombo),
                    limit: 20)).Items;

            PackResultList.ItemsSource = list;
            PackStatus.Text = list.Count == 0 ? "没有找到相关整合包" : $"找到 {list.Count} 个结果";
            PackListHint.Text = english == keyword
                ? $"整合包 · 「{keyword}」"
                : $"整合包 · 「{keyword}」（按 {english} 搜索）";
            if (list.Count > 0) PackResultList.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            PackStatus.Text = "搜索失败：" + ex.Message;
            Log("整合包搜索失败：" + ex.Message);
        }
    }

    private async void PackResult_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackResultList.SelectedItem is not SearchResultItem item) return;

        PackVersionCombo.Items.Clear();
        PackStatus.Text = "正在获取版本…";

        try
        {
            var files = item.Source == "Modrinth"
                ? await _modrinth.GetVersionsAsync(item.Id)
                : await _curseforge.GetFilesAsync(item.Id);

            foreach (var f in files.Take(30))
                PackVersionCombo.Items.Add(new ComboBoxItem { Content = f.Display, Tag = f });
            if (PackVersionCombo.Items.Count > 0) PackVersionCombo.SelectedIndex = 0;
            PackStatus.Text = $"共 {files.Count} 个版本";
        }
        catch (Exception ex)
        {
            PackStatus.Text = "获取版本失败：" + ex.Message;
        }
    }

    private async void InstallPack_Click(object sender, RoutedEventArgs e)
    {
        if (PackVersionCombo.SelectedItem is not ComboBoxItem { Tag: DownloadItem pack })
        {
            await ShowMessageAsync("请先搜索整合包并选择版本。");
            return;
        }
        if (PackResultList.SelectedItem is not SearchResultItem item) return;

        PackInstallButton.IsEnabled = false;
        PackProgress.Value = 0;
        var token = ++_packTaskToken;
        _packFloor.Reset();

        var log = new Progress<string>(Log);
        var progress = new Progress<double>(p =>
        {
            if (token != _packTaskToken) return;
            if (!_packFloor.TryAdvance(p)) return;
            PackProgress.Value = p;
            PackStatus.Text = $"安装中 {p:F0}%";
        });

        var tempZip = Path.Combine(Path.GetTempPath(), "CometWorld", "packs", pack.FileName);
        try
        {
            PackStatus.Text = "下载整合包…";
            await _downloader.DownloadFileAsync(pack.Url, tempZip, pack.Sha1, null, log, probeSources: false);
            await InstallPackFileAsync(tempZip, item.Title, log, progress);
        }
        catch (Exception ex)
        {
            _packTaskToken++;
            PackStatus.Text = "安装失败：" + ex.Message;
            Log("整合包安装失败：" + ex.Message);
        }
        finally
        {
            PackInstallButton.IsEnabled = true;
        }
    }

    private async void InstallLocalPack_Click(object sender, RoutedEventArgs e)
    {
        var zip = await PickerHelper.PickFileAsync(Hwnd, ("整合包", "mrpack"), ("压缩包", "zip"));
        if (string.IsNullOrWhiteSpace(zip)) return;

        PackInstallButton.IsEnabled = false;
        PackProgress.Value = 0;
        var token = ++_packTaskToken;
        _packFloor.Reset();

        var log = new Progress<string>(Log);
        var progress = new Progress<double>(p =>
        {
            if (token != _packTaskToken) return;
            if (!_packFloor.TryAdvance(p)) return;
            PackProgress.Value = p;
            PackStatus.Text = $"安装中 {p:F0}%";
        });

        try
        {
            await InstallPackFileAsync(zip!, Path.GetFileNameWithoutExtension(zip!), log, progress);
        }
        catch (Exception ex)
        {
            _packTaskToken++;
            PackStatus.Text = "安装失败：" + ex.Message;
            Log("整合包安装失败：" + ex.Message);
        }
        finally
        {
            PackInstallButton.IsEnabled = true;
        }
    }

    private async Task InstallPackFileAsync(string zipPath, string defaultName,
        IProgress<string> log, IProgress<double> progress)
    {
        var name = PackNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = FileDownloader.SanitizeFileName(defaultName);

        if (_java == null)
        {
            await ShowMessageAsync("安装整合包需要 Java（用于安装模组加载器），请先安装 Java。");
            return;
        }

        var inst = await _packInstaller.InstallAsync(zipPath, name, _java.Path, log, progress);
        _instanceManager.Save(inst);

        _packTaskToken++;   // 清掉残留的进度回调
        PackProgress.Value = 100;
        PackStatus.Text = $"整合包已安装为实例「{inst.DisplayName}」";
        Log($"整合包安装完成：{inst.DisplayName}");
        RefreshInstances();
    }

    /// <summary>把实例列表填到模组下载的目标下拉框</summary>
    private void FillModTargets()
    {
        ModTargetCombo.Items.Clear();
        var list = InstanceList.ItemsSource as List<Instance> ?? new List<Instance>();
        foreach (var inst in list)
            ModTargetCombo.Items.Add(new ComboBoxItem { Content = inst.DisplayName, Tag = inst.Name });
        if (ModTargetCombo.Items.Count == 0) return;

        // 优先选带加载器的实例
        var modded = list.FindIndex(i => !string.IsNullOrEmpty(i.Loader));
        ModTargetCombo.SelectedIndex = modded >= 0 ? modded : 0;
    }

    // ===== 启动过场动画：全屏播放 Assets/videos/link-start.mp4 =====

    /// <summary>启动过场视频的磁盘路径（从 Assets.pak 解到 %TEMP%，没素材就是空串）</summary>
    private static string SplashVideoPath => AssetPack.FilePath("videos/link-start.mp4") ?? "";

    /// <summary>播一遍启动过场（独立全屏窗口），视频播完时 Task 完成</summary>
    private Task PlayLaunchSplashAsync()
    {
        if (_splashPlaying) return _splashTask ?? Task.CompletedTask;

        if (!File.Exists(SplashVideoPath))
        {
            Log("未找到启动动画 link-start.mp4，跳过过场。");
            return Task.CompletedTask;
        }

        var failed = new TaskCompletionSource();
        _splashTask = failed.Task;
        _splashPlaying = true;

        try
        {
            var window = new SplashWindow(SplashVideoPath, Log);
            _splashWindow = window;

            window.Finished += () =>
            {
                _splashPlaying = false;
                _splashWindow = null;
            };

            _splashTask = window.VideoDone;    // 「视频播完」= 可以准备交棒了
            window.Start();                    // 播放开始后 SplashWindow 自己会写日志
        }
        catch (Exception ex)
        {
            Log("启动动画失败：" + ex.Message);
            _splashPlaying = false;
            _splashWindow = null;
            failed.TrySetResult();
        }

        return _splashTask;
    }

    /// <summary>命令面板里的预览：播一遍就收</summary>
    private async Task PreviewSplashAsync()
    {
        await PlayLaunchSplashAsync();
        HideLaunchSplash();
    }

    /// <summary>提前收掉过场窗口</summary>
    private void HideLaunchSplash()
    {
        var window = _splashWindow;
        _splashWindow = null;
        _splashPlaying = false;

        try { window?.Skip(); } catch { /* 已经关掉就算了 */ }
    }

    /// <summary>
    /// 启动过程中出现报错时调用：作废本次启动演出，立刻停掉启动音效并关闭全屏过场动画，
    /// 不让动画盖住报错提示，也不让还没开始播的过场在报错之后又弹出来。
    /// </summary>
    private void AbortLaunchIntro()
    {
        _launchIntroToken++;
        StopLaunchSound();
        HideLaunchSplash();
    }

    // ===== 启动音效：整段播完，剩 2ms 时接上过场动画 =====

    /// <summary>音效结束前多久开过场（毫秒）</summary>
    private const double SplashLeadMs = 2;

    /// <summary>启动音效的磁盘路径（从 Assets.pak 解到 %TEMP%）</summary>
    private static string LaunchSoundPath => AssetPack.FilePath("sfx/linkstart.mp3") ?? "";

    private MediaPlayer? _launchSound;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _launchSoundTimer;

    /// <summary>
    /// 启动演出：先完整播 Link Start 音效，音效只剩 2ms 时开全屏过场。
    /// 返回的 Task 在过场播完时完成；音效缺失 / 音效开关关掉时直接开过场。
    /// 传入的 token 与 <see cref="_launchIntroToken"/> 不一致（期间报错 / 取消过）就不再开过场。
    /// </summary>
    private async Task BeginLaunchIntroAsync(int token)
    {
        await PlayLaunchSoundAsync();
        if (token != _launchIntroToken) return;
        await PlayLaunchSplashAsync();
    }

    /// <summary>播放启动音效；Task 在「音效剩 2ms」时完成（播完 / 播不了也会完成，不会挂住）</summary>
    private Task PlayLaunchSoundAsync()
    {
        if (!SaoSound.Enabled || !File.Exists(LaunchSoundPath)) return Task.CompletedTask;

        StopLaunchSound();     // 上一次没播完（连点两次）先收掉

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launchSoundDone = done;
        var player = new MediaPlayer
        {
            RealTimePlayback = true,        // 低延迟：按下即响，不然位置也会滞后几十毫秒
            AudioCategory = MediaPlayerAudioCategory.SoundEffects,
            IsLoopingEnabled = false,
            Volume = SaoSound.Volume
        };
        try { player.CommandManager.IsEnabled = false; } catch { }

        _launchSound = player;

        player.MediaEnded += (_, _) =>
        {
            done.TrySetResult();            // 没赶上 2ms 的兜底：播完就开过场
            if (ReferenceEquals(_launchSound, player))
                DispatcherQueue?.TryEnqueue(StopLaunchSound);
        };

        player.MediaFailed += (_, _) => done.TrySetResult();   // 播不了就直接开过场

        // 轮询粒度跟着 SplashLeadMs 走，盯着「时长 - 当前位置」；Task.Delay 的定时精度只有 ~15ms，卡不准
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(SplashLeadMs);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            var session = player.PlaybackSession;
            var total = session.NaturalDuration;
            if (total <= TimeSpan.Zero) return;                 // 还没解析出时长
            if (total - session.Position > TimeSpan.FromMilliseconds(SplashLeadMs)) return;

            StopLaunchSoundTimer();
            done.TrySetResult();
        };
        _launchSoundTimer = timer;

        try
        {
            player.Source = MediaSource.CreateFromUri(new Uri(LaunchSoundPath));
            player.Play();
            timer.Start();
        }
        catch
        {
            StopLaunchSound();
            done.TrySetResult();
        }

        return done.Task;
    }

    /// <summary>停掉音效并释放播放器（MediaEnded 之后 / 关窗时）；同时放行正在等音效的启动演出</summary>
    private void StopLaunchSound()
    {
        StopLaunchSoundTimer();

        var done = _launchSoundDone;
        _launchSoundDone = null;
        done?.TrySetResult();

        var player = _launchSound;
        _launchSound = null;
        if (player == null) return;

        try { player.Pause(); } catch { }
        try { player.Dispose(); } catch { }
    }

    private void StopLaunchSoundTimer()
    {
        var timer = _launchSoundTimer;
        _launchSoundTimer = null;
        if (timer == null) return;

        try { timer.Stop(); } catch { }
    }

    // ===== 启动 / 取消 / 关闭游戏 =====
    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_isPreparing)
        {
            _cts?.Cancel();
            ProgressLabel.Text = "正在取消…";
            return;
        }

        // 已在运行：按钮此时是 Log Out，点击关闭游戏
        if (_gamePids.Count > 0)
        {
            CloseGame();
            return;
        }

        // 插件接管了启动流程就交给插件
        if (await JigsawHost.Instance.TryInterceptLaunchAsync()) return;

        // 未选中实例时自动取第一个可用实例
        var inst = InstanceList.SelectedItem as Instance
                   ?? (InstanceList.ItemsSource as List<Instance>)?.FirstOrDefault();
        if (inst == null)
        {
            await ShowMessageAsync("游戏目录里没有可用的实例或版本，请先安装游戏。");
            return;
        }
        if (string.IsNullOrWhiteSpace(_account.Name))
        {
            await ShowMessageAsync("当前没有登录账户。\n请登录微软账户、用皮肤站外置登录，或者新建一个离线账户。");
            ShowPanel("account");       // 确定后直接落到账户页，省得用户自己找
            return;
        }
        // 实例设置里指定了 Java 就用它，没有才回落到全局选择
        var instanceJava = ResolveInstanceJava(inst);
        var launchJava = instanceJava ?? _java;
        if (launchJava == null)
        {
            await ShowMessageAsync("未检测到可用的 Java 运行时，请先安装 Java。");
            return;
        }

        // 启动前自检：版本定义、Java 版本、内存设置
        var problem = PreflightCheck(inst, instanceJava);
        if (problem != null)
        {
            await ShowMessageAsync(problem);
            return;
        }

        PulseGlow();

        // 先整段播启动音效，剩 2ms 时接上全屏过场，游戏在后台准备
        var introToken = ++_launchIntroToken;
        var splash = BeginLaunchIntroAsync(introToken);

        var javaPidsBefore = GetJavaPids();
        _cts = new CancellationTokenSource();
        _userStoppedGame = false;      // 新一轮启动，恢复正常闪退诊断
        SetLaunchState(true);
        LaunchProgress.Value = 0;
        ProgressLabel.Text = "准备中…";

        var token = ++_launchTaskToken;
        _launchFloor.Reset();
        var progress = new Progress<double>(p =>
        {
            if (token != _launchTaskToken) return;
            var now = Environment.TickCount64;
            if (p < 100 && now - _lastProgressTick < 100) return;
            _lastProgressTick = now;
            if (!_launchFloor.TryAdvance(p)) return;
            LaunchProgress.Value = p;
            ProgressLabel.Text = $"启动进度 {p:F0}%";
        });
        var log = new Progress<string>(Log);

        try
        {
            var instanceDir = _instanceManager.GetGameDir(inst.Name);
            Directory.CreateDirectory(instanceDir);
            var nativesDir = _instanceManager.GetNativesDir(inst.Name);
            Directory.CreateDirectory(nativesDir);

            // 快速游玩是 1.20 才有的参数，老版本传进去会被当成未知参数
            var quickPlay = inst.QuickPlayTarget ?? "";
            if (quickPlay.Length > 0 && !SupportsQuickPlay(inst.McVersion))
            {
                Log($"版本 {inst.McVersion} 不支持快速游玩参数，本次忽略。");
                quickPlay = "";
            }

            var launcher = new MinecraftLauncher(_settings, log, progress, _cts.Token,
                instanceDir, nativesDir)
            {
                // 实例级设置：内存 / 窗口类型 / 快速游玩（没设的项保持全局默认）
                MemoryOverrideMB = inst.MemoryMB,
                Fullscreen = string.Equals(inst.WindowType, "fullscreen", StringComparison.OrdinalIgnoreCase),
                QuickPlayTarget = quickPlay,
                GameDirOverride = inst.GameDirOverride,
                JvmArgs = inst.JvmArgs,
                EnvironmentVariables = inst.EnvironmentVariables,
                ProcessPriority = inst.ProcessPriority,
                AutoSwitchLanguage = inst.AutoSwitchLanguage,
                CheckIntegrity = inst.CheckFileIntegrity ?? _settings.CheckFileIntegrity
            };

            // 闪退诊断在后台线程产生，封送回 UI 线程弹提示框
            launcher.CrashTip += (title, body) =>
                DispatcherQueue?.TryEnqueue(() =>
                {
                    // 自己点的 Log Out 强杀进程，退出码当然不是 0，但这不是闪退
                    if (_userStoppedGame) return;

                    // 出现启动报错：先直接收掉启动音效和启动动画，再弹报错提示
                    AbortLaunchIntro();
                    _ = ShowCrashTipAsync(title, body);
                });

            // 外置登录：先确保 authlib-injector 就位，再尽量把令牌续期（过期了单机能进，联机会被踢）
            var authServerApi = "";
            var authlibJar = "";
            var prefetched = "";
            if (_account.IsExternal && _account.ServerUrl.Length > 0)
            {
                authServerApi = _account.ServerUrl;
                LaunchProgress.IsIndeterminate = true;
                ProgressLabel.Text = "准备外置登录组件…";
                try
                {
                    authlibJar = await AuthlibInjector.EnsureJarAsync(log, _cts.Token);

                    if (!await YggdrasilService.ValidateAsync(authServerApi, _account.AccessToken,
                            _account.RefreshToken, _cts.Token))
                    {
                        var (newToken, newClient) = await YggdrasilService.RefreshAsync(authServerApi,
                            _account.AccessToken, _account.RefreshToken, _cts.Token);
                        _account.AccessToken = newToken;
                        _account.RefreshToken = newClient;
                        _settings.Save();
                        Log("外置登录令牌已续期。");
                    }

                    prefetched = await YggdrasilService.GetPrefetchedAsync(authServerApi, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 令牌 / 组件出问题不该直接卡死启动：照常进游戏，只是皮肤和联机鉴权可能不生效
                    Log("外置登录准备失败（继续以离线方式启动）：" + ex.Message);
                }
                finally
                {
                    LaunchProgress.IsIndeterminate = false;
                }
            }

            await launcher.LaunchAsync(inst.VersionId, _account.Name, _account.Uuid,
                _account.AccessToken, launchJava, _account.UserType, authServerApi, authlibJar, prefetched);

            // 记录本次启动新起的 java 进程，供 Log Out 关闭游戏使用
            _gamePids.Clear();
            _gamePids.AddRange(GetJavaPids().Except(javaPidsBefore));

            // 进程启动后开始计游戏时长
            if (_gamePids.Count > 0)
                PlayTimeTracker.Begin(PlayTimeTracker.KeyOf(_account.IsMicrosoft, _account.Uuid, _account.Name));

            // 开始监视游戏窗口
            StartGameWindowWatcher();

            _launchTaskToken++;   // 清掉残留的进度回调，避免「已启动」被刷回百分比
            ProgressLabel.Text = "游戏已启动";
            _isPreparing = false;
            SetLaunchState(false);

            // 动画播完且游戏窗口出现后收过场
            await splash;
            var gameExited = await WaitForGameWindowAsync();

            // 游戏进程在窗口出现前就退出了（多半是启动报错 / 闪退）：直接收掉动画，不走正常交棒
            if (gameExited)
            {
                AbortLaunchIntro();
                _launchTaskToken++;
                _gamePids.Clear();
                StopGameWindowWatcher();
                SetLaunchState(false);
                ProgressLabel.Text = "启动失败";
                Log("游戏进程在窗口出现前退出，已直接关闭启动动画。");
                return;
            }

            HideLaunchSplash();
            ApplyLauncherAction(inst);
            _gameWindowWatcher?.FocusNow();   // 过场一关就把游戏窗口顶到前台，不用用户点任务栏
            _ = WatchGameAsync();
        }
        catch (OperationCanceledException)
        {
            _launchTaskToken++;
            ProgressLabel.Text = "已取消";
            Log("操作已取消。");
            AbortLaunchIntro();         // 取消时把启动音效和还没收的过场一起收掉
            SetLaunchState(false);
        }
        catch (Exception ex)
        {
            _launchTaskToken++;
            ProgressLabel.Text = "启动失败";
            Log($"错误：{ex.Message}");
            AbortLaunchIntro();
            SetLaunchState(false);
            await ShowMessageAsync("启动失败：\n" + ex.Message);
        }
    }

    /// <summary>启动前自检：返回问题描述，null 表示可以启动</summary>
    /// <param name="java">这次实际要用的 Java（实例指定时由调用方传入）</param>
    private string? PreflightCheck(Instance inst, JavaInfo? java = null)
    {
        var vj = _versionManager.LoadLocal(inst.VersionId);
        if (vj == null)
            return $"本地缺少版本 {inst.VersionId} 的定义文件。\n请先到「下载」页安装该版本。";

        var useJava = java ?? _java;
        if (useJava == null) return "未检测到可用的 Java 运行时，请先安装 Java。";

        var required = MinecraftLauncher.GetRequiredJava(vj);
        if (!inst.SkipJavaCheck && useJava.MajorVersion > 0 && useJava.MajorVersion < required)
        {
            // 实例里自己指定了 Java：不替用户换，直接说明问题
            if (java != null)
            {
                return $"实例「{inst.DisplayName}」需要 Java {required} 或更高版本，\n" +
                       $"但实例指定的是 {useJava.Display}。\n" +
                       "请到「实例管理 → 游戏设置」换一个 Java，或改回「自动」。";
            }

            // 先尝试自动切换到满足要求的 Java
            var better = JavaDetector.GetDefault(_javaList, required);
            if (better != null && better.Path != useJava.Path)
            {
                _java = better;
                _settings.JavaPath = better.Path;
                _settings.Save();
                Log($"已自动切换到 {better.Display} 以满足 Java {required}+ 要求。");
            }
            else
            {
                return $"实例「{inst.DisplayName}」需要 Java {required} 或更高版本，\n" +
                       $"当前 Java 为 {useJava.Display}。请安装对应版本的 Java 后在设置页选择。";
            }
        }

        // 加载器实例库没下齐不拦启动，PrepareAsync 会补下
        if (!string.IsNullOrEmpty(inst.Loader))
        {
            var missing = CountMissingLibraries(inst.VersionId);
            if (missing > 0)
                Log($"实例「{inst.DisplayName}」有 {missing} 个依赖库缺失，启动时会自动补下。");
        }

        // 按物理内存 75% 封顶：实例自己设了内存就只提示，全局手动模式才回写配置
        var instanceMemory = inst.MemoryMB > 0;
        var mem = instanceMemory ? inst.MemoryMB : _settings.EffectiveMemoryMB();
        if (mem > 0)
        {
            try
            {
                var (_, total, _) = HardwareMonitor.GetMemory();
                if (total > 0)
                {
                    var cap = (int)Math.Max(512, Math.Min(65536, total * 1024 * 0.75));
                    if (mem > cap)
                    {
                        if (instanceMemory)
                        {
                            Log($"实例内存 {mem} MB 超过本机物理内存 {total:F0} GB 的安全上限，本次按 {cap} MB 启动。");
                        }
                        else if (!_settings.AutoMemory)
                        {
                            Log($"最大内存 {mem} MB 超过本机物理内存 {total:F0} GB 的安全上限，已自动降到 {cap} MB。");
                            _settings.MaxMemoryMB = cap.ToString();
                            _settings.Save();
                        }
                    }
                }
            }
            catch
            {
                // 读取内存失败时不拦
            }
        }

        return null;
    }

    /// <summary>数一遍 inheritsFrom 链上缺失的库文件</summary>
    private int CountMissingLibraries(string versionId)
    {
        var missing = 0;
        var id = versionId;

        for (var guard = 0; guard < 4 && !string.IsNullOrEmpty(id); guard++)
        {
            var vj = _versionManager.LoadLocal(id);
            if (vj == null) break;
            missing += MinecraftLauncher.CountMissingLibraries(_settings, vj);
            id = vj.InheritsFrom;
        }

        return missing;
    }

    /// <summary>过场动画结束后的交棒：按设置退出 / 最小化 / 保持打开</summary>
    private void ApplyLauncherAction(Instance inst)
    {
        try
        {
            // 实例级启动器可见性优先：明确选「保持」或「最小化」就不再走全局设置
            if (string.Equals(inst.LauncherVisibility, "keep", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (string.Equals(inst.LauncherVisibility, "minimize", StringComparison.OrdinalIgnoreCase))
            {
                Win32.Minimize(Hwnd);
                return;
            }

            switch (_settings.LauncherAction)
            {
                case "退出":
                    Application.Current.Exit();
                    break;
                case "最小化":
                    Win32.Minimize(Hwnd);
                    break;
                default:
                    break;   // 保持打开：什么都不做
            }
        }
        catch
        {
            // 最小化或退出失败时忽略
        }
    }

    /// <summary>微软令牌临近过期时用刷新令牌静默续期</summary>
    private async Task RefreshMicrosoftTokenIfNeededAsync()
    {
        var index = _settings.SelectedAccountIndex;
        var acc = _settings.CurrentAccount;
        if (acc is not { IsMicrosoft: true } || string.IsNullOrEmpty(acc.RefreshToken)) return;
        if (DateTime.Now < acc.ExpiresAt.AddHours(-1)) return;
        if (!_settings.HasMicrosoftClientId) return;

        try
        {
            var access = await MicrosoftAuth.RefreshMicrosoftTokenAsync(
                _settings.EffectiveMicrosoftClientId, acc.RefreshToken, CancellationToken.None);
            var fresh = await MicrosoftAuth.LoginWithMicrosoftAsync(
                access, acc.RefreshToken, new Progress<string>(Log), CancellationToken.None);

            // 续期后写回列表同一位置，保持当前选中账户
            if (index >= 0 && index < _settings.Accounts.Count)
                _settings.Accounts[index] = fresh;

            _settings.Save();
            DispatcherQueue.TryEnqueue(RefreshAccount);
            Log($"微软令牌已自动续期：{fresh.Name}");
        }
        catch (Exception ex)
        {
            Log("微软令牌续期失败，可到设置页重新登录：" + ex.Message);
        }
    }

    /// <summary>侧边菜单里的本机累计游戏时长</summary>
    private string PlayTimeLabel()
    {
        if (_account == null) return "";

        var key = PlayTimeTracker.KeyOf(_account.IsMicrosoft, _account.Uuid, _account.Name);
        return "累计 " + PlayTimeTracker.Format(PlayTimeTracker.Total(key));
    }

    /// <summary>切换按钮的启动 / 取消 / 关闭状态</summary>
    private void SetLaunchState(bool busy)
    {
        _isPreparing = busy;
        LinkStartText.Text = busy || _gamePids.Count > 0 ? "Log Out" : "Link Start";
        // 11 月 6 日只有 Log Out 失灵，Link Start 照常可以启动
        LinkStartButton.IsEnabled = !(IsSaoEventDay && _gamePids.Count > 0);
    }

    private void CloseGame()
    {
        // 主动 Log Out：进程是被我们自己杀的，退出码必然非 0，别当成闪退弹提示
        _userStoppedGame = _gamePids.Count > 0;

        foreach (var pid in _gamePids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(true);
            }
            catch
            {
                // 进程已退出
            }
        }
        _gamePids.Clear();
        StopGameWindowWatcher();
        SetLaunchState(false);
        ProgressLabel.Text = "游戏已关闭";
        Log("已关闭游戏进程。");
    }

    /// <summary>java 和 javaw 都算作游戏进程</summary>
    private static List<int> GetJavaPids() =>
        Process.GetProcessesByName("java").Concat(Process.GetProcessesByName("javaw"))
            .Select(p => p.Id).ToList();

    /// <summary>开始监视游戏进程的窗口（见 GameWindowWatcher）</summary>
    private void StartGameWindowWatcher()
    {
        _gameWindowWatcher?.Stop();

        _gameWindowWatcher = new GameWindowWatcher(
            () => { try { return _gamePids.ToArray(); } catch { return Array.Empty<int>(); } },
            () => !_splashPlaying,       // 过场还在播就先别抢前台
            Log);

        _gameWindowWatcher.Start();
    }

    private void StopGameWindowWatcher()
    {
        try { _gameWindowWatcher?.Stop(); } catch { /* 忽略 */ }
        _gameWindowWatcher = null;
    }

    /// <summary>等待游戏进程的第一个窗口出现（最多 60 秒）；返回 true 表示游戏进程在窗口出现前就退出了</summary>
    private async Task<bool> WaitForGameWindowAsync()
    {
        var watcher = _gameWindowWatcher;
        if (watcher == null) return false;

        var window = watcher.FirstWindow;

        // 真正看进程是否还活着：只判 _gamePids.Count 的话，进程闪退后要等 WatchGameAsync 清理，
        // 期间会白等到 60 秒超时，过场也一直挂在屏幕上
        var gameExited = Task.Run(async () =>
        {
            while (true)
            {
                if (_gamePids.Count == 0) return;

                var anyAlive = false;
                foreach (var pid in _gamePids.ToList())
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        if (!p.HasExited) anyAlive = true;
                    }
                    catch
                    {
                        // 进程已不存在
                    }
                }

                if (!anyAlive) return;
                await Task.Delay(500);
            }
        });

        var finished = await Task.WhenAny(window, gameExited, Task.Delay(TimeSpan.FromSeconds(60)));

        if (finished == window) { Log("游戏窗口已出现，收过场。"); return false; }
        if (finished == gameExited) { Log("游戏进程已退出，收过场。"); return true; }
        Log("等游戏窗口超过 60 秒，先收过场。");
        return false;
    }

    /// <summary>游戏自己退出后，把按钮恢复成 Link Start</summary>
    private async Task WatchGameAsync()
    {
        while (_gamePids.Count > 0)
        {
            await Task.Delay(2000);
            var alive = false;
            foreach (var pid in _gamePids.ToList())
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (!p.HasExited) alive = true;
                }
                catch
                {
                    // 进程已不存在
                }
            }

            if (!alive)
            {
                _gamePids.Clear();
                StopGameWindowWatcher();
                PlayTimeTracker.End();          // 收尾本机时长统计
                _isPreparing = false;
                SetLaunchState(false);
                ProgressLabel.Text = "游戏已退出";
                Log("游戏进程已退出。");
                break;
            }
        }
    }

    /// <summary>点击启动按钮时的柔光呼吸</summary>
    private void PulseGlow()
    {
        var glow = new Storyboard();
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0
        });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), Value = 0.22
        });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520)), Value = 0
        });
        Storyboard.SetTarget(fade, GlowRing);
        Storyboard.SetTargetProperty(fade, "Opacity");

        glow.Children.Add(fade);
        glow.Begin();
    }

    // ===== 设置页 =====

    /// <summary>设置页右侧内容切换 + 左侧圆列高亮（点圆走 <c>SettingsSidebar.Selected</c>）</summary>
    /// <summary>设置分类的中文名（日志和提示用）</summary>
    private static string SettingsPaneName(string pane) => pane switch
    {
        "general" => "通用",
        "game" => "游戏",
        "download" => "下载",
        "appearance" => "外观",
        "toolbox" => "百宝箱",
        "plugins" => "插件",
        "maintain" => "维护",
        "about" => "关于",
        _ => pane
    };

    private void ShowSettingsPane(string tag)
    {
        var panes = new (string Tag, FrameworkElement Pane)[]
        {
            ("general", SettingsPaneGeneral),
            ("game", SettingsPaneGame),
            ("download", SettingsPaneDownload),
            ("appearance", SettingsPaneAppearance),
            ("toolbox", SettingsPaneToolbox),
            ("plugins", SettingsPanePlugins),
            ("maintain", SettingsPaneMaintain),
            ("about", SettingsPaneAbout)
        };

        foreach (var (paneTag, pane) in panes)
            pane.Visibility = paneTag == tag ? Visibility.Visible : Visibility.Collapsed;

        SettingsSidebar.SetActive(tag);

        if (tag == "plugins") RefreshPluginList();   // 每次进来按磁盘与宿主的真实状态重画
        if (tag == "toolbox") RefreshFilterUi();    // 显卡是按机器走的，每次进来重测一次
    }

    // ===== 设置页：百宝箱 =====

    /// <summary>回填面板时不触发保存</summary>
    private bool _filterUiSyncing;

    /// <summary>把配置回填到面板（总开关 + 渲染 API）</summary>
    private void RefreshFilterUi()
    {
        try
        {
            _filterUiSyncing = true;
            try
            {
                FilterToggle.IsOn = _settings.Filter.Enabled;
                SetRenderApiCombo(_settings.Filter.RenderApi);
            }
            finally
            {
                _filterUiSyncing = false;
            }
        }
        catch (Exception ex)
        {
            Log("刷新画质增强面板失败：" + ex.Message);
        }
    }

    /// <summary>回填渲染 API 下拉（不触发保存）</summary>
    private void SetRenderApiCombo(string api)
    {
        foreach (var item in RenderApiCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), api, StringComparison.OrdinalIgnoreCase))
            {
                RenderApiCombo.SelectedItem = item;
                return;
            }
        }
        RenderApiCombo.SelectedIndex = 0;
    }

    /// <summary>渲染 API 变更：保存并提示（26.2 原生 Vulkan 请手动选 Vulkan）</summary>
    private void RenderApiCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded || _filterUiSyncing) return;
        var api = (RenderApiCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        if (_settings.Filter.RenderApi == api) return;
        _settings.Filter.RenderApi = api;
        _settings.Save();
        Log("渲染 API 已设为 " + (api == "vulkan" ? "Vulkan" : api == "opengl" ? "OpenGL" : "自动") + "。");
    }

    /// <summary>开启 / 关闭：每次开启都重新弹一次免责声明</summary>
    private async void FilterToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded || _filterUiSyncing) return;

        if (!FilterToggle.IsOn)
        {
            _settings.Filter.Enabled = false;
            _settings.Save();

            // 关掉总开关顺带清掉上次没还原的注入；游戏正在跑时会删不掉，
            // session 会保留，下次启动游戏前继续重试。
            var restored = await FilterService.Instance.RestoreNowAsync(new Progress<string>(Log));
            Log(restored ? "已关闭画质增强，并清理了残留注入。" : "已关闭画质增强。");
            return;
        }

        var agreed = await SaoAlertHost.ShowAsync("画质增强风险提示",
            "🔻 重要警告：注入属于修改进程，绝大多数带反作弊的服务器会直接封禁账号，仅允许单机、无反作弊私服使用！",
            withCancel: true, okLabel: "我已知晓全部风险，仅单机使用");

        if (!agreed)
        {
            _filterUiSyncing = true;
            try { FilterToggle.IsOn = false; }
            finally { _filterUiSyncing = false; }
            return;
        }

        _settings.Filter.Enabled = true;
        _settings.Filter.AcceptedDisclaimer = FilterService.DisclaimerVersion;
        _settings.Save();


        Log("已启用画质增强，下次启动游戏时注入。");
    }

    // ===== 设置页：插件管理 =====
    // 列表只负责显示（名称 / 版本 / 简介 / 状态），操作统一对着选中的那一行做

    private static readonly Windows.UI.Color PluginGray = Windows.UI.Color.FromArgb(0xFF, 0x88, 0x88, 0x88);
    private static readonly Windows.UI.Color PluginGreen = Windows.UI.Color.FromArgb(0xFF, 0x3F, 0xA4, 0x5B);
    private static readonly Windows.UI.Color PluginRed = Windows.UI.Color.FromArgb(0xFF, 0xE0, 0x5A, 0x5A);
    private static readonly Windows.UI.Color PluginAmber = Windows.UI.Color.FromArgb(0xFF, 0xD9, 0x8A, 0x00);

    private void PluginRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshPluginList();
        Log("插件列表已刷新。");
    }

    private void PluginOpenDir_Click(object sender, RoutedEventArgs e) =>
        PickerHelper.OpenInExplorer(JigsawHost.Instance.PluginsRoot);

    /// <summary>缓存完整的插件数据，筛选只在内存里过滤</summary>
    private List<PluginRow> _pluginRows = new();

    /// <summary>按磁盘上的 plugin.json + 宿主的真实运行状态重建数据，再按当前筛选刷新界面</summary>
    private void RefreshPluginList()
    {
        var host = JigsawHost.Instance;
        var rows = new List<PluginRow>();

        foreach (var (directory, manifest, discoverError) in PluginLoader.Discover())
        {
            var fallbackName = Path.GetFileName(directory);
            var id = manifest?.Id ?? fallbackName;
            var disabled = _settings.DisabledPlugins.Contains(id, StringComparer.OrdinalIgnoreCase);
            var running = host.IsRunning(id);

            // 一次读取同时拿到「当前指纹」和「批准过的指纹」，避免重复读盘
            var hash = host.EntryHash(id);
            var approved = host.ApprovedHash(id);
            var mismatch = hash.Length > 0 && approved.Length > 0
                           && !string.Equals(hash, approved, StringComparison.OrdinalIgnoreCase);

            var hostError = host.States
                .FirstOrDefault(s => string.Equals(s.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))?.Error;
            var error = discoverError ?? hostError;

            string status;
            Windows.UI.Color color;

            if (mismatch)
            {
                status = "入口文件已变更，需要重新信任后才会加载";
                color = PluginAmber;
            }
            else if (error is { Length: > 0 })
            {
                status = "加载失败：" + error;
                color = PluginRed;
            }
            else if (disabled)
            {
                status = "已禁用";
                color = PluginGray;
            }
            else if (running)
            {
                status = "运行中";
                color = PluginGreen;
            }
            else
            {
                status = host.IsStarted ? "未加载" : "未加载（本次以安全模式启动）";
                color = PluginGray;
            }

            var failed = mismatch || error is { Length: > 0 };
            var version = string.IsNullOrWhiteSpace(manifest?.Version) ? "-" : manifest!.Version;
            var author = string.IsNullOrWhiteSpace(manifest?.Author) ? "" : manifest!.Author;
            var iconSource = LoadPluginIcon(directory, manifest?.Icon);

            rows.Add(new PluginRow
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(manifest?.Name) ? fallbackName : manifest!.Name,
                Version = version,
                Author = author,
                VersionLine = "v" + version + (author.Length == 0 ? "" : " · " + author),
                DescriptionLine = string.IsNullOrWhiteSpace(manifest?.Description)
                    ? "（没有填写简介）"
                    : manifest!.Description,
                ApiLevel = manifest?.ApiLevel ?? 0,
                Entry = string.IsNullOrWhiteSpace(manifest?.Entry) ? id + ".dll" : manifest!.Entry,
                Hash = hash,
                StatusText = status,
                StatusBrush = new SolidColorBrush(color),
                Running = running,
                Enabled = !disabled,
                NeedTrust = mismatch,
                IconSource = iconSource,
                FilterKey = failed ? "failed" : running ? "running" : disabled ? "disabled" : "idle"
            });
        }

        _pluginRows = rows
            .OrderByDescending(r => r.Running)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        ApplyPluginFilter();
    }

    /// <summary>读插件自带图标（plugin.json 的 icon，相对插件目录）；没有就返回 null，界面用默认拼图图标</summary>
    private static Microsoft.UI.Xaml.Media.ImageSource? LoadPluginIcon(string directory, string? iconName)
    {
        if (string.IsNullOrWhiteSpace(iconName)) return null;

        try
        {
            var path = Path.Combine(directory, iconName);
            if (!File.Exists(path)) return null;

            return new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按筛选下拉过滤，并尽量把原来选中的那一行留住</summary>
    private void ApplyPluginFilter(string? keepId = null)
    {
        var tag = (PluginFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        keepId ??= (PluginList.SelectedItem as PluginRow)?.Id;

        var visible = _pluginRows
            .Where(row => tag switch
            {
                "running" => row.Running,
                "disabled" => !row.Enabled,
                "failed" => row.FilterKey == "failed",
                _ => true
            })
            .ToList();

        PluginList.ItemsSource = visible;
        PluginCountLabel.Text = visible.Count == 0 ? "" : visible.Count + " 个";

        // 选中项变化会自己刷新详情；这里只处理「选中的那条没了」的情况
        var restore = keepId == null ? null : visible.FirstOrDefault(r => r.Id == keepId);
        PluginList.SelectedItem = restore;
        if (restore == null) ShowPluginDetail(null);
    }

    private void PluginFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pluginRows.Count == 0) return;   // 页面还没铺数据
        ApplyPluginFilter();
    }

    /// <summary>底部信息行：状态 / 入口 / 指纹 / 能力；没选中就清空</summary>
    private void ShowPluginDetail(PluginRow? row)
    {
        if (row == null)
        {
            PluginSelectionInfo.Text = "";
            return;
        }

        PluginSelectionInfo.Text = InfoLine(row, null);
        ScanPluginAbilitiesAsync(row);
    }

    private static string InfoLine(PluginRow row, string? abilities) =>
        $"{row.StatusText} · 入口 {row.Entry} · SHA256 " +
        $"{(row.Hash.Length >= 16 ? row.Hash[..16] + "…" : "未取到")} · 能力 " +
        (abilities ?? "扫描中…");

    /// <summary>能力清单放到后台扫（只读文件，扫完确认还是同一行才写回去）</summary>
    private async void ScanPluginAbilitiesAsync(PluginRow row)
    {
        var path = JigsawHost.Instance.EntryPath(row.Id);

        IReadOnlyList<string> tags;
        try
        {
            tags = await Task.Run<IReadOnlyList<string>>(() =>
                File.Exists(path) ? PluginRiskScan.Tags(path) : Array.Empty<string>());
        }
        catch
        {
            tags = Array.Empty<string>();
        }

        if ((PluginList.SelectedItem as PluginRow)?.Id != row.Id) return;   // 已经切走了
        PluginSelectionInfo.Text = InfoLine(row, tags.Count == 0 ? "没发现常见的敏感调用" : string.Join(" / ", tags));
    }

    private void PluginList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowPluginDetail(PluginList.SelectedItem as PluginRow);

    /// <summary>行内的禁用 / 启用按钮：按钮的 DataContext 就是那一行的 PluginRow</summary>
    private void PluginRowToggle_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PluginRow row) return;

        var enable = !row.Enabled;
        var ok = JigsawHost.Instance.SetEnabled(row.Id, enable);
        Log($"插件 {row.Id} 已{(enable ? "启用" : "禁用")}{(ok ? "。" : "，但没能加载成功，详见日志。")}");

        RefreshPluginList();
        PluginList.SelectedItem = _pluginRows.FirstOrDefault(r => r.Id == row.Id);
    }

    /// <summary>行内的「重新信任」：把当前文件指纹记为已批准并重新加载</summary>
    private void PluginRowTrust_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PluginRow row) return;

        var ok = JigsawHost.Instance.TrustAndReload(row.Id);
        Log($"重新信任插件 {row.Id}：{(ok ? "已加载。" : "加载失败，详见日志。")}");

        RefreshPluginList();
        PluginList.SelectedItem = _pluginRows.FirstOrDefault(r => r.Id == row.Id);
    }

    /// <summary>行内的删除：确认后连目录一起删掉</summary>
    private async void PluginRowDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PluginRow row) return;

        var sure = await ConfirmAsync("删除插件",
            $"确定删除「{row.Name}」吗？\n会连同 JigsawAPI\\{row.Id} 整个目录一起删掉，无法撤销。", "删除");
        if (!sure) return;

        var ok = JigsawHost.Instance.DeletePlugin(row.Id, out var message);
        RefreshPluginList();
        if (!ok)
        {
            await ShowMessageAsync(message);
            return;
        }

        if (message.Length > 0)
        {
            await ShowMessageAsync(message);
            return;
        }

        Log($"插件已删除：{row.Id}");
    }

    /// <summary>添加插件：选插件文件（plugin.json 或 dll）→ 校验同目录的 plugin.json → 确认指纹与能力 → 复制进 JigsawAPI 并加载</summary>
    private async void PluginAdd_Click(object sender, RoutedEventArgs e)
    {
        // 安全模式下宿主没初始化 UI 引用，插件装进来也跑不起来，先说清楚
        if (!JigsawHost.Instance.IsStarted)
        {
            await ShowMessageAsync("本次启动没有加载插件系统（安全模式或 --no-plugins），无法添加插件。\n请正常启动启动器后再试。");
            return;
        }

        // 选文件而不是选文件夹：Vista 之后 comdlg32 内部就是 IFileDialog，外观是新的，提权环境也能弹
        // 默认过滤器用「所有文件」，这样 plugin.json、dll、压缩包都能看见（不会再被过滤成只剩一种）
        var picked = PickerHelper.PickFileWin32(Hwnd, "选择要添加的插件文件或插件包",
            "所有文件 (*.*)\0*.*\0插件包 (*.jigpack;*.zip;*.cjig;*.jigsaw)\0*.jigpack;*.zip;*.cjig;*.jigsaw\0Jigsaw 插件包 (*.jigpack)\0*.jigpack\0插件说明文件 (plugin.json)\0plugin.json\0插件程序集 (*.dll)\0*.dll\0");
        if (string.IsNullOrWhiteSpace(picked))
        {
            if (PickerHelper.LastError is { Length: > 0 } pickerError)
                await ShowMessageAsync("打开文件选择框失败：" + pickerError);
            return;
        }

        // 插件包（.jigpack / zip / cjig / jigsaw）：解到临时目录，再从里面找 plugin.json
        string? tempDir = null;
        string source;
        var lower = picked.ToLowerInvariant();

        var isRawZip = lower.EndsWith(".zip") || lower.EndsWith(".cjig") || lower.EndsWith(".jigsaw");
        var isJigPack = lower.EndsWith(JigsawPackFormat.Extension);

        if (isRawZip || isJigPack)
        {
            string? password = null;

            // .jigpack 的头部是明文的：先按平台拦截，免得用户白输一次密码
            if (isJigPack)
            {
                JigsawPackHeader header;

                try
                {
                    header = JigsawPackReader.ReadHeader(picked);
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("读取插件包失败：" + ex.Message);
                    return;
                }

                if (!JigsawPlatformId.Matches(header.Platform))
                {
                    await ShowMessageAsync(
                        $"这个插件包是给 {header.Platform} 做的，当前平台是 {JigsawPlatformId.Current}，装上也跑不起来。");
                    return;
                }

                if (header.Encrypted)
                {
                    var name = string.IsNullOrWhiteSpace(header.PluginName) ? Path.GetFileName(picked) : header.PluginName;
                    password = await PromptAsync("插件包已加密", $"「{name}」由发布者加密，请输入解包密码：", "");
                    if (password == null) return;
                }
            }

            try
            {
                tempDir = Path.Combine(Path.GetTempPath(), "CometWorld.Jigsaw", "install-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);

                if (isJigPack)
                    JigsawPackReader.Extract(picked, tempDir, password, JigsawPackPurpose.Install);
                else
                    System.IO.Compression.ZipFile.ExtractToDirectory(picked, tempDir, overwriteFiles: true);
            }
            catch (Exception ex)
            {
                if (tempDir != null)
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                    tempDir = null;
                }

                await ShowMessageAsync((isJigPack ? "解包插件包失败：" : "解压插件包失败：") + ex.Message);
                return;
            }

            var extracted = tempDir!;

            // plugin.json 可能在包根目录，也可能被套了一层文件夹：取最浅的那个
            source = Directory.GetFiles(extracted, "plugin.json", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .OrderBy(d => d!.Length)
                .FirstOrDefault() ?? extracted;

            if (!File.Exists(Path.Combine(source, "plugin.json")))
            {
                await ShowMessageAsync("插件包里没有 plugin.json。\n插件包内容应该是 plugin.json + 插件程序集。");
                return;
            }
        }
        else
        {
            // 兼容旧方式：插件是一个目录（plugin.json + dll），选了其中哪个文件都按它所在的目录处理
            var dir = Path.GetDirectoryName(picked);
            if (string.IsNullOrWhiteSpace(dir))
            {
                await ShowMessageAsync("取不到这个文件所在的文件夹：" + picked);
                return;
            }

            source = dir;
        }

        var manifest = PluginLoader.ReadManifest(source, out var manifestError);
        if (manifest == null)
        {
            await ShowMessageAsync($"「{Path.GetFileName(picked)}」所在的文件夹不是插件：{manifestError}\n插件文件夹里需要有 plugin.json。");
            return;
        }

        if (!JigsawPlatformId.Matches(manifest.Platform))
        {
            await ShowMessageAsync(
                $"这个插件是给 {manifest.Platform} 做的，当前平台是 {JigsawPlatformId.Current}，装上也跑不起来。");
            return;
        }

        var id = manifest.Id.Trim();
        if (!IsSafePluginId(id))
        {
            await ShowMessageAsync("plugin.json 里的 id 不合法（不能含路径分隔符、冒号或非法字符）：" + id);
            return;
        }

        var entryName = string.IsNullOrWhiteSpace(manifest.Entry) ? id + ".dll" : manifest.Entry.Trim();
        if (Path.GetFileName(entryName) != entryName)
        {
            await ShowMessageAsync("plugin.json 里的 entry 只能写文件名，不能带路径：" + entryName);
            return;
        }

        var entryPath = Path.Combine(source, entryName);
        if (!File.Exists(entryPath))
        {
            await ShowMessageAsync("找不到入口程序集：" + entryName);
            return;
        }

        var target = Path.Combine(JigsawHost.Instance.PluginsRoot, id);
        var sameFolder = string.Equals(
            Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

        var hash = PluginRiskScan.Hash(entryPath);
        var abilities = PluginRiskScan.Tags(entryPath);
        var abilityText = abilities.Count == 0 ? "没发现常见的敏感调用" : string.Join(" / ", abilities);

        var detail =
            $"名称：{manifest.Name}\n" +
            $"版本：{manifest.Version}\n" +
            $"作者：{(string.IsNullOrWhiteSpace(manifest.Author) ? "（未填写）" : manifest.Author)}\n" +
            $"简介：{(string.IsNullOrWhiteSpace(manifest.Description) ? "（未填写）" : manifest.Description)}\n\n" +
            $"契约等级：{manifest.ApiLevel}（启动器支持 {JigsawApi.Level}）\n" +
            (string.IsNullOrWhiteSpace(manifest.Platform) ? "" : $"平台：{manifest.Platform}\n") +
            $"入口文件：{entryName}\n" +
            $"SHA256：{(hash.Length >= 16 ? hash[..16] + "…" : hash)}\n" +
            $"可能用到的能力：{abilityText}\n\n" +
            "插件和启动器同权限运行，能读写文件、联网、启动进程，只添加你信任的来源。";

        if (!sameFolder) detail += $"\n\n将复制到：JigsawAPI\\{id}";

        var sure = await ConfirmAsync(sameFolder ? "重新加载插件" : "添加插件", detail,
            sameFolder ? "重新加载" : "添加");
        if (!sure) return;

        if (!sameFolder)
        {
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, true);

                if (tempDir != null)
                {
                    // 压缩包解出来的临时目录，里面只有插件自己的文件，整目录复制是安全的
                    PickerHelper.CopyDirectory(source, target);
                }
                else
                {
                    // 直接选 plugin.json / dll 时只拷必需文件：
                    // 以前整目录复制会把「文件所在文件夹」整个拷进去——在桌面上选文件会把整个桌面拷进 JigsawAPI。
                    CopyPluginFiles(source, target, manifest, entryName);
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("复制插件失败：" + ex.Message);
                return;
            }
        }

        if (tempDir != null)
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        // 刚才确认框里已经把这版指纹给用户看过，等于一次批准
        JigsawHost.Instance.ApproveCurrentHash(id);

        var ok = JigsawHost.Instance.LoadFromDirectory(target);
        RefreshPluginList();
        PluginList.SelectedItem = _pluginRows.FirstOrDefault(r => r.Id == id);

        if (!ok)
        {
            await ShowMessageAsync("插件已放进 JigsawAPI 目录，但这次没能加载成功。\n原因见 F3 日志（常见：入口 dll 名不对、type 写错、契约等级过高、指纹不符）。");
            return;
        }

        Log($"插件已添加并加载：{manifest.Name} {manifest.Version}（{id}）");
        await ShowMessageAsync($"插件「{manifest.Name}」已添加并加载。");
    }

    /// <summary>插件 id 会成为目录名，只允许普通文件名</summary>
    private static bool IsSafePluginId(string id) =>
        id.Length > 0
        && id != "." && id != ".."
        && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && id.IndexOfAny(new[] { '/', '\\', ':' }) < 0;

    /// <summary>
    /// 只复制插件必需的文件（plugin.json / 入口 dll / 图标 / deps / runtimeconfig）。
    /// 绝不能整目录复制：用户可能选中桌面上的 plugin.json，整目录会把桌面所有东西拷进 JigsawAPI。
    /// </summary>
    private static void CopyPluginFiles(string source, string target, JigsawPluginManifest manifest, string entryName)
    {
        Directory.CreateDirectory(target);

        void CopyFile(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (Path.GetFileName(name) != name) return;   // 只允许纯文件名，防止路径穿越

            var from = Path.Combine(source, name);
            if (!File.Exists(from)) return;

            File.Copy(from, Path.Combine(target, name), true);
        }

        CopyFile("plugin.json");
        CopyFile(entryName);
        CopyFile(manifest.Icon);

        // 单文件插件靠 deps.json / runtimeconfig.json 解析依赖
        var stem = Path.GetFileNameWithoutExtension(entryName);
        CopyFile(stem + ".deps.json");
        CopyFile(stem + ".runtimeconfig.json");
    }

    /// <summary>下载性能数值项：改完立刻写到配置并应用到下载层</summary>
    private void DownloadTuning_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_settingsLoaded || double.IsNaN(args.NewValue)) return;

        _settings.DownloadSegments = (int)Math.Clamp(DownloadSegmentsBox.Value, 1, 32);
        _settings.DownloadStallSeconds = (int)Math.Clamp(DownloadStallBox.Value, 5, 120);
        _settings.DownloadRetryRounds = (int)Math.Clamp(DownloadRetryBox.Value, 1, 5);
        _settings.Save();
        ApplyNetworkSettings();
    }

    /// <summary>是否启用分段并发下载</summary>
    private void DownloadTuning_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;
        _settings.SegmentedDownload = SegmentedDownloadBox.IsChecked == true;
        _settings.Save();
        ApplyNetworkSettings();
        Log(_settings.SegmentedDownload ? "已启用分段并发下载。" : "已关闭分段下载，退回单连接。");
    }

    /// <summary>安装完是否保留下载的临时文件（整合包解压目录等）</summary>
    private void KeepDownloadFiles_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;
        _settings.KeepDownloadedFiles = KeepDownloadFilesBox.IsChecked == true;
        _settings.Save();
        Log(_settings.KeepDownloadedFiles
            ? "安装完成后会保留下载的游戏文件。"
            : "安装完成后会清理下载的临时文件。");
    }

    /// <summary>手动清掉下载残留：整合包解压临时目录、续传残留、natives 残留、安装日志。游戏版本与库文件一律不动</summary>
    private async void DeleteDownloadedFiles_Click(object sender, RoutedEventArgs e)
    {
        // 只清整合包解压目录；%TEMP%\CometWorld\pack 是启动器自己解包的资源，不能删
        var tempRoot = Path.Combine(Path.GetTempPath(), "CometWorld", "modpack");

        var scan = await Task.Run(() =>
        {
            long total = DirectorySizeSafe(tempRoot);

            var parts = ResumeLeftovers().ToList();
            foreach (var f in parts) total += FileSizeSafe(f);

            // 残留的 natives / 安装器日志 / 空 instances 目录
            var leftovers = FindGameDirLeftovers();
            foreach (var p in leftovers)
                total += Directory.Exists(p) ? DirectorySizeSafe(p) : FileSizeSafe(p);

            // 没被任何实例引用的游戏版本
            var versions = FindUnusedVersions();
            foreach (var name in versions)
                total += DirectorySizeSafe(Path.Combine(_settings.VersionsDir, name));

            // 一个在用版本都没有时，assets / libraries / cache 也没用了
            var shared = FindOrphanSharedDirs();
            foreach (var d in shared) total += DirectorySizeSafe(d);

            return (Total: total, Parts: parts, Leftovers: leftovers, Versions: versions, Shared: shared);
        });

        if (scan.Total <= 0 && scan.Leftovers.Count == 0 && scan.Versions.Count == 0 && scan.Shared.Count == 0)
        {
            await ShowMessageAsync("没有找到可以清理的下载文件。");
            return;
        }

        var lines = new List<string>();
        if (Directory.Exists(tempRoot)) lines.Add("· 整合包解压出来的临时目录");
        if (scan.Parts.Count > 0) lines.Add($"· 没下完的断点续传残留 {scan.Parts.Count} 个");
        if (scan.Leftovers.Count > 0) lines.Add($"· 残留的 natives 目录 / 安装日志 {scan.Leftovers.Count} 项");
        if (scan.Versions.Count > 0)
            lines.Add("· 没有实例在用的游戏版本 " + scan.Versions.Count + " 个："
                      + string.Join("、", scan.Versions.Take(5))
                      + (scan.Versions.Count > 5 ? " 等" : ""));
        if (scan.Shared.Count > 0) lines.Add("· 没有版本在用的 assets / libraries / cache");

        var ok = await ConfirmAsync("删除已下载的游戏文件",
            "将删除：\n" + string.Join("\n", lines)
            + $"\n\n预计释放约 {FormatSize(scan.Total)}。删掉游戏版本后需要重新下载才能再玩。",
            "删除");
        if (!ok) return;

        var freed = 0L;
        var failed = 0;

        await Task.Run(() =>
        {
            // 目录、文件都走这一条，删不掉的记个数
            void Kill(string path)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        freed += DirectorySizeSafe(path);
                        Directory.Delete(path, true);
                    }
                    else if (File.Exists(path))
                    {
                        freed += FileSizeSafe(path);
                        File.Delete(path);
                    }
                }
                catch
                {
                    failed++;
                }
            }

            Kill(tempRoot);
            foreach (var f in scan.Parts) Kill(f);
            foreach (var p in scan.Leftovers) Kill(p);
            foreach (var name in scan.Versions) Kill(Path.Combine(_settings.VersionsDir, name));
            foreach (var d in scan.Shared) Kill(d);
        });

        RefreshInstances();     // 版本文件变了，实例页的版本列表跟着刷新

        var report = $"已删除 {FormatSize(freed)} 的下载文件。";
        if (scan.Versions.Count > 0) report += $"\n连带清掉 {scan.Versions.Count} 个没有实例在用的游戏版本。";
        if (failed > 0) report += $"\n有 {failed} 项正在被占用，没删掉。";
        Log("清理下载残留：" + report.Replace('\n', ' '));
        await ShowMessageAsync(report);
    }

    /// <summary>游戏目录里没人用的残留：.natives-*、安装器日志、空 instances</summary>
    private List<string> FindGameDirLeftovers()
    {
        var list = new List<string>();

        try
        {
            var used = UsedVersionIds();

            if (Directory.Exists(_settings.VersionsDir))
            {
                foreach (var dir in Directory.GetDirectories(_settings.VersionsDir))
                {
                    var name = Path.GetFileName(dir);
                    if (!name.StartsWith(".natives-", StringComparison.OrdinalIgnoreCase)) continue;

                    var id = name[".natives-".Length..];
                    if (id.Length > 0 && used.Contains(id)) continue;   // 还有实例在用这个版本
                    list.Add(dir);
                }
            }

            // Forge / NeoForge 安装器留下的 *.jar.log
            if (Directory.Exists(_settings.GameDirectory))
            {
                foreach (var log in Directory.GetFiles(_settings.GameDirectory, "*.jar.log"))
                    list.Add(log);
            }

            // 空着的 instances 目录
            if (Directory.Exists(_settings.InstancesDir)
                && !Directory.EnumerateFileSystemEntries(_settings.InstancesDir).Any())
            {
                list.Add(_settings.InstancesDir);
            }
        }
        catch
        {
            // 读不到就按没有处理
        }

        return list;
    }

    /// <summary>versions 目录下没有被任何实例（含 inheritsFrom 链）引用的版本</summary>
    private List<string> FindUnusedVersions()
    {
        var result = new List<string>();

        try
        {
            if (!Directory.Exists(_settings.VersionsDir)) return result;

            var used = UsedVersionIds();

            foreach (var dir in Directory.GetDirectories(_settings.VersionsDir))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.')) continue;          // .natives 这类隐藏目录另算
                if (used.Contains(name)) continue;
                result.Add(name);
            }
        }
        catch
        {
            // 读不到就按没有处理
        }

        return result;
    }

    /// <summary>没有任何版本在用（也就没有实例）时，assets / libraries / cache 都是白占空间</summary>
    private List<string> FindOrphanSharedDirs()
    {
        var list = new List<string>();

        try
        {
            if (_instanceManager.Scan().Count > 0) return list;

            var used = UsedVersionIds();
            var hasVersionInUse = Directory.Exists(_settings.VersionsDir)
                && Directory.GetDirectories(_settings.VersionsDir)
                    .Any(d =>
                    {
                        var n = Path.GetFileName(d);
                        return !n.StartsWith('.') && used.Contains(n);
                    });

            if (hasVersionInUse) return list;

            foreach (var dir in new[]
                     {
                         _settings.AssetsDir,
                         _settings.LibrariesDir,
                         Path.Combine(_settings.GameDirectory, "cache")
                     })
            {
                if (Directory.Exists(dir)) list.Add(dir);
            }
        }
        catch
        {
            // 读不到就按没有处理
        }

        return list;
    }

    /// <summary>实例正在使用的版本 id（含 inheritsFrom 链上的父版本）</summary>
    private HashSet<string> UsedVersionIds()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var inst in _instanceManager.Scan())
        {
            var id = inst.VersionId;
            var guard = 0;
            while (!string.IsNullOrWhiteSpace(id) && guard++ < 24 && used.Add(id))
                id = ReadInheritsFrom(Path.Combine(_settings.VersionsDir, id, id + ".json"));
        }

        return used;
    }

    /// <summary>没有实例再用这个版本时，把 versions\.natives-&lt;版本&gt; 解压目录一起删掉</summary>
    private void CleanNativesIfUnused(string versionId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(versionId)) return;
            if (UsedVersionIds().Contains(versionId)) return;

            var dir = Path.Combine(_settings.VersionsDir, ".natives-" + versionId);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch
        {
            // 删不掉就算了，下次清理按钮还能兜住
        }
    }

    /// <summary>读版本 json 的 inheritsFrom，失败返回 null</summary>
    private static string? ReadInheritsFrom(string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
            return doc.RootElement.TryGetProperty("inheritsFrom", out var p) ? p.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>目录总大小；不存在或读不到按 0 算</summary>
    private static long DirectorySizeSafe(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }

    private static long FileSizeSafe(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    /// <summary>断点续传残留：*.part、*.part.meta、*.part.segN</summary>
    private IEnumerable<string> ResumeLeftovers()
    {
        foreach (var root in new[] { _settings.GameDirectory, _settings.InstancesDir })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            string[] found;
            try
            {
                found = Directory.GetFiles(root, "*.part*", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var f in found) yield return f;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("F1") + " GB";
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("F1") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("F1") + " KB";
        return bytes + " B";
    }

    private void InitSettingsUi()
    {
        _settingsLoaded = false;

        BgVolumeSlider.Value = Math.Clamp(_settings.BackgroundVolume, 0, 100);
        BgVolumeLabel.Text = _settings.BackgroundVolume + "%";
        BgMuteBox.IsChecked = _settings.BackgroundMuted;
        ContentScrimSlider.Value = Math.Clamp(_settings.ContentScrimOpacity, 0, 100);
        ContentScrimLabel.Text = _settings.ContentScrimOpacity + "%";
        ApplyContentScrim();
        RefreshBackgroundVideoList();
        RefreshBackgroundMusicList();
        UpdateBackgroundLoopUi();
        RefreshFilterUi();

        // 深色模式（与右上角主题按钮同一份配置）
        DarkModeBox.IsChecked = _settings.DarkMode;

        // 界面质感档位（0 真实 / 1 自然 / 2 柔和）
        GlassModeCombo.SelectedIndex = Math.Clamp(_settings.GlassMode, 0, 2);
        GlassRuntime.Apply(_settings.GlassMode, _settings.DarkMode);

        GameDirBox.Text = _settings.GameDirectory;

        CfKeyBox.Text = _settings.CurseForgeApiKey;
        JvmArgsBox.Text = _settings.JvmArgs;
        ProxyBox.Text = _settings.HttpProxy;
        ModMirrorBox.Text = _settings.ModMirror;

        // 此时 _settingsLoaded 仍为 false，Checked 事件不回写配置
        AutoCleanMemoryBox.IsChecked = _settings.AutoCleanMemory;
        AutoCleanIntervalBox.Value = _settings.AutoCleanIntervalSeconds;
        ApplyMemoryGuard();

        // 每轮压制结束后把释放量写回设置页
        MemoryGuard.Swept -= OnMemorySwept;
        MemoryGuard.Swept += OnMemorySwept;

        // 正在跑的游戏不参与回收
        MemoryGuard.SkipPidsProvider = () =>
        {
            try { return _gamePids.ToArray(); }
            catch { return null; }
        };

        // 未提权时提供「以管理员身份重启」入口
        AutoCleanElevateButton.Visibility = MemoryCleaner.IsElevated
            ? Visibility.Collapsed
            : Visibility.Visible;

        foreach (ComboBoxItem item in SourceCombo.Items)
            item.IsSelected = (item.Tag as string) == _settings.DownloadSource;
        if (SourceCombo.SelectedIndex < 0) SourceCombo.SelectedIndex = 0;

        foreach (ComboBoxItem item in LauncherActionCombo.Items)
            item.IsSelected = (item.Tag as string) == _settings.LauncherAction;
        if (LauncherActionCombo.SelectedIndex < 0) LauncherActionCombo.SelectedIndex = 0;

        SyncMenuStyleCombo();
        ApplyMenuStyle(_settings.UseSaoMenu, save: false);

        FillJavaCombo();
        UpdateMemoryUi();

        // 下载性能：分段并发 / 卡死判定 / 重试轮数
        DownloadSegmentsBox.Value = Math.Clamp(_settings.DownloadSegments, 1, 32);
        DownloadStallBox.Value = Math.Clamp(_settings.DownloadStallSeconds, 5, 120);
        DownloadRetryBox.Value = Math.Clamp(_settings.DownloadRetryRounds, 1, 5);
        SegmentedDownloadBox.IsChecked = _settings.SegmentedDownload;
        KeepDownloadFilesBox.IsChecked = _settings.KeepDownloadedFiles;

        // 版本隔离（策略 + 当前实例覆盖）
        UpdateIsolationUi();

        GlobalCheckIntegrityToggle.IsOn = _settings.CheckFileIntegrity;

        // 「运行环境」行已按用户要求删除；编译日期后面补一句技术栈，一行说清这软件是怎么来的
        AboutVersionLabel.Text = "编译日期 " + AppInfo.Version
            + "  |  使用 C# 语言开发，使用 WinUI 3 UI 框架，基于 .NET 8";

        ShowSettingsPane("general");   // 每次打开设置页都从「通用」开始

        _settingsLoaded = true;

        JigsawHost.Instance.NotifyHostRefreshed("settings");
    }

    /// <summary>
    /// 回显「菜单样式」下拉：内置两项 + 插件注册的候选。
    /// 只做增量补齐、不清空 Items —— 清空会把插件用 Ui.Patch 自己加进来的项一起冲掉。
    /// 配置里记的是 Tag，按 Tag 匹配而不是下标，否则插件项会把内置项的位置顶乱。
    /// </summary>
    private void SyncMenuStyleCombo()
    {
        var wanted = _settings.EffectiveMenuStyle;

        _syncingMenuStyle = true;
        try
        {
            EnsureMenuStyleItem("sao", "SAO 菜单（按住左键向下滑呼出）");
            EnsureMenuStyleItem("legacy", "侧滑菜单（贴左边缘 / 向右滑呼出）");

            // 注册式插件项：补齐；插件注销掉的则从下拉里移除
            var registered = JigsawHost.Instance.MenuStyles;
            foreach (var style in registered)
                EnsureMenuStyleItem("jigsaw:" + style.Key, style.DisplayName + "（插件提供）");

            for (var i = MenuStyleCombo.Items.Count - 1; i >= 0; i--)
            {
                if (MenuStyleCombo.Items[i] is not ComboBoxItem { Tag: string oldTag }) continue;
                if (!oldTag.StartsWith("jigsaw:", StringComparison.OrdinalIgnoreCase)) continue;
                if (registered.Any(s => string.Equals("jigsaw:" + s.Key, oldTag, StringComparison.OrdinalIgnoreCase)))
                    continue;

                MenuStyleCombo.Items.RemoveAt(i);
            }

            var index = -1;
            for (var i = 0; i < MenuStyleCombo.Items.Count; i++)
            {
                if (MenuStyleCombo.Items[i] is ComboBoxItem { Tag: string t } &&
                    string.Equals(t, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            // 配置里的插件菜单不在了（插件被禁用 / 删掉）：回落到内置 SAO 菜单
            if (index < 0)
            {
                index = 0;
                if (!string.Equals(wanted, "sao", StringComparison.OrdinalIgnoreCase))
                {
                    _settings.MenuStyle = "sao";
                    _settings.UseSaoMenu = true;
                    _settings.Save();
                    Log("原来选的插件菜单已不可用，菜单样式回落到 SAO 菜单。");
                }
            }

            MenuStyleCombo.SelectedIndex = index;
        }
        finally
        {
            _syncingMenuStyle = false;
        }
    }

    /// <summary>下拉里没有这个 Tag 才补一项（已存在就不动，避免插件自己加的项被覆盖）</summary>
    private void EnsureMenuStyleItem(string tag, string content)
    {
        foreach (var item in MenuStyleCombo.Items)
        {
            if (item is ComboBoxItem { Tag: string existing } &&
                string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        MenuStyleCombo.Items.Add(new ComboBoxItem { Content = content, Tag = tag });
    }

    /// <summary>设置页显示时再对齐一次菜单样式（不弹确认框）</summary>
    private void MenuStyleCombo_Loaded(object sender, RoutedEventArgs e) => SyncMenuStyleCombo();

    /// <summary>刷新内存卡片：单选状态、滑杆范围与取值、用量条</summary>
    private void UpdateMemoryUi()
    {
        _syncingMemory = true;
        try
        {
            AutoMemoryRadio.IsChecked = _settings.AutoMemory;
            ManualMemoryRadio.IsChecked = !_settings.AutoMemory;

            // 滑杆上限取物理内存的 75%
            var max = 65536;
            try
            {
                var (_, total, _) = HardwareMonitor.GetMemory();
                if (total > 0) max = (int)Math.Min(65536, Math.Max(512, total * 1024 * 0.75));
            }
            catch { }

            var mb = _settings.EffectiveMemoryMB();
            MemorySlider.Maximum = max;
            MemorySlider.Value = Math.Clamp(mb, 512, max);
            MemoryBox.Value = Math.Min(mb, 65536);

            MemorySlider.IsEnabled = !_settings.AutoMemory;
            MemoryBox.IsEnabled = !_settings.AutoMemory;
        }
        finally
        {
            _syncingMemory = false;
        }

        UpdateMemoryUsage();
    }

    /// <summary>刷新内存用量进度条与两行小字</summary>
    private void UpdateMemoryUsage(double usedGb = -1, double totalGb = -1, double percent = -1)
    {
        try
        {
            if (usedGb < 0 || totalGb <= 0)
            {
                var (u, t, p) = HardwareMonitor.GetMemory();
                usedGb = u;
                totalGb = t;
                percent = p;
            }

            MemoryUsageBar.Value = Math.Clamp(percent, 0, 100);
            MemoryUsageLabel.Text = $"已使用 {usedGb:F1} GiB / 总内存 {totalGb:F1} GiB";
        }
        catch
        {
            // 读取失败时保持原样
        }

        MemoryAllocLabel.Text = $"游戏分配 {_settings.EffectiveMemoryMB() / 1024.0:F1} GiB";
    }

    private void MemoryMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded || _syncingMemory) return;

        var auto = ReferenceEquals(sender, AutoMemoryRadio);
        if (_settings.AutoMemory == auto) return;

        if (!auto)
        {
            // 切到手动时以当前自动值作起点
            _settings.MaxMemoryMB = _settings.EffectiveMemoryMB().ToString();
        }

        _settings.AutoMemory = auto;
        _settings.Save();
        UpdateMemoryUi();
    }

    private void MemorySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_settingsLoaded || _syncingMemory || _settings.AutoMemory) return;

        var mb = (int)Math.Round(e.NewValue / 256) * 256;
        mb = Math.Clamp(mb, 512, 65536);
        _settings.MaxMemoryMB = mb.ToString();
        _settings.Save();

        _syncingMemory = true;
        try { MemoryBox.Value = mb; }
        finally { _syncingMemory = false; }
        UpdateMemoryUsage();
    }

    private async void BrowseGameDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickerHelper.PickFolderAsync(Hwnd);
        if (string.IsNullOrWhiteSpace(path)) return;

        _settings.GameDirectory = path;
        _settings.Save();
        GameDirBox.Text = path;
        Log("游戏目录已更改为：" + path);
        RefreshInstances();
        RefreshJava();
    }

    private void OpenGameDir_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_settings.GameDirectory))
            Directory.CreateDirectory(_settings.GameDirectory);
        PickerHelper.OpenInExplorer(_settings.GameDirectory);
    }

    private void MemoryBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_settingsLoaded || _syncingMemory || _settings.AutoMemory) return;
        var v = double.IsNaN(args.NewValue) ? 4096 : (int)Math.Clamp(args.NewValue, 512, 65536);
        _settings.MaxMemoryMB = v.ToString();
        _settings.Save();

        _syncingMemory = true;
        try { MemorySlider.Value = Math.Clamp(v, MemorySlider.Minimum, MemorySlider.Maximum); }
        finally { _syncingMemory = false; }
        UpdateMemoryUsage();
    }

    /// <summary>设置页「界面质感」：只改共享 AcrylicBrush 的罩染参数</summary>
    private void GlassMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded) return;

        var mode = GlassModeCombo.SelectedIndex < 0 ? 0 : GlassModeCombo.SelectedIndex;
        _settings.GlassMode = Math.Clamp(mode, 0, 2);
        _settings.Save();
        GlassRuntime.Apply(_settings.GlassMode, _settings.DarkMode);
        Log($"界面质感已切换：{GlassRuntime.ModeName(_settings.GlassMode)}");
    }

    /// <summary>点「关于」页整行时，按行上的 Tag 开链接</summary>
    private async void AboutRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || string.IsNullOrWhiteSpace(tag)) return;
        e.Handled = true;
        await OpenAboutTagAsync(tag);
    }

    /// <summary>关于页 Tag 分发：短标签走映射，其余当作 URL 开系统浏览器</summary>
    private async Task OpenAboutTagAsync(string tag)
    {
        try
        {
            // 短标签与地址的映射放在 AppInfo
            var url = tag == "sao" ? AppInfo.SaoUiProjectUrl : tag;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                await Windows.System.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            Log("打开链接失败：" + ex.Message);
        }
    }

    /// <summary>全局「检查游戏文件完整性」开关</summary>
    private void GlobalCheckIntegrity_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;

        _settings.CheckFileIntegrity = GlobalCheckIntegrityToggle.IsOn;
        _settings.Save();
    }

    /// <summary>设置页「默认版本隔离策略」：只决定没单独设置过的实例怎么隔离</summary>
    private void IsolationPolicy_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded) return;

        var policy = IsolationPolicyCombo.SelectedIndex switch
        {
            1 => AppSettings.IsolationModded,
            2 => AppSettings.IsolationNone,
            _ => AppSettings.IsolationAll
        };

        if (_settings.IsolationPolicy == policy) return;

        _settings.IsolationPolicy = policy;
        _settings.Save();
        UpdateIsolationUi();
        RefreshMods();
        RefreshSaves();

        Log("默认版本隔离策略：" + IsolationPolicyName(policy));
    }

    /// <summary>当前实例单独覆盖隔离（写回 instance.json 的 isolation 字段）</summary>
    private void InstanceIsolation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded) return;
        if (InstanceList.SelectedItem is not Instance inst) return;

        var isolation = InstanceIsolationCombo.SelectedIndex switch
        {
            1 => true,
            2 => false,
            _ => (bool?)null
        };

        if (inst.Isolation == isolation) return;

        inst.Isolation = isolation;
        _instanceManager.Save(inst);
        UpdateIsolationUi();

        RefreshMods();
        RefreshSaves();

        Log($"{inst.Name} 的版本隔离：{(isolation == true ? "开启" : isolation == false ? "关闭" : "跟随默认策略")}");
    }

    /// <summary>刷新整张版本隔离卡片：策略下拉、说明、当前实例状态与它实际会用的游戏目录</summary>
    private void UpdateIsolationUi()
    {
        IsolationPolicyCombo.SelectedIndex = _settings.IsolationPolicy switch
        {
            AppSettings.IsolationModded => 1,
            AppSettings.IsolationNone => 2,
            _ => 0
        };

        IsolationPolicyHint.Text = _settings.IsolationPolicy switch
        {
            AppSettings.IsolationModded => "只为模组实例（带 Forge / Fabric 等加载器，或 mods 里已有 jar）开启版本隔离。",
            AppSettings.IsolationNone => "不自动为新安装的实例开启版本隔离，所有实例共用游戏目录。",
            _ => "为所有新安装的实例自动开启版本隔离。"
        };

        if (InstanceList.SelectedItem is not Instance inst)
        {
            InstanceIsolationCombo.IsEnabled = false;
            InstanceIsolationCombo.SelectedIndex = 0;
            InstanceIsolationTitle.Text = "当前实例";
            InstanceIsolationHint.Text = "还没有选中实例，先在「游戏实例」里选一个。";
            return;
        }

        InstanceIsolationCombo.IsEnabled = true;
        InstanceIsolationCombo.SelectedIndex = inst.Isolation switch
        {
            true => 1,
            false => 2,
            _ => 0
        };

        var isolated = _instanceManager.IsIsolated(inst);
        InstanceIsolationTitle.Text = "当前实例：" + inst.Name;
        InstanceIsolationHint.Text =
            $"{(isolated ? "已隔离" : "未隔离")} · 游戏目录 {_instanceManager.GetGameDir(inst.Name)}";
    }

    private static string IsolationPolicyName(string policy) => policy switch
    {
        AppSettings.IsolationModded => "只隔离模组实例",
        AppSettings.IsolationNone => "不隔离",
        _ => "隔离所有实例"
    };

    /// <summary>设置页「深色模式」开关：和标题栏右上角那个按钮是同一个动作</summary>
    private void DarkModeBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;

        var dark = DarkModeBox.IsChecked == true;
        if (_settings.DarkMode == dark) return;

        _settings.DarkMode = dark;
        _settings.Save();
        ApplyTheme();
        RefreshAccountList();      // 账户行的颜色是按主题取的，换主题要重画
        Log(dark ? "已切换到深色模式。" : "已切换到浅色模式。");
    }

    /// <summary>设置页「持续压制内存占用」开关：改完立刻生效，不用重启启动器</summary>
    private void AutoCleanMemory_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;

        var on = AutoCleanMemoryBox.IsChecked == true;
        if (_settings.AutoCleanMemory == on) return;

        _settings.AutoCleanMemory = on;
        _settings.Save();
        ApplyMemoryGuard();

        Log(on
            ? $"已开启持续内存压制：每 {MemoryGuard.IntervalSeconds} 秒回收一次启动器与游戏的工作集。"
            : "已关闭持续内存压制。");
    }

    /// <summary>内存压制间隔：改完立即重启定时器生效</summary>
    private void AutoCleanInterval_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_settingsLoaded) return;
        var seconds = double.IsNaN(args.NewValue) ? 30 : (int)Math.Clamp(args.NewValue, 5, 3600);
        if (_settings.AutoCleanIntervalSeconds == seconds) return;
        _settings.AutoCleanIntervalSeconds = seconds;
        _settings.Save();
        if (_settings.AutoCleanMemory)
        {
            ApplyMemoryGuard();
            Log($"内存压制间隔已改为 {seconds} 秒。");
        }
    }

    /// <summary>按配置启停内存压制（启动时 InitSettingsUi 调一次，之后开关变化再调）</summary>
    private void ApplyMemoryGuard()
    {
        if (_settings.AutoCleanMemory)
        {
            MemoryGuard.Start(_settings.AutoCleanIntervalSeconds);
            Log($"持续内存压制已启动：每 {MemoryGuard.IntervalSeconds} 秒回收一次" +
                (MemoryCleaner.IsElevated ? "（已提权，含系统进程）。" : "（未提权，系统进程清不到）。"));
        }
        else
        {
            MemoryGuard.Stop();
        }
    }

    /// <summary>手动立刻回收一轮</summary>
    private async void AutoCleanNow_Click(object sender, RoutedEventArgs e)
    {
        AutoCleanNowButton.IsEnabled = false;
        ProgressLabel.Text = "正在回收内存…";
        try
        {
            var freed = await Task.Run(MemoryGuard.SweepNow);
            ProgressLabel.Text = $"内存已释放 {freed} MB";
            if (freed < 16) Log($"内存回收完成，本轮释放约 {freed} MB。");
        }
        catch (Exception ex)
        {
            Log("内存回收失败：" + ex.Message);
        }
        finally
        {
            AutoCleanNowButton.IsEnabled = true;
        }
    }

    /// <summary>回收结果回到 UI 线程再写控件</summary>
    private void OnMemorySwept(long freed)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (freed >= 16) Log($"内存压制：本轮回收约 {freed} MB。");
        });
    }

    /// <summary>以管理员身份重启启动器</summary>
    private void AutoCleanElevate_Click(object sender, RoutedEventArgs e)
    {
        if (MemoryCleaner.IsElevated) return;

        if (!MemoryCleaner.RestartElevated(out var error))
        {
            Log("以管理员身份重启已取消或失败：" + (error ?? "未知原因"));
            return;
        }

        Log("已拉起管理员身份的启动器，当前实例即将退出。");
        Application.Current.Exit();
    }

    private void JavaCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingJavaCombo || !_settingsLoaded || JavaCombo.SelectedItem is not JavaInfo java) return;

        _java = java;
        _settings.JavaPath = java.Path;
        _settings.JavaPathManual = java.IsManual;
        if (java.IsManual) java.ShowPath = true;
        _settings.Save();
        Log("已选择 Java：" + java.Display);
    }

    private void DeleteJavaItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: JavaInfo { IsManual: true } java }) return;

        var wasCurrent = _java != null && string.Equals(_java.Path, java.Path, StringComparison.OrdinalIgnoreCase);
        var deleted = java.Display;

        _javaList.Remove(java);
        if (wasCurrent)
        {
            _java = null;
            _settings.JavaPath = "";
            _settings.JavaPathManual = false;
            _java = JavaDetector.GetDefault(_javaList);
            if (_java != null)
            {
                _settings.JavaPath = _java.Path;
                _settings.JavaPathManual = _java.IsManual;
            }
            _settings.Save();
        }

        JavaCombo.IsDropDownOpen = false;
        FillJavaCombo();
        Log((wasCurrent ? "已删除当前手动指定的 Java 运行时选项：" : "已删除手动指定的 Java 运行时选项：") + deleted);
    }

    private void RescanJava_Click(object sender, RoutedEventArgs e)
    {
        RefreshJava();
        Log($"Java 检测完成，共 {_javaList.Count} 个运行时。");
    }

    private async void PickJava_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickJavaExecutableAsync();
        if (string.IsNullOrWhiteSpace(path)) return;

        ApplyManualJava(path);
        Log("已手动指定 Java：" + _settings.JavaPath);
    }

    /// <summary>用 Win32 文件选择框选 Java（WinRT FileOpenPicker 在非打包 / 提权环境会没反应）</summary>
    private async Task<string?> PickJavaExecutableAsync()
    {
        var path = PickerHelper.PickFileWin32(Hwnd, "选择 Java 可执行文件（javaw.exe / java.exe）",
            "Java 可执行文件 (javaw.exe;java.exe)\0javaw.exe;java.exe\0可执行文件 (*.exe)\0*.exe\0所有文件 (*.*)\0*.*\0");

        if (string.IsNullOrWhiteSpace(path) && PickerHelper.LastError is { Length: > 0 } error)
        {
            Log("手动选择 Java 失败：" + error);
            await ShowMessageAsync("打开文件选择框失败：" + error);
        }

        return path;
    }

    /// <summary>保存手动指定的 Java：优先用同目录的 javaw.exe 并加入下拉框选中</summary>
    private void ApplyManualJava(string path)
    {
        var target = path;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            var javaw = Path.Combine(dir, "javaw.exe");
            if (File.Exists(javaw)) target = javaw;
        }

        // 手动选择：直接生成带完整路径的手动条目并放到第一位，下拉里能看清选了哪个文件
        _javaList.RemoveAll(j => string.Equals(j.Path, target, StringComparison.OrdinalIgnoreCase));
        var info = new JavaInfo { Path = target, Version = "手动指定", MajorVersion = 0, ShowPath = true, IsManual = true };
        _javaList.Insert(0, info);

        _java = info;
        _settings.JavaPath = target;
        _settings.JavaPathManual = true;
        _settings.Save();
        FillJavaCombo();
    }

    private void SourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded || SourceCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (_settings.DownloadSource == tag) return;

        _settings.DownloadSource = tag;
        _settings.Save();
        Log("下载源已切换为：" + tag);
    }

    private void CfKeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;
        _settings.CurseForgeApiKey = CfKeyBox.Text.Trim();
        _settings.Save();
    }

    private void JvmArgsBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;
        _settings.JvmArgs = JvmArgsBox.Text.Trim();
        _settings.Save();
    }

    /// <summary>把代理 / 模组镜像应用到下载层</summary>
    private void ApplyNetworkSettings()
    {
        FileDownloader.ConfigureProxy(_settings.HttpProxy);
        MicrosoftAuth.ConfigureProxy(_settings.HttpProxy);   // 登录请求也走同一个代理
        DownloadMirror.CustomModMirror = string.IsNullOrWhiteSpace(_settings.ModMirror)
            ? null
            : _settings.ModMirror.Trim();

        // 下载性能参数，下一轮下载生效
        FileDownloader.MaxSegments = Math.Clamp(_settings.DownloadSegments, 1, 32);
        FileDownloader.StallTimeout = TimeSpan.FromSeconds(Math.Clamp(_settings.DownloadStallSeconds, 5, 120));
        FileDownloader.MaxRounds = Math.Clamp(_settings.DownloadRetryRounds, 1, 5);
        FileDownloader.EnableSegmentedDownload = _settings.SegmentedDownload;
    }

    private void ProxyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;
        _settings.HttpProxy = ProxyBox.Text.Trim();
        _settings.Save();
        ApplyNetworkSettings();
        Log(string.IsNullOrEmpty(_settings.HttpProxy)
            ? "下载代理已清空（跟随系统设置）"
            : "下载代理已设置为：" + _settings.HttpProxy);
    }

    private void ModMirrorBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;
        _settings.ModMirror = ModMirrorBox.Text.Trim();
        _settings.Save();
        ApplyNetworkSettings();
        Log(string.IsNullOrEmpty(_settings.ModMirror)
            ? "模组镜像已清空（模组文件走官方 CDN）"
            : "模组镜像已设置为：" + _settings.ModMirror);
    }

    private void LauncherAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded || LauncherActionCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (_settings.LauncherAction == tag) return;

        _settings.LauncherAction = tag;
        _settings.Save();
    }

    /// <summary>切换菜单样式：先弹确认框，点否把下拉框拨回去</summary>
    private async void MenuStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMenuStyle || !_settingsLoaded) return;
        if (MenuStyleCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;

        // 注册式插件菜单（Tag = jigsaw:plugin:<插件id>:<样式id>）
        if (tag.StartsWith("jigsaw:plugin:", StringComparison.OrdinalIgnoreCase))
        {
            var styleKey = tag["jigsaw:".Length..];
            var style = JigsawHost.Instance.MenuStyles
                .FirstOrDefault(s => string.Equals(s.Key, styleKey, StringComparison.OrdinalIgnoreCase));

            if (style == null)
            {
                SyncMenuStyleCombo();   // 插件已经没了，拨回配置里的样式
                return;
            }

            var okPlugin = await ConfirmAsync("切换菜单样式",
                $"确定切换到「{style.DisplayName}」（插件提供）吗？\n\n"
                + "菜单的外观和内容都由这个插件决定，呼出手势沿用你上次用的内置样式。\n"
                + "想换回来，重新在这里选 SAO 菜单 / 侧滑菜单就行。",
                "是");

            if (!okPlugin)
            {
                SyncMenuStyleCombo();
                return;
            }

            if (!JigsawHost.Instance.SelectMenuStyle(styleKey))
            {
                await ShowMessageAsync("切换失败：这个插件菜单没能接管，插件可能已被禁用。");
                SyncMenuStyleCombo();
                return;
            }

            _settings.MenuStyle = tag;
            _settings.Save();

            // 收起当前打开的菜单，免得新样式下残留旧界面
            CloseSaoMenu();
            CloseMenu();
            Log($"菜单样式已切换为插件菜单：{style.DisplayName}");
            return;
        }

        // 内置两项
        if (tag is "sao" or "legacy")
        {
            var wantSao = tag == "sao";
            if (wantSao == _settings.UseSaoMenu &&
                string.Equals(_settings.EffectiveMenuStyle, tag, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var name = wantSao ? "SAO 菜单" : "侧滑菜单";
            var ok = await ConfirmAsync("切换菜单样式",
                $"确定切换到「{name}」吗？\n\n" + (wantSao
                    ? "SAO 菜单：按住鼠标左键向下滑呼出，左上角的 CPU / 内存占用会隐藏。"
                    : "侧滑菜单：鼠标贴左边缘停留或向右滑呼出，左上角恢复显示 CPU / 内存占用。"),
                "是");

            if (!ok)
            {
                SyncMenuStyleCombo();   // 点否：拨回配置里的样式（不会再弹确认）
                return;
            }

            ApplyMenuStyle(wantSao);
            return;
        }

        // 其它 Tag：插件用 Ui.Patch 自己加进来的项，由插件自己的 SelectionChanged 处理，宿主不插手
        Log($"菜单样式下拉：外部选项 {tag}（交给插件处理）");
    }

    /// <summary>应用菜单样式：切换占用显示可见性并收起另一套菜单</summary>
    private void ApplyMenuStyle(bool sao, bool save = true)
    {
        if (save)
        {
            var key = sao ? "sao" : "legacy";

            // 切回内置样式时让接管菜单的插件交还菜单（restore 传入 save=false 时不动）
            JigsawHost.Instance.SelectMenuStyle(key);

            if (_settings.UseSaoMenu != sao ||
                !string.Equals(_settings.EffectiveMenuStyle, key, StringComparison.OrdinalIgnoreCase))
            {
                _settings.UseSaoMenu = sao;
                _settings.MenuStyle = key;
                _settings.Save();
            }
        }

        // SAO 菜单自带左侧信息面板，隐藏左上角占用行；插件菜单没有面板，照常显示
        var hideUsage = sao && !JigsawHost.Instance.HasCustomMenu;
        CpuMemLabel.Visibility = hideUsage ? Visibility.Collapsed : Visibility.Visible;
        if (!hideUsage) UpdateUsages();   // 重新显示时先填上数，别停在“--”

        // 切换时两套菜单都收掉
        CloseSaoMenu();
        CloseMenu();
        MenuPanel.Visibility = Visibility.Collapsed;

        // 新模式第一次开菜单前把音效备好
        if (sao)
            SaoSound.WarmUp(SaoSound.Kind.Open, SaoSound.Kind.Close, SaoSound.Kind.Sub, SaoSound.Kind.Select);
        else
            SaoSound.WarmUp(SaoSound.Kind.MenuOpen, SaoSound.Kind.MenuClose, SaoSound.Kind.Select);

        if (save) Log(sao ? "菜单样式已切换为 SAO 菜单。" : "菜单样式已切换为侧滑菜单。");
    }

    // ===== 微软账号登录 =====
    // 登录使用启动器内置的第三方应用 ID（AppSettings.DefaultMicrosoftClientId）
    private async void MicrosoftLoginButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings.HasMicrosoftClientId)
        {
            await ShowMessageAsync(
                "这个版本没有内置微软登录 Client ID，登录功能暂时不可用。\n\n" +
                "开发者请在 AppSettings.DefaultMicrosoftClientId 里填入自己的 Azure 应用 ID（第三方应用），" +
                "并在 Azure 里把 " + MicrosoftAuth.BuildRedirectUri(_settings.MicrosoftRedirectPort) +
                " 登记为「移动和桌面应用」的重定向 URI。\n" +
                "终端用户不需要做任何配置——别的启动器也是把开发者自己的应用 ID 内置进去的。");
            return;
        }

        var clientId = _settings.EffectiveMicrosoftClientId;

        MicrosoftLoginButton.IsEnabled = false;
        var log = new Progress<string>(m =>
        {
            Log(m);
            MsLoginHint.Text = m;
        });

        try
        {
            (string AccessToken, string RefreshToken) tokens;
            try
            {
                MsLoginHint.Text = "正在打开浏览器，请在网页里登录微软账号并授权…";
                tokens = await MicrosoftAuth.LoginWithBrowserAsync(
                    clientId,
                    _settings.MicrosoftRedirectPort,
                    async url => await Windows.System.Launcher.LaunchUriAsync(new Uri(url)),
                    log,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                // 浏览器授权未完成时把原因写进提示与弹窗
                var reason = MicrosoftAuth.Describe(ex);
                MsLoginHint.Text = "浏览器授权未完成：" + reason;
                Log("浏览器授权未完成：" + reason);
                await ShowMessageAsync(
                    "浏览器授权没有完成：\n" + reason + "\n\n" +
                    "请检查：\n" +
                    "· 默认浏览器能不能打开 https://login.microsoftonline.com（代理 / DNS-over-HTTPS 可能拦它）\n" +
                    "· Azure 应用里是否登记了重定向 URI " +
                    MicrosoftAuth.BuildRedirectUri(_settings.MicrosoftRedirectPort) + "\n" +
                    "· 本机 " + _settings.MicrosoftRedirectPort + " 端口有没有被别的程序占用");
                return;
            }

            await FinishMicrosoftLoginAsync(tokens.AccessToken, tokens.RefreshToken, log);
        }
        catch (Exception ex)
        {
            MsLoginHint.Text = "登录失败：" + ex.Message;
            Log("微软登录失败：" + ex.Message);
            await ShowMessageAsync("微软登录失败：\n" + ex.Message);
        }
        finally
        {
            MicrosoftLoginButton.IsEnabled = true;
        }
    }

    private async Task FinishMicrosoftLoginAsync(string access, string refresh, IProgress<string> log)
    {
        var account = await MicrosoftAuth.LoginWithMicrosoftAsync(access, refresh, log, CancellationToken.None);

        // 同名微软账户重新登录时覆盖，不重复添加
        _settings.AddOrUpdateAccount(account);
        _settings.Save();
        RefreshAccount();

        MsLoginHint.Text = "已登录：" + account.Name;
        Log($"微软账号登录成功：{account.Name}");
        ProgressLabel.Text = $"已登录 {account.Name}";
    }

    private enum DeviceLoginResult { Success, Cancelled, Expired }

    /// <summary>设备码流程：弹代码 → 浏览器输入 → 轮询拿令牌，过期自动换新</summary>
    private async Task<bool> LoginWithDeviceCodeAsync(IProgress<string> log)
    {
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var device = await MicrosoftAuth.RequestDeviceCodeAsync(
                    _settings.EffectiveMicrosoftClientId, log, CancellationToken.None);

                // 代码已复制到剪贴板
                CopyToClipboard(device.UserCode);

                // 从可用的官方入口里挑一个打开
                device.VerificationUri = await MicrosoftAuth.PickVerificationUrlAsync(device, CancellationToken.None);
                log.Report($"已获取设备码 {device.UserCode}（已复制），登录页：{device.VerificationUri}");
                try { await Windows.System.Launcher.LaunchUriAsync(new Uri(device.VerificationUri)); }
                catch { /* 打不开浏览器时用户可手动访问 */ }

                var result = await RunDeviceCodeDialogAsync(device, log);
                if (result == DeviceLoginResult.Success) return true;
                if (result == DeviceLoginResult.Cancelled)
                {
                    MsLoginHint.Text = "登录已取消，可以再点一次重新获取代码。";
                    Log("微软登录已取消。");
                    return false;
                }

                MsLoginHint.Text = "上一个代码已过期，正在换新代码…";
                Log("设备码已过期，重新申请一个。");
            }

            MsLoginHint.Text = "设备码多次过期，请重新点击登录。";
            return false;
        }
        catch (Exception ex)
        {
            MsLoginHint.Text = "登录失败：" + ex.Message;
            Log("设备码登录失败：" + ex.Message);
            await ShowMessageAsync("微软登录失败：\n" + ex.Message);
            return false;
        }
    }

    /// <summary>展示设备码并轮询令牌，取消或过期时返回</summary>
    private async Task<DeviceLoginResult> RunDeviceCodeDialogAsync(DeviceCodeInfo device, IProgress<string> log)
    {
        using var cts = new CancellationTokenSource();

        while (true)
        {
            var dialog = BuildDeviceCodeDialog(device);
            var dialogTask = dialog.ShowAsync().AsTask();
            var pollTask = MicrosoftAuth.PollForTokenAsync(
                device, _settings.EffectiveMicrosoftClientId, log, cts.Token);

            var finished = await Task.WhenAny(dialogTask, pollTask);
            if (finished == pollTask)
            {
                try { dialog.Hide(); } catch { /* 对话框已关闭 */ }

                if (pollTask.IsFaulted && pollTask.Exception?.InnerException is DeviceCodeExpiredException)
                {
                    _ = pollTask.Exception;   // 标成已观察，免得留一个 UnobservedTaskException
                    return DeviceLoginResult.Expired;
                }

                var (access, refresh) = await pollTask;
                await FinishMicrosoftLoginAsync(access, refresh, log);
                return DeviceLoginResult.Success;
            }

            var result = await dialogTask;
            if (result == ContentDialogResult.Primary)
            {
                CopyToClipboard(device.UserCode);
                continue;   // 复制完代码后继续等待授权
            }

            cts.Cancel();
            _ = pollTask.ContinueWith(t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return DeviceLoginResult.Cancelled;
        }
    }

    private ContentDialog BuildDeviceCodeDialog(DeviceCodeInfo info)
    {
        var primaryBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextPrimaryBrush"];
        var secondaryBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextSecondaryBrush"];

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "请在浏览器里打开下面的链接，输入代码完成授权（已尝试自动打开）：",
            TextWrapping = TextWrapping.Wrap,
            Foreground = primaryBrush
        });
        panel.Children.Add(new TextBlock
        {
            Text = info.UserCode,
            FontSize = 30,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            IsTextSelectionEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = primaryBrush
        });

        // 浏览器未自动打开时点链接手动进入
        panel.Children.Add(new HyperlinkButton
        {
            Content = new TextBlock
            {
                Text = info.VerificationUri,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            },
            NavigateUri = new Uri(info.VerificationUri),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left
        });

        panel.Children.Add(new TextBlock
        {
            Text = "代码已经复制到剪贴板，浏览器里直接粘贴即可；15 分钟内有效，过期会自动换一个新的。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = secondaryBrush
        });

        return new ContentDialog
        {
            Title = "微软账号登录",
            Content = panel,
            PrimaryButtonText = "复制代码",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        }
        catch
        {
            // 剪贴板不可用时手动选中复制
        }
    }

    // ===== 动态背景声音 =====
    private void BgVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var v = (int)Math.Clamp(e.NewValue, 0, 100);
        BgVolumeLabel.Text = v + "%";
        if (!_settingsLoaded) return;

        _settings.BackgroundVolume = v;
        _background.SetVolume(UsingCustomBackground ? v / 100.0 : 0);
        _bgMusic.SetVolume(v / 100.0);

        // 调音量视为取消静音
        if (v > 0 && _settings.BackgroundMuted)
        {
            _settings.BackgroundMuted = false;
            BgMuteBox.IsChecked = false;
            _background.SetMuted(UsingCustomBackground ? false : true);
            _bgMusic.SetMuted(false);
        }
        _settings.Save();
    }

    private void BgMute_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded) return;

        _settings.BackgroundMuted = BgMuteBox.IsChecked == true;
        _settings.Save();

        // 视频静音规则见 VideoAlwaysMuted（配了自定义音乐 / 内置视频时恒定静音），音乐跟随开关
        _background.SetMuted(VideoAlwaysMuted || _settings.BackgroundMuted);
        _bgMusic.SetMuted(_settings.BackgroundMuted);
    }

    /// <summary>横线下方区域的遮罩不透明度（0~100 → Opacity 0~1），实时生效</summary>
    private void ContentScrim_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var v = (int)Math.Clamp(e.NewValue, 0, 100);
        ContentScrimLabel.Text = v + "%";
        if (!_settingsLoaded) return;

        _settings.ContentScrimOpacity = v;
        _settings.Save();
        ApplyContentScrim();
    }

    private void ApplyContentScrim() =>
        ContentScrimBorder.Opacity = Math.Clamp(_settings.ContentScrimOpacity, 0, 100) / 100.0;

    // ===== 维护 =====
    private async void CleanTemp_Click(object sender, RoutedEventArgs e)
    {
        var freed = await Task.Run(() =>
        {
            long total = 0;
            total += PickerHelper.ClearPartFiles(_settings.LibrariesDir);
            total += PickerHelper.ClearPartFiles(_settings.AssetsDir);
            total += PickerHelper.ClearPartFiles(_settings.VersionsDir);
            total += PickerHelper.ClearPartFiles(_settings.InstancesDir);
            return total;
        });
        Log($"已清理临时文件，释放 {PickerHelper.FormatSize(freed)}。");
        await ShowMessageAsync($"临时文件清理完成，释放 {PickerHelper.FormatSize(freed)}。");
    }

    private async void CleanCache_Click(object sender, RoutedEventArgs e)
    {
        var ok = await ConfirmAsync("清理缓存",
            "将删除已下载的依赖库与游戏资源（不会删除版本、存档与模组）。\n下次启动游戏时会重新下载。确定继续吗？",
            "清理");
        if (!ok) return;

        var freed = await Task.Run(() =>
            PickerHelper.ClearDirectory(_settings.LibrariesDir) + PickerHelper.ClearDirectory(_settings.AssetsDir));
        Log($"缓存已清理，释放 {PickerHelper.FormatSize(freed)}。");
        await ShowMessageAsync($"缓存清理完成，释放 {PickerHelper.FormatSize(freed)}。");
    }

    private void OpenAppDir_Click(object sender, RoutedEventArgs e) =>
        PickerHelper.OpenInExplorer(AppContext.BaseDirectory);

    /// <summary>本窗口句柄（文件选择器与前台判断用）</summary>
    private IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// <summary>关窗收尾：主动 Dispose 音效与视频背景的 MediaPlayer</summary>
    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        JigsawHost.Instance.Stop();

        try { _hotkeyHook?.Dispose(); } catch { }
        StopGameWindowWatcher();
        try { PlayTimeTracker.End(); } catch { }      // 关启动器时游戏还在跑也要把时长落盘
        try { _background.Detach(); } catch { }
        try { _bgMusic.Dispose(); } catch { }
        try { SaoSound.Shutdown(); } catch { }
        try { StopLaunchSound(); } catch { }
        try { _logWindow?.Close(); } catch { }
    }

    /// <summary>是否跳过插件加载：命令行 --no-plugins 或启动时按住 Shift</summary>
    private static bool PluginsDisabledByUser() =>
        Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--no-plugins", StringComparison.OrdinalIgnoreCase))
        || Win32.IsShiftDown();

    // ===== 日志：主界面不显示，F3 打开独立日志窗口 =====
    private void Log(string message)
    {
        LogHub.Write($"[{DateTime.Now:HH:mm:ss}] {message}");
        JigsawHost.Instance.NotifyLog(message);
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.F3)
        {
            OpenLogWindow();
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            // ESC 先退出小组件编辑，再关两套菜单
            if (_homeEditMode) ExitHomeEditMode();
            if (_saoOpen) CloseSaoMenu();
            if (_menuOpen) CloseMenu();

            e.Handled = true;
        }
    }

    private void LogHotkey_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_splashPlaying) return;    // 过场动画期间不让日志窗口盖上来

        OpenLogWindow();
    }

    private void OpenLogWindow()
    {
        if (_logWindow != null)
        {
            _logWindow.Activate();
            return;
        }

        var win = new LogWindow();
        win.Shell = _shell ??= BuildShell();          // 终端命令表（懒建一次，窗口反复开关复用）
        win.Closed += (_, _) => _logWindow = null;
        _logWindow = win;

        win.Activate();

        // 设成主窗口的附属窗口：只在启动器之上；其他程序最大化时会正常覆盖它
        Win32.SetOwner(WinRT.Interop.WindowNative.GetWindowHandle(win), Hwnd);
    }

    // ===== 调试终端 =====
    // 命令注册表见 Services/Shell.cs：加功能只需在 BuildShell() 里 Add 一条
    private Shell? _shell;

    private static readonly string[] PageTags =
        { "home", "launch", "instance", "download", "settings", "account", "saves", "online" };

    /// <summary>六边形节点可用的分类 key（顺序即位次）</summary>
    private static readonly string[] HexKeys =
        { "mod", "modpack", "resourcepack", "shader", "map", "loader", "game" };

    private static readonly string[] DownloadTags = { "game", "modpack", "mod", "shader", "resourcepack", "map" };

    private Shell BuildShell()
    {
        var shell = new Shell
        {
            // # 开头的行交给系统终端（cmd.exe），输出抓回日志窗口
            SystemHandler = cmd => SystemShell.RunAsync(cmd),
            SystemHint = "#<系统命令>  交给 Windows 终端执行，例如 #dir / #ipconfig / #java -version"
        };

        static Task<string?> Ok(string? text = "OK") => Task.FromResult(text);

        // ---- 基础 ----
        shell.Add("help", "help [命令]", "显示命令列表 / 单条命令详情", "基础",
            ctx => Ok(shell.HelpText(ctx.Args.Count > 0 ? ctx.Arg(0) : null)),
            _ => shell.Commands.Select(c => c.Name));

        shell.Add("clear", "clear", "清空日志显示", "基础",
            _ => { LogHub.Clear(); return Ok(); }, "cls");

        shell.Add("close", "close", "关闭日志窗口", "基础",
            _ => { _logWindow?.Close(); return Ok(null); }, "exit", "quit");

        shell.Add("echo", "echo <文本>", "原样输出一段文本", "基础",
            ctx => Ok(ctx.ArgsText));

        shell.Add("ver", "ver", "启动器版本与目录", "基础", _ => Ok(
            "Comet World Launcher " + (typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "dev") + "\n" +
            "启动器目录：" + AppContext.BaseDirectory + "\n" +
            "配置文件：comet.config.json\n" +
            "游戏目录：" + _settings.GameDirectory + "\n" +
            "实例目录：" + _settings.InstancesDir));

        // ---- 导航 ----
        shell.Add("page", "page <" + string.Join("|", PageTags) + ">", "切到指定页面", "导航",
            ctx =>
            {
                var tag = ctx.Arg(0).ToLowerInvariant();
                if (!PageTags.Contains(tag)) return Ok("page 只能取：" + string.Join(" / ", PageTags));
                ShowPanel(tag);
                return Ok("已切到 " + PageName(tag));
            },
            _ => PageTags);

        shell.Add("back", "back", "回到主页", "导航",
            _ => { ShowPanel("home"); return Ok(); });

        shell.Add("hex", "hex <" + string.Join("|", HexKeys) + ">", "按六边形节点切到下载分类", "导航",
            ctx =>
            {
                var key = ctx.Arg(0).ToLowerInvariant();
                if (!HexKeys.Contains(key)) return Ok("hex 只能取：" + string.Join(" / ", HexKeys));
                if (_hexNodes.All(n => n.Key != key)) return Ok("没有这个节点：" + key);
                if (key == "loader") return Ok("「模组加载器」暂未接入页面");

                ShowPanel("download");
                SelectDownloadCategory(key);
                return Ok("下载页 → " + CategoryName(key));
            },
            _ => HexKeys);

        shell.Add("panel", "panel close", "收起当前功能面板", "导航",
            _ =>
            {
                if (_hexFeaturePage == null) return Ok("当前没有展开的面板");
                CloseHexPanel();
                return Ok("收起中…");
            },
            _ => new[] { "close" });

        shell.Add("menu", "menu [open|close|toggle]", "打开 / 关闭侧边菜单", "导航",
            ctx =>
            {
                var action = ctx.Args.Count == 0 ? "toggle" : ctx.Arg(0).ToLowerInvariant();
                if (_saoOpen)
                {
                    if (action is "close" or "toggle") CloseSaoMenu();
                }
                else if (action is not "close")
                {
                    OpenSaoMenu();
                }

                return Ok("菜单：" + (_saoOpen ? "打开" : "关闭"));
            },
            _ => new[] { "open", "close", "toggle" });

        // ---- 外观 ----
        shell.Add("theme", "theme [dark|light|toggle]", "切换深浅色", "外观",
            ctx =>
            {
                var arg = ctx.Arg(0).ToLowerInvariant();
                if (arg is "dark" or "light")
                {
                    if (_settings.DarkMode != (arg == "dark")) DarkMode_Click(this, new RoutedEventArgs());
                }
                else
                {
                    DarkMode_Click(this, new RoutedEventArgs());
                }

                return Ok("主题：" + (_settings.DarkMode ? "深色" : "浅色"));
            },
            _ => new[] { "dark", "light", "toggle" });

        shell.Add("glass", "glass [real|natural|soft]", "液态玻璃质感档位（不带参数 = 查看）", "外观",
            ctx =>
            {
                var arg = ctx.Arg(0).ToLowerInvariant();
                var index = arg switch
                {
                    "real" or "0" => 0,
                    "natural" or "1" => 1,
                    "soft" or "2" => 2,
                    _ => -1
                };
                if (index < 0) return Ok("当前质感：" + GlassRuntime.ModeName(_settings.GlassMode));
                GlassModeCombo.SelectedIndex = index;   // 走 SelectionChanged：写配置 + 立即生效
                return Ok("质感：" + GlassRuntime.ModeName(index));
            },
            _ => new[] { "real", "natural", "soft" });

        shell.Add("darkmode", "darkmode [on|off|toggle]", "深色模式开关", "外观",
            ctx =>
            {
                var arg = ctx.Arg(0).ToLowerInvariant();
                bool? want = arg switch
                {
                    "on" or "1" or "true" or "dark" => true,
                    "off" or "0" or "false" or "light" => false,
                    "toggle" or "" => !_settings.DarkMode,
                    _ => null
                };
                if (want == null) return Ok("darkmode 需要 on / off / toggle");

                if (_settings.DarkMode != want.Value) DarkMode_Click(this, new RoutedEventArgs());
                return Ok("主题：" + (_settings.DarkMode ? "深色" : "浅色"));
            },
            _ => new[] { "on", "off", "toggle" });

        shell.Add("volume", "volume <0-100>", "动态背景音量", "外观",
            ctx =>
            {
                var volume = ctx.IntArg(0, -1);
                if (volume is < 0 or > 100) return Ok("volume 需要 0~100 的数字");
                BgVolumeSlider.Value = volume;      // 走既有的 ValueChanged：写设置 + 立即应用
                return Ok("音量：" + volume + "%");
            },
            _ => new[] { "0", "30", "50", "80", "100" });

        shell.Add("mute", "mute [on|off|toggle]", "动态背景静音开关", "外观",
            ctx =>
            {
                var arg = ctx.Arg(0).ToLowerInvariant();
                var wantMute = arg switch
                {
                    "toggle" or "" => !_settings.BackgroundMuted,
                    "on" or "1" or "true" => true,
                    "off" or "0" or "false" => false,
                    _ => (bool?)null
                };
                if (wantMute == null) return Ok("mute 需要 on / off / toggle");
                BgMuteBox.IsChecked = wantMute;
                return Ok("动态背景：" + (wantMute.Value ? "静音" : "有声"));
            },
            _ => new[] { "on", "off", "toggle" });

        shell.Add("skin", "skin <PNG 路径|reset>", "离线账户皮肤 / 恢复默认", "外观",
            ctx =>
            {
                var arg = ctx.ArgsText;
                if (arg.Length == 0) return Ok("用法：skin <PNG 路径> 或 skin reset");
                var reset = arg.Equals("reset", StringComparison.OrdinalIgnoreCase);
                if (!reset && !File.Exists(arg.Trim('"'))) return Ok("找不到文件：" + arg);
                _settings.SkinPath = reset ? string.Empty : arg.Trim('"');
                _settings.Save();
                return Ok(reset ? "皮肤已恢复默认" : "皮肤已切换");
            },
            _ => new[] { "reset" });

        shell.Add("bg", "bg [reload|reset|<图片或视频路径>]", "换动态背景（图片 / 视频）/ 重新加载", "外观",
            ctx =>
            {
                var arg = ctx.ArgsText;
                if (arg.Length > 0 && arg is not ("reload" or "reset"))
                {
                    if (!File.Exists(arg.Trim('"'))) return Ok("找不到文件：" + arg);
                    _settings.BackgroundVideo = arg.Trim('"');
                    _settings.Save();
                }
                else if (arg == "reset")
                {
                    _settings.BackgroundVideo = "";
                    _settings.Save();
                }

                SetupBackground();
                RefreshBackgroundVideoList();
                return Ok("动态背景：" + (_bgImage.IsShowing ? "图片背景" : _background.IsPlaying ? "已播放" : "未播放") +
                          (string.IsNullOrEmpty(_settings.BackgroundVideo) ? "（默认视频）" : "（" + _settings.BackgroundVideo + "）"));
            },
            _ => new[] { "reload", "reset" });

        // ---- 游戏 ----
        shell.Add("launch", "launch", "启动 / 取消启动游戏", "游戏",
            _ => { Launch_Click(this, new RoutedEventArgs()); return Ok("已触发启动流程（进度见主页）"); },
            "play", "start");

        shell.Add("stop", "stop", "结束本启动器拉起的游戏进程", "游戏",
            _ =>
            {
                if (_gamePids.Count == 0) return Ok("没有正在运行的游戏");
                CloseGame();
                return Ok("已结束游戏进程");
            },
            "kill");

        shell.Add("clean", "clean", "清理内存（需要管理员，会自动提权）", "游戏",
            ctx => { _ = CleanMemoryAsync(); return Ok("已开始清理，进度见主页右下角"); },
            "mem");

        shell.Add("status", "status", "打印当前状态", "游戏", _ => Ok(
            "当前页面：" + PageName(_currentPage) + "（" + _currentPage + "）\n" +
            "账户：" + MenuAccountLabel.Text + " · " + MenuAccountTypeLabel.Text + "\n" +
            "占用：CPU " + _cpuPercent + "% / 内存 " + _memPercent + "%\n" +
            "动态背景：" + (_background.IsPlaying ? "开" : "关") +
            " · 音量 " + _settings.BackgroundVolume + "%" +
            " · " + (_settings.BackgroundMuted ? "静音" : "有声") + "\n" +
            "皮肤：" + (string.IsNullOrEmpty(_settings.SkinPath) ? "默认 Steve" : _settings.SkinPath) + "\n" +
            "主题：" + (_settings.DarkMode ? "深色" : "浅色") +
            " · 菜单：" + (_saoOpen ? "打开" : "关闭") + "\n" +
            "实例：" + (((InstanceList.SelectedItem as Instance)?.DisplayName) ?? "未选择") +
            " · 运行中的游戏进程：" + _gamePids.Count),
            "stats", "state");

        // ---- 实例 ----
        shell.Add("inst", "inst [list|use <名>|del <名>|refresh|open]", "游戏实例管理", "实例",
            async ctx =>
            {
                var action = ctx.Arg(0).ToLowerInvariant();
                var name = ctx.ArgsFrom(1);

                switch (action)
                {
                    case "list":
                    case "":
                    {
                        var list = _instanceManager.Scan();
                        if (list.Count == 0) return "还没有实例（去下载页装一个版本）";
                        return string.Join("\n", list.Select(i =>
                            "· " + i.DisplayName + "  版本 " + i.McVersion +
                            (string.IsNullOrWhiteSpace(i.Loader) ? "" : "  " + i.Loader + " " + i.LoaderVersion)));
                    }

                    case "use":
                    {
                        var inst = FindInstance(name);
                        if (inst == null) return "没有这个实例：" + name;
                        ShowPanel("launch");
                        InstanceList.SelectedItem = inst;
                        return "已切换到 " + inst.DisplayName;
                    }

                    case "del":
                    {
                        var inst = FindInstance(name);
                        if (inst == null) return "没有这个实例：" + name;
                        var ok = await ConfirmAsync("删除实例", $"确定删除「{inst.DisplayName}」吗？存档与模组会一并移除。", "删除");
                        if (!ok) return "已取消";
                        _instanceManager.Delete(inst.Name);
                        CleanNativesIfUnused(inst.VersionId);
                        RefreshInstances();
                        return "已删除 " + inst.DisplayName;
                    }

                    case "refresh":
                        RefreshInstances();
                        return "已重新扫描实例目录";

                    case "open":
                    {
                        var inst = InstanceList.SelectedItem as Instance;
                        var dir = inst == null ? _settings.InstancesDir : _instanceManager.GetGameDir(inst.Name);
                        OpenPath(dir);
                        return dir;
                    }

                    default:
                        return "inst 的用法：list / use <名> / del <名> / refresh / open";
                }
            },
            args => args.Count == 0
                ? new[] { "list", "use", "del", "refresh", "open" }
                : args[0] is "use" or "del"
                    ? _instanceManager.Scan().Select(i => i.Name)
                    : Array.Empty<string>());

        // ---- 实例的独立命令（inst 的子操作单独拎出来） ----
        shell.Add("newinst", "newinst <名称> [版本]", "新建实例，版本默认取第一个本地版本", "实例",
            ctx =>
            {
                var name = FileDownloader.SanitizeFileName(ctx.Arg(0));
                if (string.IsNullOrWhiteSpace(name)) return Ok("用法：newinst <名称> [版本]");

                var versions = _versionManager.ScanLocal();
                if (versions.Count == 0) return Ok("游戏目录里还没有已安装的版本，请先到下载页安装");

                var versionId = ctx.Arg(1);
                if (versionId.Length == 0)
                {
                    versionId = versions[0].Id;
                }
                else if (!versions.Any(v => string.Equals(v.Id, versionId, StringComparison.OrdinalIgnoreCase)))
                {
                    return Ok("没有这个版本：" + versionId + "（可用：" +
                              string.Join(" / ", versions.Take(8).Select(v => v.Id)) + "）");
                }

                if (_instanceManager.Load(name) != null) return Ok("已存在名为「" + name + "」的实例");

                // 从版本 id 推断原版版本与加载器
                var inst = new Instance
                {
                    Name = name,
                    McVersion = versionId,
                    VersionId = versionId,
                    Loader = "",
                    LoaderVersion = "",
                    CreatedAt = DateTime.Now
                };

                if (versionId.StartsWith("fabric-loader-", StringComparison.OrdinalIgnoreCase))
                {
                    inst.Loader = "fabric";
                    inst.McVersion = versionId["fabric-loader-".Length..].Split('-').Last();
                    inst.LoaderVersion = versionId.Split('-')[2];
                }
                else if (versionId.StartsWith("quilt-loader-", StringComparison.OrdinalIgnoreCase))
                {
                    inst.Loader = "quilt";
                    inst.McVersion = versionId["quilt-loader-".Length..].Split('-').Last();
                    inst.LoaderVersion = versionId.Split('-')[2];
                }
                else if (versionId.Contains("-forge-", StringComparison.OrdinalIgnoreCase))
                {
                    inst.Loader = versionId.StartsWith("neoforge", StringComparison.OrdinalIgnoreCase) ? "neoforge" : "forge";
                    var parts = versionId.Split('-');
                    inst.McVersion = parts.First();
                    inst.LoaderVersion = parts.Last();
                }

                _instanceManager.Save(inst);
                Log("已创建实例：" + inst.DisplayName);
                RefreshInstances();
                ShowPanel("launch");
                return Ok("已创建实例：" + inst.DisplayName + "（版本 " + versionId + "）");
            },
            args => args.Count == 1
                ? _versionManager.ScanLocal().Select(v => v.Id)
                : Array.Empty<string>());

        shell.Add("renameinst", "renameinst <旧名> <新名>", "重命名实例", "实例",
            async ctx =>
            {
                var oldName = ctx.Arg(0);
                var newName = ctx.ArgsFrom(1).Trim().Trim('"');
                if (newName.Length == 0) return "用法：renameinst <旧名> <新名>";

                var inst = FindInstance(oldName);
                if (inst == null) return "没有这个实例：" + oldName;

                var safe = FileDownloader.SanitizeFileName(newName);
                if (string.IsNullOrWhiteSpace(safe)) return "名称不合法";
                if (safe == inst.Name) return "名称没有变化";
                if (_instanceManager.Load(safe) != null) return "已存在名为「" + safe + "」的实例";

                try
                {
                    var oldDir = _instanceManager.GetDir(inst.Name);
                    var newDir = _instanceManager.GetDir(safe);
                    if (Directory.Exists(oldDir))
                        await Task.Run(() => Directory.Move(oldDir, newDir));

                    inst.Name = safe;
                    _instanceManager.Save(inst);
                }
                catch (Exception ex)
                {
                    return "重命名失败：" + ex.Message;
                }

                RefreshInstances();
                return "实例已重命名为：" + safe;
            },
            args => args.Count == 1 ? _instanceManager.Scan().Select(i => i.Name) : Array.Empty<string>());

        shell.Add("copyinst", "copyinst <源实例> <新名>", "复制实例（含存档与模组）", "实例",
            async ctx =>
            {
                var srcName = ctx.Arg(0);
                var newName = ctx.ArgsFrom(1).Trim().Trim('"');
                if (newName.Length == 0) return "用法：copyinst <源实例> <新名>";

                var inst = FindInstance(srcName);
                if (inst == null) return "没有这个实例：" + srcName;

                var safe = FileDownloader.SanitizeFileName(newName);
                if (string.IsNullOrWhiteSpace(safe)) return "名称不合法";
                if (_instanceManager.Load(safe) != null) return "已存在名为「" + safe + "」的实例";

                try
                {
                    var src = _instanceManager.GetDir(inst.Name);
                    var dst = _instanceManager.GetDir(safe);
                    if (Directory.Exists(src))
                        await Task.Run(() => PickerHelper.CopyDirectory(src, dst));

                    _instanceManager.Save(new Instance
                    {
                        Name = safe,
                        McVersion = inst.McVersion,
                        Loader = inst.Loader,
                        LoaderVersion = inst.LoaderVersion,
                        VersionId = inst.VersionId,
                        CreatedAt = DateTime.Now
                    });
                }
                catch (Exception ex)
                {
                    return "复制失败：" + ex.Message;
                }

                RefreshInstances();
                return "已复制为：" + safe;
            },
            args => args.Count == 1 ? _instanceManager.Scan().Select(i => i.Name) : Array.Empty<string>());

        shell.Add("delinst", "delinst <名称>", "删除实例（存档与模组一并移除）", "实例",
            async ctx =>
            {
                var inst = FindInstance(ctx.ArgsText.Trim().Trim('"'));
                if (inst == null) return "没有这个实例：" + ctx.ArgsText;

                var ok = await ConfirmAsync("删除实例",
                    $"确定删除「{inst.DisplayName}」吗？\n该实例的存档、模组与配置会一并移除，无法恢复。",
                    "删除");
                if (!ok) return "已取消";

                if (!Directory.Exists(_instanceManager.GetDir(inst.Name)))
                {
                    RefreshInstances();
                    return "「" + inst.DisplayName + "」的实例目录已不存在，已刷新列表";
                }

                try
                {
                    await Task.Run(() => _instanceManager.Delete(inst.Name));
                    CleanNativesIfUnused(inst.VersionId);
                }
                catch (Exception ex)
                {
                    return "删除失败：" + ex.Message;
                }

                Log("已删除实例：" + inst.DisplayName);
                RefreshInstances();
                return "已删除 " + inst.DisplayName;
            },
            _ => _instanceManager.Scan().Select(i => i.Name));

        shell.Add("refreshinst", "refreshinst", "重新扫描实例目录", "实例",
            _ => { RefreshInstances(); return Ok("已重新扫描实例目录"); },
            "instrefresh");

        shell.Add("openinst", "openinst", "打开当前实例目录", "实例",
            _ =>
            {
                var inst = InstanceList.SelectedItem as Instance;
                var dir = inst == null ? _settings.InstancesDir : _instanceManager.GetGameDir(inst.Name);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                PickerHelper.OpenInExplorer(dir);
                return Ok(dir);
            });

        shell.Add("openmods", "openmods", "打开当前实例的 mods 目录", "实例",
            _ =>
            {
                var inst = InstanceList.SelectedItem as Instance;
                var dir = inst == null
                    ? Path.Combine(_settings.InstancesDir, "mods")
                    : _instanceManager.GetModsDir(inst.Name);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                PickerHelper.OpenInExplorer(dir);
                return Ok(dir);
            });

        // 当前实例的模组文件名（含 .disabled），给 mod 命令和 Tab 补全共用
        IEnumerable<string> ModFileNames()
        {
            if (InstanceList.SelectedItem is not Instance current) return Array.Empty<string>();
            var modsDir = _instanceManager.GetModsDir(current.Name);
            if (!Directory.Exists(modsDir)) return Array.Empty<string>();
            return Directory.GetFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly)
                .Concat(Directory.GetFiles(modsDir, "*.jar.disabled", SearchOption.TopDirectoryOnly))
                .Select(Path.GetFileName)
                .OfType<string>();
        }

        shell.Add("mod", "mod [list|on|off|del <文件名>]", "当前实例的模组管理", "实例",
            async ctx =>
            {
                if (InstanceList.SelectedItem is not Instance inst) return "请先在左侧选择一个实例";

                var action = ctx.Arg(0).ToLowerInvariant();
                var files = ModFileNames().OrderBy(f => f).ToList();

                if (action.Length == 0 || action == "list")
                {
                    if (files.Count == 0) return "该实例还没有模组（mods 目录：" + _instanceManager.GetModsDir(inst.Name) + "）";
                    return string.Join("\n", files.Select(f =>
                        (f.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? "[禁用] " : "[启用] ") + f));
                }

                var target = ctx.ArgsFrom(1).Trim().Trim('"');
                if (target.Length == 0)
                    return "mod 的用法：list / on <文件名> / off <文件名> / del <文件名>";

                // 允许写全名，也允许只写关键词（先精确、再前缀、最后包含）
                var file = files.FirstOrDefault(f => string.Equals(f, target, StringComparison.OrdinalIgnoreCase))
                           ?? files.FirstOrDefault(f => f.StartsWith(target, StringComparison.OrdinalIgnoreCase))
                           ?? files.FirstOrDefault(f => f.Contains(target, StringComparison.OrdinalIgnoreCase));
                if (file == null) return "找不到模组：" + target;

                var dir = _instanceManager.GetModsDir(inst.Name);
                var path = Path.Combine(dir, file);
                try
                {
                    switch (action)
                    {
                        case "on":
                        case "enable":
                            if (!file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                                return "「" + file + "」已经是启用状态";
                            var enabled = file[..^".disabled".Length];
                            File.Move(path, Path.Combine(dir, enabled), true);
                            RefreshMods();
                            return "已启用：" + enabled;

                        case "off":
                        case "disable":
                            if (file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                                return "「" + file + "」已经是禁用状态";
                            File.Move(path, path + ".disabled", true);
                            RefreshMods();
                            return "已禁用：" + file;

                        case "del":
                        case "delete":
                        {
                            var ok = await ConfirmAsync("删除模组", $"确定删除「{file}」吗？", "删除");
                            if (!ok) return "已取消";
                            File.Delete(path);
                            RefreshMods();
                            return "已删除：" + file;
                        }

                        default:
                            return "mod 的用法：list / on <文件名> / off <文件名> / del <文件名>";
                    }
                }
                catch (Exception ex)
                {
                    return "操作失败：" + ex.Message;
                }
            },
            args => args.Count >= 1 && args[0] is "on" or "off" or "del"
                ? ModFileNames()
                : new[] { "list", "on", "off", "del" });

        shell.Add("saves", "saves [list|open|refresh]", "当前实例的存档", "存档",
            ctx =>
            {
                if (InstanceList.SelectedItem is not Instance inst) return Ok("请先在左侧选择一个实例");

                var dir = Path.Combine(_instanceManager.GetGameDir(inst.Name), "saves");
                switch (ctx.Arg(0).ToLowerInvariant())
                {
                    case "":
                    case "list":
                    {
                        var dirs = Directory.Exists(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>();
                        if (dirs.Length == 0) return Ok("这个实例还没有存档（" + dir + "）");
                        return Ok(string.Join("\n", dirs
                            .OrderByDescending(Directory.GetLastWriteTime)
                            .Select(d => "· " + Path.GetFileName(d))));
                    }

                    case "open":
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        PickerHelper.OpenInExplorer(dir);
                        return Ok(dir);

                    case "refresh":
                        RefreshSaves();
                        return Ok("已重新扫描存档");

                    default:
                        return Ok("saves 的用法：list / open / refresh");
                }
            },
            _ => new[] { "list", "open", "refresh" });

        // ---- 下载 ----
        shell.Add("down", "down <" + string.Join("|", DownloadTags) + ">", "切到下载页的指定分类", "下载",
            ctx =>
            {
                var tag = ctx.Arg(0).ToLowerInvariant();
                if (!DownloadTags.Contains(tag)) return Ok("down 只能取：" + string.Join(" / ", DownloadTags));
                ShowPanel("download");
                SelectDownloadCategory(tag);
                return Ok("下载页 → " + CategoryName(tag));
            },
            _ => DownloadTags);

        shell.Add("search", "search <关键词>", "在下载页按关键词搜索", "下载",
            ctx =>
            {
                var keyword = ctx.ArgsText;
                if (keyword.Length == 0) return Ok("用法：search <关键词>");
                ShowPanel("download");
                DlSearchBox.Text = keyword;
                DlSearch_Click(this, new RoutedEventArgs());
                return Ok("已在「" + CategoryName(_category) + "」里搜索：" + keyword);
            });

        // ---- 配置项：每个设置项一条独立命令 ----
        // 约定：不带参数 = 查看当前值，带参数 = 写入并保存；字符串项可以用 clear / reset 清空。
        Task<string?> SetProp(string propName, string raw, Action? after = null)
        {
            var prop = typeof(AppSettings).GetProperty(propName);
            if (prop == null) return Ok("没有这个配置项：" + propName);

            raw = raw.Trim().Trim('"');
            if (raw.Length == 0) return Ok(prop.Name + " = " + Format(prop.GetValue(_settings)));

            if (prop.PropertyType == typeof(string) &&
                raw.ToLowerInvariant() is "clear" or "reset" or "-" or "空")
                raw = "";

            try
            {
                object value;
                if (prop.PropertyType == typeof(int))
                {
                    value = int.Parse(raw);
                }
                else if (prop.PropertyType == typeof(bool))
                {
                    var text = raw.ToLowerInvariant();
                    if (text is "1" or "true" or "on" or "yes" or "开" or "是") value = true;
                    else if (text is "0" or "false" or "off" or "no" or "关" or "否") value = false;
                    else return Ok(prop.Name + " 需要 on / off");
                }
                else
                {
                    value = raw;
                }

                prop.SetValue(_settings, value);
                _settings.Save();
                after?.Invoke();
                return Ok(prop.Name + " = " + Format(prop.GetValue(_settings)) + "（已保存）");
            }
            catch (Exception ex)
            {
                return Ok("类型不对：" + ex.Message);
            }
        }

        shell.Add("gamedir", "gamedir [绝对路径]", "游戏目录，不带参数 = 查看", "配置",
            ctx =>
            {
                var raw = ctx.ArgsText.Trim().Trim('"');
                if (raw.Length > 0 && !Path.IsPathRooted(raw))
                    return Ok("gamedir 需要绝对路径，例如 D:\\Games\\.minecraft");
                return SetProp(nameof(AppSettings.GameDirectory), raw, () =>
                {
                    GameDirBox.Text = _settings.GameDirectory;
                    RefreshInstances();
                    RefreshJava();
                });
            },
            _ => new[] { _settings.GameDirectory },
            "gamedirectory", "mcdir");

        shell.Add("maxmem", "maxmem [512-65536]", "最大内存 (MB)，不带参数 = 查看", "配置",
            ctx =>
            {
                var raw = ctx.Arg(0);
                if (raw.Length == 0)
                    return Ok($"MaxMemoryMB = {_settings.MaxMemoryMB}（自动分配 {(_settings.AutoMemory ? "开" : "关")}，"
                              + $"当前生效 {_settings.EffectiveMemoryMB()}）");
                if (!int.TryParse(raw, out var mb) || mb is < 512 or > 65536)
                    return Ok("maxmem 需要 512~65536 的整数");
                _settings.MaxMemoryMB = mb.ToString();
                _settings.AutoMemory = false;   // 命令行给了具体数值就切到手动，否则改了也不生效
                _settings.Save();
                UpdateMemoryUi();               // 同步设置页
                return Ok("MaxMemoryMB = " + mb + "（已保存，分配方式改为手动）");
            },
            _ => new[] { "2048", "4096", "8192", "16384" },
            "memory", "ram");

        shell.Add("javapath", "javapath [javaw.exe 路径|auto]", "Java 运行时，auto = 重新自动检测", "配置",
            ctx =>
            {
                var raw = ctx.ArgsText.Trim().Trim('"');
                if (raw.Length == 0)
                    return Ok("JavaPath = " + Format(_settings.JavaPath) +
                              "（当前使用：" + (_java?.Display ?? "未检测") + "）");

                if (raw.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                    raw.ToLowerInvariant() is "clear" or "reset")
                {
                    _settings.JavaPath = "";
                    _settings.JavaPathManual = false;
                    _settings.Save();
                    RefreshJava();
                    return Ok("JavaPath 已交给自动检测（当前：" + (_java?.Display ?? "未检测到") + "）");
                }

                if (!File.Exists(raw)) return Ok("找不到文件：" + raw);

                // 选到 java.exe 时换成同目录的 javaw.exe
                var dir = Path.GetDirectoryName(raw);
                if (!string.IsNullOrEmpty(dir))
                {
                    var javaw = Path.Combine(dir, "javaw.exe");
                    if (File.Exists(javaw)) raw = javaw;
                }

                _settings.JavaPath = raw;
                _settings.JavaPathManual = true;
                _settings.Save();
                var existing = _javaList.FirstOrDefault(j => string.Equals(j.Path, raw, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = new JavaInfo
                    {
                        Path = raw,
                        Version = "手动指定",
                        MajorVersion = 0,
                        ShowPath = true,
                        IsManual = true
                    };
                    _javaList.Insert(0, existing);
                }
                else
                {
                    existing.ShowPath = true;
                    existing.IsManual = true;
                }
                _java = existing;
                FillJavaCombo();
                return Ok("JavaPath = " + raw + "（已保存）");
            },
            _ => new[] { "auto" },
            "java");

        shell.Add("jvmargs", "jvmargs [JVM 参数|clear]", "附加 JVM 参数，不带参数 = 查看", "配置",
            ctx => SetProp(nameof(AppSettings.JvmArgs), ctx.ArgsText,
                () => JvmArgsBox.Text = _settings.JvmArgs),
            _ => new[] { "clear" },
            "jvm");

        shell.Add("action", "action [保持打开|最小化|退出]", "启动游戏后启动器的行为", "配置",
            ctx =>
            {
                var raw = ctx.Arg(0);
                if (raw.Length == 0) return Ok("LauncherAction = " + Format(_settings.LauncherAction));

                var value = raw.ToLowerInvariant() switch
                {
                    "保持打开" or "keep" or "keepopen" or "open" => "保持打开",
                    "最小化" or "min" or "minimize" => "最小化",
                    "退出" or "exit" or "close" or "quit" => "退出",
                    _ => null
                };
                if (value == null) return Ok("action 只能取：保持打开 / 最小化 / 退出");

                _settings.LauncherAction = value;
                _settings.Save();
                foreach (ComboBoxItem item in LauncherActionCombo.Items)
                    if ((item.Tag as string) == value) { LauncherActionCombo.SelectedItem = item; break; }
                return Ok("LauncherAction = " + value + "（已保存）");
            },
            _ => new[] { "保持打开", "最小化", "退出" },
            "launcheraction", "afterlaunch");

        shell.Add("source", "source [自动|BMCLAPI|官方]", "游戏下载源，不带参数 = 查看", "配置",
            ctx =>
            {
                var raw = ctx.Arg(0);
                if (raw.Length == 0) return Ok("DownloadSource = " + Format(_settings.DownloadSource));

                var value = raw.ToLowerInvariant() switch
                {
                    "自动" or "auto" => DownloadMirror.Auto,
                    "bmclapi" or "mirror" or "国内" => DownloadMirror.Bmclapi,
                    "官方" or "official" or "mojang" => DownloadMirror.Official,
                    _ => null
                };
                if (value == null) return Ok("source 只能取：自动 / BMCLAPI / 官方");

                _settings.DownloadSource = value;
                _settings.Save();
                foreach (ComboBoxItem item in SourceCombo.Items)
                    if ((item.Tag as string) == value) { SourceCombo.SelectedItem = item; break; }
                return Ok("DownloadSource = " + value + "（已保存）");
            },
            _ => new[] { "自动", "BMCLAPI", "官方" },
            "downloadsource", "src");

        shell.Add("proxy", "proxy [地址|clear]", "下载 HTTP 代理，clear = 跟随系统", "配置",
            ctx => SetProp(nameof(AppSettings.HttpProxy), ctx.ArgsText, () =>
            {
                ProxyBox.Text = _settings.HttpProxy;
                ApplyNetworkSettings();
            }),
            _ => new[] { "clear", "http://127.0.0.1:7890" },
            "httpproxy");

        shell.Add("modmirror", "modmirror [前缀|clear]", "模组 CDN 镜像前缀，clear = 用官方", "配置",
            ctx => SetProp(nameof(AppSettings.ModMirror), ctx.ArgsText, () =>
            {
                ModMirrorBox.Text = _settings.ModMirror;
                ApplyNetworkSettings();
            }),
            _ => new[] { "clear" },
            "mirror");

        shell.Add("cfkey", "cfkey [Key|clear]", "CurseForge API Key，clear = 用内置 Key", "配置",
            ctx => SetProp(nameof(AppSettings.CurseForgeApiKey), ctx.ArgsText,
                () => CfKeyBox.Text = _settings.CurseForgeApiKey),
            _ => new[] { "clear" },
            "curseforgekey");

        shell.Add("msclient", "msclient [Client ID|clear]", "覆盖内置的微软登录 Client ID（一般不用填）", "配置",
            ctx => SetProp(nameof(AppSettings.MicrosoftClientId), ctx.ArgsText),
            _ => new[] { "clear" },
            "microsoftclientid", "clientid");

        shell.Add("msport", "msport [端口]", "微软登录回环端口，不带参数 = 查看", "配置",
            ctx =>
            {
                var raw = ctx.Arg(0);
                if (raw.Length == 0) return Ok("MicrosoftRedirectPort = " + _settings.MicrosoftRedirectPort);
                if (!int.TryParse(raw, out var port) || port is < 1 or > 65535)
                    return Ok("msport 需要 1~65535 的端口号");

                _settings.MicrosoftRedirectPort = port;
                _settings.Save();
                return Ok("MicrosoftRedirectPort = " + port + "（已保存）");
            },
            _ => new[] { "17342" },
            "microsoftport", "redirectport");

        shell.Add("menustyle", "menustyle [sao|legacy]", "菜单样式，不带参数 = 查看", "配置",
            ctx =>
            {
                var raw = ctx.Arg(0).ToLowerInvariant();
                if (raw.Length == 0)
                    return Ok("UseSaoMenu = " + Format(_settings.UseSaoMenu) +
                              "（" + (_settings.UseSaoMenu ? "SAO 菜单" : "侧滑菜单") + "）");

                bool? sao = raw switch
                {
                    "sao" or "new" or "1" or "true" => true,
                    "legacy" or "old" or "slide" or "0" or "false" => false,
                    _ => null
                };
                if (sao == null) return Ok("menustyle 只能取：sao / legacy");

                var wantKey = sao.Value ? "sao" : "legacy";
                if (string.Equals(_settings.EffectiveMenuStyle, wantKey, StringComparison.OrdinalIgnoreCase))
                    return Ok("UseSaoMenu = " + Format(sao.Value) + "（没有变化）");

                ApplyMenuStyle(sao.Value);
                SyncMenuStyleCombo();
                return Ok("UseSaoMenu = " + Format(sao.Value) + "（已保存）");
            },
            _ => new[] { "sao", "legacy" },
            "uistyle");

        shell.Add("username", "username [名称]", "不带参数 = 查看当前账户；带名称 = 新建/切换离线账户", "账户",
            ctx =>
            {
                var raw = ctx.ArgsText.Trim().Trim('"');
                if (raw.Length == 0) return Ok("Account = " + (_settings.CurrentAccount?.Name ?? "（未添加账户）"));

                var problem = ValidateOfflineName(raw, null);
                if (problem != null) return Ok(problem);

                _settings.AddOrUpdateAccount(AppSettings.MakeOfflineAccount(raw.Trim()));
                _settings.Save();
                RefreshAccount();
                return Ok("已切换到离线账户：" + raw.Trim());
            },
            "name", "player");

        shell.Add("scrim", "scrim [0-100]", "背景遮罩不透明度，不带参数 = 查看", "配置",
            ctx =>
            {
                var raw = ctx.Arg(0);
                if (raw.Length == 0) return Ok("ContentScrimOpacity = " + _settings.ContentScrimOpacity);
                if (!int.TryParse(raw, out var v) || v is < 0 or > 100)
                    return Ok("scrim 需要 0~100 的整数");

                _settings.ContentScrimOpacity = v;
                _settings.Save();
                ContentScrimSlider.Value = v;   // 走 ValueChanged：同步标签与遮罩
                ContentScrimLabel.Text = v + "%";
                ApplyContentScrim();
                return Ok("ContentScrimOpacity = " + v + "（已保存）");
            },
            _ => new[] { "0", "25", "50", "75", "100" },
            "scrimopacity", "opacity");

        // ---- 维护 / 账户：设置页上那些按钮也各给一条命令 ----
        shell.Add("cleantemp", "cleantemp", "清理版本 / 资源 / 实例目录里的 .part 临时文件", "维护",
            async _ =>
            {
                var freed = await Task.Run(() =>
                    PickerHelper.ClearPartFiles(_settings.LibrariesDir) +
                    PickerHelper.ClearPartFiles(_settings.AssetsDir) +
                    PickerHelper.ClearPartFiles(_settings.VersionsDir) +
                    PickerHelper.ClearPartFiles(_settings.InstancesDir));
                Log($"已清理临时文件，释放 {PickerHelper.FormatSize(freed)}。");
                return "已清理临时文件，释放 " + PickerHelper.FormatSize(freed);
            },
            "temp");

        shell.Add("clearcache", "clearcache", "清理已下载的依赖库与资源（下次启动会重新下载）", "维护",
            async _ =>
            {
                var ok = await ConfirmAsync("清理缓存",
                    "将删除已下载的依赖库与游戏资源（不会删除版本、存档与模组）。\n下次启动游戏时会重新下载。确定继续吗？",
                    "清理");
                if (!ok) return "已取消";

                var freed = await Task.Run(() =>
                    PickerHelper.ClearDirectory(_settings.LibrariesDir) +
                    PickerHelper.ClearDirectory(_settings.AssetsDir));
                Log($"缓存已清理，释放 {PickerHelper.FormatSize(freed)}。");
                return "缓存已清理，释放 " + PickerHelper.FormatSize(freed);
            },
            "cache");

        shell.Add("rescanjava", "rescanjava", "重新检测 Java 运行时", "维护",
            _ =>
            {
                RefreshJava();
                Log($"Java 检测完成，共 {_javaList.Count} 个运行时。");
                return Ok(_javaList.Count == 0
                    ? "未检测到 Java，请安装 Java 8 / 17 / 21"
                    : "共检测到 " + _javaList.Count + " 个 Java 运行时，当前使用：" + (_java?.Display ?? "未选择"));
            },
            "javascan");

        shell.Add("pickjava", "pickjava", "弹出文件选择框手动指定 javaw.exe", "维护",
            async _ =>
            {
                var path = await PickJavaExecutableAsync();
                if (string.IsNullOrWhiteSpace(path)) return "已取消";

                ApplyManualJava(path);
                Log("已手动指定 Java：" + _settings.JavaPath);
                return "JavaPath = " + _settings.JavaPath + "（已保存）";
            },
            "javapick");

        shell.Add("login", "login", "登录微软账号（弹窗流程）", "账户",
            _ =>
            {
                MicrosoftLoginButton_Click(this, new RoutedEventArgs());
                return Ok("已开始微软登录，按弹窗提示操作");
            },
            "mslogin");

        shell.Add("offline", "offline <名称>", "新建/切换离线账户", "账户",
            ctx =>
            {
                var name = ctx.ArgsText.Trim().Trim('"');
                if (name.Length == 0) return Task.FromResult<string?>("用法：offline <名称>");

                var problem = ValidateOfflineName(name, null);
                if (problem != null) return Task.FromResult<string?>(problem);

                _settings.AddOrUpdateAccount(AppSettings.MakeOfflineAccount(name.Trim()));
                _settings.Save();
                RefreshAccount();
                Log("已切换到离线账户：" + name.Trim());
                return Task.FromResult<string?>("已切换到离线账户：" + name.Trim());
            },
            "offlinemode");

        shell.Add("appdir", "appdir", "打开启动器所在目录", "系统",
            _ =>
            {
                PickerHelper.OpenInExplorer(AppContext.BaseDirectory);
                return Ok(AppContext.BaseDirectory);
            },
            "launcherdir");

        shell.Add("minimize", "minimize", "最小化主窗口", "系统",
            _ => { Win32.Minimize(Hwnd); return Ok("已最小化"); },
            "min");

        shell.Add("splash", "splash", "预览启动过场动画（放完自动收）", "系统",
            ctx =>
            {
                _ = PreviewSplashAsync();
                return Ok("正在播放启动动画");
            },
            "linkstart");

        shell.Add("maximize", "maximize", "最大化主窗口", "系统",
            _ => { MaximizeWindow(); return Ok("已最大化"); },
            "max");

        shell.Add("restore", "restore", "还原主窗口", "系统",
            _ => { Win32.Restore(Hwnd); return Ok("已还原"); });

        shell.Add("schematictest", "schematictest", "原理图解析自检：生成测试文件、解析、导出预览", "调试",
            _ => Ok(RunSchematicSelfTest()),
            "sctest");

        // ---- 配置 ----
        shell.Add("cfg", "cfg [list|get <键>|set <键> <值>|save]", "查看 / 修改 comet.config.json", "配置",
            ctx =>
            {
                var action = ctx.Arg(0).ToLowerInvariant();
                var props = typeof(AppSettings).GetProperties()
                    .Where(p => p.CanWrite && p.Name != "Account")
                    .OrderBy(p => p.Name)
                    .ToList();

                switch (action)
                {
                    case "list":
                    case "":
                        return Ok(string.Join("\n", props.Select(p =>
                            p.Name.PadRight(24) + " = " + Format(p.GetValue(_settings)))));

                    case "get":
                    {
                        var prop = props.FirstOrDefault(p =>
                            string.Equals(p.Name, ctx.Arg(1), StringComparison.OrdinalIgnoreCase));
                        return Ok(prop == null
                            ? "没有这个配置项：" + ctx.Arg(1)
                            : prop.Name + " = " + Format(prop.GetValue(_settings)));
                    }

                    case "set":
                    {
                        var prop = props.FirstOrDefault(p =>
                            string.Equals(p.Name, ctx.Arg(1), StringComparison.OrdinalIgnoreCase));
                        if (prop == null) return Ok("没有这个配置项：" + ctx.Arg(1));

                        var raw = ctx.ArgsFrom(2).Trim('"');
                        try
                        {
                            object value = prop.PropertyType == typeof(int)
                                ? int.Parse(raw)
                                : prop.PropertyType == typeof(bool)
                                    ? raw is "1" or "true" or "on" or "yes"
                                    : raw;
                            prop.SetValue(_settings, value);
                            _settings.Save();
                            ApplyNetworkSettings();
                            return Ok(prop.Name + " = " + Format(prop.GetValue(_settings)) + "（已保存）");
                        }
                        catch (Exception ex)
                        {
                            return Ok("类型不对：" + ex.Message);
                        }
                    }

                    case "save":
                        _settings.Save();
                        return Ok("已写入 comet.config.json");

                    default:
                        return Ok("cfg 的用法：list / get <键> / set <键> <值> / save");
                }
            },
            args => args.Count == 0
                ? new[] { "list", "get", "set", "save" }
                : args[0] is "get" or "set"
                    ? typeof(AppSettings).GetProperties().Where(p => p.CanWrite).Select(p => p.Name)
                    : Array.Empty<string>());

        // ---- 系统 ----
        shell.Add("open", "open <game|inst|mods|saves|logs|config>", "用资源管理器打开目录", "系统",
            ctx =>
            {
                var target = ctx.Arg(0).ToLowerInvariant();
                var inst = InstanceList.SelectedItem as Instance;
                var instDir = inst == null ? _settings.InstancesDir : _instanceManager.GetGameDir(inst.Name);

                var path = target switch
                {
                    "game" => _settings.GameDirectory,
                    "inst" or "instance" => instDir,
                    "mods" => Path.Combine(instDir, "mods"),
                    "saves" => Path.Combine(instDir, "saves"),
                    "logs" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CometWorld"),
                    "config" => AppContext.BaseDirectory,
                    _ => ""
                };

                if (path.Length == 0) return Ok("open 只能取：game / inst / mods / saves / logs / config");
                OpenPath(path);
                return Ok(path);
            },
            _ => new[] { "game", "inst", "mods", "saves", "logs", "config" });

        shell.Add("sys", "sys", "硬件与占用信息", "系统", _ => Ok(
            CpuModelLabel.Text + "\n" + GpuLabel.Text + "\n" + DisplayLabel.Text + "\n" +
            "CPU " + _cpuPercent + "% · 内存 " + _memPercent + "%"));

        shell.Add("win", "win [min|max|restore]", "主窗口最小化 / 最大化 / 还原", "系统",
            ctx =>
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                switch (ctx.Arg(0).ToLowerInvariant())
                {
                    case "min": Win32.Minimize(hwnd); return Ok("已最小化");
                    case "max": MaximizeWindow(); return Ok("已最大化");
                    case "restore": Win32.Restore(hwnd); return Ok("已还原");
                    default: return Ok("win 的用法：min / max / restore");
                }
            },
            _ => new[] { "min", "max", "restore" });

        // ---- 调试 ----
        shell.Add("alert", "alert <文本>", "弹一个提示框", "调试",
            ctx =>
            {
                _ = ShowMessageAsync(ctx.ArgsText.Length == 0 ? "来自终端的提示" : ctx.ArgsText);
                return Ok();
            });

        shell.Add("confirm", "confirm <文本>", "弹一个确认框，结果写进日志", "调试",
            ctx =>
            {
                var text = ctx.ArgsText.Length == 0 ? "来自终端的确认框" : ctx.ArgsText;
                _ = ConfirmFromTerminalAsync(text);
                return Ok();
            });

        shell.Add("log", "log <文本>", "手动往日志里写一行", "调试",
            ctx => { if (ctx.ArgsText.Length > 0) Log(ctx.ArgsText); return Ok(); });

        // ---- 插件 ----
        shell.Add("plugin", "plugin [list|reload|enable|disable|dir] [id]", "Jigsaw 插件：查看 / 重载 / 启用禁用 / 打开目录", "插件",
            ctx =>
            {
                var host = JigsawHost.Instance;
                var action = ctx.Arg(0).ToLowerInvariant();

                switch (action)
                {
                    case "":
                    case "list":
                    case "ls":
                        return Task.FromResult<string?>(host.Describe());

                    case "reload":
                    {
                        var target = ctx.Arg(1);
                        if (string.IsNullOrWhiteSpace(target))
                        {
                            host.ReloadAll();
                            return Task.FromResult<string?>("已重载全部插件。");
                        }
                        return Task.FromResult<string?>(host.Reload(target) ? $"已重载 {target}" : $"没有这个插件：{target}");
                    }

                    case "enable":
                    case "disable":
                    {
                        var id = ctx.Arg(1);
                        if (string.IsNullOrWhiteSpace(id)) return Task.FromResult<string?>("用法：plugin enable|disable <id>");
                        var enable = action == "enable";
                        if (!host.SetEnabled(id, enable)) return Task.FromResult<string?>($"没有这个插件：{id}");
                        return Task.FromResult<string?>(enable ? $"已启用 {id}" : $"已禁用 {id}");
                    }

                    case "dir":
                    case "open":
                        OpenPath(host.PluginsRoot);
                        return Task.FromResult<string?>(host.PluginsRoot);

                    default:
                        return Task.FromResult<string?>("用法：plugin [list|reload <id>|enable <id>|disable <id>|dir]");
                }
            },
            args => args.Count <= 1
                ? new[] { "list", "reload", "enable", "disable", "dir" }
                : JigsawHost.Instance.States.Select(s => s.Manifest.Id));

        return shell;
    }

    private static string Format(object? value) => value switch
    {
        null => "(null)",
        bool b => b ? "true" : "false",
        string s => s.Length == 0 ? "(空)" : s,
        _ => value.ToString() ?? ""
    };

    private void OpenPath(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("打开目录失败：" + ex.Message);
        }
    }

    private async Task ConfirmFromTerminalAsync(string text)
    {
        var ok = await ConfirmAsync("终端确认", text, "确认");
        Log(ok ? "终端确认框结果：点了 ○ 确认" : "终端确认框结果：点了 ✕ 取消");
    }

    // ===== 提示 =====
    // 提示统一走 SAO 提示框（Controls/SaoAlert）
    private async Task ShowMessageAsync(string message)
    {
        try
        {
            await SaoAlertHost.ShowMessageAsync("Comet World", message);
        }
        catch
        {
            // 忽略弹窗失败
        }
    }

    /// <summary>闪退提示框：标题与正文都来自崩溃诊断结果</summary>
    private async Task ShowCrashTipAsync(string title, string body)
    {
        try
        {
            await SaoAlertHost.ShowMessageAsync(title, body);
        }
        catch
        {
            // 忽略弹窗失败
        }
    }

    private async Task<bool> ConfirmAsync(string title, string message, string primaryText)
    {
        try
        {
            return await SaoAlertHost.ShowAsync(title, message, withCancel: true, okLabel: primaryText);
        }
        catch
        {
            return false;
        }
    }

    // ===== 联机页（陶瓦联机 Terracotta） =====
    private TerracottaService? _terracotta;
    private DispatcherTimer? _onlineTimer;
    private bool _onlinePolling;
    private bool _onlineInstalling;
    private string _onlineRoom = "";

    /// <summary>上一次刷到界面上的成员列表指纹，用来避免每 500ms 重建一次列表</summary>
    private string _onlineMemberKey = "";

    /// <summary>最近一次拿到的组件状态，重新进联机页时按它先摆好按钮，不用等下一轮轮询</summary>
    private TerracottaStatus? _lastOnlineStatus;

    /// <summary>房主 / 加入方显示名</summary>
    private string OnlinePlayerName =>
        string.IsNullOrWhiteSpace(_account?.Name) ? "Comet Player" : _account!.Name;

    /// <summary>进入联机页：刷新按钮并开始轮询</summary>
    private void EnterOnlinePage()
    {
        _terracotta ??= new TerracottaService();

        // 先按上次拿到的状态摆按钮：正在开房时进来也直接看到「离开房间」
        RefreshOnlineButtons(_lastOnlineStatus);
        StartOnlinePolling();

        if (_terracotta.IsRunning) _ = PollOnlineOnceAsync();
    }

    /// <summary>离开联机页：停止轮询，组件进程保留供下次复用</summary>
    private void LeaveOnlinePage()
    {
        _onlineTimer?.Stop();
    }

    private void StartOnlinePolling()
    {
        _onlineTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _onlineTimer.Tick -= OnlineTimer_Tick;
        _onlineTimer.Tick += OnlineTimer_Tick;
        if (!_onlineTimer.IsEnabled) _onlineTimer.Start();
    }

    private async void OnlineTimer_Tick(object? sender, object e)
    {
        if (_onlinePolling || _terracotta is not { IsRunning: true }) return;

        await PollOnlineOnceAsync();
    }

    /// <summary>拉一次房间状态并刷到界面</summary>
    private async Task PollOnlineOnceAsync()
    {
        if (_terracotta == null || _onlinePolling) return;

        _onlinePolling = true;
        try
        {
            var status = await _terracotta.PollAsync(CancellationToken.None);

            if (status == null)
            {
                // 接口断了：组件可能被外部关掉
                OnlineStateText.Text = "连接已断开";
                OnlineDetailText.Text = "和陶瓦机组件的本地接口断了，点「启动陶瓦联机」重连。";
                OnlineDetailText.Visibility = Visibility.Visible;
                _lastOnlineStatus = null;
                _onlineTimer?.Stop();
                return;
            }

            ApplyOnlineStatus(status);
        }
        finally
        {
            _onlinePolling = false;
        }
    }

    /// <summary>组件状态 → 界面文案</summary>
    private void ApplyOnlineStatus(TerracottaStatus status)
    {
        _lastOnlineStatus = status;
        _onlineRoom = status.Room;

        var showRoom = status.Room.Length > 0 && (status.IsHostOk || status.IsGuestOk);
        OnlineRoomPanel.Visibility = showRoom ? Visibility.Visible : Visibility.Collapsed;
        OnlineRoomText.Text = status.Room;

        var showUrl = status.IsGuestOk && status.Url.Length > 0;
        OnlineUrlPanel.Visibility = showUrl ? Visibility.Visible : Visibility.Collapsed;
        OnlineUrlText.Text = status.Url;

        SyncOnlineMembers(status.Members);
        OnlineMemberList.Visibility = status.Members.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineMemberEmpty.Visibility = status.Members.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

        var detail = "";

        switch (status.State)
        {
            case "waiting":
                OnlineStateText.Text = "待机";
                detail = "创建房间当房主，或者输入朋友的房间码加入。";
                break;

            case "host-scanning":
                OnlineStateText.Text = "等待游戏开放局域网";
                detail = "先进入游戏打开存档，按 ESC →「对局域网开放」，陶瓦扫到端口后会自动建房。";
                break;

            case "host-starting":
                OnlineStateText.Text = "正在创建房间";
                detail = "房间码马上就好。";
                break;

            case "host-ok":
                OnlineStateText.Text = "房间已就绪";
                detail = "把房间码发给朋友，让他们在联机页输入就能进来。";
                break;

            case "guest-connecting":
            case "guest-starting":
                OnlineStateText.Text = "正在连接房主";
                detail = status.Difficulty.Length > 0
                    ? $"正在打通 P2P 通道（难度：{status.Difficulty}），请稍等。"
                    : "正在打通 P2P 通道，请稍等。";
                break;

            case "guest-ok":
                OnlineStateText.Text = "已加入房间";
                detail = "直接进多人游戏就行，陶瓦已经把房间广播到局域网列表。";
                break;

            case "exception":
                OnlineStateText.Text = "出错了";
                detail = status.ExceptionText + "（点「离开房间」回到待机）";
                break;

            default:
                OnlineStateText.Text = status.State;
                break;
        }

        OnlineDetailText.Text = detail;
        OnlineDetailText.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;

        RefreshOnlineButtons(status);
    }

    /// <summary>成员列表变了才换 ItemsSource：每 500ms 重设一次会让名字一帧一帧地闪</summary>
    private void SyncOnlineMembers(List<TerracottaMember> members)
    {
        var key = string.Join("|", members.Select(m => m.Name + "\u0001" + m.Kind));
        if (key == _onlineMemberKey) return;

        _onlineMemberKey = key;
        OnlineMemberList.ItemsSource = members;
    }

    /// <summary>按组件是否就绪、当前是否空闲切换按钮</summary>
    private void RefreshOnlineButtons(TerracottaStatus? status = null)
    {
        var installed = TerracottaService.IsInstalled;
        var running = _terracotta?.IsRunning == true;
        var idle = status == null || status.IsIdle;     // 待机：可以创建 / 加入；exception 也算不在待机

        OnlineInstallButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        OnlineInstallButton.Content = installed ? "启动陶瓦联机" : "下载并启动陶瓦联机";
        OnlineInstallButton.IsEnabled = !_onlineInstalling;

        // 「离开房间」是非待机状态唯一的出口：房间已建 / 正在连接 / 出错时都必须留着，
        // 否则建完房按钮整排消失，只能重开启动器才能回到创建 / 加入界面。
        OnlineActionsPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        OnlineCreateButton.Visibility = running && idle ? Visibility.Visible : Visibility.Collapsed;
        OnlineLeaveButton.Visibility = running && !idle ? Visibility.Visible : Visibility.Collapsed;
        OnlineJoinPanel.Visibility = running && idle ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>首次下载组件并启动进程</summary>
    private async void OnlineInstall_Click(object sender, RoutedEventArgs e)
    {
        _terracotta ??= new TerracottaService();
        if (_onlineInstalling) return;

        _onlineInstalling = true;
        RefreshOnlineButtons();

        try
        {
            var installed = TerracottaService.IsInstalled;

            OnlineProgressText.Text = installed ? "正在启动组件…" : "正在下载组件…";
            OnlineProgressText.Visibility = Visibility.Visible;

            OnlineDownloadPanel.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
            OnlineDownloadBar.Value = 0;
            OnlineDownloadText.Text = "正在连接下载源…";

            var log = new Progress<string>(Log);
            var progress = new Progress<(long Received, long Total)>(p =>
            {
                var total = p.Total > 0 ? p.Total : 8_200_000;
                var pct = Math.Clamp(p.Received * 100.0 / total, 0, 100);
                OnlineDownloadBar.Value = pct;
                OnlineDownloadText.Text = $"{p.Received / 1048576.0:F1} / {total / 1048576.0:F1} MB · {pct:F0}%";
            });

            await _terracotta.InstallAsync(log, progress, CancellationToken.None);

            if (!installed)
            {
                OnlineDownloadBar.Value = 100;
                OnlineDownloadText.Text = "下载完成，正在解压…";
            }

            var ok = await _terracotta.EnsureRunningAsync(log, CancellationToken.None);

            if (!ok)
            {
                OnlineStateText.Text = "启动失败";
                OnlineDetailText.Text = "组件没起来。按 F3 看日志，或手动下载发行包解压后把 terracotta.exe 放到 terracotta 目录。";
                OnlineDetailText.Visibility = Visibility.Visible;
                return;
            }

            OnlineProgressText.Visibility = Visibility.Collapsed;
            OnlineDownloadPanel.Visibility = Visibility.Collapsed;
            StartOnlinePolling();
            await PollOnlineOnceAsync();
        }
        catch (Exception ex)
        {
            OnlineStateText.Text = "组件没准备好";
            OnlineDetailText.Text = ex.Message;
            OnlineDetailText.Visibility = Visibility.Visible;
            OnlineDownloadPanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _onlineInstalling = false;
            RefreshOnlineButtons();
        }
    }

    /// <summary>以房主身份开房</summary>
    private async void OnlineCreate_Click(object sender, RoutedEventArgs e)
    {
        if (_terracotta is not { IsRunning: true }) return;

        OnlineProgressText.Text = "正在创建房间…";
        OnlineProgressText.Visibility = Visibility.Visible;

        var ok = await _terracotta.CreateRoomAsync(OnlinePlayerName, CancellationToken.None);
        if (!ok)
        {
            OnlineProgressText.Text = "创建请求没发出去，稍后再试一次。";
            return;
        }

        OnlineProgressText.Visibility = Visibility.Collapsed;
        await PollOnlineOnceAsync();
    }

    /// <summary>以加入方身份进房</summary>
    private async void OnlineJoin_Click(object sender, RoutedEventArgs e)
    {
        var room = OnlineRoomBox.Text?.Trim() ?? "";
        if (room.Length == 0)
        {
            await ShowMessageAsync("请先填房间码，格式像 U/XXXX-XXXX-XXXX-XXXX。");
            return;
        }

        if (_terracotta is not { IsRunning: true }) return;

        OnlineProgressText.Text = "正在加入房间…";
        OnlineProgressText.Visibility = Visibility.Visible;

        var ok = await _terracotta.JoinRoomAsync(room, OnlinePlayerName, CancellationToken.None);
        if (!ok)
        {
            OnlineProgressText.Text = "房间码格式不对，或者当前状态不允许加入。";
            return;
        }

        OnlineProgressText.Visibility = Visibility.Collapsed;
        OnlineRoomBox.Text = "";
        await PollOnlineOnceAsync();
    }

    /// <summary>回到待机（也是异常状态的出口）</summary>
    private async void OnlineLeave_Click(object sender, RoutedEventArgs e)
    {
        if (_terracotta == null) return;

        OnlineProgressText.Text = "正在离开房间…";
        OnlineProgressText.Visibility = Visibility.Visible;

        try
        {
            await _terracotta.ResetAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // 组件不回应也要把界面放回待机，不能把用户锁死在房间里
            Log("离开房间失败：" + ex.Message);
        }

        OnlineRoomBox.Text = "";
        OnlineRoomPanel.Visibility = Visibility.Collapsed;
        OnlineUrlPanel.Visibility = Visibility.Collapsed;
        OnlineMemberList.ItemsSource = null;
        OnlineMemberList.Visibility = Visibility.Collapsed;
        OnlineMemberEmpty.Visibility = Visibility.Visible;
        _onlineMemberKey = "";
        _onlineRoom = "";

        await PollOnlineOnceAsync();
        OnlineProgressText.Visibility = Visibility.Collapsed;
    }

    /// <summary>复制房间码到剪贴板</summary>
    private void OnlineCopyRoom_Click(object sender, RoutedEventArgs e)
    {
        if (_onlineRoom.Length == 0) return;

        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(_onlineRoom);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Log("房间码已复制：" + _onlineRoom);
        }
        catch
        {
            // 剪贴板被别的程序占用时忽略
        }
    }
}

/// <summary>存档页列表项（classic Binding 用，必须是公开类型）</summary>
public sealed class SaveEntry
{
    public string Name { get; set; } = "";
    public string Info { get; set; } = "";
    public string Dir { get; set; } = "";
    public long Ticks { get; set; }
}
