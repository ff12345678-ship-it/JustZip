# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
  下载官方 7-Zip MSI，管理安装方式解包（不安装到系统），取出 7z.dll 与 License.txt。
  输出：third_party/7zip/{x64,arm64}/7z.dll、License.txt；third_party/7zip/VERSION.txt
.PARAMETER Version
  形如 "26.06"；默认从 https://www.7-zip.org/ 首页解析最新版本。
#>
param([string]$Version)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$outRoot = Join-Path $root 'third_party\7zip'

if (-not $Version) {
    $home7z = (Invoke-WebRequest -UseBasicParsing 'https://www.7-zip.org/').Content
    $m = [regex]::Match($home7z, '7-Zip (\d+\.\d+) \(\d{4}-\d{2}-\d{2}\)')
    if (-not $m.Success) { throw '无法从 7-zip.org 首页解析最新版本，请用 -Version 指定' }
    $Version = $m.Groups[1].Value
}
$tag = $Version.Replace('.', '')
Write-Host "7-Zip 版本: $Version"

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("justzip-7z-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp | Out-Null
$lines = @("7-Zip $Version", "Fetched: $(Get-Date -Format s)")
try {
    foreach ($arch in 'x64', 'arm64') {
        $url = "https://www.7-zip.org/a/7z$tag-$arch.msi"
        $msi = Join-Path $tmp "7z-$arch.msi"
        try { Invoke-WebRequest -UseBasicParsing $url -OutFile $msi }
        catch { Write-Warning "跳过 ${arch}: $url 不存在"; continue }

        $sig = Get-AuthenticodeSignature $msi
        Write-Host "$arch MSI 签名: $($sig.Status) $($sig.SignerCertificate.Subject)"

        $extract = Join-Path $tmp "x-$arch"
        $p = Start-Process msiexec.exe -ArgumentList @('/a', "`"$msi`"", '/qn', "TARGETDIR=`"$extract`"") -Wait -PassThru
        if ($p.ExitCode -ne 0) { throw "msiexec /a 失败 ($arch): $($p.ExitCode)" }

        $dll = Get-ChildItem $extract -Recurse -Filter 7z.dll | Select-Object -First 1
        $lic = Get-ChildItem $extract -Recurse -Filter License.txt | Select-Object -First 1
        if (-not $dll) { throw "$arch 解包结果中没有 7z.dll" }

        $dest = Join-Path $outRoot $arch
        New-Item -ItemType Directory -Force $dest | Out-Null
        Copy-Item $dll.FullName $dest -Force
        if ($lic) { Copy-Item $lic.FullName $dest -Force }

        $hash = (Get-FileHash (Join-Path $dest '7z.dll') -Algorithm SHA256).Hash
        Write-Host "$arch 7z.dll SHA256: $hash"
        $lines += "$arch  $url  SHA256(7z.dll)=$hash"
    }
    $lines | Set-Content (Join-Path $outRoot 'VERSION.txt') -Encoding utf8
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
