# 把 Assets 下的图片 / 音频 / 视频打成一个 Assets.pak（输出在 Assets 目录），由 csproj 复制到输出目录。
# 用法：在项目根目录执行  powershell -ExecutionPolicy Bypass -File Tools\pack-assets.ps1
#
# 注意：本仓库直接以 Assets\Assets.pak 的形式提供素材（源码里只有 app.ico、blocks、Fonts），
# 所以正常情况下不需要运行本脚本；要改素材，先把原始图片 / 音频 / 视频放回 Assets 再运行。

param(
    [string]$ProjectDir = (Split-Path -Parent $PSScriptRoot)
)

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$assetsDir = Join-Path $ProjectDir 'Assets'
$pakPath = Join-Path $assetsDir 'Assets.pak'   # 资源包自己也放在 Assets 里

if (-not (Test-Path $assetsDir)) {
    Write-Error "找不到 Assets 目录：$assetsDir"
    exit 1
}

# 要进包的扩展名：图片、图标、音频、视频
$exts = @('.png', '.ico', '.jpg', '.jpeg', '.bmp', '.gif', '.webp', '.mp3', '.wav', '.ogg', '.mp4', '.webm', '.mov')

# 不进包的素材：logo.png 是 2080×2012 的原始品牌图（界面用的是 256px 的 logo-icon.png）
$excluded = @('logo.png')

$files = Get-ChildItem $assetsDir -Recurse -File | Where-Object {
    $exts -contains $_.Extension.ToLower() -and
    $_.FullName -notlike "*$([System.IO.Path]::DirectorySeparatorChar)Fonts$([System.IO.Path]::DirectorySeparatorChar)*" -and
    $excluded -notcontains $_.FullName.Substring($assetsDir.Length + 1).Replace('\', '/')
}

# 没有素材就直接失败：绝不能用空包覆盖掉仓库里现成的 Assets.pak
if ($files.Count -eq 0) {
    Write-Error "Assets 里没有可打包的素材（图片 / 音频 / 视频）。本仓库以 Assets\Assets.pak 提供素材，源码里只保留 app.ico、blocks、Fonts；要重新打包请先把素材放回 Assets。"
    exit 1
}

if (Test-Path $pakPath) { Remove-Item $pakPath -Force }

$zip = [System.IO.Compression.ZipFile]::Open($pakPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files) {
        # 包内条目名用 / 分隔，与代码里的 "videos/background.mp4" 一致
        $rel = $file.FullName.Substring($assetsDir.Length + 1).Replace('\', '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $file.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
        Write-Host ("  + " + $rel)
    }
}
finally {
    $zip.Dispose()
}

$mb = [math]::Round((Get-Item $pakPath).Length / 1MB, 2)
Write-Host ("已生成 " + $pakPath + "  (" + $files.Count + " 个文件, " + $mb + " MB)")
