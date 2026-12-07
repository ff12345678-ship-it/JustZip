# JustZip

运行在 Windows 10 / 11 上的免费、无广告、纯净、全兼容桌面解压缩软件。底层动态调用官方 7-Zip `7z.dll`，专注解决日常高频解压痛点。

## 下载

到 [Releases](https://github.com/ff12345678-ship-it/JustZip/releases) 页面下载（目前提供 64 位版本，无需另装 .NET 或其他运行库）：

- **安装版** `JustZip-<版本>-setup-x64.exe`：只装给当前用户，不需要管理员权限；可添加右键菜单，可在系统设置里卸载。
- **便携版** `JustZip-<版本>-portable-x64.zip`：解压即用，需要右键菜单时在“设置 → 右键菜单”里开启。密码本和设置仍保存在当前 Windows 账户下。

**关于系统安全提示**：安装包和程序目前没有代码签名，运行时 Windows 可能显示“Windows 已保护你的电脑”。点“更多信息”，再点“仍要运行”。可以用同名的 `.sha256.txt` 核对下载的文件：

```powershell
Get-FileHash ".\JustZip-0.1.0-setup-x64.exe" -Algorithm SHA256   # 换成你下载的文件名
```

Windows 11 上，JustZip 的右键菜单位于“显示更多选项”（或按住 Shift 右键）里。

## 核心特性

- **全格式解压与多格式打包**：基于官方 7-Zip `7z.dll`，支持 ZIP、7z、RAR、TAR、GZ、BZ2、XZ、ZST、ISO、CAB、WIM、分卷压缩包等常见归档格式解压；支持创建 **ZIP / 7z / TAR / TAR.GZ**（含压缩级别、AES-256 / ZipCrypto 加密、7z 加密文件名、固实压缩与分卷打包；**永远不实现 RAR 压缩**）。
- **智能解压（Smart Extract）**：自动分析压缩包根目录结构，单文件或单文件夹直接落到当前目录，多根条目自动新建同名文件夹，并自动过滤 `__MACOSX` 等系统垃圾目录。
- **文件名编码自动检测**：自动识别 GBK、Shift-JIS、EUC-KR、Big5、UTF-8 等非 UTF-8 压缩包文件名，告别跨地区压缩包乱码，也支持在主窗口或命令行手动切换代码页。
- **图种 / 视频种（Polyglot）深度扫描**：自动识别隐藏在 JPG/PNG/MP4/MKV 等媒体文件末尾的压缩包并直接浏览/解压，支持右键对媒体文件一键执行“检测隐藏压缩包”。
- **密码本**：常用密码经 Windows DPAPI 加密保存在本机（仅当前账户可读），遇到加密包自动尝试，主窗口、右键快速解压和命令行共用；可手动添加和备注，也可在输密码或新建压缩包时勾选保存。可在设置中关闭自动尝试。
- **包内预览**：不用解压即可在主窗口右侧查看图片和文本（单个文件上限 20 MB）。
- **右键菜单自定义**：在设置中逐项选择显示哪些菜单项。
- **路径安全防护**：内置安全路径解析，自动拦截 Zip Slip（`../` 路径穿越）、非法绝对路径、Windows 保留设备名及危险符号链接逃逸，并支持超长路径（`longPathAware`）与 >4GB 大文件流式处理。
- **右键秒开 + 现代主窗口双路径**：
  - `JustZip.Quick.exe`（NativeAOT 编译，约 20ms 冷启动，调用系统原生 `IProgressDialog`）：负责右键“智能解压 / 解压到同名文件夹 / 解压到此处”以及“压缩为 .zip / .7z”；目标已有同名文件时自动改名；遇到加密包或无法识别的格式时交接给主窗口处理。
  - `JustZip.exe`（.NET 10 WPF + 内置 Fluent 主题，自动跟随系统深/浅色模式）：提供目录树浏览、选中项局部解压、双击临时预览、拖出文件、新建/添加到压缩包对话框、密码/覆盖询问与深度扫描。
  - `JustZip.ShellExt.dll`（原生 C++17 + WRL `IExplorerCommand`）：提供经典右键菜单，覆盖文件与文件夹；代码中也实现了 Windows 11 一级菜单接口，但需要代码签名才能启用，当前发布版未启用。
  - `jz.exe`（NativeAOT 命令行）：提供脚本与终端友好的 `formats` / `probe` / `list` / `extract` / `create` 命令。

## 界面预览

| 浅色主题（Shift-JIS 自动识别） | 深色主题（Shift-JIS 自动识别） |
|---|---|
| ![浅色主题](docs/screenshots/sjis_light.png) | ![深色主题](docs/screenshots/sjis_dark.png) |

| 视频种（Polyglot）识别 | 空白主窗口（拖放区） |
|---|---|
| ![视频种识别](docs/screenshots/polyglot_video_dark.png) | ![空白主窗口](docs/screenshots/empty_light.png) |

## 组件与目录结构

| 路径 | 产物 | 说明 |
|---|---|---|
| `src/JustZip.Core` | `JustZip.Core.dll` | 核心库：7z.dll COM 互操作、图种扫描、编码检测、智能解压规划、路径安全（AOT 兼容） |
| `src/JustZip.App` | `JustZip.exe` | WPF 主窗口（依赖框架 + ReadyToRun，需系统安装 .NET 10 桌面运行时） |
| `src/JustZip.Quick` | `JustZip.Quick.exe` | NativeAOT 无控制台快速解压器（右键秒开路径） |
| `src/JustZip.Cli` | `jz.exe` | NativeAOT 命令行工具 |
| `native/JustZip.ShellExt` | `JustZip.ShellExt.dll` | C++17 + WRL Windows 资源管理器右键菜单扩展 |
| `packaging/sparse` | `JustZip.Sparse.*.msix` | Windows 11 一级右键菜单所需的 Sparse 包清单与脚本 |
| `tools/` | — | `fetch-7z.ps1`（拉取官方 `7z.dll`）、`publish.ps1`（一键发布）、`make_samples.py`（测试样本生成） |

## 构建与发布

### 环境要求

- Windows 10 / 11（x64 或 ARM64）
- [.NET 10 SDK](https://dotnet.microsoft.com/)（x64；运行 WPF 主窗口需安装对应架构的 .NET 10 Desktop Runtime）
- Visual Studio 2022 Build Tools（勾选“使用 C++ 的桌面开发”与 Windows 10/11 SDK，用于 NativeAOT 链接及 `JustZip.ShellExt.dll` / Sparse 包构建）

### 1. 获取官方 7z.dll

```powershell
powershell -ExecutionPolicy Bypass -File tools\fetch-7z.ps1
```

脚本会从 7-Zip 官网下载官方 MSI、校验证书签名、以管理模式解包提取 `7z.dll` 与 `License.txt`（不向系统安装软件），并将来源与 SHA256 记录到 `third_party\7zip\VERSION.txt`。

### 2. 构建与测试

```powershell
# 构建解决方案
dotnet build JustZip.slnx -p:Platform=x64

# 运行核心单元测试
dotnet test tests\JustZip.Core.Tests -p:Platform=x64
```

### 3. 一键发布

```powershell
# 便携零依赖版（推荐对外分发：WPF 主程序自包含单文件，内置 .NET 10 桌面运行时，解压即用）
powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Arch x64 -SelfContained -Zip

# 依赖框架轻量版（约 10.5 MB，需系统已安装 .NET 10 Desktop Runtime）
powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Arch x64
```

- **便携零依赖版**：输出到 `publish\portable-x64\`（共 8 个文件，约 74 MB；加 `-Zip` 会额外生成约 64 MB 的 `publish\JustZip-<version>-portable-x64.zip` 及 `.sha256.txt` 校验文件），包含 `JustZip.exe`（自包含单文件）、`JustZip.Quick.exe`（NativeAOT）、`jz.exe`（NativeAOT）、`JustZip.ShellExt.dll`（静态链接 CRT）、`7z.dll` 及许可证文件，全部零外部运行时依赖。
- **依赖框架轻量版**：输出到 `publish\app-x64\`（约 10.5 MB），适合已安装 .NET 10 桌面运行时的机器。

## 右键菜单集成（可选）

### Windows 11 一级右键菜单（尚未启用）

`packaging\sparse` 是一级菜单所需的稀疏包清单与脚本。Windows 11 会拒绝注册含右键菜单扩展的未签名包（错误 `0x80073D2B`），需要先用受信任的代码签名证书签名，并把清单里的 `Publisher` 改成证书主题。目前请使用下面的经典右键菜单。

### 传统经典右键菜单（Windows 10 / 经典菜单）

```powershell
# 注册到当前用户（HKCU）
powershell -ExecutionPolicy Bypass -File native\JustZip.ShellExt\register-classic.ps1 -DllPath publish\app-x64\JustZip.ShellExt.dll

# 撤销注册
powershell -ExecutionPolicy Bypass -File native\JustZip.ShellExt\register-classic.ps1 -Unregister
```

## 命令行用法（`jz.exe`）

```text
jz formats                                   列出 7z.dll 支持的格式
jz probe   <file> [--no-deep]                探测真实格式、图种偏移与文件名编码
jz list    <file> [--cp auto|936|932|949|950|65001] [-p 密码]
jz extract <file> [-o 父目录] [--mode smart|folder|here] [--overwrite rename|overwrite|skip]
                    [--cp auto|936|932|949|950|65001] [-p 密码] [--test]
jz create  <输出包> <文件或目录...> [-f zip|7z|tar|targz] [-l 0..9] [-p 密码]
                    [--encrypt-names] [--zip-crypto] [--solid on|off] [--split 100m] [-y]
```

退出码：`0` 成功、`1` 部分错误、`2` 失败、`3` 密码错误、`4` 取消。

## 第三方组件与 `7z.dll` 来源校验

本项目当前捆绑/引用的官方 `7z.dll` 信息如下（可随时通过 `tools\fetch-7z.ps1` 重新核验）：

- **版本**：7-Zip `26.06`
- **二进制来源（x64）**：`https://www.7-zip.org/a/7z2606-x64.msi`
- **SHA256 (`x64/7z.dll`)**：`500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E`
- **对应源码**：<https://github.com/ip7z/7zip/releases/download/26.06/7z2606-src.7z>
- **LGPL 2.1 全文**：[third_party/7zip/LGPL-2.1.txt](third_party/7zip/LGPL-2.1.txt)（发布包内为 `LGPL-2.1.txt`）

JustZip 通过动态加载方式调用未修改的官方 `7z.dll`，严格遵守 GNU LGPL 及 unRAR 附加限制条款（**绝不用于开发 RAR 压缩器**）。完整的第三方组件及许可证文本（7-Zip、.NET、CommunityToolkit.Mvvm）见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。

## 开源协议、品牌声明与反换皮说明

### 1. 源代码许可

Copyright (c) 2026 ff12345678-ship-it and JustZip contributors

源码地址：<https://github.com/ff12345678-ship-it/JustZip>

本项目源代码依据 [Mozilla Public License 2.0](LICENSE)（MPL-2.0）开源。下列声明适用于本仓库中的全部项目源文件（第三方组件除外，见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)）：

> This Source Code Form is subject to the terms of the Mozilla Public
> License, v. 2.0. If a copy of the MPL was not distributed with this
> file, You can obtain one at https://mozilla.org/MPL/2.0/.

简要说明（以 [LICENSE](LICENSE) 原文为准）：

- 你可以自由使用、修改和分发，包括商业用途。
- 分发时，本项目的源文件以及你对它们做的修改必须继续以 MPL-2.0 公开源码。
- 只分发编译后的程序时，必须告诉接收者从哪里获取对应的源码。
- 你自己新增的独立文件可以使用其他许可。

另请遵守第三方组件的许可，特别是 7-Zip 与 unRAR 的限制条款。

### 2. 名称与图标保留声明

**MPL-2.0 不授予任何商标权利。`JustZip` 名称、项目 Logo 及应用图标（`src/JustZip.App/Assets/JustZip.ico`）不在授权范围内，归原项目及作者保留。**

### 3. 关于二次分发与“换皮”

JustZip 的初衷是做一款**免费、无广告、无捆绑、无追踪**的纯净工具，因此我们明确提出以下要求与呼吁：

- **禁止冒名换皮**：如果你基于本项目源码进行修改、二次打包、再分发或商业化，**必须更换软件名称、应用图标、包名及发布者标识**，不得继续使用 “JustZip” 或容易引起用户混淆的近似名称与图标，也不得暗示你的分发版与本项目存在官方关联或背书。
- **坚决反对广告与流氓捆绑**：严禁以 JustZip 名义分发任何植入广告、弹窗推广、静默安装、捆绑第三方软件、劫持默认关联或收集用户隐私的修改版。请广大用户认准官方源码构建或官方发布渠道，谨防第三方下载站的篡改或换皮安装包。
- **合规署名与许可证传递**：任何基于本项目的二次分发都必须完整保留 `LICENSE` 与 `THIRD-PARTY-NOTICES.txt`，并遵守 7-Zip / unRAR 的相关限制条款（不得用于开发 RAR 压缩功能）。
