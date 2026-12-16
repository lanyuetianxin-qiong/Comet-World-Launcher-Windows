using System.Text;

namespace CometLauncher.Services;

/// <summary>一条命令的执行上下文：原文 / 命令名 / 切好的参数</summary>
public sealed class ShellContext
{
    public string Raw { get; init; } = "";
    public string Name { get; init; } = "";
    public IReadOnlyList<string> Args { get; init; } = Array.Empty<string>();

    /// <summary>参数原文（去掉命令名，保留空格；整段文本类命令用它）</summary>
    public string ArgsText { get; init; } = "";

    public string Arg(int index) => index >= 0 && index < Args.Count ? Args[index] : "";

    public string ArgsFrom(int index) =>
        index >= Args.Count ? "" : string.Join(' ', Args.Skip(index));

    public int IntArg(int index, int fallback) =>
        int.TryParse(Arg(index), out var value) ? value : fallback;

    public bool HasArg(string value) =>
        Args.Any(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase));
}

/// <summary>一条命令：名字 / 别名 / 用法 / 说明 / 分组 / 处理函数 / 补全候选</summary>
public sealed class ShellCommand
{
    public string Name { get; init; } = "";
    public string[] Aliases { get; init; } = Array.Empty<string>();
    public string Usage { get; init; } = "";
    public string Description { get; init; } = "";
    public string Group { get; init; } = "常规";
    public Func<ShellContext, Task<string?>> Handler { get; init; } = _ => Task.FromResult<string?>(null);

    /// <summary>Tab 补全候选：传入已输入的参数，返回可能的取值（不用带命令名）</summary>
    public Func<IReadOnlyList<string>, IEnumerable<string>>? Suggest { get; init; }
}

/// <summary>极简 shell：命令注册表 + 参数解析 + 自动帮助 + Tab 补全。</summary>
public sealed class Shell
{
    private readonly List<ShellCommand> _commands = new();
    private readonly Dictionary<string, ShellCommand> _index = new(StringComparer.OrdinalIgnoreCase);

    public string Prompt { get; set; } = "❯";
    public IReadOnlyList<ShellCommand> Commands => _commands;

    /// <summary>以 # 开头的行交给宿主的外部终端执行（启动器里接的是 cmd.exe）。</summary>
    public Func<string, Task<string?>>? SystemHandler { get; set; }

    /// <summary>帮助末尾关于 # 的提示，宿主可以覆盖</summary>
    public string SystemHint { get; set; } = "#<系统命令>   交给 Windows 终端执行，例如 #dir / #ipconfig";

    public Shell Add(ShellCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Name)) return this;
        _commands.Add(command);
        _index[command.Name] = command;
        foreach (var alias in command.Aliases)
            if (!string.IsNullOrWhiteSpace(alias)) _index[alias] = command;
        return this;
    }

    public Shell Add(string name, string usage, string description, string group,
        Func<ShellContext, Task<string?>> handler, params string[] aliases) =>
        Add(new ShellCommand
        {
            Name = name,
            Usage = usage,
            Description = description,
            Group = group,
            Handler = handler,
            Aliases = aliases
        });

    public Shell Add(string name, string usage, string description, string group,
        Func<ShellContext, Task<string?>> handler,
        Func<IReadOnlyList<string>, IEnumerable<string>> suggest, params string[] aliases) =>
        Add(new ShellCommand
        {
            Name = name,
            Usage = usage,
            Description = description,
            Group = group,
            Handler = handler,
            Aliases = aliases,
            Suggest = suggest
        });

    public bool Has(string name) => _index.ContainsKey(name);

    // ================= 执行 =================

    public async Task<string?> ExecuteAsync(string line)
    {
        // # 开头：整行转给系统终端，不做自己的分词
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('#'))
        {
            var external = trimmed[1..].Trim();
            if (external.Length == 0) return "用法：#<系统命令>，例如 #dir";
            if (SystemHandler == null) return "当前宿主没有接系统终端。";

            try
            {
                return await SystemHandler(external);
            }
            catch (Exception ex)
            {
                return "系统终端执行出错：" + ex.Message;
            }
        }

        var tokens = Tokenize(line, out var argsText);
        if (tokens.Count == 0) return null;

        var name = tokens[0];
        var args = tokens.Skip(1).ToList();

        if (name is "help" or "?" or "/?")
            return HelpText(args.Count > 0 ? args[0] : null);

        if (!_index.TryGetValue(name, out var command))
            return $"未知命令：{name}（输入 help 查看全部命令，Tab 可补全）";

        var ctx = new ShellContext
        {
            Raw = line,
            Name = command.Name,
            Args = args,
            ArgsText = argsText
        };

        try
        {
            return await command.Handler(ctx);
        }
        catch (Exception ex)
        {
            return $"命令「{command.Name}」执行出错：{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>按空格切词，支持双引号包住带空格的参数</summary>
    private static List<string> Tokenize(string line, out string argsText)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        var endOfFirst = -1;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                inQuote = !inQuote;
                continue;
            }

            if (!inQuote && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    if (tokens.Count == 1) endOfFirst = i;
                }
                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0) tokens.Add(current.ToString());
        argsText = endOfFirst >= 0 ? line[(endOfFirst + 1)..].Trim() : "";
        return tokens;
    }

    // ================= 帮助 =================

    public string HelpText(string? topic)
    {
        if (!string.IsNullOrWhiteSpace(topic))
        {
            if (!_index.TryGetValue(topic.Trim(), out var cmd))
                return $"没有这条命令：{topic}";

            var sb = new StringBuilder();
            sb.AppendLine(cmd.Usage);
            sb.AppendLine("  " + cmd.Description);
            if (cmd.Aliases.Length > 0)
                sb.AppendLine("  别名：" + string.Join(" / ", cmd.Aliases));
            if (cmd.Suggest != null)
            {
                var values = cmd.Suggest(Array.Empty<string>()).Take(12).ToList();
                if (values.Count > 0) sb.AppendLine("  可选：" + string.Join(" / ", values));
            }
            return sb.ToString().TrimEnd();
        }

        var width = Math.Clamp(_commands.Max(c => c.Usage.Length), 12, 46);
        var text = new StringBuilder();
        text.AppendLine($"Comet World 终端 · 共 {_commands.Count} 条命令（help <命令> 看详情，Tab 补全）");
        text.AppendLine("  " + SystemHint);

        foreach (var group in _commands.GroupBy(c => c.Group))
        {
            text.AppendLine();
            text.AppendLine("[" + group.Key + "]");
            foreach (var cmd in group)
            {
                var usage = cmd.Usage.PadRight(width);
                text.AppendLine("  " + usage + "  " + cmd.Description);
            }
        }

        return text.ToString().TrimEnd();
    }

    // ================= Tab 补全 =================

    /// <summary>传入光标前的整行文本，返回可替换成整行的候选</summary>
    public IReadOnlyList<string> Complete(string lineBeforeCaret)
    {
        var text = lineBeforeCaret ?? "";
        var endsWithSpace = text.Length > 0 && char.IsWhiteSpace(text[^1]);
        var tokens = Tokenize(text.TrimEnd(), out _);

        // 第一个词：补命令名
        if (tokens.Count == 0 || (tokens.Count == 1 && !endsWithSpace))
        {
            var prefix = tokens.Count == 1 ? tokens[0] : "";
            return _commands
                .SelectMany(c => new[] { c.Name }.Concat(c.Aliases))
                .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n)
                .ToList();
        }

        // 后续参数：从命令自己的候选里挑
        if (!_index.TryGetValue(tokens[0], out var command) || command.Suggest == null)
            return Array.Empty<string>();

        var args = tokens.Skip(1).ToList();
        var last = endsWithSpace ? "" : args[^1];
        var head = endsWithSpace ? args : args.Take(args.Count - 1).ToList();

        return command.Suggest(head)
            .Where(v => v.StartsWith(last, StringComparison.OrdinalIgnoreCase))
            .Select(v => command.Name + " " + string.Join(' ', head.Append(v)))
            .ToList();
    }
}
