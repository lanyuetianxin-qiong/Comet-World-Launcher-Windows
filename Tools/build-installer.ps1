# 一键出安装包：先 Release 发布（散装，不用单文件），再用 WiX 打成 MSI。
# 用法（项目根目录）：powershell -NoProfile -ExecutionPolicy Bypass -File Tools\build-installer.ps1
# 依赖：WiX 5（dotnet tool install --global wix --version 5.0.2）

param(
    [string]$ProjectDir = (Split-Path -Parent $PSScriptRoot),
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

# MSBuild 路径不写死：不同机器上 VS 版本与安装位置都不一样，
# 优先用环境变量 MSBUILD_EXE，其次用 vswhere 找最新的带 MSBuild 组件的实例
$msbuild = $env:MSBUILD_EXE
if ([string]::IsNullOrWhiteSpace($msbuild)) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild `
                    -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
    }
}
if ([string]::IsNullOrWhiteSpace($msbuild) -or -not (Test-Path $msbuild)) {
    throw "找不到 MSBuild：请安装 Visual Studio（含「WinUI 应用开发」工作负载），或用环境变量 MSBUILD_EXE 指定 MSBuild.exe 完整路径"
}

$csproj = Join-Path $ProjectDir 'CometLauncher.csproj'

if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw "找不到 wix，请先执行：dotnet tool install --global wix --version 5.0.2"
}

# 正在运行的启动器会锁住 exe，先提醒
if (Get-Process CometWorld -ErrorAction SilentlyContinue) {
    throw 'CometWorld.exe 正在运行，先关掉再打包'
}

# MSI 的 ProductVersion 限制：major/minor < 256、build < 65536
# 用「2000 年以来的天数」当 build，随日期稳定递增，又不会越界
$build = [int]((Get-Date).Date - (Get-Date '2000-01-01')).TotalDays
$version = "1.0.$build"
$today = (Get-Date).ToString('yyyy.MM.dd')

# 载荷目录放在 obj 下：每次打包前整个删掉重建，
# 这样上次发布剩下的旧 dll / 旧资源不会混进安装包，也不会碰到 bin 里的用户数据。
$payload = Join-Path $ProjectDir 'obj\installer-payload'
if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Path $payload -Force | Out-Null

Write-Host "== 1/3 清理载荷目录 $payload"
Write-Host "== 2/3 发布 Release ($today, MSI 版本 $version)"

# 注意别在 PublishDir 末尾加反斜杠：路径里有空格，PowerShell 会把参数包成 "...payload\"，
# 结尾的 \" 会被 MSBuild 当成转义引号，把后面的 /v:m /nologo 一起吞进路径（MSB4184 非法字符）
$publishArg = '/p:PublishDir=' + $payload
& $msbuild $csproj /t:Publish /p:Configuration=$Configuration /p:Platform=x64 $publishArg /v:m /nologo
if ($LASTEXITCODE -ne 0) { throw "发布失败（exit $LASTEXITCODE）" }

if (-not (Test-Path (Join-Path $payload 'CometWorld.exe'))) { throw "载荷目录里没有 CometWorld.exe：$payload" }

# 装给用户没用的东西：调试符号、XML 文档、以及发布过程留下的临时文件
$junk = Get-ChildItem $payload -Recurse -File -Include *.pdb, *.xml, *.tmp, *.log -ErrorAction SilentlyContinue
if ($junk) {
    $junk | Remove-Item -Force -ErrorAction SilentlyContinue
    Write-Host ("  已清掉 {0} 个无用文件" -f $junk.Count)
}

# 运行时用不到的调试 / 诊断组件（Release 不产出 pdb，也不需要抓 dump）：
#   Microsoft.DiaSymReader.Native.*  读 pdb 符号用
#   mscordaccore*.dll                生成 / 分析 dump 用
# 删掉不影响启动与运行，只是崩溃时拿不到带符号的托管栈（VS 调试照常）
$runtimeJunk = Get-ChildItem $payload -File -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -like 'mscordaccore*.dll' -or $_.Name -like 'Microsoft.DiaSymReader.Native.*'
}
if ($runtimeJunk) {
    $runtimeJunk | Remove-Item -Force -ErrorAction SilentlyContinue
    Write-Host ("  已清掉 {0} 个调试组件（约 4.9MB）" -f @($runtimeJunk).Count)
}

# 运行时才生成 / 只属于开发机的东西，绝对不能进安装包
#   log            运行日志
#   JigsawAPI      用户安装的插件
#   plugins        旧版插件目录
# 注意：upscaling（超分组件）和 authlib-injector（联机组件）是自带的，必须保留
$dropDirs = @('log', 'JigsawAPI', 'plugins')
foreach ($d in $dropDirs) {
    $p = Join-Path $payload $d
    if (Test-Path $p) {
        Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "  已移除目录：$d"
    }
}

# 用户自己的配置
$cfg = Join-Path $payload 'comet.config.json'
if (Test-Path $cfg) {
    Remove-Item $cfg -Force -ErrorAction SilentlyContinue
    Write-Host "  已移除用户配置：comet.config.json"
}

# WinAppSDK / .NET 的语言卫星目录只留中文和英文，其余几十个语言目录删掉
$keepCultures = @('zh-CN', 'zh-TW', 'en-us', 'en-US')
$cultureDirs = Get-ChildItem $payload -Directory |
    Where-Object { $_.Name -match '^[A-Za-z]{2,3}(-[A-Za-z]{2,8})+$' -and $keepCultures -notcontains $_.Name }
if ($cultureDirs) {
    $cultureDirs | ForEach-Object { Remove-Item $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host ("  已移除 {0} 个多余语言目录" -f @($cultureDirs).Count)
}

# 这两个 WinAppSDK 运行时 dll 单独放到显式目录，由 Package.wxs 用超高版本号强制安装。
# 留在载荷里会被 Windows Installer 的「文件版本相同就跳过」规则忽略，导致安装后缺文件、启动崩溃。
$explicit = Join-Path $ProjectDir 'obj\installer-explicit'
if (Test-Path $explicit) { Remove-Item $explicit -Recurse -Force }
New-Item -ItemType Directory -Path $explicit -Force | Out-Null

foreach ($name in @('Microsoft.ui.xaml.dll', 'Microsoft.UI.Xaml.Phone.dll')) {
    $src = Join-Path $payload $name
    if (-not (Test-Path $src)) { throw "载荷里缺少 $name" }
    Move-Item $src (Join-Path $explicit $name) -Force
    Write-Host "  已转为强制安装：$name"
}

$fileCount = (Get-ChildItem $payload -Recurse -File).Count
$payloadMb = [math]::Round((Get-ChildItem $payload -Recurse -File | Measure-Object Length -Sum).Sum / 1MB, 1)
Write-Host "  载荷：$fileCount 个文件 / $payloadMb MB"

Write-Host "== 3/3 生成 MSI"

$msi = Join-Path $ProjectDir "CometWorld-Setup-$today.msi"
if (Test-Path $msi) { Remove-Item $msi -Force }

Push-Location $ProjectDir
try {
    wix build 'Installer\Package.wxs' -arch x64 `
        -ext WixToolset.UI.wixext `
        -ext WixToolset.Util.wixext `
        -culture zh-CN `
        -d "ProductVersion=$version" `
        -d "PublishDir=$payload" `
        -d "ExplicitDir=$explicit" `
        -d "ProjectDir=$ProjectDir" `
        -o $msi
    if ($LASTEXITCODE -ne 0) { throw "wiX 构建失败（exit $LASTEXITCODE）" }
}
finally {
    Pop-Location
}

$mb = [math]::Round((Get-Item $msi).Length / 1MB, 1)
Write-Host ""
Write-Host "安装包已生成：$msi  ($mb MB)"
