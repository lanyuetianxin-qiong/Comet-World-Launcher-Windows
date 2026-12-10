using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CometLauncher.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace CometLauncher;

/// <summary>独立的运行日志窗口（F3 打开）</summary>
public sealed class LogWindow : Window
{
    // 日志正文用虚拟化 ListView：只有屏幕内的行会被真正排版，
    // 追加一行几乎不花时间（以前用 RichTextBlock 单段落，每加一行都要重排全部内容，
    // 而 WinUI 所有窗口共用一个 UI 线程，日志窗口一排版主界面就跟着卡一下）
    private readonly ListView _logList = new();
    private readonly ObservableCollection<string> _lines = new();
    private ScrollViewer? _logScroll;
    private bool _autoScroll = true;
    private bool _scrollPending;
    private readonly TextBox _input;
    private readonly FontFamily _mono = new("Consolas");

    private readonly List<string> _history = new();
    private int _historyIndex;

    // 日志先攒进缓冲区，由定时器批量刷新
    private readonly System.Text.StringBuilder _pending = new();
    private readonly object _pendingGate = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _flushTimer;

    /// <summary>保留的行数上限。列表是虚拟化的，留多一点只占内存，不增加排版开销</summary>
    private const int MaxLines = 400;
    private const int TrimBatch = 100;

    /// <summary>窗口是否在前台：后台时不排版，等回到前台一次性补</summary>
    private bool _active = true;

    /// <summary>命令表：主窗口在创建日志窗口时挂上。窗口只负责输入解析和显示。</summary>
    public Shell? Shell { get; set; }

    public LogWindow()
    {
        Title = "运行日志 · Comet World";

        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x0E, 0x16, 0x24)),
            Padding = new Thickness(0)
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部工具条
        var header = new Grid { Padding = new Thickness(16, 12, 16, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = "运行日志",
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center
        });

        var clear = new Button
        {
            Content = "清空",
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 4),
            Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(7)
        };
        clear.Click += (_, _) => LogHub.Clear();
        Grid.SetColumn(clear, 1);
        header.Children.Add(clear);
        root.Children.Add(header);

        // 日志正文：虚拟化列表（自带滚动），容器样式压到最薄，看起来还是一条条紧凑的文字
        _logList.ItemsSource = _lines;
        _logList.SelectionMode = ListViewSelectionMode.None;
        _logList.IsItemClickEnabled = false;
        _logList.BorderThickness = new Thickness(0);
        _logList.Background = new SolidColorBrush(Colors.Transparent);
        _logList.Padding = new Thickness(0, 4, 0, 10);
        _logList.ItemContainerTransitions = null;

        var itemStyle = new Style(typeof(ListViewItem));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 0, 16, 0)));
        itemStyle.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
        itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Colors.Transparent)));
        itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        itemStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Top));
        _logList.ItemContainerStyle = itemStyle;

        _logList.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
            "<TextBlock Text='{Binding}' FontFamily='Consolas' FontSize='12.5'" +
            " TextWrapping='Wrap' Foreground='#E0FFFFFF' Margin='0,1,0,1'/></DataTemplate>");

        // 往上滚就停止自动跟随
        _logList.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler((_, e) =>
            {
                if (e.GetCurrentPoint(_logList).Properties.MouseWheelDelta > 0) _autoScroll = false;
            }), handledEventsToo: true);

        // 滚回底部再恢复跟随（ScrollViewer 要等模板展开后才有）
        _logList.Loaded += (_, _) =>
        {
            _logScroll = FindScrollViewer(_logList);
            if (_logScroll != null)
                _logScroll.ViewChanged += (_, _) =>
                {
                    if (_logScroll!.ScrollableHeight - _logScroll.VerticalOffset < 48) _autoScroll = true;
                };
        };

        Grid.SetRow(_logList, 1);
        root.Children.Add(_logList);

        // 底部终端输入
        var inputBar = new Grid
        {
            Padding = new Thickness(16, 8, 16, 12),
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF))
        };
        inputBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var prompt = new TextBlock
        {
            Text = "❯",
            FontFamily = _mono,
            FontSize = 14,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xF2, 0xC0, 0x4A))
        };
        inputBar.Children.Add(prompt);

        _input = new TextBox
        {
            PlaceholderText = "help 看命令 · Tab 补全 · ↑↓ 历史",
            FontFamily = _mono,
            FontSize = 13,
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = new SolidColorBrush(Colors.White),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 2, 0, 2)
        };
        // 覆盖 TextBox 主题资源以匹配深色底
        var inputRes = _input.Resources;
        foreach (var key in new[]
                 {
                     "TextControlBackground", "TextControlBackgroundPointerOver",
                     "TextControlBackgroundFocused", "TextControlBackgroundDisabled"
                 })
            inputRes[key] = new SolidColorBrush(Colors.Transparent);
        foreach (var key in new[]
                 {
                     "TextControlBorderBrush", "TextControlBorderBrushPointerOver",
                     "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled"
                 })
            inputRes[key] = new SolidColorBrush(Colors.Transparent);
        foreach (var key in new[]
                 {
                     "TextControlForeground", "TextControlForegroundPointerOver",
                     "TextControlForegroundFocused"
                 })
            inputRes[key] = new SolidColorBrush(Colors.White);
        inputRes["TextControlPlaceholderForeground"] =
            new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
        inputRes["TextControlPlaceholderForegroundPointerOver"] =
            new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
        inputRes["TextControlPlaceholderForegroundFocused"] =
            new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));

        _input.KeyDown += Input_KeyDown;
        Grid.SetColumn(_input, 1);
        inputBar.Children.Add(_input);

        Grid.SetRow(inputBar, 2);
        root.Children.Add(inputBar);

        Content = root;

        AppendLines(LogHub.Tail(400).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        LogHub.LineAdded += OnLineAdded;
        LogHub.Cleared += OnCleared;

        _flushTimer = DispatcherQueue.CreateTimer();
        _flushTimer.Interval = TimeSpan.FromMilliseconds(500);
        // 低优先级排队：排版再慢也排在鼠标/键盘/动画之后，不让日志窗口把主界面卡住
        _flushTimer.Tick += (_, _) =>
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FlushPending);
        _flushTimer.Start();

        Closed += (_, _) =>
        {
            LogHub.LineAdded -= OnLineAdded;
            LogHub.Cleared -= OnCleared;
            _flushTimer?.Stop();
            _flushTimer = null;
        };

        // 只在真正变为激活态时补日志、抢焦点。以前每次激活状态变化（包括失活）都抢焦点，
        // 点一下主窗口 → 日志窗口失活 → 又 Programmatic 抢回焦点 → 系统重新激活日志窗口，
        // 而鼠标还在主窗口上又把它抢回去，两个窗口反复互相抢激活，共用一个 UI 线程，
        // 表现就是日志窗口狂闪、主窗口卡顿。失活时什么都不做即可掐断这个循环。
        Activated += (_, e) =>
        {
            var nowActive = e.WindowActivationState != WindowActivationState.Deactivated;
            _active = nowActive;
            if (!nowActive) return;
            FlushPending();
            FocusInput();
        };
        // TextBox 模板自带一个清空按钮，深色面板上像个残影，进模板里把它藏掉
        _input.Loaded += (_, _) => HideClearButton(_input);
        root.Loaded += (_, _) => FocusInput();

        try { AppWindow.ResizeClient(new SizeInt32(900, 620)); }
        catch { /* 部分环境下无法调整尺寸，忽略 */ }
    }

    // ================= 终端 =================

    private void FocusInput()
    {
        // 后台不抢焦点；已有焦点（比如用户正点着输入框）也不再重复抢，避免引发窗口激活抖动
        if (!_active || _input.FocusState != FocusState.Unfocused) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                _input.Focus(FocusState.Programmatic);
                _input.SelectionStart = _input.Text.Length;
            }
            catch
            {
                // 窗口正在关闭时忽略
            }
        });
    }

    private void Input_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                RunCommand();
                break;

            case VirtualKey.Tab:
                e.Handled = true;
                CompleteInput();
                break;

            case VirtualKey.Escape:
                e.Handled = true;
                _input.Text = string.Empty;
                break;

            case VirtualKey.Up:
                e.Handled = true;
                BrowseHistory(-1);
                break;

            case VirtualKey.Down:
                e.Handled = true;
                BrowseHistory(1);
                break;
        }
    }

    /// <summary>Tab 补全：唯一候选直接填上，多个候选列出来（再按一次 Tab 也不会乱）</summary>
    private void CompleteInput()
    {
        if (Shell == null) return;

        var caret = Math.Clamp(_input.SelectionStart, 0, _input.Text.Length);
        var before = _input.Text[..caret];

        IReadOnlyList<string> candidates;
        try
        {
            candidates = Shell.Complete(before);
        }
        catch
        {
            return;
        }

        if (candidates.Count == 0) return;

        if (candidates.Count == 1)
        {
            var filled = candidates[0] + " ";
            _input.Text = filled + _input.Text[caret..];
            _input.SelectionStart = filled.Length;
            return;
        }

        LogHub.Write("  " + string.Join("   ", candidates));
    }

    private void BrowseHistory(int delta)
    {
        if (_history.Count == 0) return;

        _historyIndex = Math.Clamp(_historyIndex + delta, 0, _history.Count);
        _input.Text = _historyIndex >= _history.Count ? string.Empty : _history[_historyIndex];
        _input.SelectionStart = _input.Text.Length;
    }

    private async void RunCommand()
    {
        var line = (_input.Text ?? string.Empty).Trim();
        if (line.Length == 0) return;

        _input.Text = string.Empty;

        if (_history.Count == 0 || _history[^1] != line) _history.Add(line);
        _historyIndex = _history.Count;

        LogHub.Write("❯ " + line);
        FlushPending();     // 自己敲的命令要立刻看到回显，不能等下一拍

        // 外部命令：& 开头交给 cmd， # 开头交给 PowerShell
        if (line[0] == '&' || line[0] == '#')
        {
            RunExternal(line[0], line[1..].Trim());
            return;
        }

        if (Shell == null)
        {
            LogHub.Write("  终端还没接上命令表。");
            return;
        }

        string? output;
        try
        {
            output = await Shell.ExecuteAsync(line);
        }
        catch (Exception ex)
        {
            output = "命令执行出错：" + ex.Message;
        }

        if (string.IsNullOrWhiteSpace(output)) return;

        foreach (var text in output.Replace("\r", string.Empty).Split('\n'))
            LogHub.Write("  " + text);

        FlushPending();
    }

    /// <summary>外部命令：& 交给 cmd，# 交给 PowerShell，输出回显到日志窗口</summary>
    private void RunExternal(char prefix, string command)
    {
        if (command.Length == 0)
        {
            LogHub.Write("  用法：& dir    或    # Get-ChildItem");
            return;
        }

        var fileName = prefix == '&' ? "cmd.exe" : "powershell.exe";

        string arguments;
        if (prefix == '&')
        {
            arguments = "/c chcp 65001 >nul & " + command;      // 先切 UTF-8，免得中文输出乱码
        }
        else
        {
            // PowerShell 5.1 默认按系统 ANSI 输出中文，直接按 UTF-8 解码就是乱码。
            // 这里在脚本开头强制把输出编码切成 UTF-8；
            // 用 -EncodedCommand 传 Base64(UTF-16LE)，命令里的引号 / 中文都不会被转义破坏。
            var script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                         "$OutputEncoding=[Text.Encoding]::UTF8; " + command;

            arguments = "-NoProfile -EncodedCommand " +
                        Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            var proc = new System.Diagnostics.Process { StartInfo = psi };

            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    DispatcherQueue.TryEnqueue(() => LogHub.Write("  " + e.Data));
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    DispatcherQueue.TryEnqueue(() => LogHub.Write("  [err] " + e.Data));
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            LogHub.Write("  执行失败（" + fileName + "）：" + ex.Message);
        }
    }

    // ================= 日志显示 =================

    /// <summary>只入缓冲，不碰界面（可能在任意线程被调用）</summary>
    private void OnLineAdded(string line)
    {
        lock (_pendingGate)
        {
            _pending.Append(line).Append('\n');
            // 缓冲本身也要设上限，别在极端刷屏时把内存吃掉
            if (_pending.Length > 200_000) _pending.Remove(0, _pending.Length - 100_000);
        }
    }

    /// <summary>把攒下的日志批量追加进 RichTextBlock（每拍最多 60 行，窗口在后台时不动）</summary>
    private void FlushPending()
    {
        // 窗口在后台就别排版了：WinUI 3 所有窗口共用同一个 UI 线程，
        // 这边排一次上千行会把主窗口的菜单动画、视频渲染一起卡住。
        if (!_active) return;

        string batch;
        lock (_pendingGate)
        {
            if (_pending.Length == 0) return;
            batch = _pending.ToString();
            _pending.Clear();
        }

        // 日志刷得太猛时丢掉前面：否则刷新永远追不上，界面会一直滚动、一直闪
        if (batch.Length > 60_000)
        {
            var tail = batch[^40_000..];
            var cut = tail.IndexOf('\n');
            if (cut >= 0 && cut + 1 < tail.Length) tail = tail[(cut + 1)..];
            batch = "（日志输出过快，前面的已省略）\n" + tail;
        }

        var lines = batch.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        // 每拍只显示「最新的尾部」：超出的直接丢掉，绝不塞回缓冲。
        // 以前是把剩下的塞回缓冲，游戏启动那种每秒上千行的输出会让缓冲永远排不空，
        // 于是每一拍都在重排 + 追滚动，表现就是窗口狂闪、UI 线程被占满、主界面点不动。
        const int maxPerFlush = 60;
        if (lines.Length > maxPerFlush)
            lines = lines[^maxPerFlush..];

        AppendLines(lines);
    }

    /// <summary>把行加进列表；超出上限时一次砍掉一批最老的</summary>
    private void AppendLines(IEnumerable<string> lines)
    {
        var added = false;
        foreach (var line in lines)
        {
            _lines.Add(line);
            added = true;
        }

        if (_lines.Count > MaxLines)
        {
            var drop = Math.Min(_lines.Count - MaxLines + TrimBatch, _lines.Count);
            for (var i = 0; i < drop; i++) _lines.RemoveAt(0);
        }

        if (added) ScrollToEnd();
    }

    private void OnCleared() => DispatcherQueue.TryEnqueue(() =>
    {
        _lines.Clear();
        _autoScroll = true;
    });

    /// <summary>自动跟随到底部（只在贴底状态下做，滚上去看历史时不打扰）</summary>
    private void ScrollToEnd()
    {
        if (!_autoScroll || _scrollPending || _lines.Count == 0) return;
        _scrollPending = true;

        DispatcherQueue.TryEnqueue(() =>
        {
            _scrollPending = false;
            try
            {
                _logList.ScrollIntoView(_lines[^1]);
            }
            catch
            {
                // 窗口收尾阶段列表可能已经不可用，忽略
            }
        });
    }

    /// <summary>沿可视化树找 ListView 内部的 ScrollViewer（判断是否贴底用）</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;

            var found = FindScrollViewer(child);
            if (found != null) return found;
        }

        return null;
    }

    private static bool HideClearButton(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button && button.Name == "DeleteButton")
            {
                // 用 IsHitTestVisible 代替 Visibility 隐藏按钮
                button.Opacity = 0;
                button.IsHitTestVisible = false;
                return true;
            }

            if (HideClearButton(child)) return true;
        }

        return false;
    }
}
