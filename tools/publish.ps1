# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
  一键发布：把 jz.exe、JustZip.Quick.exe（NativeAOT）、JustZip.exe（WPF）、JustZip.ShellExt.dll、7z.dll 汇总到发布目录。
.PARAMETER Arch
  目标架构：x64 或 arm64，默认 x64。
.PARAMETER SelfContained
  生成便携零依赖版（输出到 publish\portable-<arch>\）：WPF 主程序打包为自包含单文件，自带 .NET 10 桌面运行时，解压即用无需预先安装运行时。
.PARAMETER Zip
  额外把发布目录打包为 .zip 压缩包并生成 .sha256.txt 校验文件。
.PARAMETER Installer
  额外用 Inno Setup（6.3+ 或 7）生成安装包（需与 -SelfContained 一起用，且本机已装 Inno Setup）。
.EXAMPLE
  .\tools\publish.ps1                        #依赖框架轻量版 -> publish\app-x64\
  .\tools\publish.ps1 -SelfContained         # 便携零依赖版   -> publish\portable-x64\
  .\tools\publish.ps1 -SelfContained -Zip    # 便携零依赖版并生成 zip + SHA256
#>
param(
    [ValidateSet('x64', 'arm64')][string]$Arch = 'x64',
    [switch]$SelfContained,
    [switch]$Zip,
    [switch]$Installer
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# 缺少解压引擎或许可证的包不能发布，编译前就检查
$sz = Join-Path $root "third_party\7zip\$Arch"
foreach ($required in (Join-Path $sz '7z.dll'), (Join-Path $sz 'License.txt'), (Join-Path $root 'third_party\7zip\LGPL-2.1.txt')) {
    if (-not (Test-Path $required)) { throw "缺少 $required，请先运行 tools\fetch-7z.ps1" }
}

# 安装包需要 Inno Setup；先检查，避免编译完才发现缺工具
if ($Installer) {
    if (-not $SelfContained -or $Arch -ne 'x64') { throw '-Installer 只支持与 -SelfContained 一起生成 x64 安装包' }
    $bases = $env:ProgramFiles, ${env:ProgramFiles(x86)}, (Join-Path $env:LOCALAPPDATA 'Programs')
    $iscc = foreach ($major in 7, 6) { foreach ($base in $bases) { Join-Path $base "Inno Setup $major\ISCC.exe" } }
    $iscc = $iscc | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw '未找到 Inno Setup（ISCC.exe），请先从 https://jrsoftware.org/isdl.php 安装' }
}
# 优先用 64 位 dotnet（PATH 里的可能是没有 SDK 的 x86 版）
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction Stop).Source }

# MSBuild 用 vswhere 查找，兼容任意版本的 Visual Studio / Build Tools
$vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
$env:Path = "$vsInstaller;$env:Path"
$vswhere = Join-Path $vsInstaller 'vswhere.exe'
if (-not (Test-Path $vswhere)) { throw '未找到 vswhere.exe，请安装 Visual Studio Build Tools（含 C++ 桌面开发）' }
$msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw '未找到 MSBuild.exe' }

$rid = "win-$Arch"
$platform = if ($Arch -eq 'x64') { 'x64' } else { 'ARM64' }
$variant = if ($SelfContained) { 'portable' } else { 'app' }
$out = Join-Path $root "publish\$variant-$Arch"
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $out | Out-Null

function Invoke-Step([string]$name, [scriptblock]$body) {
    Write-Host "==> $name" -ForegroundColor Cyan
    & $body
    if ($LASTEXITCODE -ne 0) { throw "$name 失败（退出码 $LASTEXITCODE）" }
}

# NativeAOT：命令行与右键快速解压（天生零依赖）
foreach ($proj in 'JustZip.Cli', 'JustZip.Quick') {
    $csproj = Join-Path $root "src\$proj\$proj.csproj"
    if (Test-Path $csproj) {
        Invoke-Step $proj { & $dotnet publish $csproj -c Release -r $rid -p:Platform=$platform -nologo -v:q -o $out }
    } else { Write-Warning "跳过 $proj（项目不存在）" }
}

# WPF 主程序：默认依赖框架（轻量）；-SelfContained 时为自包含单文件（内置 .NET 10 桌面运行时，零依赖）
$app = Join-Path $root 'src\JustZip.App\JustZip.App.csproj'
if (Test-Path $app) {
    if ($SelfContained) {
        Invoke-Step 'JustZip.App (SelfContained SingleFile)' {
            & $dotnet publish $app -c Release -r $rid -p:Platform=$platform `
                --self-contained true `
                -p:PublishSingleFile=true `
                -p:IncludeNativeLibrariesForSelfExtract=true `
                -p:EnableCompressionInSingleFile=true `
                -p:PublishReadyToRun=true `
                -p:DebugType=none `
                -p:DebugSymbols=false `
                -nologo -v:q -o $out
        }
    } else {
        Invoke-Step 'JustZip.App (Framework-Dependent)' {
            & $dotnet publish $app -c Release -r $rid -p:Platform=$platform `
                --self-contained false `
                -p:PublishReadyToRun=true `
                -nologo -v:q -o $out
        }
    }
} else { Write-Warning '跳过 JustZip.App（项目不存在）' }

# C++ 右键菜单（Release 已静态链接 /MT，零 VC++ 运行时依赖）
$vcx = Join-Path $root 'native\JustZip.ShellExt\JustZip.ShellExt.vcxproj'
if (Test-Path $vcx) {
    Invoke-Step 'JustZip.ShellExt' { & $msbuild $vcx /p:Configuration=Release /p:Platform=$platform /nologo /v:m "/p:OutDir=$out\" }
} else { Write-Warning '跳过 JustZip.ShellExt（项目不存在）' }

# 7-Zip 与许可证
Copy-Item (Join-Path $sz '7z.dll') $out -Force
Copy-Item (Join-Path $sz 'License.txt') (Join-Path $out '7-Zip-License.txt') -Force
# LGPL 要求随二进制附带许可全文
Copy-Item (Join-Path $root 'third_party\7zip\LGPL-2.1.txt') $out -Force
foreach ($f in 'THIRD-PARTY-NOTICES.txt', 'LICENSE') {
    if (Test-Path (Join-Path $root $f)) { Copy-Item (Join-Path $root $f) $out -Force }
}
# .NET 运行时自带的第三方声明（运行时代码打包进了发布的程序）
Copy-Item (Join-Path (Split-Path $dotnet) 'ThirdPartyNotices.txt') (Join-Path $out 'DOTNET-ThirdPartyNotices.txt') -Force

# 清理调试符号和链接中间文件
Get-ChildItem $out -Include *.pdb, *.lib, *.exp, *.iobj, *.ipdb -Recurse | Remove-Item -Force
$files = Get-ChildItem $out -File | Sort-Object Name
$totalMB = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 2)
Write-Host "`n发布完成：$out（共 $($files.Count) 个文件，合计 $totalMB MB）" -ForegroundColor Green
$files | Format-Table Name, @{ n = 'KB'; e = { [math]::Round($_.Length / 1KB) } } -AutoSize

$props = [xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw -Encoding UTF8)
# 有多个 PropertyGroup，只取写了 Version 的那一个
$ver = $props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $ver) { $ver = '0.0.0' }

if ($Zip) {
    $zipName = if ($SelfContained) { "JustZip-$ver-portable-$Arch.zip" } else { "JustZip-$ver-framework-dependent-$Arch.zip" }
    $zipPath = Join-Path $root "publish\$zipName"
    Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($out, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
    $shaFile = "$zipPath.sha256.txt"
    "$hash  $zipName" | Set-Content $shaFile -Encoding ascii
    $zipMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host "已打包：$zipPath（$zipMB MB）" -ForegroundColor Green
    Write-Host "SHA256：$hash" -ForegroundColor Yellow
}

if ($Installer) {
    Invoke-Step 'Inno Setup 安装包' { & $iscc /Qp "/DAppVersion=$ver" (Join-Path $root 'packaging\installer\JustZip.iss') }
    $setup = Join-Path $root "publish\JustZip-$ver-setup-x64.exe"
    $setupHash = (Get-FileHash $setup -Algorithm SHA256).Hash
    "$setupHash  $(Split-Path $setup -Leaf)" | Set-Content "$setup.sha256.txt" -Encoding ascii
    Write-Host "安装包：$setup`nSHA256：$setupHash" -ForegroundColor Green
}
