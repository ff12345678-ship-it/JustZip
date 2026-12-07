# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
  JustZip 稀疏包：打包 / 注册 / 注销（Win11 一级右键菜单）。
.EXAMPLE
  .\sparse.ps1 build
  .\sparse.ps1 register   -InstallDir <项目目录>\publish\app-x64    # 目录内须有 JustZip.ShellExt.dll、JustZip.exe
  .\sparse.ps1 unregister
.NOTES
  开发阶段用“未签名包”方式（Publisher 含微软规定 OID + Add-AppxPackage -AllowUnsigned），无需证书。
  正式发布：替换 Publisher 为签名证书 Subject，用 signtool 签名 msix，注册时去掉 -AllowUnsigned。
  注销后若菜单残留，重启资源管理器即可。
#>
param(
    [Parameter(Mandatory)][ValidateSet('build', 'register', 'unregister')][string]$Action,
    [string]$InstallDir,
    [ValidateSet('x64', 'arm64')][string]$Arch = 'x64'
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path -Parent (Split-Path -Parent $here)
$outDir = Join-Path $root 'publish\sparse'
$msix = Join-Path $outDir "JustZip.Sparse.$Arch.msix"
$packageName = 'JustZip.ShellExtension'
$publisher = ([xml](Get-Content (Join-Path $here 'AppxManifest.xml') -Raw -Encoding UTF8)).Package.Identity.Publisher

function Get-OurPackages {
    # 按名称 + Publisher 精确匹配，避免误删同名的其他包
    @(Get-AppxPackage -Name $packageName | Where-Object { $_.Publisher -eq $publisher })
}

function Get-PeMachine([string]$path) {
    # 校验 MZ / PE 签名后读取 Machine 字段：0x8664 = x64，0xAA64 = ARM64
    $fs = [IO.File]::OpenRead($path)
    try {
        $br = New-Object IO.BinaryReader $fs
        if ($fs.Length -lt 0x40 -or $br.ReadUInt16() -ne 0x5A4D) { throw "$path 不是有效的 PE 文件（缺少 MZ）" }
        $fs.Position = 0x3C; $peOffset = $br.ReadInt32()
        if ($peOffset -lt 0x40 -or $peOffset + 6 -gt $fs.Length) { throw "$path 的 PE 头偏移无效" }
        $fs.Position = $peOffset
        if ($br.ReadUInt32() -ne 0x00004550) { throw "$path 缺少 PE 签名" }
        $br.ReadUInt16()
    } finally { $fs.Dispose() }
}

function Get-MsixIdentity([string]$msixPath) {
    # 从实际 msix 中读取身份，用于注册后核对
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($msixPath)
    try {
        $reader = New-Object IO.StreamReader ($zip.GetEntry('AppxManifest.xml').Open())
        try { ([xml]$reader.ReadToEnd()).Package.Identity } finally { $reader.Dispose() }
    } finally { $zip.Dispose() }
}

function Find-MakeAppx {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $exe = Get-ChildItem $kits -Recurse -Filter makeappx.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $exe) { throw '找不到 makeappx.exe，请安装 Windows SDK' }
    $exe.FullName
}

function New-PlaceholderPng([string]$path, [int]$size) {
    # 占位图标：圆角方块 + "Z"。正式发布前替换为原创设计图标。
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 37, 99, 235))
    $g.FillRectangle($brush, [int]($size * 0.08), [int]($size * 0.08), [int]($size * 0.84), [int]($size * 0.84))
    $font = New-Object System.Drawing.Font 'Segoe UI', ([float]($size * 0.5)), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = 'Center'; $fmt.LineAlignment = 'Center'
    $g.DrawString('Z', $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, 0, $size, $size), $fmt)
    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

switch ($Action) {
    'build' {
        $stage = Join-Path $outDir "stage-$Arch"   # 每个架构独立暂存目录，可并行构建
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force (Join-Path $stage 'Assets') | Out-Null
        $manifest = Get-Content (Join-Path $here 'AppxManifest.xml') -Raw -Encoding UTF8
        $manifest = $manifest.Replace('ProcessorArchitecture="x64"', "ProcessorArchitecture=`"$Arch`"")
        [IO.File]::WriteAllText((Join-Path $stage 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding $false))
        foreach ($a in @(@('StoreLogo.png', 50), @('Square150x150Logo.png', 150), @('Square44x44Logo.png', 44))) {
            $src = Join-Path $here "Assets\$($a[0])"
            $dst = Join-Path $stage "Assets\$($a[0])"
            if (Test-Path $src) { Copy-Item $src $dst } else { New-PlaceholderPng $dst $a[1] }
        }
        Remove-Item $msix -Force -ErrorAction SilentlyContinue
        & (Find-MakeAppx) pack /d $stage /p $msix /nv /o
        if ($LASTEXITCODE -ne 0) { throw "makeappx 失败：$LASTEXITCODE" }
        Write-Host "已生成：$msix"
    }
    'register' {
        if (-not $InstallDir) { throw '请用 -InstallDir 指定安装目录（包含 JustZip.ShellExt.dll）' }
        $InstallDir = (Resolve-Path $InstallDir).Path
        if (-not (Test-Path $msix)) { throw "请先运行：.\sparse.ps1 build -Arch $Arch" }

        # 注册前核对：必需文件齐全、DLL 架构与包一致
        foreach ($f in 'JustZip.ShellExt.dll', 'JustZip.exe', 'JustZip.Quick.exe', '7z.dll') {
            if (-not (Test-Path (Join-Path $InstallDir $f))) { throw "$InstallDir 中缺少 $f" }
        }
        $expected = @{ x64 = 0x8664; arm64 = 0xAA64 }[$Arch]
        $machine = Get-PeMachine (Join-Path $InstallDir 'JustZip.ShellExt.dll')
        if ($machine -ne $expected) { throw ('JustZip.ShellExt.dll 架构 (0x{0:X4}) 与包架构 {1} 不一致' -f $machine, $Arch) }

        # 原地更新，不先删除旧包：失败时旧版本仍可用
        try {
            Add-AppxPackage -Path $msix -ExternalLocation $InstallDir -AllowUnsigned -ForceUpdateFromAnyVersion
        } catch {
            Write-Warning "注册失败，原有注册（如有）保持不变：$($_.Exception.Message)"
            throw
        }
        $id = Get-MsixIdentity $msix
        $pkg = Get-OurPackages | Where-Object { $_.Version -eq $id.Version -and "$($_.Architecture)" -eq $id.ProcessorArchitecture }
        if (-not $pkg) { throw "注册命令完成，但未找到版本 $($id.Version)、架构 $($id.ProcessorArchitecture) 的已安装包" }
        $pkg | Select-Object PackageFullName, Version, Architecture, InstallLocation | Format-List
        Write-Host '已注册。打开新的资源管理器窗口，右键压缩包即可看到 JustZip 菜单。'
    }
    'unregister' {
        $pkgs = Get-OurPackages
        if (-not $pkgs) { Write-Host '未注册，无需注销。'; break }
        foreach ($p in $pkgs) { Remove-AppxPackage -Package $p.PackageFullName }
        Write-Host '已注销。若菜单仍显示，请重启资源管理器。'
    }
}
