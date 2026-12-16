using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CometLauncher.Services;

/// <summary>把一行命令交给系统终端（cmd.exe）执行，并把输出抓回来。</summary>
public static class SystemShell
{
    private static Encoding? _oem;

    /// <summary>cmd 输出按 OEM 代码页（中文系统 936）解码</summary>
    private static Encoding OemEncoding
    {
        get
        {
            if (_oem != null) return _oem;
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch
            {
                try { _oem = Encoding.GetEncoding(936); }
                catch { _oem = Encoding.UTF8; }
            }

            return _oem;
        }
    }

    public static async Task<string?> RunAsync(string command, int timeoutMs = 20000)
    {
        if (string.IsNullOrWhiteSpace(command)) return "用法：#<系统命令>，例如 #dir";

        var startInfo = new ProcessStartInfo("cmd.exe", "/d /c " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = OemEncoding,
            StandardErrorEncoding = OemEncoding,
            WorkingDirectory = AppContext.BaseDirectory
        };

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();

        void Collect(object? _, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (output) output.AppendLine(e.Data);
        }

        process.OutputDataReceived += Collect;
        process.ErrorDataReceived += Collect;

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return "启动 cmd 失败：" + ex.Message;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var exited = await Task.Run(() => process.WaitForExit(timeoutMs));
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* 已经退出了 */ }
            return $"命令超过 {timeoutMs / 1000} 秒没结束，已终止（交互式程序请用 #start）";
        }

        process.WaitForExit();   // 等异步输出回调把最后几行吐完

        string text;
        lock (output) text = output.ToString().TrimEnd();
        return text.Length == 0 ? "（命令没有输出，退出码 " + process.ExitCode + "）" : text;
    }
}
