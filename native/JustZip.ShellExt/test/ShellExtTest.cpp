// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <wrl/client.h>
#include "../NameRules.h"
#include <cstdio>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;

// {E46A9F33-A30F-4AC2-9A91-0F27A0E67CF4}
static const GUID CLSID_JustZipRootCommand =
    { 0xE46A9F33, 0xA30F, 0x4AC2, { 0x9A, 0x91, 0x0F, 0x27, 0xA0, 0xE6, 0x7C, 0xF4 } };

// {A2CEA23F-D922-41C6-97ED-D8ABE3FF6A84}
static const GUID CLSID_JustZipContextMenu =
    { 0xA2CEA23F, 0xD922, 0x41C6, { 0x97, 0xED, 0xD8, 0xAB, 0xE3, 0xFF, 0x6A, 0x84 } };

int wmain(int argc, wchar_t** argv)
{
    if (argc < 2)
    {
        fwprintf(stderr, L"Usage: ShellExtTest.exe <path-to-JustZip.ShellExt.dll>\n");
        return 1;
    }

    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    HMODULE hMod = LoadLibraryW(argv[1]);
    if (!hMod)
    {
        fwprintf(stderr, L"LoadLibraryW failed: %lu\n", GetLastError());
        return 2;
    }

    using DllGetClassObjectFn = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, void**);
    auto pDllGetClassObject = reinterpret_cast<DllGetClassObjectFn>(GetProcAddress(hMod, "DllGetClassObject"));
    if (!pDllGetClassObject)
    {
        fwprintf(stderr, L"GetProcAddress(DllGetClassObject) failed\n");
        return 3;
    }

    ComPtr<IClassFactory> factory;
    HRESULT hr = pDllGetClassObject(CLSID_JustZipRootCommand, IID_PPV_ARGS(&factory));
    if (FAILED(hr))
    {
        fwprintf(stderr, L"DllGetClassObject failed: 0x%08X\n", hr);
        return 4;
    }

    ComPtr<IExplorerCommand> cmd;
    hr = factory->CreateInstance(nullptr, IID_PPV_ARGS(&cmd));
    if (FAILED(hr))
    {
        fwprintf(stderr, L"CreateInstance(IExplorerCommand) failed: 0x%08X\n", hr);
        return 5;
    }

    PWSTR title = nullptr;
    if (FAILED(cmd->GetTitle(nullptr, &title)) || !title || wcscmp(title, L"JustZip") != 0)
    {
        fwprintf(stderr, L"GetTitle failed\n");
        return 6;
    }
    wprintf(L"Title: %ls\n", title);
    CoTaskMemFree(title);

    EXPCMDFLAGS flags = 0;
    if (FAILED(cmd->GetFlags(&flags)) || (flags & ECF_HASSUBCOMMANDS) == 0)
    {
        fwprintf(stderr, L"GetFlags failed\n");
        return 7;
    }
    wprintf(L"Flags: 0x%X\n", flags);

    EXPCMDSTATE state = ECS_ENABLED;
    if (FAILED(cmd->GetState(nullptr, FALSE, &state)) || state != ECS_HIDDEN)
    {
        fwprintf(stderr, L"GetState(nullptr) expected ECS_HIDDEN, got 0x%X\n", state);
        return 8;
    }

    ComPtr<IEnumExplorerCommand> enumCmd;
    if (FAILED(cmd->EnumSubCommands(&enumCmd)) || !enumCmd)
    {
        fwprintf(stderr, L"EnumSubCommands failed\n");
        return 9;
    }

    IExplorerCommand* sub = nullptr;
    ULONG fetched = 99;

    // 1. 验证 EnumSubCommands 始终返回全部 8 个子命令，且 Next(1) 正常返回第 1 项
    hr = enumCmd->Next(1, &sub, &fetched);
    if (hr != S_OK || fetched != 1 || sub == nullptr)
    {
        fwprintf(stderr, L"Next(1) failed: hr=0x%08X fetched=%lu sub=%p\n", hr, fetched, sub);
        return 10;
    }
    sub->Release();
    sub = nullptr;

    // 2. 验证 Clone 后两个枚举器游标互不影响，且 Skip/Reset 正常工作
    ComPtr<IEnumExplorerCommand> cloned;
    if (FAILED(enumCmd->Clone(&cloned)) || !cloned)
    {
        fwprintf(stderr, L"Clone failed\n");
        return 11;
    }
    if (cloned->Skip(7) != S_OK || cloned->Skip(1) != S_FALSE || enumCmd->Reset() != S_OK)
    {
        fwprintf(stderr, L"Clone/Skip/Reset failed\n");
        return 12;
    }

    // 3. 验证 Reset 后可用 Next(8, arr, nullptr) 一次取回全部 8 个子命令
    IExplorerCommand* arr[8] = {};
    hr = enumCmd->Next(8, arr, nullptr);
    if (hr != S_OK)
    {
        fwprintf(stderr, L"Next(8, nullptr) failed: hr=0x%08X\n", hr);
        return 13;
    }
    for (IExplorerCommand* item : arr)
    {
        if (!item)
        {
            fwprintf(stderr, L"Next(8, nullptr) returned null item\n");
            return 13;
        }
        item->Release();
    }

    // 4. 验证 GetArchiveBaseName 规则与 C# SmartExtractPlanner.GetArchiveBaseName 完全一致
    struct BaseNameCase { const wchar_t* input; const wchar_t* expected; };
    const BaseNameCase cases[] = {
        { L"a.zip", L"a" },
        { L"a.tar.gz", L"a" },
        { L"a.TGZ", L"a" },
        { L"a.tar.bz2", L"a" },
        { L"a.tbz2", L"a" },
        { L"a.tar.xz", L"a" },
        { L"a.txz", L"a" },
        { L"a.tar.zst", L"a" },
        { L"a.tzst", L"a" },
        { L"movie.part1.rar", L"movie" },
        { L"movie.part01.rar", L"movie" },
        { L"a.7z.001", L"a" },
        { L"a.zip.001", L"a" },
        { L"a.z01", L"a" },
        { L"v1.2.0.zip", L"v1.2.0" },
        { L"...zip", L"archive" },
        { L"movie.rar.001", L"movie" },
        { L"a.7z.0001", L"a.7z" },
        { L"x . .zip", L"x " },
    };
    for (const auto& c : cases)
    {
        std::wstring actual = justzip::GetArchiveBaseName(c.input);
        if (actual != c.expected)
        {
            fwprintf(stderr, L"GetArchiveBaseName(%ls) expected %ls, got %ls\n", c.input, c.expected, actual.c_str());
            return 14;
        }
    }

    wprintf(L"ShellExtTest PASSED (%zu BaseName cases)\n", _countof(cases));

    // 5. 验证 SuggestCompressBaseName 规则
    struct CompressNameCase
    {
        const wchar_t* firstName;
        bool firstIsDir;
        size_t count;
        const wchar_t* parentDirName;
        const wchar_t* expected;
    };
    const CompressNameCase compressCases[] = {
        { L"report.docx", false, 1, L"Docs", L"report" },
        { L"archive.tar.gz", false, 1, L"Docs", L"archive.tar" },
        { L"README", false, 1, L"Docs", L"README" },
        { L".gitignore", false, 1, L"Repo", L".gitignore" },
        { L"", false, 1, L"Docs", L"archive" },
        { L"MyFolder", true, 1, L"Docs", L"MyFolder" },
        { L"v1.2.0", true, 1, L"Docs", L"v1.2.0" },
        { L"", true, 1, L"Docs", L"archive" },
        { L"a.txt", false, 2, L"Project", L"Project" },
        { L"a.txt", false, 3, L"", L"archive" },
        { L"a.txt", false, 2, L"C:", L"archive" },
        { L"a.txt", false, 2, L"C:\\", L"archive" },
        { L"a.txt", false, 2, L"D:/", L"archive" },
    };
    for (const auto& c : compressCases)
    {
        std::wstring actual = justzip::SuggestCompressBaseName(c.firstName, c.firstIsDir, c.count, c.parentDirName);
        if (actual != c.expected)
        {
            fwprintf(stderr, L"SuggestCompressBaseName(%ls, %d, %zu, %ls) expected %ls, got %ls\n",
                c.firstName, c.firstIsDir ? 1 : 0, c.count, c.parentDirName, c.expected, actual.c_str());
            return 15;
        }
    }
    wprintf(L"ShellExtTest PASSED (%zu SuggestCompressBaseName cases)\n", _countof(compressCases));

    // 5. 验证经典右键菜单 COM 扩展 JustZipContextMenu 可通过 DllGetClassObject 实例化并支持 IShellExtInit + IContextMenu
    ComPtr<IClassFactory> ctxFactory;
    hr = pDllGetClassObject(CLSID_JustZipContextMenu, IID_PPV_ARGS(&ctxFactory));
    if (FAILED(hr) || !ctxFactory)
    {
        fwprintf(stderr, L"DllGetClassObject(CLSID_JustZipContextMenu) failed: 0x%08X\n", hr);
        return 16;
    }

    ComPtr<IShellExtInit> shellExtInit;
    hr = ctxFactory->CreateInstance(nullptr, IID_PPV_ARGS(&shellExtInit));
    if (FAILED(hr) || !shellExtInit)
    {
        fwprintf(stderr, L"CreateInstance(IShellExtInit) failed: 0x%08X\n", hr);
        return 17;
    }

    ComPtr<IContextMenu> contextMenu;
    hr = shellExtInit.As(&contextMenu);
    if (FAILED(hr) || !contextMenu)
    {
        fwprintf(stderr, L"QueryInterface(IContextMenu) failed: 0x%08X\n", hr);
        return 18;
    }

    wprintf(L"ShellExtTest PASSED (JustZipContextMenu IShellExtInit + IContextMenu)\n");

    // 测试注册表逐项显示/隐藏（含备份与恢复）
    {
        struct RegValBackup
        {
            const wchar_t* name;
            bool existed = false;
            DWORD type = 0;
            DWORD value = 0;
        };
        struct RegBackupGuard
        {
            std::vector<RegValBackup> items;

            RegBackupGuard()
            {
                const wchar_t* names[] = {
                    L"ShowSmartExtract", L"ShowExtractFolder", L"ShowExtractDialog", L"ShowOpen",
                    L"ShowScan", L"ShowCompressZip", L"ShowCompress7z", L"ShowCompressDialog"
                };
                HKEY hKey = nullptr;
                if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\JustZip\\ShellExt", 0, KEY_READ, &hKey) == ERROR_SUCCESS)
                {
                    for (const wchar_t* n : names)
                    {
                        RegValBackup b{ n };
                        DWORD cb = sizeof(b.value);
                        if (RegQueryValueExW(hKey, n, nullptr, &b.type, reinterpret_cast<BYTE*>(&b.value), &cb) == ERROR_SUCCESS)
                            b.existed = true;
                        items.push_back(b);
                    }
                    RegCloseKey(hKey);
                }
                else
                {
                    for (const wchar_t* n : names)
                        items.push_back(RegValBackup{ n });
                }
            }

            ~RegBackupGuard()
            {
                HKEY hKey = nullptr;
                if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\JustZip\\ShellExt", 0, KEY_WRITE, &hKey) == ERROR_SUCCESS)
                {
                    for (const auto& b : items)
                    {
                        if (b.existed)
                            RegSetValueExW(hKey, b.name, 0, b.type, reinterpret_cast<const BYTE*>(&b.value), sizeof(b.value));
                        else
                            RegDeleteValueW(hKey, b.name);
                    }
                    RegCloseKey(hKey);
                }
            }
        } regGuard;

        auto setRegDword = [](const wchar_t* name, DWORD val)
        {
            HKEY hKey = nullptr;
            if (RegCreateKeyExW(HKEY_CURRENT_USER, L"Software\\JustZip\\ShellExt", 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS)
            {
                RegSetValueExW(hKey, name, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&val), sizeof(val));
                RegCloseKey(hKey);
            }
        };

        wchar_t tempDir[MAX_PATH] = {};
        GetTempPathW(MAX_PATH, tempDir);
        std::wstring mediaFile = std::wstring(tempDir) + L"justzip_shellext_test.png";
        HANDLE hf = CreateFileW(mediaFile.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hf != INVALID_HANDLE_VALUE) CloseHandle(hf);

        auto deleteTempFile = [&]() { DeleteFileW(mediaFile.c_str()); };

        PIDLIST_ABSOLUTE pidl = nullptr;
        if (SUCCEEDED(SHParseDisplayName(mediaFile.c_str(), nullptr, &pidl, 0, nullptr)))
        {
            ComPtr<IShellItemArray> sia;
            if (SUCCEEDED(SHCreateShellItemArrayFromIDLists(1, const_cast<LPCITEMIDLIST*>(&pidl), &sia)))
            {
                // 1) 隐藏 ShowScan=0：IExplorerCommand 中 AppScan 为 ECS_HIDDEN，Root 为 ECS_ENABLED
                setRegDword(L"ShowScan", 0);

                EXPCMDSTATE rootState = ECS_DISABLED;
                if (FAILED(cmd->GetState(sia.Get(), FALSE, &rootState)) || rootState != ECS_ENABLED)
                {
                    deleteTempFile();
                    ILFree(pidl);
                    fwprintf(stderr, L"Root GetState expected ECS_ENABLED when only ShowScan=0\n");
                    return 19;
                }

                ComPtr<IEnumExplorerCommand> subEnum;
                if (SUCCEEDED(cmd->EnumSubCommands(&subEnum)))
                {
                    ComPtr<IExplorerCommand> sub;
                    ULONG fetched = 0;
                    bool foundScanHidden = false;
                    while (subEnum->Next(1, &sub, &fetched) == S_OK && fetched == 1)
                    {
                        PWSTR title = nullptr;
                        EXPCMDSTATE st = ECS_ENABLED;
                        if (SUCCEEDED(sub->GetTitle(nullptr, &title)) && title)
                        {
                            if (wcscmp(title, L"检测隐藏压缩包") == 0)
                            {
                                sub->GetState(sia.Get(), FALSE, &st);
                                if (st == ECS_HIDDEN)
                                    foundScanHidden = true;
                            }
                            CoTaskMemFree(title);
                        }
                        sub.Reset();
                    }
                    if (!foundScanHidden)
                    {
                        deleteTempFile();
                        ILFree(pidl);
                        fwprintf(stderr, L"Expected AppScan subcommand to be ECS_HIDDEN\n");
                        return 20;
                    }
                }

                // 2) 全部隐藏：Root GetState 为 ECS_HIDDEN
                setRegDword(L"ShowCompressZip", 0);
                setRegDword(L"ShowCompress7z", 0);
                setRegDword(L"ShowCompressDialog", 0);

                if (FAILED(cmd->GetState(sia.Get(), FALSE, &rootState)) || rootState != ECS_HIDDEN)
                {
                    deleteTempFile();
                    ILFree(pidl);
                    fwprintf(stderr, L"Root GetState expected ECS_HIDDEN when all items hidden\n");
                    return 21;
                }

                // 3) 恢复 ShowScan=1、压缩项=0：IContextMenu 仅 1 项且无尾部分隔线
                setRegDword(L"ShowScan", 1);
                HMENU hMenu = CreatePopupMenu();
                ComPtr<IDataObject> dataObj;
                if (SUCCEEDED(SHCreateDataObject(nullptr, 1, const_cast<LPCITEMIDLIST*>(&pidl), nullptr, IID_PPV_ARGS(&dataObj))))
                {
                    ComPtr<IShellExtInit> sei;
                    ComPtr<IContextMenu> cm;
                    if (SUCCEEDED(ctxFactory->CreateInstance(nullptr, IID_PPV_ARGS(&sei))) &&
                        SUCCEEDED(sei->Initialize(nullptr, dataObj.Get(), nullptr)) &&
                        SUCCEEDED(sei.As(&cm)))
                    {
                        HRESULT qhr = cm->QueryContextMenu(hMenu, 0, 1, 100, CMF_NORMAL);
                        if (FAILED(qhr) || HRESULT_CODE(qhr) != 1)
                        {
                            DestroyMenu(hMenu);
                            deleteTempFile();
                            ILFree(pidl);
                            fwprintf(stderr, L"QueryContextMenu expected 1 cmd, got hr=0x%08X\n", qhr);
                            return 22;
                        }
                        HMENU hSub = GetSubMenu(hMenu, 0);
                        if (!hSub || GetMenuItemCount(hSub) != 1)
                        {
                            DestroyMenu(hMenu);
                            deleteTempFile();
                            ILFree(pidl);
                            fwprintf(stderr, L"Expected submenu with 1 item (no trailing separator)\n");
                            return 23;
                        }
                    }
                }
                DestroyMenu(hMenu);

                // 4) 全部隐藏时 QueryContextMenu 不插入 JustZip 子菜单
                setRegDword(L"ShowScan", 0);
                HMENU hMenuEmpty = CreatePopupMenu();
                if (SUCCEEDED(SHCreateDataObject(nullptr, 1, const_cast<LPCITEMIDLIST*>(&pidl), nullptr, IID_PPV_ARGS(&dataObj))))
                {
                    ComPtr<IShellExtInit> sei;
                    ComPtr<IContextMenu> cm;
                    if (SUCCEEDED(ctxFactory->CreateInstance(nullptr, IID_PPV_ARGS(&sei))) &&
                        SUCCEEDED(sei->Initialize(nullptr, dataObj.Get(), nullptr)) &&
                        SUCCEEDED(sei.As(&cm)))
                    {
                        HRESULT qhr = cm->QueryContextMenu(hMenuEmpty, 0, 1, 100, CMF_NORMAL);
                        if (FAILED(qhr) || HRESULT_CODE(qhr) != 0 || GetMenuItemCount(hMenuEmpty) != 0)
                        {
                            DestroyMenu(hMenuEmpty);
                            deleteTempFile();
                            ILFree(pidl);
                            fwprintf(stderr, L"Expected no submenu when all items hidden\n");
                            return 24;
                        }
                    }
                }
                DestroyMenu(hMenuEmpty);
            }
            ILFree(pidl);
        }
        deleteTempFile();
        wprintf(L"ShellExtTest PASSED (Registry per-item visibility)\n");
    }
    fflush(stdout);
    // 所有 COM 引用必须在 FreeLibrary 之前释放，否则析构时会调用已卸载 DLL 中的 Release
    contextMenu.Reset();
    shellExtInit.Reset();
    ctxFactory.Reset();
    cloned.Reset();
    enumCmd.Reset();
    cmd.Reset();
    factory.Reset();
    FreeLibrary(hMod);
    CoUninitialize();
    return 0;
}
