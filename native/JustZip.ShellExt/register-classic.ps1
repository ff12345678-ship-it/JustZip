# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param(
    [Parameter(Mandatory = $false)]
    [string]$DllPath,
    [Parameter(Mandatory = $false)]
    [string]$InstallDir,
    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'
$clsid = '{A2CEA23F-D922-41C6-97ED-D8ABE3FF6A84}'
$clsidSubKey = "Software\Classes\CLSID\$clsid"
$clsidPsPath = "HKCU:\$clsidSubKey"
$handlerSubKeys = @(
    'Software\Classes\*\shellex\ContextMenuHandlers\JustZip',
    'Software\Classes\Directory\shellex\ContextMenuHandlers\JustZip'
)
$legacyShellKeys = @(
    'HKCU:\Software\Classes\*\shell\JustZip',
    'HKCU:\Software\Classes\Directory\shell\JustZip'
)

if ($Unregister) {
    foreach ($subKey in $handlerSubKeys) {
        $psPath = "HKCU:\$subKey"
        if (Test-Path -LiteralPath $psPath) {
            Remove-Item -LiteralPath $psPath -Recurse -Force
        }
    }
    foreach ($shellKey in $legacyShellKeys) {
        if (Test-Path -LiteralPath $shellKey) {
            Remove-Item -LiteralPath $shellKey -Recurse -Force
        }
    }
    if (Test-Path -LiteralPath $clsidPsPath) {
        Remove-Item -LiteralPath $clsidPsPath -Recurse -Force
    }
    Write-Host "已注销 JustZip 经典右键菜单。"
    exit 0
}

# 解析 DLL 路径（兼容传入 -DllPath 或 -InstallDir）
if (-not [string]::IsNullOrWhiteSpace($DllPath)) {
    $resolvedDll = (Resolve-Path -LiteralPath $DllPath).Path
}
elseif (-not [string]::IsNullOrWhiteSpace($InstallDir)) {
    $dir = (Resolve-Path -LiteralPath $InstallDir).Path
    $resolvedDll = Join-Path $dir 'JustZip.ShellExt.dll'
}
else {
    $root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
    $portable = Join-Path $root 'publish\portable-x64\JustZip.ShellExt.dll'
    $app = Join-Path $root 'publish\app-x64\JustZip.ShellExt.dll'
    if (Test-Path -LiteralPath $portable) { $resolvedDll = $portable }
    elseif (Test-Path -LiteralPath $app) { $resolvedDll = $app }
    else { throw '未指定 DLL 路径，请传入 -InstallDir 或 -DllPath' }
}

if (-not (Test-Path -LiteralPath $resolvedDll)) {
    throw "找不到 $resolvedDll"
}

# 清理旧的静态级联菜单键值，防止出现重复菜单
foreach ($shellKey in $legacyShellKeys) {
    if (Test-Path -LiteralPath $shellKey) {
        Remove-Item -LiteralPath $shellKey -Recurse -Force
    }
}

$inprocKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$clsidSubKey\InprocServer32")
try {
    $inprocKey.SetValue('', $resolvedDll, [Microsoft.Win32.RegistryValueKind]::String)
    $inprocKey.SetValue('ThreadingModel', 'Apartment', [Microsoft.Win32.RegistryValueKind]::String)
}
finally {
    $inprocKey.Dispose()
}

foreach ($subKey in $handlerSubKeys) {
    $handlerKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($subKey)
    try {
        $handlerKey.SetValue('', $clsid, [Microsoft.Win32.RegistryValueKind]::String)
    }
    finally {
        $handlerKey.Dispose()
    }
}

Write-Host "已注册 JustZip 经典右键菜单 COM 扩展：$resolvedDll"
