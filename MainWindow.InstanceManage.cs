using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using CometLauncher.Controls;
using CometLauncher.Models;
using CometLauncher.Services;
using CometLauncher.Services.Schematic;

namespace CometLauncher;

// 实例管理页（启动器内的一个页面，不是独立窗口）：左侧导航 + 右侧各设置页
public sealed partial class MainWindow
{
    /// <summary>当前正在管理的实例（从实例页的「实例管理」进来时赋值）</summary>
    private Instance? _instTarget;

    /// <summary>控件回填阶段不写配置，避免 XAML 初始化触发的 SelectionChanged 覆盖存档</summary>
    private bool _instUiReady;

    // ===== 打开 / 导航 =====

    /// <summary>左侧圆列导航的项（tag / 显示名 / Segoe Fluent 字形），只在第一次进页面时建一次</summary>
    private static readonly NavSidebarItem[] InstNavItems =
    {
        new("game", "游戏设置", "\uE713"),
        new("install", "模组加载器", "\uE896"),
        new("mods", "模组管理", "\uE74C"),
        new("resourcepacks", "资源包管理", "\uE8B7"),
        new("worlds", "世界管理", "\uE774"),
        new("schematics", "原理图管理", "\uE7B8"),
        new("browse", "浏览", "\uE8B7")
    };

    private bool _instNavReady;

    /// <summary>当前显示的是哪个实例子页（game / mods / resourcepacks / worlds / schematics ...），拖放时按它选目录</summary>
    private string _currentInstPane = "game";

    /// <summary>建左侧圆列 + 接选中回调（和下载页 / 设置页同款的侧边，强调色浅绿）</summary>
    private void InitInstNav()
    {
        if (_instNavReady) return;
        _instNavReady = true;

        InstNav.SetAccent(NavSidebar.DefaultAccent);
        InstNav.Configure(InstNavItems, "game");
        InstNav.Selected += ShowInstPane;
    }

    /// <summary>进入实例管理页并绑定到一个实例</summary>
    private void OpenInstanceManage(Instance inst)
    {
        _instTarget = _instanceManager.Load(inst.Name) ?? inst;

        InitInstNav();

        _instUiReady = false;
        try
        {
            RefreshInstManage();
        }
        finally
        {
            _instUiReady = true;
        }

        InstNav.SetActive("game");
        ShowInstPane("game");
        ShowPanel("instance");
        InstNav.PlayOpen();     // 圆逐个从上方落下，和设置页一致
    }

    /// <summary>重新把当前实例的所有设置回填到页面上</summary>
    private void RefreshInstManage()
    {
        var inst = _instTarget;
        if (inst == null) return;

        InstVersionText.Text = string.IsNullOrEmpty(inst.Loader)
            ? $"{inst.McVersion}（原版）\n版本 id：{inst.VersionId}"
            : $"{inst.LoaderDisplayName} {inst.LoaderVersion} · MC {inst.McVersion}\n版本 id：{inst.VersionId}";

        LoadInstIcon();
        BuildInstPresetCombo();
        BuildInstJavaCombo();
        BuildInstMemoryCombo();
        BuildInstWindowTypeCombo();
        BuildInstPriorityCombo();
        BuildInstLauncherVisibilityCombo();
        BuildInstCheckIntegrityCombo();
        RefreshInstQuickPlay();

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstIsolationToggle.IsOn = _instanceManager.IsIsolated(inst);
            InstGameDirBox.Text = inst.GameDirOverride ?? "";
            InstJvmArgsBox.Text = inst.JvmArgs;
            InstEnvVarsBox.Text = inst.EnvironmentVariables;
            InstAutoLanguageToggle.IsOn = !inst.AutoSwitchLanguage;   // 开关是「不自动切换」
            InstUseJavaExeToggle.IsOn = inst.UseJavaExe;
            InstSkipJavaCheckToggle.IsOn = inst.SkipJavaCheck;
        }
        finally
        {
            _instUiReady = wasReady;
        }

        RefreshInstMods();
        RefreshInstPacks();
        RefreshInstWorlds();
        RefreshInstSchematics();
        RefreshInstLoaders();
    }

    /// <summary>左侧导航切页（tag 来自 <see cref="NavSidebar"/>）</summary>
    private void ShowInstPane(string tag)
    {
        _currentInstPane = tag;

        InstPageGame.Visibility = tag == "game" ? Visibility.Visible : Visibility.Collapsed;
        InstPageInstall.Visibility = tag == "install" ? Visibility.Visible : Visibility.Collapsed;
        InstPageMods.Visibility = tag == "mods" ? Visibility.Visible : Visibility.Collapsed;
        InstPagePacks.Visibility = tag == "resourcepacks" ? Visibility.Visible : Visibility.Collapsed;
        InstPageWorlds.Visibility = tag == "worlds" ? Visibility.Visible : Visibility.Collapsed;
        InstPageSchematics.Visibility = tag == "schematics" ? Visibility.Visible : Visibility.Collapsed;
        InstPageBrowse.Visibility = tag == "browse" ? Visibility.Visible : Visibility.Collapsed;

        // 列表类页面每次进来都重扫一遍，别拿着进页面之前的旧快照
        switch (tag)
        {
            case "install": RefreshInstLoaders(); break;
            case "mods": RefreshInstMods(); break;
            case "resourcepacks": RefreshInstPacks(); break;
            case "worlds": RefreshInstWorlds(); break;
            case "schematics": RefreshInstSchematics(); break;
        }
    }

    // ===== 路径 =====

    private string InstDir => _instTarget == null ? "" : _instanceManager.GetDir(_instTarget.Name);

    private string InstGameDir => _instTarget == null ? "" : _instanceManager.GetGameDir(_instTarget.Name);

    private void SaveInstTarget()
    {
        if (_instTarget == null) return;
        _instanceManager.Save(_instTarget);
    }

    // ===== 图标 =====

    /// <summary>回填圆形游戏图标：自定义图片优先，否则按加载器画（原版 = 草方块）</summary>
    private void LoadInstIcon()
    {
        var inst = _instTarget;
        if (inst == null) return;

        var path = string.IsNullOrEmpty(inst.Icon) ? null : Path.Combine(InstDir, inst.Icon);
        InstIconHost.Child = LoaderIcon.Create(inst.Loader, path, 48);
    }

    private void InstEditIcon_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null) return;

        var path = PickerHelper.PickFileWin32(Hwnd, "选择游戏图标",
            "图片文件\0*.png;*.jpg;*.jpeg;*.bmp;*.ico\0所有文件\0*.*\0",
            Directory.Exists(InstDir) ? InstDir : null);
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            Directory.CreateDirectory(InstDir);

            // 固定叫 icon.<扩展名>，换图标时先清掉旧文件
            var fileName = "icon" + Path.GetExtension(path);
            foreach (var old in Directory.GetFiles(InstDir, "icon.*"))
            {
                if (!Path.GetFileName(old).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(old); } catch { /* 被占用就留着 */ }
                }
            }

            File.Copy(path, Path.Combine(InstDir, fileName), true);
            _instTarget.Icon = fileName;
            SaveInstTarget();
            LoadInstIcon();
            RefreshInstances();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("设置图标失败：\n" + ex.Message);
        }
    }

    private void InstResetIcon_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null) return;

        try
        {
            foreach (var old in Directory.GetFiles(InstDir, "icon.*"))
            {
                try { File.Delete(old); } catch { /* 被占用就留着 */ }
            }
        }
        catch
        {
            // 目录不存在等情况忽略
        }

        _instTarget.Icon = null;
        SaveInstTarget();
        LoadInstIcon();
        RefreshInstances();
    }

    // ===== 预设 / 隔离 =====

    private void BuildInstPresetCombo()
    {
        var inst = _instTarget;
        if (inst == null) return;

        var options = new List<PresetOption>
        {
            new() { Display = "跟随全局设置", MemoryMB = 0, Value = null },
            new() { Display = "低配 · 2048 MB", MemoryMB = 2048, Value = "low" },
            new() { Display = "标准 · 4096 MB", MemoryMB = 4096, Value = "normal" },
            new() { Display = "高配 · 8192 MB", MemoryMB = 8192, Value = "high" }
        };

        var index = options.FindIndex(o =>
            string.Equals(o.Value ?? "", inst.Preset ?? "", StringComparison.OrdinalIgnoreCase));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstPresetCombo.ItemsSource = options;
            InstPresetCombo.SelectedIndex = index < 0 ? 0 : index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstPresetCombo.SelectedItem is not PresetOption option) return;

        _instTarget.Preset = option.Value;
        _instTarget.MemoryMB = option.MemoryMB;
        SaveInstTarget();
        SelectInstMemory(option.MemoryMB);
    }

    private void InstIsolation_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        _instTarget.Isolation = InstIsolationToggle.IsOn;
        SaveInstTarget();

        // 隔离开关会换掉整个游戏目录，列表要跟着重扫
        RefreshInstMods();
        RefreshInstPacks();
        RefreshInstWorlds();
        RefreshInstSchematics();
        RefreshInstQuickPlay();
    }

    // ===== Java / 内存 / 窗口 / 快速游玩 =====

    private void BuildInstJavaCombo()
    {
        if (_instTarget == null) return;
        if (_javaList.Count == 0) _javaList = JavaDetector.DetectAll();

        var options = new List<JavaOption>
        {
            new() { Display = "自动（按版本要求选择）", Path = "" }
        };
        options.AddRange(_javaList.Select(j => new JavaOption
        {
            Display = $"{j.Display} · {j.Path}",
            Path = j.Path
        }));

        // 存过但这台机器检测不到的 Java 也要显示，否则用户以为设置丢了
        var saved = _instTarget.JavaPath ?? "";
        if (saved.Length > 0 && !options.Any(o => o.Path.Equals(saved, StringComparison.OrdinalIgnoreCase)))
            options.Add(new JavaOption { Display = "已指定（未检测到）：" + saved, Path = saved });

        var index = Math.Max(0, options.FindIndex(o =>
            o.Path.Equals(saved, StringComparison.OrdinalIgnoreCase)));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstJavaCombo.ItemsSource = options;
            InstJavaCombo.SelectedIndex = index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstJava_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstJavaCombo.SelectedItem is not JavaOption option) return;

        _instTarget.JavaPath = option.Path.Length == 0 ? null : option.Path;
        SaveInstTarget();
    }

    private void BuildInstMemoryCombo()
    {
        if (_instTarget == null) return;

        var options = new List<MemoryOption> { new() { Display = "自动（跟随全局设置）", MB = 0 } };
        foreach (var mb in new[] { 1024, 2048, 3072, 4096, 6144, 8192, 12288, 16384 })
            options.Add(new MemoryOption { Display = $"{mb} MB", MB = mb });

        // 存档里是自定义值时补一项，否则下拉框会错位选中别的档位
        if (_instTarget.MemoryMB > 0 && options.All(o => o.MB != _instTarget.MemoryMB))
            options.Add(new MemoryOption { Display = $"{_instTarget.MemoryMB} MB", MB = _instTarget.MemoryMB });

        options.Add(new MemoryOption { Display = "自定义…", MB = -1 });

        var index = Math.Max(0, options.FindIndex(o => o.MB == _instTarget.MemoryMB));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstMemoryCombo.ItemsSource = options;
            InstMemoryCombo.SelectedIndex = index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void SelectInstMemory(int memoryMB)
    {
        if (InstMemoryCombo.ItemsSource is not List<MemoryOption> options) return;

        var index = options.FindIndex(o => o.MB == memoryMB);
        if (index < 0) return;

        var wasReady = _instUiReady;
        _instUiReady = false;
        try { InstMemoryCombo.SelectedIndex = index; }
        finally { _instUiReady = wasReady; }
    }

    private async void InstMemory_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstMemoryCombo.SelectedItem is not MemoryOption option) return;

        // 选「自定义…」：弹输入框，确定后保存；取消就恢复原来的选中项
        if (option.MB < 0)
        {
            var current = _instTarget.MemoryMB > 0 ? _instTarget.MemoryMB : 4096;
            var value = await PromptMemoryMBAsync(current);

            if (_instTarget == null) return;

            if (value == null)
            {
                BuildInstMemoryCombo();
                return;
            }

            _instTarget.MemoryMB = value.Value;
            ClearInstPreset();
            SaveInstTarget();
            BuildInstMemoryCombo();
            return;
        }

        _instTarget.MemoryMB = option.MB;
        ClearInstPreset();
        SaveInstTarget();
    }

    /// <summary>手动改过内存就不再算「预设」，下拉回到「跟随全局设置」</summary>
    private void ClearInstPreset()
    {
        if (_instTarget == null || _instTarget.Preset == null) return;

        _instTarget.Preset = null;
        var preset = InstPresetCombo.ItemsSource as List<PresetOption>;
        var index = preset?.FindIndex(o => string.IsNullOrEmpty(o.Value)) ?? -1;
        if (index >= 0)
        {
            var wasReady = _instUiReady;
            _instUiReady = false;
            try { InstPresetCombo.SelectedIndex = index; }
            finally { _instUiReady = wasReady; }
        }
    }

    /// <summary>弹输入框让用户填自定义内存，返回 null 表示取消或非法</summary>
    private async Task<int?> PromptMemoryMBAsync(int current)
    {
        var box = new TextBox
        {
            Text = current.ToString(),
            Header = "内存（MB）",
            PlaceholderText = "例如 6144"
        };

        var dialog = new ContentDialog
        {
            Title = "自定义游戏内存",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        if (!int.TryParse(box.Text.Trim(), out var mb) || mb < 512 || mb > 65536)
        {
            await ShowMessageAsync("请输入 512 ~ 65536 之间的整数（MB）。");
            return null;
        }

        return mb;
    }

    private void BuildInstWindowTypeCombo()
    {
        if (_instTarget == null) return;

        var options = new List<WindowTypeOption>
        {
            new() { Display = "窗口", Value = "window" },
            new() { Display = "全屏", Value = "fullscreen" }
        };

        var index = options.FindIndex(o =>
            string.Equals(o.Value, _instTarget.WindowType, StringComparison.OrdinalIgnoreCase));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstWindowTypeCombo.ItemsSource = options;
            InstWindowTypeCombo.SelectedIndex = index < 0 ? 0 : index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstWindowType_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstWindowTypeCombo.SelectedItem is not WindowTypeOption option) return;

        _instTarget.WindowType = option.Value;
        SaveInstTarget();
    }

    private void BuildInstPriorityCombo()
    {
        if (_instTarget == null) return;

        var options = new List<WindowTypeOption>
        {
            new() { Display = "低", Value = "low" },
            new() { Display = "低于正常", Value = "below" },
            new() { Display = "正常", Value = "normal" },
            new() { Display = "高于正常", Value = "above" },
            new() { Display = "高", Value = "high" }
        };

        var index = options.FindIndex(o =>
            string.Equals(o.Value, _instTarget.ProcessPriority, StringComparison.OrdinalIgnoreCase));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstPriorityCombo.ItemsSource = options;
            InstPriorityCombo.SelectedIndex = index < 0 ? 2 : index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstPriority_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstPriorityCombo.SelectedItem is not WindowTypeOption option) return;

        _instTarget.ProcessPriority = option.Value;
        SaveInstTarget();
    }

    private void BuildInstLauncherVisibilityCombo()
    {
        if (_instTarget == null) return;

        var options = new List<WindowTypeOption>
        {
            new() { Display = "保持启动器可见", Value = "keep" },
            new() { Display = "最小化启动器", Value = "minimize" }
        };

        var index = options.FindIndex(o =>
            string.Equals(o.Value, _instTarget.LauncherVisibility, StringComparison.OrdinalIgnoreCase));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstLauncherVisibilityCombo.ItemsSource = options;
            InstLauncherVisibilityCombo.SelectedIndex = index < 0 ? 0 : index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstLauncherVisibility_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstLauncherVisibilityCombo.SelectedItem is not WindowTypeOption option) return;

        _instTarget.LauncherVisibility = option.Value;
        SaveInstTarget();
    }

    private void InstGameDir_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        var text = (InstGameDirBox.Text ?? "").Trim();
        _instTarget.GameDirOverride = text.Length == 0 ? null : text;
        SaveInstTarget();
    }

    private void InstBrowseGameDir_Click(object sender, RoutedEventArgs e)
    {
        var path = PickerHelper.PickFolderWin32(Hwnd, "选择游戏运行路径");
        if (string.IsNullOrWhiteSpace(path)) return;

        InstGameDirBox.Text = path;
    }

    /// <summary>点「高级选项」标题行展开 / 收起</summary>
    private void InstAdvancedHeader_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        var show = InstAdvancedPanel.Visibility != Visibility.Visible;
        InstAdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InstAdvancedChevron.Glyph = show ? "\uE70E" : "\uE70D";
    }

    private void InstJvmArgs_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        _instTarget.JvmArgs = InstJvmArgsBox.Text ?? "";
        SaveInstTarget();
    }

    private void InstEnvVars_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        _instTarget.EnvironmentVariables = InstEnvVarsBox.Text ?? "";
        SaveInstTarget();
    }

    private void InstAutoLanguage_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        // 开关是「不自动切换」，取反存回
        _instTarget.AutoSwitchLanguage = !InstAutoLanguageToggle.IsOn;
        SaveInstTarget();
    }

    private void BuildInstCheckIntegrityCombo()
    {
        if (_instTarget == null) return;

        var options = new List<WindowTypeOption>
        {
            new() { Display = "跟随全局设置", Value = "" },
            new() { Display = "开", Value = "on" },
            new() { Display = "关", Value = "off" }
        };

        var current = _instTarget.CheckFileIntegrity;
        var value = current == null ? "" : (current.Value ? "on" : "off");
        var index = Math.Max(0, options.FindIndex(o => o.Value == value));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstCheckIntegrityCombo.ItemsSource = options;
            InstCheckIntegrityCombo.SelectedIndex = index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstUseJavaExe_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        _instTarget.UseJavaExe = InstUseJavaExeToggle.IsOn;
        SaveInstTarget();
    }

    private void InstSkipJavaCheck_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;

        _instTarget.SkipJavaCheck = InstSkipJavaCheckToggle.IsOn;
        SaveInstTarget();
    }

    private void InstCheckIntegrity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstCheckIntegrityCombo.SelectedItem is not WindowTypeOption option) return;

        _instTarget.CheckFileIntegrity = option.Value switch
        {
            "on" => true,
            "off" => false,
            _ => null
        };
        SaveInstTarget();
    }

    /// <summary>快速游玩下拉：关闭 + 当前游戏目录里的单人存档</summary>
    private void RefreshInstQuickPlay()
    {
        if (_instTarget == null) return;

        var options = new List<QuickPlayOption> { new() { Display = "关闭", Value = "" } };

        var saves = Path.Combine(InstGameDir, "saves");
        if (Directory.Exists(saves))
        {
            foreach (var dir in Directory.GetDirectories(saves).OrderBy(x => x))
                options.Add(new QuickPlayOption { Display = Path.GetFileName(dir), Value = Path.GetFileName(dir) });
        }

        var current = _instTarget.QuickPlayTarget ?? "";
        if (current.Length > 0 && options.All(o => !o.Value.Equals(current, StringComparison.OrdinalIgnoreCase)))
            options.Add(new QuickPlayOption { Display = current + "（已不在存档列表）", Value = current });

        var index = Math.Max(0, options.FindIndex(o =>
            o.Value.Equals(current, StringComparison.OrdinalIgnoreCase)));

        var wasReady = _instUiReady;
        _instUiReady = false;
        try
        {
            InstQuickPlayCombo.ItemsSource = options;
            InstQuickPlayCombo.SelectedIndex = index;
        }
        finally
        {
            _instUiReady = wasReady;
        }
    }

    private void InstQuickPlay_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_instUiReady || _instTarget == null) return;
        if (InstQuickPlayCombo.SelectedItem is not QuickPlayOption option) return;

        _instTarget.QuickPlayTarget = option.Value;
        SaveInstTarget();
    }

    // ===== 模组加载器 =====

    /// <summary>加载器 tag → 显示名（原版/空返回「原版」）</summary>
    private static string InstLoaderName(string tag) =>
        string.IsNullOrWhiteSpace(tag) ? "原版" : ModLoaderInstaller.DisplayName(tag);

    /// <summary>已装别的加载器时，未装加载器行的冲突说明</summary>
    private static string InstLoaderConflictText(string installedTag) =>
        $"与 {InstLoaderName(installedTag)} 不兼容";

    /// <summary>重建「模组加载器」页：Minecraft 原版 + 主加载器 + OptiFine，每行带安装 / 删除 / 更新</summary>
    private void RefreshInstLoaders()
    {
        var inst = _instTarget;
        if (inst == null) return;

        InstLoaderHost.Children.Clear();
        ClearInstLoaderBusy();

        var mc = inst.McVersion;
        var current = inst.Loader ?? "";

        // 1) Minecraft：基础版本，只展示，不能删
        InstLoaderHost.Children.Add(BuildInstLoaderRow(
            iconKey: "", name: "Minecraft",
            status: string.IsNullOrWhiteSpace(mc) ? "未记录版本" : mc,
            action: null));

        // 2) Forge / NeoForge
        InstLoaderHost.Children.Add(BuildInstMainLoaderRow("forge", "Forge", mc, current, inst));
        InstLoaderHost.Children.Add(BuildInstMainLoaderRow("neoforge", "NeoForge", mc, current, inst));

        // 3) OptiFine（Forge 的模组）
        InstLoaderHost.Children.Add(BuildInstOptiFineRow(inst, current));

        // 4) Fabric / Quilt
        InstLoaderHost.Children.Add(BuildInstMainLoaderRow("fabric", "Fabric", mc, current, inst));
        InstLoaderHost.Children.Add(BuildInstMainLoaderRow("quilt", "Quilt", mc, current, inst));
    }

    /// <summary>一个主加载器行：已装 → 更新/删除；别的加载器已装 → 不兼容；原版 → 安装</summary>
    private FrameworkElement BuildInstMainLoaderRow(string tag, string name, string mc,
        string current, Instance inst)
    {
        var installed = string.Equals(current, tag, StringComparison.OrdinalIgnoreCase);
        var competing = !installed && current.Length > 0;

        string status;
        FrameworkElement? action;

        if (installed)
        {
            status = string.IsNullOrWhiteSpace(inst.LoaderVersion) ? "已安装" : inst.LoaderVersion;
            action = BuildInstLoaderActions(
                ("更新", () => _ = UpdateInstLoaderAsync(tag)),
                ("删除", () => _ = RemoveInstLoaderAsync(tag)));
        }
        else if (competing)
        {
            status = InstLoaderConflictText(current);
            action = null;
        }
        else
        {
            status = string.IsNullOrWhiteSpace(mc) ? "无法安装（缺少 Minecraft 版本）" : "未安装";
            action = BuildInstLoaderActions(("安装", () => _ = InstallInstLoaderAsync(tag)));
        }

        return BuildInstLoaderRow(tag, name, status, action);
    }

    /// <summary>OptiFine 行：只有 Forge 能装（作为 mods 里的模组）</summary>
    private FrameworkElement BuildInstOptiFineRow(Instance inst, string current)
    {
        var file = FindInstOptiFine();

        string status;
        FrameworkElement? action;

        if (string.Equals(current, "forge", StringComparison.OrdinalIgnoreCase))
        {
            if (file != null)
            {
                var fileName = Path.GetFileName(file);
                status = fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                    ? fileName + "（已禁用）"
                    : fileName;
                action = BuildInstLoaderActions(
                    ("更新", () => _ = UpdateInstOptiFineAsync()),
                    ("删除", () => _ = RemoveInstOptiFineAsync()));
            }
            else
            {
                status = "未安装";
                action = BuildInstLoaderActions(("安装", () => _ = InstallInstOptiFineAsync()));
            }
        }
        else
        {
            status = current.Length == 0
                ? "需要先安装 Forge"
                : $"与 {InstLoaderName(current)} 不兼容（需 Forge）";
            action = null;
        }

        return BuildInstLoaderRow("optifine", "OptiFine", status, action);
    }

    /// <summary>一行：方块图标 + 名称 + 状态 + 右侧操作按钮</summary>
    private FrameworkElement BuildInstLoaderRow(string iconKey, string name, string status,
        FrameworkElement? action)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(2, 8, 2, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = LoaderIcon.Create(iconKey, null, 26);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);

        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 14,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });
        texts.Children.Add(new TextBlock
        {
            Text = status,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        if (action != null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(action, 2);
            grid.Children.Add(action);
        }

        return grid;
    }

    private StackPanel BuildInstLoaderActions(params (string Text, Action OnClick)[] buttons)
    {
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        foreach (var (text, onClick) in buttons)
            actions.Children.Add(InstLoaderTextButton(text, onClick));

        return actions;
    }

    private Button InstLoaderTextButton(string text, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 4, 12, 4),
            FontSize = 12,
            CornerRadius = new CornerRadius(8)
        };

        if (Application.Current.Resources.TryGetValue("GhostButton", out var style) && style is Style s)
            button.Style = s;

        button.Click += (_, _) => onClick();
        return button;
    }

    private void SetInstLoaderBusy(string text)
    {
        InstLoaderProgressPanel.Visibility = Visibility.Visible;
        InstLoaderStatus.Text = text;
        InstLoaderProgress.Visibility = Visibility.Collapsed;
        InstLoaderProgress.Value = 0;
    }

    private void SetInstLoaderBusy(string text, double percent)
    {
        InstLoaderProgressPanel.Visibility = Visibility.Visible;
        InstLoaderStatus.Text = text;
        InstLoaderProgress.Visibility = Visibility.Visible;
        InstLoaderProgress.Value = percent;
    }

    private void ClearInstLoaderBusy()
    {
        InstLoaderProgressPanel.Visibility = Visibility.Collapsed;
        InstLoaderStatus.Text = "";
        InstLoaderProgress.Value = 0;
    }

    /// <summary>装 Forge / NeoForge 用的 Java：实例指定优先，其次全局，最后自动挑</summary>
    private string ResolveInstJavaPath()
    {
        var inst = _instTarget;
        if (inst != null && !string.IsNullOrWhiteSpace(inst.JavaPath) && File.Exists(inst.JavaPath))
            return inst.JavaPath;

        if (_java != null && File.Exists(_java.Path)) return _java.Path;

        if (_javaList.Count == 0) _javaList = JavaDetector.DetectAll();
        return JavaDetector.GetDefault(_javaList)?.Path ?? "";
    }

    /// <summary>在实例 mods 里找 OptiFine 的 jar（含已禁用）</summary>
    private string? FindInstOptiFine()
    {
        var inst = _instTarget;
        if (inst == null) return null;
        var mods = _instanceManager.GetModsDir(inst.Name);
        if (!Directory.Exists(mods)) return null;

        return Directory.GetFiles(mods, "*OptiFine*.jar*", SearchOption.TopDirectoryOnly)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private async Task InstallInstLoaderAsync(string tag)
    {
        var inst = _instTarget;
        if (inst == null) return;

        var mc = inst.McVersion;
        if (string.IsNullOrWhiteSpace(mc))
        {
            await ShowMessageAsync("这个实例没有记录 Minecraft 版本，无法安装加载器。");
            return;
        }

        var javaPath = "";
        if (tag is "forge" or "neoforge")
        {
            javaPath = ResolveInstJavaPath();
            if (string.IsNullOrWhiteSpace(javaPath))
            {
                await ShowMessageAsync("安装 Forge / NeoForge 需要 Java。请先在设置页选择 Java，再回来安装。");
                return;
            }
        }

        List<LoaderVersionItem> versions;
        try
        {
            SetInstLoaderBusy($"正在获取 {ModLoaderInstaller.DisplayName(tag)} 版本…");
            versions = await _loaderInstaller.GetLoaderVersionsAsync(tag, mc);
        }
        catch (Exception ex)
        {
            ClearInstLoaderBusy();
            await ShowMessageAsync($"获取 {ModLoaderInstaller.DisplayName(tag)} 版本失败：\n{ex.Message}");
            return;
        }

        ClearInstLoaderBusy();

        if (versions.Count == 0)
        {
            await ShowMessageAsync($"Minecraft {mc} 没有可用的 {ModLoaderInstaller.DisplayName(tag)} 版本。");
            return;
        }

        var choice = await PickInstLoaderVersionAsync(tag, mc, versions);
        if (choice == null) return;

        await RunInstLoaderInstallAsync(tag, mc, choice.Version, javaPath);
    }

    private async Task UpdateInstLoaderAsync(string tag)
    {
        var inst = _instTarget;
        if (inst == null) return;

        var mc = inst.McVersion;
        if (string.IsNullOrWhiteSpace(mc)) return;

        var javaPath = "";
        if (tag is "forge" or "neoforge")
        {
            javaPath = ResolveInstJavaPath();
            if (string.IsNullOrWhiteSpace(javaPath))
            {
                await ShowMessageAsync("更新 Forge / NeoForge 需要 Java。请先在设置页选择 Java。");
                return;
            }
        }

        try
        {
            SetInstLoaderBusy($"正在获取 {ModLoaderInstaller.DisplayName(tag)} 最新版本…");
            var versions = await _loaderInstaller.GetLoaderVersionsAsync(tag, mc);
            ClearInstLoaderBusy();

            if (versions.Count == 0)
            {
                await ShowMessageAsync($"Minecraft {mc} 没有可用的 {ModLoaderInstaller.DisplayName(tag)} 版本。");
                return;
            }

            var latest = versions[0];
            if (string.Equals(latest.Version, inst.LoaderVersion, StringComparison.OrdinalIgnoreCase))
            {
                await ShowMessageAsync($"{ModLoaderInstaller.DisplayName(tag)} 已是最新版本 {latest.Version}。");
                return;
            }

            await RunInstLoaderInstallAsync(tag, mc, latest.Version, javaPath);
        }
        catch (Exception ex)
        {
            ClearInstLoaderBusy();
            await ShowMessageAsync("获取加载器版本失败：\n" + ex.Message);
        }
    }

    private async Task RunInstLoaderInstallAsync(string tag, string mc, string loaderVersion, string javaPath)
    {
        var inst = _instTarget;
        if (inst == null) return;

        var name = ModLoaderInstaller.DisplayName(tag);
        var log = new Progress<string>(Log);
        var progress = new Progress<double>(p =>
        {
            InstLoaderProgress.Value = p;
            InstLoaderStatus.Text = $"正在安装 {name} {loaderVersion}… {p:F0}%";
        });

        SetInstLoaderBusy($"正在安装 {name} {loaderVersion}…", 0);

        try
        {
            var versionId = await Task.Run(() =>
                _loaderInstaller.InstallAsync(tag, mc, loaderVersion, javaPath, log, progress));

            inst.Loader = tag;
            inst.LoaderVersion = loaderVersion;
            inst.VersionId = versionId;
            SaveInstTarget();

            Log($"{inst.Name} 的加载器已设为 {name} {loaderVersion}（版本 id：{versionId}）");
            await ShowMessageAsync($"{name} {loaderVersion} 安装完成，实例可以启动了。");
        }
        catch (Exception ex)
        {
            Log($"安装 {name} 失败：{ex.Message}");
            await ShowMessageAsync($"安装 {name} 失败：\n{ex.Message}");
        }
        finally
        {
            ClearInstLoaderBusy();
            RefreshInstManage();
            RefreshInstances();
        }
    }

    private async Task RemoveInstLoaderAsync(string tag)
    {
        var inst = _instTarget;
        if (inst == null || !string.Equals(inst.Loader, tag, StringComparison.OrdinalIgnoreCase)) return;

        var name = ModLoaderInstaller.DisplayName(tag);
        var ok = await ConfirmAsync("删除加载器",
            $"确定删除 {name} {inst.LoaderVersion}？\n实例会回到原版 Minecraft {inst.McVersion}，已装的模组不受影响。",
            "删除");
        if (!ok) return;

        inst.Loader = "";
        inst.LoaderVersion = "";
        inst.VersionId = inst.McVersion;
        SaveInstTarget();

        Log($"{inst.Name} 已删除加载器，回到原版 Minecraft {inst.McVersion}");
        RefreshInstManage();
        RefreshInstances();
    }

    private async Task<LoaderVersionItem?> PickInstLoaderVersionAsync(string tag, string mc,
        List<LoaderVersionItem> versions)
    {
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        foreach (var v in versions)
            combo.Items.Add(new ComboBoxItem { Content = v.Display, Tag = v });

        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(new TextBlock
        {
            Text = $"为 Minecraft {mc} 选择一个 {ModLoaderInstaller.DisplayName(tag)} 版本：",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(combo);

        var dlg = new ContentDialog
        {
            Title = "安装 " + ModLoaderInstaller.DisplayName(tag),
            Content = panel,
            PrimaryButtonText = "安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        return (combo.SelectedItem as ComboBoxItem)?.Tag as LoaderVersionItem;
    }

    // ===== OptiFine（以 Forge 模组形式装进 mods） =====

    private async Task InstallInstOptiFineAsync()
    {
        var inst = _instTarget;
        if (inst == null || !string.Equals(inst.Loader, "forge", StringComparison.OrdinalIgnoreCase)) return;

        var mc = inst.McVersion;
        if (string.IsNullOrWhiteSpace(mc)) return;

        List<OptiFineVersion> versions;
        try
        {
            SetInstLoaderBusy("正在获取 OptiFine 版本…");
            versions = await _optiFine.GetVersionsAsync(mc);
        }
        catch (Exception ex)
        {
            ClearInstLoaderBusy();
            await ShowMessageAsync("获取 OptiFine 版本失败：\n" + ex.Message);
            return;
        }

        ClearInstLoaderBusy();

        if (versions.Count == 0)
        {
            await ShowMessageAsync($"Minecraft {mc} 没有可用的 OptiFine。");
            return;
        }

        var choice = await PickInstOptiFineVersionAsync(mc, versions);
        if (choice == null) return;

        await RunInstOptiFineInstallAsync(choice);
    }

    private async Task UpdateInstOptiFineAsync()
    {
        var inst = _instTarget;
        if (inst == null) return;

        var mc = inst.McVersion;
        List<OptiFineVersion> versions;
        try
        {
            SetInstLoaderBusy("正在获取 OptiFine 最新版本…");
            versions = await _optiFine.GetVersionsAsync(mc);
        }
        catch (Exception ex)
        {
            ClearInstLoaderBusy();
            await ShowMessageAsync("获取 OptiFine 版本失败：\n" + ex.Message);
            return;
        }

        ClearInstLoaderBusy();

        if (versions.Count == 0)
        {
            await ShowMessageAsync($"Minecraft {mc} 没有可用的 OptiFine。");
            return;
        }

        var latest = versions.FirstOrDefault(v => !v.IsPreview) ?? versions[0];
        var old = FindInstOptiFine();
        if (old != null && Path.GetFileName(old).Contains(latest.FileName, StringComparison.OrdinalIgnoreCase))
        {
            await ShowMessageAsync($"OptiFine 已是最新版本（{latest.Type}_{latest.Patch}）。");
            return;
        }

        if (old != null)
        {
            try { File.Delete(old); } catch { /* 被游戏占用时下次再说 */ }
        }

        await RunInstOptiFineInstallAsync(latest);
    }

    private async Task RunInstOptiFineInstallAsync(OptiFineVersion v)
    {
        var inst = _instTarget;
        if (inst == null) return;

        var modsDir = _instanceManager.GetModsDir(inst.Name);
        var log = new Progress<string>(Log);
        var progress = new Progress<double>(p =>
        {
            InstLoaderProgress.Value = p;
            InstLoaderStatus.Text = $"正在下载 OptiFine {v.Type}_{v.Patch}… {p:F0}%";
        });

        SetInstLoaderBusy($"正在下载 OptiFine {v.Type}_{v.Patch}…", 0);

        try
        {
            var dest = await Task.Run(() => _optiFine.InstallToModsAsync(v, modsDir, progress, log));
            Log($"OptiFine {v.Type}_{v.Patch} 已装进 mods：{Path.GetFileName(dest)}");
            await ShowMessageAsync($"OptiFine {v.Type}_{v.Patch} 已装进 mods。");
        }
        catch (Exception ex)
        {
            Log("下载 OptiFine 失败：" + ex.Message);
            await ShowMessageAsync("下载 OptiFine 失败：\n" + ex.Message);
        }
        finally
        {
            ClearInstLoaderBusy();
            RefreshInstLoaders();
            RefreshInstMods();
        }
    }

    private async Task RemoveInstOptiFineAsync()
    {
        var file = FindInstOptiFine();
        if (file == null) return;

        var name = Path.GetFileName(file);
        var ok = await ConfirmAsync("删除 OptiFine", $"确定从 mods 删除「{name}」？", "删除");
        if (!ok) return;

        try
        {
            File.Delete(file);
            Log("已删除 OptiFine：" + name);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("删除 OptiFine 失败：\n" + ex.Message);
            return;
        }

        RefreshInstLoaders();
        RefreshInstMods();
    }

    private async Task<OptiFineVersion?> PickInstOptiFineVersionAsync(string mc,
        List<OptiFineVersion> versions)
    {
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        foreach (var v in versions)
            combo.Items.Add(new ComboBoxItem
            {
                Content = $"{v.Type}_{v.Patch}" + (v.IsPreview ? "（预览）" : ""),
                Tag = v
            });

        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(new TextBlock
        {
            Text = $"为 Minecraft {mc} 选择一个 OptiFine 版本：",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(combo);

        var dlg = new ContentDialog
        {
            Title = "安装 OptiFine",
            Content = panel,
            PrimaryButtonText = "安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        return (combo.SelectedItem as ComboBoxItem)?.Tag as OptiFineVersion;
    }

    // ===== 模组 =====

    private List<ModMetaInfo> _instModAll = new();
    private string _instModSearch = "";
    private bool _instModMultiSelect;
    private bool _instModChecking;
    private readonly HashSet<string> _instModSelected = new(StringComparer.OrdinalIgnoreCase);

    private void RefreshInstMods()
    {
        var inst = _instTarget;
        if (inst == null) return;

        // 原版实例没有加载器：明确提示，且下面下载 / 检查更新会被拦下
        InstModNoLoaderHint.Visibility = string.IsNullOrWhiteSpace(inst.Loader)
            ? Visibility.Visible
            : Visibility.Collapsed;

        var dir = _instanceManager.GetModsDir(inst.Name);
        var metas = new List<ModMetaInfo>();

        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir, "*.jar", SearchOption.TopDirectoryOnly))
                metas.Add(ModMetaReader.Read(f));
            foreach (var f in Directory.GetFiles(dir, "*.jar.disabled", SearchOption.TopDirectoryOnly))
                metas.Add(ModMetaReader.Read(f));
        }

        _instModAll = metas.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _instModSelected.Clear();
        RenderInstMods();
    }

    private void RenderInstMods()
    {
        InstModHost.Children.Clear();

        var query = (_instModSearch ?? "").Trim();
        var list = string.IsNullOrEmpty(query)
            ? _instModAll
            : _instModAll.Where(m =>
                ContainsText(m.Name, query) || ContainsText(m.FileName, query) || ContainsText(m.ModId, query))
                .ToList();

        UpdateInstModCounts(list.Count);

        if (list.Count == 0)
        {
            InstModHost.Children.Add(new TextBlock
            {
                Text = _instModAll.Count == 0 ? "还没有模组，点上面的「添加模组」导入。" : "没有匹配的模组。",
                FontSize = 13,
                Margin = new Thickness(8, 16, 8, 16),
                Foreground = ThemeBrush("TextSecondaryBrush")
            });
        }
        else
        {
            foreach (var meta in list)
                InstModHost.Children.Add(BuildInstModRow(meta));
        }

        UpdateInstModsBulkBar();
    }

    private void UpdateInstModCounts(int shown)
    {
        var enabled = _instModAll.Count(m => m.Enabled);
        InstModCountText.Text = shown == _instModAll.Count
            ? $"共 {_instModAll.Count} 个（{enabled} 个启用）"
            : $"共 {_instModAll.Count} 个（{enabled} 个启用），匹配 {shown} 个";
    }

    private static bool ContainsText(string? text, string query) =>
        text != null && text.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>一行模组：图标 + 名称/版本/文件名 + 打开位置 / 信息 / 启用开关</summary>
    private FrameworkElement BuildInstModRow(ModMetaInfo meta)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 6, 8, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 0 多选
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 1 图标
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });               // 2 信息
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 3 打开位置
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 4 信息
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 5 检查更新
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 6 删除
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 7 开关

        if (_instModMultiSelect)
        {
            var check = new CheckBox
            {
                IsChecked = _instModSelected.Contains(meta.FileName),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            check.Checked += (_, _) => { _instModSelected.Add(meta.FileName); UpdateInstModsBulkBar(); };
            check.Unchecked += (_, _) => { _instModSelected.Remove(meta.FileName); UpdateInstModsBulkBar(); };
            Grid.SetColumn(check, 0);
            row.Children.Add(check);
        }

        var icon = BuildInstModIcon(meta, 40);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 1);
        row.Children.Add(icon);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };

        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.Children.Add(new TextBlock
        {
            Text = meta.Name,
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });

        if (!string.IsNullOrWhiteSpace(meta.Version))
        {
            title.Children.Add(new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(0x24, 0x52, 0xC9, 0x7F)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = meta.Version,
                    FontSize = 11,
                    Foreground = ThemeBrush("TextSecondaryBrush")
                }
            });
        }

        info.Children.Add(title);
        info.Children.Add(new TextBlock
        {
            Text = meta.FileName,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });

        if (!string.IsNullOrWhiteSpace(meta.UpdateStatus))
        {
            info.Children.Add(new TextBlock
            {
                Text = meta.UpdateStatus,
                FontSize = 11.5,
                Foreground = meta.UpdateAvailable
                    ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x3F, 0xB9, 0x6C))
                    : ThemeBrush("TextPrimaryBrush")
            });
        }

        // 正在检查的模组：行内显示一条不确定进度条
        if (meta.UpdateStatus == "检查中…")
        {
            info.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 2,
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch
            });
        }

        Grid.SetColumn(info, 2);
        row.Children.Add(info);

        var openButton = AccountActionButton("\uE838", "打开文件位置", () => InstOpenModLocation(meta));
        Grid.SetColumn(openButton, 3);
        row.Children.Add(openButton);

        var infoButton = AccountActionButton("\uE946", "查看模组信息", () => _ = ShowInstModInfoAsync(meta));
        Grid.SetColumn(infoButton, 4);
        row.Children.Add(infoButton);

        var updateButton = AccountActionButton("\uE895", "检查更新", () => _ = CheckInstModUpdateAsync(meta));
        Grid.SetColumn(updateButton, 5);
        row.Children.Add(updateButton);

        var deleteButton = AccountActionButton("\uE74D", "删除模组", () => _ = RemoveInstModAsync(meta));
        Grid.SetColumn(deleteButton, 6);
        row.Children.Add(deleteButton);

        var toggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var initializing = true;
        toggle.Toggled += (_, _) => { if (initializing) return; InstSetModEnabled(meta, toggle.IsOn); };
        toggle.IsOn = meta.Enabled;
        initializing = false;
        Grid.SetColumn(toggle, 7);
        row.Children.Add(toggle);

        return new Border
        {
            BorderBrush = ThemeBrush("SeparatorBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        };
    }

    private FrameworkElement BuildInstModIcon(ModMetaInfo meta, double size)
    {
        var host = new Grid { Width = size, Height = size };

        // 圆形图标：椭圆 + 图片刷，直接裁成圆（比 Image + Clip 更省事，也不受布局时机影响）
        if (!string.IsNullOrWhiteSpace(meta.IconPath) && File.Exists(meta.IconPath))
        {
            try
            {
                host.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = new Microsoft.UI.Xaml.Media.ImageBrush
                    {
                        ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(meta.IconPath)),
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
                    }
                });
                return host;
            }
            catch
            {
                // 图标解不出来就用下面的首字兜底
            }
        }

        host.Children.Add(new Border
        {
            Background = ThemeBrush("SeparatorBrush"),
            CornerRadius = new CornerRadius(size / 2),
            Child = new TextBlock
            {
                Text = meta.Name.Length > 0 ? char.ToUpperInvariant(meta.Name[0]).ToString() : "?",
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrush("TextSecondaryBrush")
            }
        });

        return host;
    }

    private void InstSetModEnabled(ModMetaInfo meta, bool enabled)
    {
        if (meta.Enabled == enabled) return;

        try
        {
            var dir = Path.GetDirectoryName(meta.FilePath) ?? "";
            if (enabled)
            {
                var target = Path.Combine(dir, meta.FileName);
                File.Move(meta.FilePath, target, true);
                meta.FilePath = target;
                meta.Enabled = true;
            }
            else
            {
                var target = meta.FilePath + ".disabled";
                File.Move(meta.FilePath, target, true);
                meta.FilePath = target;
                meta.Enabled = false;
            }

            UpdateInstModCounts(_instModAll.Count);
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("切换启用状态失败：\n" + ex.Message);
            RefreshInstMods();
        }
    }

    /// <summary>原版实例不能装 / 更新模组：给提示并返回 false</summary>
    private bool RequireInstLoaderOrTip()
    {
        if (!string.IsNullOrWhiteSpace(_instTarget?.Loader)) return true;

        _ = ShowMessageAsync(
            "这个实例没有安装模组加载器（Forge / Fabric / NeoForge / Quilt），原版无法加载模组。\n\n"
            + "请先到「模组加载器」页安装一个，再回来管理模组。");
        return false;
    }

    private void InstOpenModLocation(ModMetaInfo meta) => OpenInstPath(meta.FilePath);

    private async Task ShowInstModInfoAsync(ModMetaInfo meta)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        head.Children.Add(BuildInstModIcon(meta, 48));

        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock
        {
            Text = meta.Name,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });
        AddInstModInfoLine(titles, "文件名：", meta.FileName);
        AddInstModInfoLine(titles, "版本：", meta.Version);
        AddInstModInfoLine(titles, "作者：", meta.Authors);
        head.Children.Add(titles);
        panel.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(meta.Description))
        {
            panel.Children.Add(new TextBlock
            {
                Text = meta.Description,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush("TextPrimaryBrush")
            });
        }

        var key = string.IsNullOrWhiteSpace(meta.ModId) ? meta.Name : meta.ModId;
        var links = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(0, 6, 0, 0)
        };

        // 点链接时才去定位项目详情页：弹窗立即出现，点开也不会落到搜索页
        AddInstModInfoResolveLink(links, "CurseForge",
            () => ResolveCurseForgeUrlAsync(meta),
            $"https://www.curseforge.com/minecraft/search?search={Uri.EscapeDataString(key)}");
        AddInstModInfoResolveLink(links, "Modrinth",
            () => ResolveModrinthUrlAsync(meta),
            $"https://modrinth.com/mods?q={Uri.EscapeDataString(key)}");
        AddInstModInfoLink(links, "官方页面",
            !string.IsNullOrWhiteSpace(meta.Homepage) ? meta.Homepage : meta.Sources);
        AddInstModInfoResolveLink(links, "MC 百科页面",
            () => ResolveMcModUrlAsync(meta),
            $"https://www.mcmod.cn/s?key={Uri.EscapeDataString(key)}");
        panel.Children.Add(links);

        // 内容进场动画：从下方 16px 滑入 + 淡入（ContentDialog 模板本身不带这个）
        var contentScroll = new ScrollViewer { Content = panel, MaxHeight = 460 };
        contentScroll.Transitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection
        {
            new Microsoft.UI.Xaml.Media.Animation.EntranceThemeTransition { FromVerticalOffset = 16 }
        };

        var dlg = new ContentDialog
        {
            Title = "模组信息",
            Content = contentScroll,
            CloseButtonText = "确定",
            XamlRoot = RootGrid.XamlRoot
        };

        try
        {
            await dlg.ShowAsync();
        }
        catch (Exception ex)
        {
            // 已经有一个 ContentDialog 开着时 WinUI 会拒绝再开，记录到日志而不是静默失败
            Log("打开模组信息失败：" + ex.Message);
        }
    }

    /// <summary>点击时才解析并打开详情页；解析失败就用兜底搜索页</summary>
    private HyperlinkButton AddInstModInfoResolveLink(Panel panel, string text,
                                                      Func<Task<string?>> resolve, string fallbackUrl)
    {
        var button = new HyperlinkButton
        {
            Content = text,
            Padding = new Thickness(0),
            FontSize = 12
        };
        button.Click += async (_, _) =>
        {
            var url = fallbackUrl;
            try
            {
                var resolved = await resolve();
                if (!string.IsNullOrWhiteSpace(resolved)) url = resolved;
            }
            catch
            {
                // 解析失败就用兜底地址
            }

            try { await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); }
            catch { /* 打不开浏览器时忽略 */ }
        };
        panel.Children.Add(button);
        return button;
    }

    /// <summary>
    /// 在多条搜索结果里挑标题和模组名最对得上的那条。
    /// 之前直接取第一条，CurseForge 搜 "sodium" 第一条未必是 Sodium，会跳到别的模组。
    /// </summary>
    private static SearchResultItem? PickBestMatch(IEnumerable<SearchResultItem> items, ModMetaInfo meta)
    {
        var names = new[] { meta.Name, meta.ModId }
            .Select(NormalizeModName)
            .Where(n => n.Length > 0)
            .ToHashSet();

        var list = items.ToList();

        // 1) 标题完全一致
        var exact = list.FirstOrDefault(i => names.Contains(NormalizeModName(i.Title)));
        if (exact != null) return exact;

        // 2) 标题包含模组名（或反过来）
        return list.FirstOrDefault(i =>
        {
            var title = NormalizeModName(i.Title);
            return title.Length > 0 && names.Any(n => title.Contains(n) || n.Contains(title));
        });
    }

    private static string NormalizeModName(string? name) =>
        new string((name ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    /// <summary>在 Modrinth 上找到该模组的 project slug；找不到返回 null</summary>
    private async Task<string?> ResolveModrinthSlugAsync(ModMetaInfo meta)
    {
        var query = string.IsNullOrWhiteSpace(meta.ModId) ? meta.Name : meta.ModId;
        if (string.IsNullOrWhiteSpace(query)) return null;

        try
        {
            var hits = await _modrinth.SearchAsync(query, "mod", 5);
            var best = PickBestMatch(hits, meta);
            var slug = string.IsNullOrWhiteSpace(best?.Slug) ? best?.Id : best.Slug;
            return string.IsNullOrWhiteSpace(slug) ? null : slug;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ResolveModrinthUrlAsync(ModMetaInfo meta)
    {
        var slug = await ResolveModrinthSlugAsync(meta);
        return string.IsNullOrWhiteSpace(slug) ? null : $"https://modrinth.com/mod/{slug}";
    }

    private async Task<string?> ResolveCurseForgeUrlAsync(ModMetaInfo meta)
    {
        // 配了 CurseForge API Key 就官方搜索、按标题精确匹配
        if (_curseforge.HasKey)
        {
            var query = string.IsNullOrWhiteSpace(meta.ModId) ? meta.Name : meta.ModId;
            if (!string.IsNullOrWhiteSpace(query))
            {
                try
                {
                    var hits = await _curseforge.SearchAsync(query, modpack: false, pageSize: 10);
                    var best = PickBestMatch(hits, meta);
                    if (!string.IsNullOrWhiteSpace(best?.Slug))
                        return $"https://www.curseforge.com/minecraft/mc-mods/{best.Slug}";
                }
                catch
                {
                    // 官方接口失败就退回下面的 Modrinth slug
                }
            }
        }

        // 没配 Key（或搜索失败）：借 Modrinth 的项目 slug 拼 CurseForge 详情页，两边 slug 基本一致
        var slug = await ResolveModrinthSlugAsync(meta);
        return string.IsNullOrWhiteSpace(slug)
            ? null
            : $"https://www.curseforge.com/minecraft/mc-mods/{slug}";
    }

    private static readonly System.Net.Http.HttpClient McModHttp = CreateMcModHttp();

    private static System.Net.Http.HttpClient CreateMcModHttp()
    {
        var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        return client;
    }

    /// <summary>
    /// 用模组名在 MC 百科搜一次，取第一个 class/{id}.html 作为详情页。
    /// 先用 jar 里的原名（英文基本都能命中），失败再退回中文名 / modId；都拿不到返回 null。
    /// </summary>
    private async Task<string?> ResolveMcModUrlAsync(ModMetaInfo meta)
    {
        var queries = new List<string>();
        void Add(string? q)
        {
            var value = (q ?? "").Trim();
            if (value.Length > 0 && !queries.Contains(value, StringComparer.OrdinalIgnoreCase))
                queries.Add(value);
        }

        Add(meta.Name);
        Add(ModChineseNames.ChineseOf(meta.ModId, meta.Name));
        Add(meta.ModId);

        foreach (var query in queries)
        {
            var result = await SearchMcModAsync(query);
            if (result != null) return result;
        }

        return null;
    }

    private async Task<string?> SearchMcModAsync(string query)
    {
        try
        {
            var url = "https://www.mcmod.cn/s?key=" + Uri.EscapeDataString(query);
            using var response = await McModHttp.GetAsync(url);
            if (!response.IsSuccessStatusCode) return null;

            var html = await response.Content.ReadAsStringAsync();
            var match = System.Text.RegularExpressions.Regex.Match(
                html, @"href=""https?://www\.mcmod\.cn/class/(\d+)\.html""");

            return match.Success ? $"https://www.mcmod.cn/class/{match.Groups[1].Value}.html" : null;
        }
        catch
        {
            return null;
        }
    }

    private void AddInstModInfoLine(StackPanel panel, string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        panel.Children.Add(new TextBlock
        {
            Text = label + value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });
    }

    private HyperlinkButton? AddInstModInfoLink(Panel panel, string text, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var button = new HyperlinkButton
            {
                Content = text,
                NavigateUri = new Uri(url),
                Padding = new Thickness(0),
                FontSize = 12
            };
            panel.Children.Add(button);
            return button;
        }
        catch
        {
            // url 不规范就跳过
            return null;
        }
    }

    // ===== 模组工具栏 =====

    private void InstModsRefresh_Click(object sender, RoutedEventArgs e) => RefreshInstMods();

    private void InstModsSearch_Click(object sender, RoutedEventArgs e)
    {
        if (InstModSearchBox.Visibility == Visibility.Visible)
        {
            InstModSearchBox.Visibility = Visibility.Collapsed;
            InstModSearchBox.Text = "";
            _instModSearch = "";
            RenderInstMods();
            return;
        }

        InstModSearchBox.Visibility = Visibility.Visible;
        InstModSearchBox.Focus(FocusState.Programmatic);
    }

    private void InstModSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _instModSearch = InstModSearchBox.Text ?? "";
        RenderInstMods();
    }

    private void InstAddMod_Click(object sender, RoutedEventArgs e) => InstImportMod_Click(sender, e);

    private void InstModsMultiSelect_Click(object sender, RoutedEventArgs e)
    {
        _instModMultiSelect = !_instModMultiSelect;
        if (!_instModMultiSelect) _instModSelected.Clear();
        RenderInstMods();
    }

    private void UpdateInstModsBulkBar()
    {
        InstModsBulkBar.Visibility = _instModMultiSelect ? Visibility.Visible : Visibility.Collapsed;
        InstModsMultiSelectLabel.Text = _instModMultiSelect ? "退出多选" : "多选";
        InstModsSelectedText.Text = $"已选 {_instModSelected.Count} 个";
    }

    private void InstModsBulkEnable_Click(object sender, RoutedEventArgs e) => SetSelectedInstMods(true);

    private void InstModsBulkDisable_Click(object sender, RoutedEventArgs e) => SetSelectedInstMods(false);

    private void SetSelectedInstMods(bool enabled)
    {
        var targets = _instModAll
            .Where(m => _instModSelected.Contains(m.FileName) && m.Enabled != enabled)
            .ToList();

        foreach (var meta in targets)
            InstSetModEnabled(meta, enabled);

        RenderInstMods();
    }

    private async void InstModsBulkDelete_Click(object sender, RoutedEventArgs e)
    {
        var targets = _instModAll.Where(m => _instModSelected.Contains(m.FileName)).ToList();
        if (targets.Count == 0)
        {
            await ShowMessageAsync("请先在列表里勾选要删除的模组。");
            return;
        }

        var preview = string.Join("\n", targets.Take(8).Select(t => "· " + t.FileName));
        var ok = await ConfirmAsync("删除模组",
            $"确定删除这 {targets.Count} 个模组吗？\n{preview}" + (targets.Count > 8 ? "\n…" : ""),
            "删除");
        if (!ok) return;

        var failed = 0;
        foreach (var meta in targets)
        {
            try { File.Delete(meta.FilePath); }
            catch { failed++; }
        }

        Log(failed == 0
            ? $"已删除 {targets.Count} 个模组"
            : $"删除模组：成功 {targets.Count - failed} 个，失败 {failed} 个");

        _instModSelected.Clear();
        RefreshInstMods();
    }

    private async void InstModsCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_instModChecking) return;
        if (!RequireInstLoaderOrTip()) return;

        var targets = _instModAll.Where(m => !string.IsNullOrWhiteSpace(m.Name)).ToList();
        if (targets.Count == 0)
        {
            await ShowMessageAsync("列表里还没有模组。");
            return;
        }

        _instModChecking = true;
        var candidates = new List<ModUpdateCandidate>();

        foreach (var meta in targets)
        {
            meta.UpdateStatus = "检查中…";
            meta.UpdateAvailable = false;
        }
        RenderInstMods();

        try
        {
            // 同时检查所有模组（并发上限 4，避免被 Modrinth 限流）
            using var gate = new SemaphoreSlim(4);
            var tasks = targets.Select(async meta =>
            {
                await gate.WaitAsync();
                try
                {
                    var candidate = await CheckOneInstModUpdateAsync(meta);
                    if (candidate != null) candidates.Add(candidate);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);
        }
        finally
        {
            _instModChecking = false;
            RenderInstMods();
        }

        if (candidates.Count > 0)
            await ShowModUpdatesDialogAsync(candidates);
        else
            await ShowMessageAsync("所有模组都已是最新。");
    }

    /// <summary>一条可用的模组更新（检查更新的结果）</summary>
    private sealed class ModUpdateCandidate
    {
        public ModMetaInfo Mod = null!;
        public string LatestVersion = "";
        public string DownloadUrl = "";
        public string FileName = "";
        public string? Sha1 = "";
        public long Size;
        public string Source = "Modrinth";
    }

    /// <summary>单个模组的「检查更新」：先显示检查中，有更新就弹更新窗口</summary>
    private async Task CheckInstModUpdateAsync(ModMetaInfo meta)
    {
        if (!RequireInstLoaderOrTip()) return;

        meta.UpdateStatus = "检查中…";
        meta.UpdateAvailable = false;
        RenderInstMods();

        var candidate = await CheckOneInstModUpdateAsync(meta);
        RenderInstMods();

        if (candidate != null)
            await ShowModUpdatesDialogAsync(new List<ModUpdateCandidate> { candidate });
    }

    /// <summary>删掉单个模组（当前文件，含 .disabled 状态）</summary>
    private async Task RemoveInstModAsync(ModMetaInfo meta)
    {
        var title = string.IsNullOrWhiteSpace(meta.Name) ? meta.FileName : meta.Name;
        var ok = await ConfirmAsync("删除模组",
            $"确定删除「{title}」吗？\n文件：{meta.FileName}", "删除");
        if (!ok) return;

        try
        {
            File.Delete(meta.FilePath);
            Log("已删除模组：" + meta.FileName);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("删除模组失败：\n" + ex.Message);
            return;
        }

        _instModSelected.Remove(meta.FileName);
        RefreshInstMods();
    }

    /// <summary>检查一个模组是否有更新；有就返回候选（同时写好 meta.UpdateStatus）</summary>
    private async Task<ModUpdateCandidate?> CheckOneInstModUpdateAsync(ModMetaInfo meta)
    {
        try
        {
            var query = string.IsNullOrWhiteSpace(meta.ModId) ? meta.Name : meta.ModId;
            var hits = await _modrinth.SearchAsync(query, "mod", 1);
            var hit = hits.FirstOrDefault();
            if (hit == null)
            {
                meta.UpdateStatus = "未找到";
                meta.UpdateAvailable = false;
                return null;
            }

            // 只取当前实例匹配的游戏版本 + 加载器，别把 26.3 / 26.4 的版本装进 26.2 实例
            var versions = await _modrinth.GetVersionsAsync(hit.Id, _instTarget?.McVersion, _instTarget?.Loader);
            var latest = versions.FirstOrDefault();
            if (latest == null)
            {
                meta.UpdateStatus = "无匹配版本";
                meta.UpdateAvailable = false;
                return null;
            }

            // 本地已经有同名文件就说明已经是最新（版本号字符串格式不统一，直接比字符串会一直判「可更新」）
            if (!string.IsNullOrWhiteSpace(latest.FileName)
                && string.Equals(latest.FileName, meta.FileName, StringComparison.OrdinalIgnoreCase))
            {
                meta.UpdateStatus = "已是最新";
                meta.UpdateAvailable = false;
                return null;
            }

            var latestVersion = ExtractDownloadVersion(latest.Display);
            if (string.IsNullOrWhiteSpace(latestVersion))
            {
                meta.UpdateStatus = "已是最新";
                meta.UpdateAvailable = false;
                return null;
            }

            if (!string.IsNullOrWhiteSpace(meta.Version)
                && !string.Equals(latestVersion, meta.Version, StringComparison.OrdinalIgnoreCase))
            {
                meta.UpdateStatus = "可更新 " + latestVersion;
                meta.UpdateAvailable = true;
                return new ModUpdateCandidate
                {
                    Mod = meta,
                    LatestVersion = latestVersion,
                    DownloadUrl = latest.Url,
                    FileName = latest.FileName,
                    Sha1 = latest.Sha1,
                    Size = latest.Size
                };
            }

            meta.UpdateStatus = "已是最新";
            meta.UpdateAvailable = false;
            return null;
        }
        catch
        {
            meta.UpdateStatus = "检查失败";
            meta.UpdateAvailable = false;
            return null;
        }
    }

    /// <summary>「模组更新检查」窗口：列出可更新的模组与版本变化，勾选后一键更新</summary>
    private async Task ShowModUpdatesDialogAsync(List<ModUpdateCandidate> candidates)
    {
        var list = new StackPanel { Spacing = 4 };
        var rows = new List<(ModUpdateCandidate Candidate, CheckBox Check)>();

        foreach (var c in candidates)
        {
            var check = new CheckBox
            {
                IsChecked = true,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };

            var icon = BuildInstModIcon(c.Mod, 36);
            icon.VerticalAlignment = VerticalAlignment.Center;

            var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };

            var title = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.Children.Add(new TextBlock
            {
                Text = c.Mod.Name,
                FontSize = 14,
                Foreground = ThemeBrush("TextPrimaryBrush")
            });
            if (!string.IsNullOrWhiteSpace(c.Mod.ModId)) title.Children.Add(BuildModTag(c.Mod.ModId));
            title.Children.Add(BuildModTag(c.Source));
            title.Children.Add(BuildModTag("稳定版本"));
            info.Children.Add(title);

            info.Children.Add(new TextBlock
            {
                Text = $"{c.Mod.Version} → {c.LatestVersion}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush("TextPrimaryBrush")
            });

            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(4, 6, 4, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetColumn(check, 0);
            row.Children.Add(check);
            Grid.SetColumn(icon, 1);
            row.Children.Add(icon);
            Grid.SetColumn(info, 2);
            row.Children.Add(info);

            rows.Add((c, check));
            list.Children.Add(new Border
            {
                BorderBrush = ThemeBrush("SeparatorBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = row
            });
        }

        var dlg = new ContentDialog
        {
            Title = "模组更新检查",
            Content = new ScrollViewer { Content = list, MaxHeight = 460 },
            PrimaryButtonText = "更新",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var selected = rows.Where(r => r.Check.IsChecked == true).Select(r => r.Candidate).ToList();
        if (selected.Count == 0)
        {
            await ShowMessageAsync("没有勾选要更新的模组。");
            return;
        }

        await ApplyModUpdatesAsync(selected);
    }

    private Border BuildModTag(string text) => new()
    {
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0x52, 0xC9, 0x7F)),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(6, 1, 6, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = ThemeBrush("TextSecondaryBrush")
        }
    };

    /// <summary>下载勾选的更新并替换旧文件</summary>
    private async Task ApplyModUpdatesAsync(List<ModUpdateCandidate> updates)
    {
        var inst = _instTarget;
        if (inst == null) return;

        var modsDir = _instanceManager.GetModsDir(inst.Name);
        Directory.CreateDirectory(modsDir);

        var ok = 0;
        var fail = 0;

        for (var i = 0; i < updates.Count; i++)
        {
            var u = updates[i];
            InstModCountText.Text = $"正在更新 {i + 1}/{updates.Count}：{u.Mod.Name}…";
            try
            {
                var dest = Path.Combine(modsDir, u.FileName);
                await _downloader.DownloadFileAsync(u.DownloadUrl, dest, u.Sha1, null, new Progress<string>(Log));

                if (!string.Equals(Path.GetFullPath(u.Mod.FilePath), Path.GetFullPath(dest),
                        StringComparison.OrdinalIgnoreCase)
                    && File.Exists(u.Mod.FilePath))
                {
                    try { File.Delete(u.Mod.FilePath); } catch { /* 被占用就留着 */ }
                }

                ok++;
                Log($"模组已更新：{u.Mod.Name} {u.Mod.Version} → {u.LatestVersion}");
            }
            catch (Exception ex)
            {
                fail++;
                Log($"更新 {u.Mod.Name} 失败：{ex.Message}");
            }
        }

        RefreshInstMods();
        await ShowMessageAsync(fail == 0
            ? $"已更新 {ok} 个模组。"
            : $"更新完成：成功 {ok} 个，失败 {fail} 个。");
    }

    private static string ExtractDownloadVersion(string display)
    {
        var parts = display.Split('　', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0].Trim() : "";
    }

    private void InstImportMod_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null || !RequireInstLoaderOrTip()) return;

        var path = PickerHelper.PickFileWin32(Hwnd, "选择要导入的模组",
            "模组文件\0*.jar\0所有文件\0*.*\0");
        if (string.IsNullOrWhiteSpace(path)) return;

        var dir = _instanceManager.GetModsDir(_instTarget.Name);
        try
        {
            Directory.CreateDirectory(dir);
            File.Copy(path, Path.Combine(dir, Path.GetFileName(path)), true);
            RefreshInstMods();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("导入模组失败：\n" + ex.Message);
        }
    }

    private void InstOpenModsDir_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null) return;
        OpenInstPath(_instanceManager.GetModsDir(_instTarget.Name), create: true);
    }

    // ===== 资源包 =====

    private string InstPacksDir => _instTarget == null ? "" : Path.Combine(InstGameDir, "resourcepacks");

    private List<InstFileEntry> _instPackAll = new();
    private string _instPackSearch = "";

    private void RefreshInstPacks()
    {
        if (_instTarget == null) return;

        var dir = InstPacksDir;
        var items = new List<InstFileEntry>();
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(f);
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    items.Add(new InstFileEntry { Name = name, Enabled = true });
                else if (name.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase))
                    items.Add(new InstFileEntry { Name = name, Enabled = false });
            }
        }

        _instPackAll = items.OrderBy(x => x.Name).ToList();
        RenderInstPacks();
    }

    private void RenderInstPacks()
    {
        InstPackHost.Children.Clear();

        var query = (_instPackSearch ?? "").Trim();
        var list = string.IsNullOrEmpty(query)
            ? _instPackAll
            : _instPackAll.Where(x => ContainsText(x.Name, query)).ToList();

        var enabled = _instPackAll.Count(x => x.Enabled);
        InstPackCountText.Text = list.Count == _instPackAll.Count
            ? $"共 {_instPackAll.Count} 个（{enabled} 个启用）"
            : $"共 {_instPackAll.Count} 个（{enabled} 个启用），匹配 {list.Count} 个";

        if (list.Count == 0)
        {
            InstPackHost.Children.Add(new TextBlock
            {
                Text = _instPackAll.Count == 0 ? "还没有资源包，点上面的「添加资源包」导入。" : "没有匹配的资源包。",
                FontSize = 13,
                Margin = new Thickness(8, 16, 8, 16),
                Foreground = ThemeBrush("TextSecondaryBrush")
            });
        }
        else
        {
            foreach (var item in list)
                InstPackHost.Children.Add(BuildInstPackRow(item));
        }
    }

    /// <summary>资源包文件名去掉 .zip / .zip.disabled 后缀后的显示名</summary>
    private static string PackDisplayName(string name)
    {
        if (name.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase))
            return name[..^".zip.disabled".Length];
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return name[..^".zip".Length];
        return name;
    }

    /// <summary>从资源包 zip 里读 pack.png 当图标（解压到临时目录缓存）；没有就返回 null</summary>
    private static Microsoft.UI.Xaml.Media.ImageSource? LoadPackIcon(string zipPath)
    {
        try
        {
            if (!File.Exists(zipPath)) return null;

            var cacheDir = Path.Combine(Path.GetTempPath(), "comet-pack-icons");
            Directory.CreateDirectory(cacheDir);

            var cachePath = Path.Combine(cacheDir,
                Path.GetFileName(zipPath) + "-" + new FileInfo(zipPath).Length + ".png");

            if (!File.Exists(cachePath))
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
                var entry = zip.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "pack.png", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return null;

                using var input = entry.Open();
                using var output = File.Create(cachePath);
                input.CopyTo(output);
            }

            return new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(cachePath));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>圆形首字图标（没有图片素材时用）</summary>
    private FrameworkElement BuildInstLetterIcon(string name, double size)
    {
        return new Border
        {
            Width = size,
            Height = size,
            Background = ThemeBrush("SeparatorBrush"),
            CornerRadius = new CornerRadius(size / 2),
            Child = new TextBlock
            {
                Text = name.Length > 0 ? char.ToUpperInvariant(name[0]).ToString() : "?",
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrush("TextSecondaryBrush")
            }
        };
    }

    /// <summary>一行资源包：图标 + 名称/文件名 + 打开位置 / 删除 / 启用开关</summary>
    private FrameworkElement BuildInstPackRow(InstFileEntry item)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 6, 8, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 0 图标
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });               // 1 信息
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 2 打开位置
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 3 删除
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 4 开关

        // 资源包自带 pack.png 就显示成圆形图标，没有才退回首字母
        var packIcon = LoadPackIcon(Path.Combine(InstPacksDir, item.Name));
        var icon = packIcon != null
            ? new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(20),
                Background = new Microsoft.UI.Xaml.Media.ImageBrush
                {
                    ImageSource = packIcon,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
                }
            }
            : BuildInstLetterIcon(PackDisplayName(item.Name), 40);

        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };

        info.Children.Add(new TextBlock
        {
            Text = PackDisplayName(item.Name),
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });
        info.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });

        Grid.SetColumn(info, 1);
        row.Children.Add(info);

        var openButton = AccountActionButton("\uE838", "打开文件位置",
            () => OpenInstPath(Path.Combine(InstPacksDir, item.Name)));
        Grid.SetColumn(openButton, 2);
        row.Children.Add(openButton);

        var deleteButton = AccountActionButton("\uE74D", "删除资源包", () => _ = RemoveInstPackAsync(item));
        Grid.SetColumn(deleteButton, 3);
        row.Children.Add(deleteButton);

        var toggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var initializing = true;
        toggle.Toggled += (_, _) => { if (initializing) return; InstSetPackEnabled(item, toggle.IsOn); };
        toggle.IsOn = item.Enabled;
        initializing = false;
        Grid.SetColumn(toggle, 4);
        row.Children.Add(toggle);

        return new Border
        {
            BorderBrush = ThemeBrush("SeparatorBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        };
    }

    private void InstSetPackEnabled(InstFileEntry item, bool enabled)
    {
        if (item.Enabled == enabled) return;

        var dir = InstPacksDir;
        try
        {
            if (enabled)
            {
                var target = Path.Combine(dir,
                    item.Name.Replace(".disabled", "", StringComparison.OrdinalIgnoreCase));
                File.Move(Path.Combine(dir, item.Name), target, true);
            }
            else
            {
                File.Move(Path.Combine(dir, item.Name), Path.Combine(dir, item.Name + ".disabled"), true);
            }
            RefreshInstPacks();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("切换启用状态失败：\n" + ex.Message);
            RefreshInstPacks();
        }
    }

    private async Task RemoveInstPackAsync(InstFileEntry item)
    {
        var ok = await ConfirmAsync("删除资源包",
            $"确定删除资源包「{PackDisplayName(item.Name)}」吗？", "删除");
        if (!ok) return;

        try
        {
            File.Delete(Path.Combine(InstPacksDir, item.Name));
            RefreshInstPacks();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("删除资源包失败：\n" + ex.Message);
        }
    }

    private void InstRefreshPacks_Click(object sender, RoutedEventArgs e) => RefreshInstPacks();

    private void InstPackSearch_Click(object sender, RoutedEventArgs e)
    {
        if (InstPackSearchBox.Visibility == Visibility.Visible)
        {
            InstPackSearchBox.Visibility = Visibility.Collapsed;
            InstPackSearchBox.Text = "";
            _instPackSearch = "";
            RenderInstPacks();
        }
        else
        {
            InstPackSearchBox.Visibility = Visibility.Visible;
            InstPackSearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void InstPackSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _instPackSearch = InstPackSearchBox.Text ?? "";
        RenderInstPacks();
    }

    private void InstImportPack_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null) return;

        var path = PickerHelper.PickFileWin32(Hwnd, "选择要导入的资源包",
            "资源包\0*.zip\0所有文件\0*.*\0");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            Directory.CreateDirectory(InstPacksDir);
            File.Copy(path, Path.Combine(InstPacksDir, Path.GetFileName(path)), true);
            RefreshInstPacks();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("导入资源包失败：\n" + ex.Message);
        }
    }

    private void InstOpenPacksDir_Click(object sender, RoutedEventArgs e) => OpenInstPath(InstPacksDir, create: true);

    // ===== 世界 =====

    private string InstSavesDir => _instTarget == null ? "" : Path.Combine(InstGameDir, "saves");

    private List<InstWorldEntry> _instWorldAll = new();
    private string _instWorldSearch = "";

    private void RefreshInstWorlds()
    {
        if (_instTarget == null) return;

        var dir = InstSavesDir;
        var items = new List<InstWorldEntry>();
        if (Directory.Exists(dir))
        {
            foreach (var d in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(d);
                if (name.StartsWith('.')) continue;

                var time = Directory.GetLastWriteTime(d);
                items.Add(new InstWorldEntry
                {
                    Name = name,
                    Path = d,
                    Time = time,
                    Display = $"{name}　（{time:yyyy-MM-dd HH:mm}）"
                });
            }
        }

        _instWorldAll = items.OrderByDescending(x => x.Time).ToList();
        RenderInstWorlds();
    }

    private void RenderInstWorlds()
    {
        InstWorldHost.Children.Clear();

        var query = (_instWorldSearch ?? "").Trim();
        var list = string.IsNullOrEmpty(query)
            ? _instWorldAll
            : _instWorldAll.Where(x => ContainsText(x.Name, query)).ToList();

        InstWorldCountText.Text = list.Count == _instWorldAll.Count
            ? $"共 {_instWorldAll.Count} 个"
            : $"共 {_instWorldAll.Count} 个，匹配 {list.Count} 个";

        if (list.Count == 0)
        {
            InstWorldHost.Children.Add(new TextBlock
            {
                Text = _instWorldAll.Count == 0 ? "还没有存档。" : "没有匹配的存档。",
                FontSize = 13,
                Margin = new Thickness(8, 16, 8, 16),
                Foreground = ThemeBrush("TextSecondaryBrush")
            });
        }
        else
        {
            foreach (var item in list)
                InstWorldHost.Children.Add(BuildInstWorldRow(item));
        }
    }

    /// <summary>一行存档：图标 + 名称/最后修改时间 + 打开存档 / 删除</summary>
    private FrameworkElement BuildInstWorldRow(InstWorldEntry item)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 6, 8, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 0 图标
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });               // 1 信息
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 2 打开存档
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 3 删除

        var icon = BuildInstWorldIcon(item, 40);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });
        info.Children.Add(new TextBlock
        {
            Text = $"最后修改 {item.Time:yyyy-MM-dd HH:mm}",
            FontSize = 11,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });
        Grid.SetColumn(info, 1);
        row.Children.Add(info);

        var openButton = AccountActionButton("\uE838", "打开存档文件夹", () => OpenInstPath(item.Path));
        Grid.SetColumn(openButton, 2);
        row.Children.Add(openButton);

        var deleteButton = AccountActionButton("\uE74D", "删除存档", () => _ = RemoveInstWorldAsync(item));
        Grid.SetColumn(deleteButton, 3);
        row.Children.Add(deleteButton);

        return new Border
        {
            BorderBrush = ThemeBrush("SeparatorBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        };
    }

    /// <summary>存档图标：优先用存档目录里的 icon.png，没有就用圆形首字</summary>
    private FrameworkElement BuildInstWorldIcon(InstWorldEntry item, double size)
    {
        var iconPath = Path.Combine(item.Path, "icon.png");
        if (File.Exists(iconPath))
        {
            try
            {
                return new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = new Microsoft.UI.Xaml.Media.ImageBrush
                    {
                        ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(iconPath)),
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
                    }
                };
            }
            catch
            {
                // 图标解不出来就用首字兜底
            }
        }

        return BuildInstLetterIcon(item.Name, size);
    }

    private async Task RemoveInstWorldAsync(InstWorldEntry item)
    {
        if (!await ConfirmAsync("删除存档", $"确定删除存档「{item.Name}」吗？删除后无法恢复。", "删除")) return;

        try
        {
            Directory.Delete(item.Path, true);
            RefreshInstWorlds();
            RefreshInstQuickPlay();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("删除存档失败：\n" + ex.Message);
        }
    }

    private void InstRefreshWorlds_Click(object sender, RoutedEventArgs e) => RefreshInstWorlds();

    private void InstWorldSearch_Click(object sender, RoutedEventArgs e)
    {
        if (InstWorldSearchBox.Visibility == Visibility.Visible)
        {
            InstWorldSearchBox.Visibility = Visibility.Collapsed;
            InstWorldSearchBox.Text = "";
            _instWorldSearch = "";
            RenderInstWorlds();
        }
        else
        {
            InstWorldSearchBox.Visibility = Visibility.Visible;
            InstWorldSearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void InstWorldSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _instWorldSearch = InstWorldSearchBox.Text ?? "";
        RenderInstWorlds();
    }

    private void InstOpenWorldsDir_Click(object sender, RoutedEventArgs e) => OpenInstPath(InstSavesDir, create: true);

    // ===== 原理图 =====

    private string InstSchematicsDir => _instTarget == null ? "" : Path.Combine(InstGameDir, "schematics");

    private List<InstFileEntry> _instSchematicAll = new();
    private string _instSchematicSearch = "";

    private static readonly string[] SchematicExtensions = { ".litematic", ".schematic", ".schem", ".nbt" };

    private void RefreshInstSchematics()
    {
        if (_instTarget == null) return;

        var dir = InstSchematicsDir;
        var items = new List<InstFileEntry>();
        if (Directory.Exists(dir))
        {
            items = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly)
                .Where(f => SchematicExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .Select(f => new InstFileEntry { Name = Path.GetFileName(f), Enabled = true })
                .OrderBy(x => x.Name)
                .ToList();
        }

        _instSchematicAll = items;
        RenderInstSchematics();
    }

    private void RenderInstSchematics()
    {
        InstSchematicHost.Children.Clear();

        var query = (_instSchematicSearch ?? "").Trim();
        var list = string.IsNullOrEmpty(query)
            ? _instSchematicAll
            : _instSchematicAll.Where(x => ContainsText(x.Name, query)).ToList();

        InstSchematicCountText.Text = list.Count == _instSchematicAll.Count
            ? $"共 {_instSchematicAll.Count} 个"
            : $"共 {_instSchematicAll.Count} 个，匹配 {list.Count} 个";

        if (list.Count == 0)
        {
            InstSchematicHost.Children.Add(new TextBlock
            {
                Text = _instSchematicAll.Count == 0 ? "还没有原理图，点上面的「导入原理图」添加。" : "没有匹配的原理图。",
                FontSize = 13,
                Margin = new Thickness(8, 16, 8, 16),
                Foreground = ThemeBrush("TextSecondaryBrush")
            });
        }
        else
        {
            foreach (var item in list)
                InstSchematicHost.Children.Add(BuildInstSchematicRow(item));
        }
    }

    /// <summary>原理图格式名（.litematic → litematic）</summary>
    private static string SchematicFormat(string fileName) =>
        Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();

    /// <summary>一行原理图：图标 + 名称/格式·大小·修改时间 + 打开位置 / 删除</summary>
    private FrameworkElement BuildInstSchematicRow(InstFileEntry item)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 6, 8, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 0 图标
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });               // 1 信息
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 2 信息
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 3 打开位置
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                                   // 4 删除

        var path = Path.Combine(InstSchematicsDir, item.Name);
        var icon = BuildInstLetterIcon(Path.GetFileNameWithoutExtension(item.Name), 40);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = Path.GetFileNameWithoutExtension(item.Name),
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });

        var meta = SchematicFormat(item.Name).ToUpperInvariant();
        try
        {
            var fi = new FileInfo(path);
            meta += $"　{FormatSize(fi.Length)}　{fi.LastWriteTime:yyyy-MM-dd HH:mm}";
        }
        catch
        {
            // 读不到文件信息时只显示格式
        }

        info.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });
        Grid.SetColumn(info, 1);
        row.Children.Add(info);

        var infoButton = AccountActionButton("\uE946", "查看原理图信息", () => _ = ShowSchematicDetailsAsync(item));
        Grid.SetColumn(infoButton, 2);
        row.Children.Add(infoButton);

        var openButton = AccountActionButton("\uE838", "打开文件位置", () => OpenInstPath(path));
        Grid.SetColumn(openButton, 3);
        row.Children.Add(openButton);

        var deleteButton = AccountActionButton("\uE74D", "删除原理图", () => _ = RemoveInstSchematicAsync(item));
        Grid.SetColumn(deleteButton, 4);
        row.Children.Add(deleteButton);

        return new Border
        {
            BorderBrush = ThemeBrush("SeparatorBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        };
    }

    private async Task RemoveInstSchematicAsync(InstFileEntry item)
    {
        var ok = await ConfirmAsync("删除原理图",
            $"确定删除原理图「{Path.GetFileNameWithoutExtension(item.Name)}」吗？", "删除");
        if (!ok) return;

        try
        {
            var path = Path.Combine(InstSchematicsDir, item.Name);
            SaveSchematicBackup(path);
            File.Delete(path);
            RefreshInstSchematics();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("删除原理图失败：\n" + ex.Message);
        }
    }

    private async Task ShowSchematicDetailsAsync(InstFileEntry item)
    {
        var path = Path.Combine(InstSchematicsDir, item.Name);

        SchematicInfo schematic;
        try
        {
            schematic = await Task.Run(() => SchematicReader.Read(path));
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("解析原理图失败：\n" + ex.Message);
            return;
        }

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };

        var summaryText = new TextBlock
        {
            Text = $"尺寸 {schematic.SizeX} × {schematic.SizeY} × {schematic.SizeZ}　方块 {schematic.TotalBlocks:N0}",
            FontSize = 13,
            Foreground = ThemeBrush("TextSecondaryBrush")
        };
        var formatText = new TextBlock
        {
            Text = $"格式 {schematic.Format.ToUpperInvariant()}　共 {schematic.Materials.Count} 种材料",
            FontSize = 12,
            Foreground = ThemeBrush("TextSecondaryBrush")
        };
        panel.Children.Add(summaryText);
        panel.Children.Add(formatText);

        var thumbHost = new StackPanel { Spacing = 4 };
        panel.Children.Add(thumbHost);

        async Task RefreshThumbnailAsync()
        {
            thumbHost.Children.Clear();
            try
            {
                var previewDir = Path.Combine(Path.GetTempPath(), "comet-schematic-preview");
                Directory.CreateDirectory(previewDir);
                var thumbPath = Path.Combine(previewDir,
                    Path.GetFileNameWithoutExtension(item.Name) + "-" + schematic.TotalBlocks + ".png");

                await Task.Run(() => SchematicPreview.RenderIsoToPng(schematic, thumbPath, 200));

                thumbHost.Children.Add(new Image
                {
                    Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(thumbPath)),
                    Width = 160,
                    Height = 160,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left
                });
            }
            catch
            {
                // 缩略图失败不影响信息展示
            }
        }
        await RefreshThumbnailAsync();

        var nameBox = new TextBox { Header = "名称", Text = schematic.Name, PlaceholderText = "原理图名称" };
        var authorBox = new TextBox { Header = "作者", Text = schematic.Author, PlaceholderText = "作者" };
        var descBox = new TextBox
        {
            Header = "描述",
            Text = schematic.Description,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 64,
            PlaceholderText = "描述（可空）"
        };
        panel.Children.Add(nameBox);
        panel.Children.Add(authorBox);
        panel.Children.Add(descBox);

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(new TextBlock
        {
            Text = "材料清单",
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrush("TextPrimaryBrush")
        });
        var copyButton = new Button { Content = "复制清单", FontSize = 12 };
        copyButton.Click += (_, _) =>
        {
            CopyToClipboard(BuildMaterialsText(schematic));
            Log("已复制原理图材料清单：" + item.Name);
        };
        header.Children.Add(copyButton);
        panel.Children.Add(header);

        var materialHost = new StackPanel { Spacing = 2 };
        void RenderMaterials()
        {
            materialHost.Children.Clear();
            const int limit = 300;
            foreach (var material in schematic.Materials.Take(limit))
            {
                materialHost.Children.Add(new TextBlock
                {
                    Text = $"{BlockChineseNames.DisplayName(material.BlockId)}　×{material.Count:N0}（{BlockChineseNames.FormatCount(material.Count)}）",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeBrush("TextPrimaryBrush")
                });
            }
            if (schematic.Materials.Count > limit)
            {
                materialHost.Children.Add(new TextBlock
                {
                    Text = $"……还有 {schematic.Materials.Count - limit} 种，复制清单可看全部",
                    FontSize = 12,
                    Foreground = ThemeBrush("TextSecondaryBrush")
                });
            }
            if (schematic.Materials.Count == 0)
            {
                materialHost.Children.Add(new TextBlock
                {
                    Text = "这个格式没有可解析的方块数据。",
                    FontSize = 12,
                    Foreground = ThemeBrush("TextSecondaryBrush")
                });
            }
        }
        RenderMaterials();

        panel.Children.Add(new ScrollViewer
        {
            Content = materialHost,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });

        // 替换方块内嵌在弹窗里：WinUI 同时只允许一个 ContentDialog，不能再弹一个
        var fromCombo = new ComboBox
        {
            Header = "原方块",
            MinWidth = 300,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        void FillFromCombo()
        {
            fromCombo.Items.Clear();
            foreach (var material in schematic.Materials)
                fromCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{BlockChineseNames.DisplayName(material.BlockId)}（{material.BlockId}）",
                    Tag = material.BlockId
                });
            if (fromCombo.Items.Count > 0) fromCombo.SelectedIndex = 0;
        }
        FillFromCombo();

        var toBox = new TextBox { Header = "替换为（方块 ID）", Text = "minecraft:stone" };
        var confirmReplaceButton = new Button { Content = "确认替换", FontSize = 12 };

        var replacePanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        replacePanel.Children.Add(fromCombo);
        replacePanel.Children.Add(toBox);
        replacePanel.Children.Add(confirmReplaceButton);

        confirmReplaceButton.Click += async (_, _) =>
        {
            var from = (fromCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
            var to = toBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return;
            if (!to.Contains(':')) to = "minecraft:" + to;

            try
            {
                SaveSchematicBackup(path);
                var changed = await Task.Run(() => SchematicWriter.ReplaceBlock(schematic, from, to));
                schematic = await Task.Run(() => SchematicReader.Read(path));

                summaryText.Text = $"尺寸 {schematic.SizeX} × {schematic.SizeY} × {schematic.SizeZ}　方块 {schematic.TotalBlocks:N0}";
                formatText.Text = $"格式 {schematic.Format.ToUpperInvariant()}　共 {schematic.Materials.Count} 种材料";
                FillFromCombo();
                RenderMaterials();
                await RefreshThumbnailAsync();

                Log($"原理图替换方块：{from} → {to}（{changed} 项）");
                await ShowMessageAsync(changed > 0
                    ? $"已把「{BlockChineseNames.DisplayName(from)}」替换为「{BlockChineseNames.DisplayName(to)}」，材料清单已刷新。"
                    : "没有找到要替换的方块。");
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("替换失败：\n" + ex.Message);
            }
        };

        panel.Children.Add(replacePanel);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var saveButton = new Button { Content = "保存信息", FontSize = 12 };
        saveButton.Click += async (_, _) =>
        {
            try
            {
                SaveSchematicBackup(path);
                await Task.Run(() => SchematicWriter.SaveMetadata(
                    schematic, nameBox.Text.Trim(), authorBox.Text.Trim(), descBox.Text.Trim()));
                Log("已保存原理图信息：" + item.Name);
                await ShowMessageAsync("已保存。");
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("保存失败：\n" + ex.Message);
            }
        };

        var replaceButton = new Button { Content = "替换方块", FontSize = 12 };
        replaceButton.Click += (_, _) =>
        {
            replacePanel.Visibility = replacePanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        };

        var previewButton = new Button { Content = "导出预览图", FontSize = 12 };
        previewButton.Click += async (_, _) =>
        {
            try
            {
                var outPath = Path.Combine(InstSchematicsDir,
                    Path.GetFileNameWithoutExtension(item.Name) + "-preview.png");
                await Task.Run(() => SchematicPreview.RenderIsoToPng(schematic, outPath, 640));
                Log("已导出原理图预览：" + outPath);
                OpenInstPath(outPath);
                await ShowMessageAsync("已生成预览图：\n" + outPath);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("导出预览失败：\n" + ex.Message);
            }
        };

        actions.Children.Add(saveButton);
        actions.Children.Add(replaceButton);
        actions.Children.Add(previewButton);

        // 内容可滚动，三个按钮固定在弹窗底部，不用翻页就能点
        var contentStack = new StackPanel { Spacing = 8 };
        contentStack.Children.Add(new ScrollViewer
        {
            Content = panel,
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        contentStack.Children.Add(new Border
        {
            BorderBrush = ThemeBrush("SeparatorBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 8, 0, 0),
            Child = actions
        });

        var dialog = new ContentDialog
        {
            Title = "原理图信息",
            Content = contentStack,
            CloseButtonText = "关闭",
            XamlRoot = RootGrid.XamlRoot
        };

        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Log("打开原理图信息失败：" + ex.Message);
        }
    }

    private static string BuildMaterialsText(SchematicInfo schematic)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{schematic.Name}（{schematic.SizeX}×{schematic.SizeY}×{schematic.SizeZ}，共 {schematic.TotalBlocks:N0} 方块）");
        foreach (var material in schematic.Materials)
            sb.AppendLine($"{BlockChineseNames.DisplayName(material.BlockId)} x{material.Count}（{BlockChineseNames.FormatCount(material.Count)}）");
        return sb.ToString();
    }

    private async Task ReplaceSchematicBlockAsync(SchematicInfo schematic, InstFileEntry item)
    {
        if (schematic.Materials.Count == 0)
        {
            await ShowMessageAsync("这个原理图没有可统计的材料，无法替换。");
            return;
        }

        var fromCombo = new ComboBox
        {
            Header = "原方块",
            MinWidth = 300,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var material in schematic.Materials)
            fromCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{BlockChineseNames.DisplayName(material.BlockId)}（{material.BlockId}）",
                Tag = material.BlockId
            });
        fromCombo.SelectedIndex = 0;

        var toBox = new TextBox { Header = "替换为（方块 ID）", Text = "minecraft:stone" };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(fromCombo);
        panel.Children.Add(toBox);
        panel.Children.Add(new TextBlock
        {
            Text = "只改调色板，不动方块数据；替换前会自动备份。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextSecondaryBrush")
        });

        var dialog = new ContentDialog
        {
            Title = "替换方块",
            Content = panel,
            PrimaryButtonText = "替换",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (fromCombo.SelectedItem is not ComboBoxItem fromItem) return;

        var from = fromItem.Tag?.ToString() ?? "";
        var to = toBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return;
        if (!to.Contains(':')) to = "minecraft:" + to;

        try
        {
            SaveSchematicBackup(schematic.FilePath);
            var changed = await Task.Run(() => SchematicWriter.ReplaceBlock(schematic, from, to));
            Log($"原理图替换方块：{from} → {to}（{changed} 项）");
            await ShowMessageAsync(changed > 0
                ? $"已把「{BlockChineseNames.DisplayName(from)}」替换为「{BlockChineseNames.DisplayName(to)}」。\n重新打开信息可看到新的材料清单。"
                : "没有找到要替换的方块。");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("替换失败：\n" + ex.Message);
        }
    }

    /// <summary>把原理图复制一份到 schematics/.comet-backup（编辑 / 删除前用）</summary>
    private void SaveSchematicBackup(string path)
    {
        try
        {
            var backupDir = Path.Combine(InstSchematicsDir, ".comet-backup");
            Directory.CreateDirectory(backupDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var name = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            File.Copy(path, Path.Combine(backupDir, $"{name}-{stamp}{ext}"), true);
        }
        catch
        {
            // 备份失败不阻断主流程
        }
    }

    private async void InstSchematicDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_instSchematicAll.Count < 2)
        {
            await ShowMessageAsync("原理图少于 2 个，无需检查。");
            return;
        }

        var groups = new Dictionary<string, List<InstFileEntry>>(StringComparer.Ordinal);
        foreach (var file in _instSchematicAll)
        {
            try
            {
                var path = Path.Combine(InstSchematicsDir, file.Name);
                var hash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
                if (!groups.TryGetValue(hash, out var list))
                    groups[hash] = list = new List<InstFileEntry>();
                list.Add(file);
            }
            catch
            {
                // 读不了就跳过
            }
        }

        var duplicates = groups.Values.Where(g => g.Count > 1).ToList();
        if (duplicates.Count == 0)
        {
            await ShowMessageAsync("没有发现重复的原理图。");
            return;
        }

        var body = string.Join("\n\n", duplicates.Select(g =>
            string.Join("\n  ", g.Select(f => f.Name))));
        var ok = await ConfirmAsync("发现重复原理图",
            "以下文件内容完全相同：\n\n" + body + "\n\n要删除每组里除第一个之外的副本吗？（会先备份）", "删除副本");
        if (!ok) return;

        var removed = 0;
        foreach (var group in duplicates)
        {
            foreach (var file in group.Skip(1))
            {
                try
                {
                    var path = Path.Combine(InstSchematicsDir, file.Name);
                    SaveSchematicBackup(path);
                    File.Delete(path);
                    removed++;
                }
                catch
                {
                    // 删不掉就跳过
                }
            }
        }

        RefreshInstSchematics();
        Log($"原理图去重：删除 {removed} 个重复文件");
        await ShowMessageAsync($"已删除 {removed} 个重复文件（备份在 .comet-backup）。");
    }

    private void InstRefreshSchematics_Click(object sender, RoutedEventArgs e) => RefreshInstSchematics();

    private void InstSchematicsSearch_Click(object sender, RoutedEventArgs e)
    {
        if (InstSchematicSearchBox.Visibility == Visibility.Visible)
        {
            InstSchematicSearchBox.Visibility = Visibility.Collapsed;
            InstSchematicSearchBox.Text = "";
            _instSchematicSearch = "";
            RenderInstSchematics();
        }
        else
        {
            InstSchematicSearchBox.Visibility = Visibility.Visible;
            InstSchematicSearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void InstSchematicSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _instSchematicSearch = InstSchematicSearchBox.Text ?? "";
        RenderInstSchematics();
    }

    private void InstImportSchematic_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null) return;

        var path = PickerHelper.PickFileWin32(Hwnd, "选择要导入的原理图",
            "原理图\0*.litematic;*.schematic;*.schem;*.nbt\0所有文件\0*.*\0");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            Directory.CreateDirectory(InstSchematicsDir);
            File.Copy(path, Path.Combine(InstSchematicsDir, Path.GetFileName(path)), true);
            RefreshInstSchematics();
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("导入原理图失败：\n" + ex.Message);
        }
    }

    private void InstOpenSchematicsDir_Click(object sender, RoutedEventArgs e) =>
        OpenInstPath(InstSchematicsDir, create: true);

    /// <summary>跳到下载页搜索 Litematica（投影模组），由用户在下载页自己选版本下载</summary>
    private void InstInstallSchematicMod_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel("download");
        SelectDownloadCategory("mod");

        DispatcherQueue.TryEnqueue(() =>
        {
            // 目标实例对齐当前实例，避免下到别的实例
            if (_instTarget != null)
            {
                foreach (var item in ModTargetCombo.Items)
                {
                    if (item is ComboBoxItem combo && (combo.Tag as string) == _instTarget.Name)
                    {
                        combo.IsSelected = true;
                        break;
                    }
                }
            }

            DlSearchBox.Text = "litematica";
            DlSearch_Click(this, new RoutedEventArgs());
        });

        Log("原理图管理：跳到下载页搜索 Litematica");
    }

    // ===== 原理图自检 =====

    /// <summary>生成测试原理图并解析，验证「NBT 读写 → 解析 → 统计 → 预览」链路</summary>
    private string RunSchematicSelfTest()
    {
        var sb = new System.Text.StringBuilder();
        var dir = Path.Combine(Path.GetTempPath(), "comet-schematic-test");
        Directory.CreateDirectory(dir);

        try
        {
            // 1) 3×3 全石头：精确断言，验证解析内核
            var litePath = Path.Combine(dir, "selftest.litematic");
            BuildTestLitematic(litePath, 3, 3, 3, "minecraft:stone");
            var lite = SchematicReader.Read(litePath);
            sb.AppendLine($"[litematic] 尺寸 {lite.SizeX}×{lite.SizeY}×{lite.SizeZ}，方块 {lite.TotalBlocks}，材料 {lite.Materials.Count} 种");
            sb.AppendLine("  " + string.Join("，", lite.Materials.Select(m => $"{m.BlockId}×{m.Count}")));
            sb.AppendLine(IsExpected(lite, 3, 3, 3, 27, "minecraft:stone", 27)
                ? "  结果：通过"
                : "  结果：不符（预期 3×3×3 / 27 个石头）");

            // 2) 16×8×16 示例小房子：给界面看效果（多材料 + 有轮廓）
            var housePath = Path.Combine(dir, "demo-house.litematic");
            BuildDemoHouse(housePath);
            var house = SchematicReader.Read(housePath);
            sb.AppendLine($"[房子] 尺寸 {house.SizeX}×{house.SizeY}×{house.SizeZ}，方块 {house.TotalBlocks}，材料 {house.Materials.Count} 种");
            sb.AppendLine("  " + string.Join("，", house.Materials.Select(m => $"{BlockChineseNames.DisplayName(m.BlockId)}×{m.Count}")));
            sb.AppendLine(house.SizeX == 16 && house.SizeY == 8 && house.SizeZ == 16 && house.Materials.Count >= 3
                ? "  结果：通过"
                : "  结果：不符（预期 16×8×16，至少 3 种材料）");

            // 3) 放进实例（没选中实例就落到第一个）
            var target = _instTarget ?? _instanceManager.Scan().FirstOrDefault();
            if (target == null)
            {
                sb.AppendLine("[实例] 没有可用实例，文件只在临时目录；手动复制到任意实例的 schematics 即可。");
            }
            else
            {
                try
                {
                    var schematicsDir = Path.Combine(_instanceManager.GetGameDir(target.Name), "schematics");
                    Directory.CreateDirectory(schematicsDir);
                    File.Copy(litePath, Path.Combine(schematicsDir, "selftest.litematic"), true);
                    File.Copy(housePath, Path.Combine(schematicsDir, "demo-house.litematic"), true);
                    sb.AppendLine($"[实例] 已放入实例「{target.Name}」的 schematics：selftest.litematic、demo-house.litematic");

                    if (ReferenceEquals(target, _instTarget))
                        RefreshInstSchematics();
                    else
                        sb.AppendLine("  （当时没选中实例，已放到第一个实例；进入它的「原理图管理」点刷新即可看到）");
                }
                catch (Exception ex)
                {
                    sb.AppendLine("[实例] 复制失败：" + ex.Message);
                }
            }

            // 4) .schem 格式
            var schemPath = Path.Combine(dir, "selftest.schem");
            BuildTestSchematic(schemPath, 2, 2, 2, "minecraft:oak_planks");
            var schem = SchematicReader.Read(schemPath);
            sb.AppendLine($"[schem] 尺寸 {schem.SizeX}×{schem.SizeY}×{schem.SizeZ}，方块 {schem.TotalBlocks}，材料 {schem.Materials.Count} 种");
            sb.AppendLine(IsExpected(schem, 2, 2, 2, 8, "minecraft:oak_planks", 8)
                ? "  结果：通过"
                : "  结果：不符（预期 2×2×2 / 8 个木板）");

            // 5) 预览图（用房子，放大 8 倍看清轮廓）
            var pngPath = Path.Combine(dir, "demo-house-preview.png");
            SchematicPreview.RenderToPng(house, pngPath, 64, 8);
            sb.AppendLine($"[预览] {new FileInfo(pngPath).Length} 字节 → {pngPath}");

            sb.AppendLine("[折算] " + BlockChineseNames.FormatCount(1728 + 64 + 5) + "（预期：1 潜影盒 + 1 组 + 5 个）");
            sb.AppendLine("测试文件目录：" + dir);
        }
        catch (Exception ex)
        {
            sb.AppendLine("自检异常：" + ex);
        }

        return sb.ToString();
    }

    private static bool IsExpected(SchematicInfo info, int sx, int sy, int sz, long blocks, string blockId, long count) =>
        info.SizeX == sx && info.SizeY == sy && info.SizeZ == sz &&
        info.TotalBlocks == blocks && info.Materials.Count == 1 &&
        string.Equals(info.Materials[0].BlockId, blockId, StringComparison.OrdinalIgnoreCase) &&
        info.Materials[0].Count == count;

    private static NbtTag Int3(int x, int y, int z) => new(NbtType.Compound, new Dictionary<string, NbtTag>
    {
        ["x"] = new NbtTag(NbtType.Int, x),
        ["y"] = new NbtTag(NbtType.Int, y),
        ["z"] = new NbtTag(NbtType.Int, z)
    });

    private static void BuildTestLitematic(string path, int sx, int sy, int sz, string blockId)
    {
        var palette = new List<NbtTag>
        {
            new(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["Name"] = new NbtTag(NbtType.String, "minecraft:air")
            }),
            new(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["Name"] = new NbtTag(NbtType.String, blockId)
            })
        };

        long volume = (long)sx * sy * sz;
        const int bits = 2;
        var longs = new long[(int)Math.Ceiling(volume * bits / 64.0)];
        for (long i = 0; i < volume; i++)
        {
            var bitIndex = i * bits;
            longs[(int)(bitIndex >> 6)] |= 1L << (int)(bitIndex & 63);
        }

        var root = new Dictionary<string, NbtTag>
        {
            ["MinecraftDataVersion"] = new NbtTag(NbtType.Int, 3700),
            ["Version"] = new NbtTag(NbtType.Int, 6),
            ["Metadata"] = new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["Name"] = new NbtTag(NbtType.String, "自检原理图"),
                ["Author"] = new NbtTag(NbtType.String, "Comet"),
                ["Description"] = new NbtTag(NbtType.String, "3×3×3 全石头"),
                ["EnclosingSize"] = Int3(sx, sy, sz),
                ["TotalBlocks"] = new NbtTag(NbtType.Int, (int)volume),
                ["TotalVolume"] = new NbtTag(NbtType.Int, (int)volume),
                ["RegionCount"] = new NbtTag(NbtType.Int, 1)
            }),
            ["Regions"] = new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["main"] = new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
                {
                    ["Position"] = Int3(0, 0, 0),
                    ["Size"] = Int3(sx, sy, sz),
                    ["BlockStatePalette"] = new NbtTag(NbtType.List, palette),
                    ["BlockStates"] = new NbtTag(NbtType.LongArray, longs)
                })
            })
        };

        NbtWriter.WriteFile(path, new NbtTag(NbtType.Compound, root));
    }

    /// <summary>示例小房子：16×8×16，石头地板 + 橡木木板墙 + 玻璃窗 + 门（无顶，俯视能看出轮廓）</summary>
    private static void BuildDemoHouse(string path)
    {
        const int sx = 16, sy = 8, sz = 16;
        var paletteIds = new[] { "minecraft:air", "minecraft:stone", "minecraft:oak_planks", "minecraft:glass" };
        var palette = paletteIds
            .Select(id => new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["Name"] = new NbtTag(NbtType.String, id)
            }))
            .ToList();

        var indices = new int[sx * sy * sz];
        var n = 0;
        for (var y = 0; y < sy; y++)
        for (var z = 0; z < sz; z++)
        for (var x = 0; x < sx; x++)
        {
            var v = 0;
            var edge = x == 0 || x == sx - 1 || z == 0 || z == sz - 1;

            if (y == 0)
            {
                v = 1;                                  // 地板：石头
            }
            else if (edge && y < sy - 1)
            {
                v = 2;                                  // 墙：橡木木板（不盖顶）
                if (y == 3 && (x + z) % 4 == 0) v = 3;  // 窗户：玻璃
                if (z == 0 && (x == sx / 2 || x == sx / 2 - 1) && (y == 1 || y == 2)) v = 0;  // 门
            }

            indices[n++] = v;
        }

        const int bits = 2;   // 4 个 palette 项 → 2 位
        var longs = new long[(int)Math.Ceiling(indices.Length * (double)bits / 64)];
        for (var i = 0; i < indices.Length; i++)
        {
            var bitIndex = (long)i * bits;
            longs[(int)(bitIndex >> 6)] |= (long)indices[i] << (int)(bitIndex & 63);
        }

        var root = new Dictionary<string, NbtTag>
        {
            ["MinecraftDataVersion"] = new NbtTag(NbtType.Int, 3700),
            ["Version"] = new NbtTag(NbtType.Int, 6),
            ["Metadata"] = new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["Name"] = new NbtTag(NbtType.String, "示例小房子"),
                ["Author"] = new NbtTag(NbtType.String, "Comet"),
                ["Description"] = new NbtTag(NbtType.String, "16×8×16 无顶小房子：石头地板、橡木木板墙、玻璃窗"),
                ["EnclosingSize"] = Int3(sx, sy, sz),
                ["TotalBlocks"] = new NbtTag(NbtType.Int, indices.Count(v => v != 0)),
                ["TotalVolume"] = new NbtTag(NbtType.Int, indices.Length),
                ["RegionCount"] = new NbtTag(NbtType.Int, 1)
            }),
            ["Regions"] = new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
            {
                ["main"] = new NbtTag(NbtType.Compound, new Dictionary<string, NbtTag>
                {
                    ["Position"] = Int3(0, 0, 0),
                    ["Size"] = Int3(sx, sy, sz),
                    ["BlockStatePalette"] = new NbtTag(NbtType.List, palette),
                    ["BlockStates"] = new NbtTag(NbtType.LongArray, longs)
                })
            })
        };

        NbtWriter.WriteFile(path, new NbtTag(NbtType.Compound, root));
    }

    private static void BuildTestSchematic(string path, int w, int h, int l, string blockId)
    {
        var palette = new Dictionary<string, NbtTag>
        {
            ["minecraft:air"] = new NbtTag(NbtType.Int, 0),
            [blockId] = new NbtTag(NbtType.Int, 1)
        };

        var volume = w * h * l;
        var blockData = new sbyte[volume];
        for (var i = 0; i < volume; i++) blockData[i] = 1;

        var root = new Dictionary<string, NbtTag>
        {
            ["Version"] = new NbtTag(NbtType.Int, 2),
            ["Width"] = new NbtTag(NbtType.Short, (short)w),
            ["Height"] = new NbtTag(NbtType.Short, (short)h),
            ["Length"] = new NbtTag(NbtType.Short, (short)l),
            ["Palette"] = new NbtTag(NbtType.Compound, palette),
            ["BlockData"] = new NbtTag(NbtType.ByteArray, blockData)
        };

        NbtWriter.WriteFile(path, new NbtTag(NbtType.Compound, root));
    }

    // ===== 浏览 =====

    private void InstOpenDir_Click(object sender, RoutedEventArgs e)
    {
        if (_instTarget == null) return;

        var tag = (sender as FrameworkElement)?.Tag?.ToString() ?? "";
        var path = tag switch
        {
            "instancedir" => _settings.GameDirectory,
            "gamedir" => InstGameDir,
            "instancejson" => Path.Combine(InstDir, "instance.json"),
            _ => Path.Combine(InstGameDir, tag)
        };

        OpenInstPath(path, create: tag is "mods" or "resourcepacks" or "saves" or "schematics"
            or "config" or "logs" or "screenshots");
    }

    // ===== 工具 =====

    // ===== 拖拽添加 =====

    private void InstPage_DragEnter(object sender, DragEventArgs e)
    {
        if (_currentPage != "instance") return;
        if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;

        Log("拖放：进入实例管理区域");
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "松开即可添加到" + InstPaneDropName(_currentInstPane);
        e.DragUIOverride.IsCaptionVisible = true;
    }

    private void InstPage_DragOver(object sender, DragEventArgs e)
    {
        if (_currentPage != "instance") return;
        if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;

        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "松开即可添加到" + InstPaneDropName(_currentInstPane);
        e.DragUIOverride.IsCaptionVisible = true;
    }

    private async void InstPage_Drop(object sender, DragEventArgs e)
    {
        if (_currentPage != "instance") return;
        if (_instTarget == null) return;
        if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;

        var items = await e.DataView.GetStorageItemsAsync();
        var files = items.OfType<Windows.Storage.StorageFile>().ToList();
        if (files.Count == 0) return;

        var pane = _currentInstPane;
        var dir = pane switch
        {
            "mods" => _instanceManager.GetModsDir(_instTarget.Name),
            "resourcepacks" => InstPacksDir,
            "worlds" => InstSavesDir,
            "schematics" => InstSchematicsDir,
            _ => ""
        };

        if (dir.Length == 0)
        {
            await ShowMessageAsync("把文件拖到「模组管理 / 资源包管理 / 世界管理 / 原理图管理」页才能添加。");
            return;
        }

        if (pane == "mods" && !RequireInstLoaderOrTip()) return;

        Directory.CreateDirectory(dir);
        var added = 0;

        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Path)) continue;
            try
            {
                File.Copy(file.Path, Path.Combine(dir, file.Name), true);
                added++;
            }
            catch (Exception ex)
            {
                Log($"拖入 {file.Name} 失败：{ex.Message}");
            }
        }

        switch (pane)
        {
            case "mods": RefreshInstMods(); break;
            case "resourcepacks": RefreshInstPacks(); break;
            case "worlds": RefreshInstWorlds(); break;
            case "schematics": RefreshInstSchematics(); break;
        }

        if (added > 0) Log($"拖拽添加 {added} 个文件到 {dir}");
    }

    private static string InstPaneDropName(string pane) => pane switch
    {
        "mods" => "模组",
        "resourcepacks" => "资源包",
        "worlds" => "存档",
        "schematics" => "原理图",
        _ => ""
    };

    /// <summary>打开目录；传的是文件时打开它所在文件夹；目录不存在且允许时先建出来</summary>
    private static void OpenInstPath(string path, bool create = false)
    {
        try
        {
            if (Directory.Exists(path))
            {
                PickerHelper.OpenInExplorer(path);
                return;
            }

            if (File.Exists(path))
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) PickerHelper.OpenInExplorer(dir);
                return;
            }

            if (create)
            {
                Directory.CreateDirectory(path);
                PickerHelper.OpenInExplorer(path);
            }
        }
        catch
        {
            // 打不开就算了
        }
    }

    // ===== 下拉框用的轻量模型 =====

    private sealed class JavaOption
    {
        public string Display { get; set; } = "";
        public string Path { get; set; } = "";
        public override string ToString() => Display;
    }

    private sealed class MemoryOption
    {
        public string Display { get; set; } = "";
        public int MB { get; set; }
        public override string ToString() => Display;
    }

    private sealed class PresetOption
    {
        public string Display { get; set; } = "";
        public int MemoryMB { get; set; }
        public string? Value { get; set; }
        public override string ToString() => Display;
    }

    private sealed class WindowTypeOption
    {
        public string Display { get; set; } = "";
        public string Value { get; set; } = "window";
        public override string ToString() => Display;
    }

    private sealed class QuickPlayOption
    {
        public string Display { get; set; } = "";
        public string Value { get; set; } = "";
        public override string ToString() => Display;
    }

    private sealed class InstFileEntry
    {
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string Display => (Enabled ? "" : "（已禁用）") + Name;
    }

    private sealed class InstWorldEntry
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public DateTime Time { get; set; }
        public string Display { get; set; } = "";
    }
}
