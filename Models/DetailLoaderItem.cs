using System.ComponentModel;

namespace CometLauncher.Models;

/// <summary>下载页「版本详情」里的加载器选项（一行一个）：纯原版 / Fabric / Quilt / Forge / NeoForge。</summary>
public sealed class DetailLoaderItem : INotifyPropertyChanged
{
    public string Tag { get; init; } = "";
    public string Name { get; init; } = "";

    private string _status = "";
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
