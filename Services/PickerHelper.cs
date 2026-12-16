using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace CometLauncher.Services;

/// <summary>非打包 WinUI 3 应用使用系统选择器时必须挂上窗口句柄</summary>
public static class PickerHelper
{
    [ComImport]
    [Guid("3E68D4BD-7135-4D10-8018-9FB6D9F33FA1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface IInitializeWithWindow
    {
        void Initialize(IntPtr hwnd);
    }

    /// <summary>把窗口句柄挂到选择器上；优先用 WinAppSDK 自带的实现，失败再退回手写 ComImport</summary>
    private static void Init(object picker, IntPtr hwnd)
    {
        try
        {
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }
        catch (Exception ex)
        {
            LogHub.Write("选择器挂窗口句柄失败，改用手写接口：" + ex.Message);
            ((IInitializeWithWindow)picker).Initialize(hwnd);
        }
    }

    /// <summary>最近一次选择器失败的原因；成功或用户取消时为空</summary>
    public static string? LastError { get; private set; }

    // ===== Win32 版文件选择框 =====
    // WinRT 的 FileOpenPicker 在非打包 / 提权 / 某些精简系统上会直接失败（异常消息还可能是空的），
    // 所以关键路径改走 comdlg32：Vista 之后它内部同样是 IFileDialog，界面是现代的，兼容性反而最好。

    // 字段全部用 blittable 类型（字符串一律走 IntPtr 手动分配）：
    // 结构体里放 StringBuilder / string 会让 Marshal.SizeOf 算不出大小（ArgumentException 0x80070057）。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public IntPtr lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public IntPtr lpstrInitialDir;
        public IntPtr lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public IntPtr lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public IntPtr lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetOpenFileNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileName(ref OpenFileName ofn);

    /// <summary>打开文件选择框（Win32 实现），返回路径；取消或失败返回 null</summary>
    /// <param name="filter">形如 <c>视频文件\0*.mp4;*.mkv\0所有文件\0*.*\0</c>（分隔符是真 NUL）</param>
    public static string? PickFileWin32(IntPtr hwnd, string title, string filter, string? initialDir = null)
    {
        const int OFN_EXPLORER = 0x00080000;
        const int OFN_FILEMUSTEXIST = 0x00001000;
        const int OFN_PATHMUSTEXIST = 0x00000800;
        const int OFN_NOCHANGEDIR = 0x00000008;
        const int MaxFile = 4096;

        LastError = null;

        var filterPtr = IntPtr.Zero;
        var titlePtr = IntPtr.Zero;
        var dirPtr = IntPtr.Zero;
        var filePtr = IntPtr.Zero;

        try
        {
            filterPtr = Marshal.StringToHGlobalUni(filter);   // 内嵌 NUL 会原样复制，末尾自动补 NUL
            titlePtr = Marshal.StringToHGlobalUni(title);
            if (!string.IsNullOrWhiteSpace(initialDir)) dirPtr = Marshal.StringToHGlobalUni(initialDir);

            filePtr = Marshal.AllocHGlobal(MaxFile * sizeof(char));
            Marshal.WriteInt16(filePtr, 0);                   // 缓冲区首字符置空

            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf(typeof(OpenFileName)),
                hwndOwner = hwnd,
                lpstrFilter = filterPtr,
                nFilterIndex = 1,
                lpstrFile = filePtr,
                nMaxFile = MaxFile,
                lpstrTitle = titlePtr,
                lpstrInitialDir = dirPtr,
                Flags = OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
            };

            if (!GetOpenFileName(ref ofn))
            {
                var code = Marshal.GetLastWin32Error();
                // 0 / 1223 都是「用户取消」，不算错误
                if (code is not 0 and not 1223) LastError = "Win32 错误 " + code;
                return null;
            }

            var path = Marshal.PtrToStringUni(filePtr);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + ") " + ex.Message;
            LogHub.Write("打开文件选择框失败：" + LastError);
            return null;
        }
        finally
        {
            if (filterPtr != IntPtr.Zero) Marshal.FreeHGlobal(filterPtr);
            if (titlePtr != IntPtr.Zero) Marshal.FreeHGlobal(titlePtr);
            if (dirPtr != IntPtr.Zero) Marshal.FreeHGlobal(dirPtr);
            if (filePtr != IntPtr.Zero) Marshal.FreeHGlobal(filePtr);
        }
    }

    // ===== Win32 版文件夹选择框 =====
    // WinRT 的 FolderPicker 在非打包 / 提权环境下会直接抛异常，连消息都是空的，
    // 所以文件夹也走 shell32 的 SHBrowseForFolder（BIF_NEWDIALOGSTYLE 就是资源管理器那种树）。

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BrowseInfo
    {
        public IntPtr hwndOwner;
        public IntPtr pidlRoot;
        public IntPtr pszDisplayName;
        public IntPtr lpszTitle;
        public uint ulFlags;
        public IntPtr lpfn;
        public IntPtr lParam;
        public int iImage;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SHBrowseForFolder(ref BrowseInfo lpbi);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, IntPtr pszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    /// <summary>打开文件夹选择框（Win32 实现），返回路径；取消或失败返回 null</summary>
    public static string? PickFolderWin32(IntPtr hwnd, string title = "选择文件夹")
    {
        const uint BIF_RETURNONLYFSDIRS = 0x0001;
        const uint BIF_EDITBOX = 0x0010;
        const uint BIF_NEWDIALOGSTYLE = 0x0040;
        const int MaxPath = 1024;

        LastError = null;

        var titlePtr = IntPtr.Zero;
        var displayPtr = IntPtr.Zero;
        var pathPtr = IntPtr.Zero;
        var pidl = IntPtr.Zero;

        try
        {
            titlePtr = Marshal.StringToHGlobalUni(title);
            displayPtr = Marshal.AllocHGlobal(MaxPath * sizeof(char));
            pathPtr = Marshal.AllocHGlobal(MaxPath * sizeof(char));
            Marshal.WriteInt16(displayPtr, 0);
            Marshal.WriteInt16(pathPtr, 0);

            var bi = new BrowseInfo
            {
                hwndOwner = hwnd,
                pszDisplayName = displayPtr,
                lpszTitle = titlePtr,
                ulFlags = BIF_RETURNONLYFSDIRS | BIF_EDITBOX | BIF_NEWDIALOGSTYLE
            };

            pidl = SHBrowseForFolder(ref bi);
            if (pidl == IntPtr.Zero) return null;    // 用户取消

            if (!SHGetPathFromIDListW(pidl, pathPtr))
            {
                LastError = "取不到所选目录的路径";
                return null;
            }

            var path = Marshal.PtrToStringUni(pathPtr);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + ") " + ex.Message;
            LogHub.Write("打开文件夹选择框失败：" + LastError);
            return null;
        }
        finally
        {
            if (titlePtr != IntPtr.Zero) Marshal.FreeHGlobal(titlePtr);
            if (displayPtr != IntPtr.Zero) Marshal.FreeHGlobal(displayPtr);
            if (pathPtr != IntPtr.Zero) Marshal.FreeHGlobal(pathPtr);
            if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
        }
    }

    /// <summary>选择文件夹，返回路径；取消返回 null。先试 WinRT，抛异常就退回 Win32</summary>
    public static async Task<string?> PickFolderAsync(IntPtr hwnd)
    {
        LastError = null;
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add("*");
            Init(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            LogHub.Write("WinRT 文件夹选择框不可用（" + ex.Message + "），改用 Win32。");
            return PickFolderWin32(hwnd);
        }
    }

    /// <summary>选择单个文件，返回路径；取消返回 null</summary>
    public static async Task<string?> PickFileAsync(IntPtr hwnd, params (string 名称, string 扩展名)[] filters)
    {
        LastError = null;
        try
        {
            var picker = new FileOpenPicker { ViewMode = PickerViewMode.List };
            var any = false;
            foreach (var (_, ext) in filters)
            {
                var e = ext.TrimStart('*', '.');
                if (string.IsNullOrWhiteSpace(e)) continue;
                picker.FileTypeFilter.Add("." + e);
                any = true;
            }
            if (!any) picker.FileTypeFilter.Add("*");
            Init(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + ") " + ex.Message;
            LogHub.Write("打开文件选择框失败：" + LastError);
            return null;
        }
    }

    /// <summary>在资源管理器中打开目录</summary>
    public static void OpenInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true
                });
        }
        catch
        {
            // 打开失败忽略
        }
    }

    /// <summary>递归统计目录大小（字节）</summary>
    public static long GetDirectorySize(string path)
    {
        long size = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { size += new FileInfo(f).Length; } catch { /* 忽略无法访问的文件 */ }
            }
        }
        catch
        {
            // 目录不可访问时按 0 处理
        }
        return size;
    }

    /// <summary>删除目录下所有文件与子目录，返回释放的字节数</summary>
    public static long ClearDirectory(string path)
    {
        if (!Directory.Exists(path)) return 0;
        var size = GetDirectorySize(path);
        try { Directory.Delete(path, true); } catch { /* 部分文件被占用时忽略 */ }
        return size;
    }

    /// <summary>删除目录下所有 .part 临时文件，返回释放的字节数</summary>
    public static long ClearPartFiles(string root)
    {
        if (!Directory.Exists(root)) return 0;
        long size = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories))
            {
                try { size += new FileInfo(f).Length; File.Delete(f); } catch { /* 忽略 */ }
            }
        }
        catch
        {
            // 忽略遍历失败
        }
        return size;
    }

    /// <summary>递归复制目录内容（已存在则覆盖）</summary>
    public static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);

        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, dir.Substring(source.Length).TrimStart('\\', '/')));

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, file.Substring(source.Length).TrimStart('\\', '/'));
            try
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(file, target, true);
            }
            catch
            {
                // 单个文件复制失败不中断
            }
        }
    }

    /// <summary>格式化字节数</summary>
    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:F0} {units[i]}" : $"{v:F1} {units[i]}";
    }
}
