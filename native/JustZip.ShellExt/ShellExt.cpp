// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <shlobj.h>
#pragma comment(lib, "gdi32.lib")
#pragma warning(push)
#pragma warning(disable: 4324)
#include <wrl/module.h>
#pragma warning(pop)
#include <wrl/implements.h>
#include <wrl/client.h>

#include "NameRules.h"

#include <cwctype>
#include <memory>
#include <string>
#include <vector>

using namespace Microsoft::WRL;

namespace
{
HMODULE g_hModule = nullptr;

struct CoTaskMemDeleter
{
    void operator()(wchar_t* p) const noexcept
    {
        if (p)
            CoTaskMemFree(p);
    }
};
using CoTaskWStr = std::unique_ptr<wchar_t, CoTaskMemDeleter>;

struct UniqueHandle
{
    HANDLE h = INVALID_HANDLE_VALUE;
    UniqueHandle() = default;
    explicit UniqueHandle(HANDLE handle) : h(handle) {}
    ~UniqueHandle() { reset(); }
    UniqueHandle(const UniqueHandle&) = delete;
    UniqueHandle& operator=(const UniqueHandle&) = delete;
    UniqueHandle(UniqueHandle&& other) noexcept : h(other.h) { other.h = INVALID_HANDLE_VALUE; }
    UniqueHandle& operator=(UniqueHandle&& other) noexcept
    {
        if (this != &other)
        {
            reset();
            h = other.h;
            other.h = INVALID_HANDLE_VALUE;
        }
        return *this;
    }
    void reset(HANDLE newHandle = INVALID_HANDLE_VALUE) noexcept
    {
        if (h != INVALID_HANDLE_VALUE && h != nullptr)
            CloseHandle(h);
        h = newHandle;
    }
    bool valid() const noexcept { return h != INVALID_HANDLE_VALUE && h != nullptr; }
};

struct TempFileGuard
{
    std::wstring path;
    bool active = false;
    explicit TempFileGuard(std::wstring p) : path(std::move(p)), active(true) {}
    ~TempFileGuard()
    {
        if (active && !path.empty())
            DeleteFileW(path.c_str());
    }
    void dismiss() noexcept { active = false; }
    TempFileGuard(const TempFileGuard&) = delete;
    TempFileGuard& operator=(const TempFileGuard&) = delete;
};

const wchar_t* const kArchiveExts[] = {
    L".zip", L".zipx", L".7z", L".rar", L".001", L".tar",
    L".gz", L".tgz", L".bz2", L".tbz2", L".xz", L".txz",
    L".zst", L".tzst", L".lz", L".lzma", L".cab", L".iso",
    L".wim", L".arj", L".lzh", L".lha", L".cpio", L".rpm",
    L".deb", L".z", L".taz"
};

const wchar_t* const kMediaExts[] = {
    L".jpg", L".jpeg", L".png", L".gif", L".webp", L".bmp",
    L".mp4", L".mkv", L".mov", L".avi", L".wmv", L".flv",
    L".m4v", L".webm", L".mp3", L".flac"
};

bool HasExtInList(const wchar_t* ext, const wchar_t* const* list, size_t count)
{
    if (!ext || !*ext)
        return false;
    for (size_t i = 0; i < count; ++i)
    {
        if (_wcsicmp(ext, list[i]) == 0)
            return true;
    }
    return false;
}

bool IsArchiveExt(const wchar_t* path)
{
    return HasExtInList(PathFindExtensionW(path), kArchiveExts, _countof(kArchiveExts));
}

bool IsMediaExt(const wchar_t* path)
{
    return HasExtInList(PathFindExtensionW(path), kMediaExts, _countof(kMediaExts));
}

bool GetModuleDirectory(std::wstring& outDir)
{
    outDir.clear();
    if (!g_hModule)
        return false;

    std::vector<wchar_t> buf(MAX_PATH);
    while (true)
    {
        DWORD len = GetModuleFileNameW(g_hModule, buf.data(), static_cast<DWORD>(buf.size()));
        if (len == 0)
            return false;
        if (len < buf.size() - 1)
        {
            std::wstring full(buf.data(), len);
            size_t slash = full.find_last_of(L"\\/");
            if (slash == std::wstring::npos)
                return false;
            outDir = full.substr(0, slash);
            return !outDir.empty();
        }
        if (buf.size() >= 32768)
            return false;
        size_t nextSize = buf.size() * 2;
        if (nextSize > 32768)
            nextSize = 32768;
        buf.resize(nextSize);
    }
}

HRESULT AllocCoTaskStr(const std::wstring& s, PWSTR* out)
{
    if (!out)
        return E_POINTER;
    *out = nullptr;
    size_t bytes = (s.size() + 1) * sizeof(wchar_t);
    PWSTR p = static_cast<PWSTR>(CoTaskMemAlloc(bytes));
    if (!p)
        return E_OUTOFMEMORY;
    memcpy(p, s.c_str(), bytes);
    *out = p;
    return S_OK;
}

std::wstring QuoteArg(const std::wstring& arg)
{
    if (arg.empty())
        return L"\"\"";
    bool needsQuotes = arg.find_first_of(L" \t\n\v\"") != std::wstring::npos;
    if (!needsQuotes)
        return arg;

    std::wstring out = L"\"";
    size_t backslashes = 0;
    for (wchar_t ch : arg)
    {
        if (ch == L'\\')
        {
            ++backslashes;
        }
        else if (ch == L'"')
        {
            out.append(backslashes * 2 + 1, L'\\');
            out.push_back(L'"');
            backslashes = 0;
        }
        else
        {
            out.append(backslashes, L'\\');
            out.push_back(ch);
            backslashes = 0;
        }
    }
    out.append(backslashes * 2, L'\\');
    out.push_back(L'"');
    return out;
}

enum class SelectionKind
{
    None,
    Archive,
    MediaSingle,
    Compressible
};

struct SelectionSummary
{
    SelectionKind kind = SelectionKind::None;
    DWORD count = 0;
    std::wstring firstName;
    bool firstIsDir = false;
    std::wstring parentDirName;
};

HRESULT InspectSelection(IShellItemArray* psiItemArray, BOOL fOkToBeSlow, SelectionSummary& summary)
{
    summary = SelectionSummary{};
    if (!psiItemArray)
        return S_OK;

    DWORD count = 0;
    if (FAILED(psiItemArray->GetCount(&count)) || count == 0)
        return S_OK;

    constexpr DWORD kFastLimit = 64;
    constexpr DWORD kSlowLimit = 4096;
    if (count > kFastLimit && !fOkToBeSlow)
        return E_PENDING;

    if (count > kSlowLimit)
    {
        summary.count = count;
        summary.kind = SelectionKind::Compressible;
        return S_OK;
    }

    bool allArchive = true;
    bool allMedia = (count == 1);

    for (DWORD i = 0; i < count; ++i)
    {
        ComPtr<IShellItem> item;
        if (FAILED(psiItemArray->GetItemAt(i, &item)) || !item)
            return S_OK;

        SFGAOF attrs = 0;
        if (FAILED(item->GetAttributes(SFGAO_FILESYSTEM | SFGAO_FILESYSANCESTOR, &attrs)))
            return S_OK;
        if ((attrs & SFGAO_FILESYSTEM) == 0)
            return S_OK;

        PWSTR rawName = nullptr;
        if (FAILED(item->GetDisplayName(SIGDN_PARENTRELATIVEPARSING, &rawName)) || !rawName)
            return S_OK;
        CoTaskWStr name(rawName);

        // Windows 对 .zip 等文件也可能带 SFGAO_FOLDER，优先用 IsArchiveExt 区分
        bool isArchiveExt = IsArchiveExt(name.get());
        bool isDir = (attrs & SFGAO_FILESYSANCESTOR) != 0 && !isArchiveExt;

        if (i == 0)
        {
            summary.firstName = name.get();
            summary.firstIsDir = isDir;
            if (count > 1)
            {
                ComPtr<IShellItem> parent;
                if (SUCCEEDED(item->GetParent(&parent)) && parent)
                {
                    PWSTR rawParent = nullptr;
                    if (SUCCEEDED(parent->GetDisplayName(SIGDN_PARENTRELATIVEPARSING, &rawParent)) && rawParent)
                    {
                        CoTaskWStr parentName(rawParent);
                        summary.parentDirName = parentName.get();
                    }
                }
            }
        }

        if (isDir || !isArchiveExt)
            allArchive = false;
        if (allMedia && (isDir || !IsMediaExt(name.get())))
            allMedia = false;
    }

    summary.count = count;
    if (allArchive)
        summary.kind = SelectionKind::Archive;
    else if (allMedia)
        summary.kind = SelectionKind::MediaSingle;
    else
        summary.kind = SelectionKind::Compressible;
    return S_OK;
}

bool ValidateAndCollectPaths(IShellItemArray* psiItemArray, bool requireSingle, bool expectMedia, bool allowDirectory, std::vector<std::wstring>& outPaths)
{
    outPaths.clear();
    if (!psiItemArray)
        return false;

    DWORD count = 0;
    if (FAILED(psiItemArray->GetCount(&count)) || count == 0)
        return false;

    if (requireSingle && count != 1)
    {
        MessageBoxW(nullptr, L"此操作仅支持单个文件。", L"JustZip", MB_OK | MB_ICONWARNING);
        return false;
    }

    outPaths.reserve(count);
    for (DWORD i = 0; i < count; ++i)
    {
        ComPtr<IShellItem> item;
        if (FAILED(psiItemArray->GetItemAt(i, &item)) || !item)
        {
            MessageBoxW(nullptr, L"无法读取选中项。", L"JustZip", MB_OK | MB_ICONERROR);
            return false;
        }

        SFGAOF attrs = 0;
        if (FAILED(item->GetAttributes(SFGAO_FILESYSTEM | SFGAO_FILESYSANCESTOR, &attrs)) ||
            (allowDirectory
                ? ((attrs & SFGAO_FILESYSTEM) == 0)
                : ((attrs & (SFGAO_FILESYSTEM | SFGAO_FILESYSANCESTOR)) != SFGAO_FILESYSTEM)))
        {
            MessageBoxW(nullptr,
                allowDirectory ? L"选中项不是有效的文件系统路径。" : L"选中项不是有效的文件系统文件。",
                L"JustZip", MB_OK | MB_ICONWARNING);
            return false;
        }

        PWSTR rawPath = nullptr;
        if (FAILED(item->GetDisplayName(SIGDN_FILESYSPATH, &rawPath)) || !rawPath)
        {
            MessageBoxW(nullptr, L"无法获取选中文件的本地路径。", L"JustZip", MB_OK | MB_ICONERROR);
            return false;
        }
        CoTaskWStr path(rawPath);

        DWORD fileAttr = GetFileAttributesW(path.get());
        if (fileAttr == INVALID_FILE_ATTRIBUTES ||
            (!allowDirectory && (fileAttr & FILE_ATTRIBUTE_DIRECTORY) != 0))
        {
            std::wstring msg = allowDirectory
                ? (L"选中项路径无效：\n" + std::wstring(path.get()))
                : (L"选中项不是有效文件：\n" + std::wstring(path.get()));
            MessageBoxW(nullptr, msg.c_str(), L"JustZip", MB_OK | MB_ICONWARNING);
            return false;
        }

        if (!allowDirectory)
        {
            bool ok = expectMedia ? IsMediaExt(path.get()) : IsArchiveExt(path.get());
            if (!ok)
            {
                std::wstring msg = L"不支持的文件类型：\n" + std::wstring(path.get());
                MessageBoxW(nullptr, msg.c_str(), L"JustZip", MB_OK | MB_ICONWARNING);
                return false;
            }
        }

        outPaths.emplace_back(path.get());
    }
    return true;
}

bool WriteListFile(const std::vector<std::wstring>& paths, std::wstring& outListPath)
{
    outListPath.clear();
    wchar_t tempDir[MAX_PATH] = {};
    DWORD len = GetTempPathW(MAX_PATH, tempDir);
    if (len == 0 || len >= MAX_PATH)
        return false;

    std::wstring justZipDir = std::wstring(tempDir) + L"JustZip";
    if (!CreateDirectoryW(justZipDir.c_str(), nullptr))
    {
        if (GetLastError() != ERROR_ALREADY_EXISTS)
            return false;
    }
    DWORD dirAttr = GetFileAttributesW(justZipDir.c_str());
    if (dirAttr == INVALID_FILE_ATTRIBUTES ||
        (dirAttr & FILE_ATTRIBUTE_DIRECTORY) == 0 ||
        (dirAttr & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
    {
        return false;
    }

    GUID guid = {};
    if (FAILED(CoCreateGuid(&guid)))
        return false;

    wchar_t guidStr[64] = {};
    swprintf_s(guidStr, L"%08x%04x%04x%02x%02x%02x%02x%02x%02x%02x%02x",
        guid.Data1, guid.Data2, guid.Data3,
        guid.Data4[0], guid.Data4[1], guid.Data4[2], guid.Data4[3],
        guid.Data4[4], guid.Data4[5], guid.Data4[6], guid.Data4[7]);

    std::wstring candidate = justZipDir + L"\\sel-" + guidStr + L".txt";
    UniqueHandle hFile(CreateFileW(candidate.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!hFile.valid())
        return false;

    TempFileGuard guard(candidate);

    std::string utf8;
    for (const auto& p : paths)
    {
        if (!p.empty())
        {
            int needed = WideCharToMultiByte(CP_UTF8, 0, p.c_str(), static_cast<int>(p.size()), nullptr, 0, nullptr, nullptr);
            if (needed <= 0)
                return false;
            size_t oldSize = utf8.size();
            utf8.resize(oldSize + needed);
            int converted = WideCharToMultiByte(CP_UTF8, 0, p.c_str(), static_cast<int>(p.size()), &utf8[oldSize], needed, nullptr, nullptr);
            if (converted != needed)
                return false;
        }
        utf8 += "\r\n";
    }

    DWORD written = 0;
    BOOL ok = WriteFile(hFile.h, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
    hFile.reset();
    if (!ok || written != utf8.size())
        return false;

    guard.dismiss();
    outListPath = std::move(candidate);
    return true;
}

HRESULT LaunchExe(const std::wstring& exeName, const std::wstring& args)
{
    std::wstring dir;
    if (!GetModuleDirectory(dir))
        return HRESULT_FROM_WIN32(ERROR_PATH_NOT_FOUND);

    std::wstring exePath = dir + L"\\" + exeName;
    if (GetFileAttributesW(exePath.c_str()) == INVALID_FILE_ATTRIBUTES)
    {
        std::wstring msg = L"找不到程序：" + exePath;
        MessageBoxW(nullptr, msg.c_str(), L"JustZip", MB_OK | MB_ICONERROR);
        return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
    }

    std::wstring cmdLine = QuoteArg(exePath) + L" " + args;
    STARTUPINFOW si = { sizeof(si) };
    PROCESS_INFORMATION pi = {};
    if (!CreateProcessW(exePath.c_str(), &cmdLine[0], nullptr, nullptr, FALSE, 0, nullptr, dir.c_str(), &si, &pi))
    {
        return HRESULT_FROM_WIN32(GetLastError());
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return S_OK;
}

enum class SubAction
{
    QuickSmart,
    QuickFolder,
    AppExtractDialog,
    AppOpen,
    AppScan,
    QuickZip,
    Quick7z,
    AppCompressDialog
};

bool IsShellExtOptionEnabled(const wchar_t* valueName)
{
    DWORD val = 1;
    DWORD cb = sizeof(val);
    LSTATUS st = RegGetValueW(
        HKEY_CURRENT_USER,
        L"Software\\JustZip\\ShellExt",
        valueName,
        RRF_RT_REG_DWORD,
        nullptr,
        &val,
        &cb);
    if (st != ERROR_SUCCESS)
        return true;
    return val != 0;
}

const wchar_t* GetActionRegValueName(SubAction action)
{
    switch (action)
    {
    case SubAction::QuickSmart:        return L"ShowSmartExtract";
    case SubAction::QuickFolder:       return L"ShowExtractFolder";
    case SubAction::AppExtractDialog:  return L"ShowExtractDialog";
    case SubAction::AppOpen:           return L"ShowOpen";
    case SubAction::AppScan:           return L"ShowScan";
    case SubAction::QuickZip:          return L"ShowCompressZip";
    case SubAction::Quick7z:           return L"ShowCompress7z";
    case SubAction::AppCompressDialog: return L"ShowCompressDialog";
    default:                           return nullptr;
    }
}

bool IsActionEnabled(SubAction action)
{
    const wchar_t* name = GetActionRegValueName(action);
    return name ? IsShellExtOptionEnabled(name) : true;
}

bool IsActionVisibleForSelection(SubAction action, const SelectionSummary& s)
{
    if (!IsActionEnabled(action))
        return false;

    switch (s.kind)
    {
    case SelectionKind::Archive:
        return (action == SubAction::QuickSmart ||
                action == SubAction::QuickFolder ||
                action == SubAction::AppExtractDialog ||
                (action == SubAction::AppOpen && s.count <= 1) ||
                action == SubAction::AppCompressDialog);
    case SelectionKind::MediaSingle:
        return (action == SubAction::AppScan ||
                action == SubAction::QuickZip ||
                action == SubAction::Quick7z ||
                action == SubAction::AppCompressDialog);
    case SelectionKind::Compressible:
        return (action == SubAction::QuickZip ||
                action == SubAction::Quick7z ||
                action == SubAction::AppCompressDialog);
    case SelectionKind::None:
    default:
        return false;
    }
}

HRESULT ExecuteSubAction(SubAction action, const std::vector<std::wstring>& paths)
{
    if (paths.empty())
        return E_INVALIDARG;

    if (action == SubAction::AppOpen)
        return LaunchExe(L"JustZip.exe", QuoteArg(paths[0]));

    if (action == SubAction::AppScan)
        return LaunchExe(L"JustZip.exe", L"--scan " + QuoteArg(paths[0]));

    std::wstring listPath;
    if (!WriteListFile(paths, listPath))
        return E_FAIL;

    TempFileGuard guard(listPath);
    HRESULT hr = E_FAIL;
    if (action == SubAction::QuickSmart)
        hr = LaunchExe(L"JustZip.Quick.exe", L"smart --list " + QuoteArg(listPath));
    else if (action == SubAction::QuickFolder)
        hr = LaunchExe(L"JustZip.Quick.exe", L"folder --list " + QuoteArg(listPath));
    else if (action == SubAction::QuickZip)
        hr = LaunchExe(L"JustZip.Quick.exe", L"zip --list " + QuoteArg(listPath));
    else if (action == SubAction::Quick7z)
        hr = LaunchExe(L"JustZip.Quick.exe", L"7z --list " + QuoteArg(listPath));
    else if (action == SubAction::AppCompressDialog)
        hr = LaunchExe(L"JustZip.exe", L"--compress-dialog --list " + QuoteArg(listPath));
    else
        hr = LaunchExe(L"JustZip.exe", L"--extract-dialog --list " + QuoteArg(listPath));

    if (SUCCEEDED(hr))
        guard.dismiss();

    return hr;
}

class JustZipSubCommand final : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IExplorerCommand>
{
public:
    JustZipSubCommand(SubAction action, std::wstring title)
        : _action(action), _title(std::move(title))
    {
    }

    IFACEMETHODIMP GetTitle(IShellItemArray* psiItemArray, PWSTR* ppszName) override
    {
        if (!ppszName) return E_POINTER;
        *ppszName = nullptr;
        try
        {
            if (_action == SubAction::QuickFolder ||
                _action == SubAction::QuickZip ||
                _action == SubAction::Quick7z)
            {
                SelectionSummary s;
                if (psiItemArray && SUCCEEDED(InspectSelection(psiItemArray, TRUE, s)) && s.kind != SelectionKind::None)
                {
                    if (_action == SubAction::QuickFolder)
                    {
                        std::wstring title = (s.count > 1 || s.firstName.empty())
                            ? L"解压到各自文件夹"
                            : (L"解压到 \"" + justzip::GetArchiveBaseName(s.firstName) + L"\\\"");
                        return AllocCoTaskStr(title, ppszName);
                    }
                    std::wstring base = justzip::SuggestCompressBaseName(
                        s.firstName, s.firstIsDir, s.count, s.parentDirName);
                    std::wstring ext = (_action == SubAction::QuickZip) ? L".zip" : L".7z";
                    return AllocCoTaskStr(L"压缩为 \"" + base + ext + L"\"", ppszName);
                }
            }
            return AllocCoTaskStr(_title, ppszName);
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP GetIcon(IShellItemArray*, PWSTR* ppszIcon) override
    {
        if (!ppszIcon) return E_POINTER;
        *ppszIcon = nullptr;
        try
        {
            std::wstring dir;
            if (!GetModuleDirectory(dir))
                return E_FAIL;
            return AllocCoTaskStr(dir + L"\\JustZip.exe,0", ppszIcon);
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP GetToolTip(IShellItemArray*, PWSTR* ppszInfotip) override
    {
        if (ppszInfotip) *ppszInfotip = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (pguidCommandName) *pguidCommandName = GUID_NULL;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetState(IShellItemArray* psiItemArray, BOOL fOkToBeSlow, EXPCMDSTATE* pCmdState) override
    {
        if (!pCmdState) return E_POINTER;
        *pCmdState = ECS_HIDDEN;
        try
        {
            SelectionSummary s;
            HRESULT hr = InspectSelection(psiItemArray, fOkToBeSlow, s);
            if (FAILED(hr))
                return hr;

            bool visible = IsActionVisibleForSelection(_action, s);
            *pCmdState = visible ? ECS_ENABLED : ECS_HIDDEN;
            return S_OK;
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP Invoke(IShellItemArray* psiItemArray, IBindCtx*) override
    {
        try
        {
            bool requireSingle = (_action == SubAction::AppOpen || _action == SubAction::AppScan);
            bool expectMedia = (_action == SubAction::AppScan);
            bool allowDirectory = (_action == SubAction::QuickZip ||
                                   _action == SubAction::Quick7z ||
                                   _action == SubAction::AppCompressDialog);

            std::vector<std::wstring> paths;
            if (!ValidateAndCollectPaths(psiItemArray, requireSingle, expectMedia, allowDirectory, paths))
                return E_INVALIDARG;

            return ExecuteSubAction(_action, paths);
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (!pFlags) return E_POINTER;
        *pFlags = ECF_DEFAULT;
        return S_OK;
    }

    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
    {
        if (ppEnum) *ppEnum = nullptr;
        return E_NOTIMPL;
    }

private:
    SubAction _action;
    std::wstring _title;
};

class JustZipEnumCommands final : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IEnumExplorerCommand>
{
public:
    explicit JustZipEnumCommands(std::vector<ComPtr<IExplorerCommand>> commands)
        : _commands(std::move(commands)), _index(0)
    {
    }

    IFACEMETHODIMP Next(ULONG celt, IExplorerCommand** pUICommand, ULONG* pceltFetched) override
    {
        if (pceltFetched)
            *pceltFetched = 0;
        if (pUICommand)
        {
            for (ULONG i = 0; i < celt; ++i)
                pUICommand[i] = nullptr;
        }
        if (!pUICommand)
            return E_POINTER;

        try
        {
            ULONG fetched = 0;
            while (fetched < celt && _index < _commands.size())
            {
                pUICommand[fetched] = _commands[_index].Get();
                pUICommand[fetched]->AddRef();
                ++_index;
                ++fetched;
            }
            if (pceltFetched)
                *pceltFetched = fetched;
            return (fetched == celt) ? S_OK : S_FALSE;
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP Skip(ULONG celt) override
    {
        size_t remain = _commands.size() - _index;
        size_t step = celt < remain ? celt : remain;
        _index += step;
        return (step == celt) ? S_OK : S_FALSE;
    }

    IFACEMETHODIMP Reset() override
    {
        _index = 0;
        return S_OK;
    }

    IFACEMETHODIMP Clone(IEnumExplorerCommand** ppenum) override
    {
        if (!ppenum) return E_POINTER;
        *ppenum = nullptr;
        try
        {
            auto clone = Make<JustZipEnumCommands>(_commands);
            if (!clone)
                return E_OUTOFMEMORY;
            clone->_index = _index;
            *ppenum = clone.Detach();
            return S_OK;
        }
        catch (...) { return E_FAIL; }
    }

private:
    std::vector<ComPtr<IExplorerCommand>> _commands;
    size_t _index;
};
} // namespace

class DECLSPEC_UUID("E46A9F33-A30F-4AC2-9A91-0F27A0E67CF4") JustZipRootCommand final
    : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IExplorerCommand>
{
public:
    IFACEMETHODIMP GetTitle(IShellItemArray*, PWSTR* ppszName) override
    {
        if (!ppszName) return E_POINTER;
        *ppszName = nullptr;
        try { return AllocCoTaskStr(L"JustZip", ppszName); }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP GetIcon(IShellItemArray*, PWSTR* ppszIcon) override
    {
        if (!ppszIcon) return E_POINTER;
        *ppszIcon = nullptr;
        try
        {
            std::wstring dir;
            if (!GetModuleDirectory(dir))
                return E_FAIL;
            return AllocCoTaskStr(dir + L"\\JustZip.exe,0", ppszIcon);
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP GetToolTip(IShellItemArray*, PWSTR* ppszInfotip) override
    {
        if (ppszInfotip) *ppszInfotip = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (pguidCommandName) *pguidCommandName = __uuidof(JustZipRootCommand);
        return pguidCommandName ? S_OK : E_POINTER;
    }

    IFACEMETHODIMP GetState(IShellItemArray* psiItemArray, BOOL fOkToBeSlow, EXPCMDSTATE* pCmdState) override
    {
        if (!pCmdState) return E_POINTER;
        *pCmdState = ECS_HIDDEN;
        try
        {
            SelectionSummary s;
            HRESULT hr = InspectSelection(psiItemArray, fOkToBeSlow, s);
            if (FAILED(hr))
                return hr;
            if (s.kind == SelectionKind::None)
                return S_OK;

            constexpr SubAction kAllActions[] = {
                SubAction::QuickSmart,
                SubAction::QuickFolder,
                SubAction::AppExtractDialog,
                SubAction::AppOpen,
                SubAction::AppScan,
                SubAction::QuickZip,
                SubAction::Quick7z,
                SubAction::AppCompressDialog,
            };
            bool anyVisible = false;
            for (SubAction a : kAllActions)
            {
                if (IsActionVisibleForSelection(a, s))
                {
                    anyVisible = true;
                    break;
                }
            }
            if (!anyVisible)
                return S_OK;

            *pCmdState = ECS_ENABLED;
            return S_OK;
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP Invoke(IShellItemArray*, IBindCtx*) override
    {
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (!pFlags) return E_POINTER;
        *pFlags = ECF_HASSUBCOMMANDS;
        return S_OK;
    }

    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        *ppEnum = nullptr;
        try
        {
            std::vector<ComPtr<IExplorerCommand>> cmds;
            auto addCmd = [&cmds](SubAction action, std::wstring title) -> bool
            {
                auto c = Make<JustZipSubCommand>(action, std::move(title));
                if (!c) return false;
                cmds.push_back(std::move(c));
                return true;
            };

            if (!addCmd(SubAction::QuickSmart, L"智能解压到此处") ||
                !addCmd(SubAction::QuickFolder, L"解压到同名文件夹") ||
                !addCmd(SubAction::AppExtractDialog, L"解压到…") ||
                !addCmd(SubAction::AppOpen, L"用 JustZip 打开") ||
                !addCmd(SubAction::AppScan, L"检测隐藏压缩包") ||
                !addCmd(SubAction::QuickZip, L"压缩为 ZIP") ||
                !addCmd(SubAction::Quick7z, L"压缩为 7z") ||
                !addCmd(SubAction::AppCompressDialog, L"添加到压缩包…"))
                return E_OUTOFMEMORY;

            auto en = Make<JustZipEnumCommands>(std::move(cmds));
            if (!en)
                return E_OUTOFMEMORY;
            *ppEnum = en.Detach();
            return S_OK;
        }
        catch (...) { return E_FAIL; }
    }
};

bool IsPreviewInContextMenuEnabled()
{
    return IsShellExtOptionEnabled(L"PreviewInContextMenu");
}

std::wstring EscapeMenuText(const std::wstring& s)
{
    std::wstring out;
    out.reserve(s.size() + 8);
    for (wchar_t ch : s)
    {
        if (ch == L'&')
            out.append(L"&&");
        else
            out.push_back(ch);
    }
    return out;
}

std::wstring TruncatePreviewPath(const std::wstring& path, size_t maxChars = 48)
{
    if (path.size() <= maxChars)
        return path;
    if (maxChars <= 1)
        return L"\u2026";
    return L"\u2026" + path.substr(path.size() - (maxChars - 1));
}

std::wstring FormatPreviewSize(unsigned long long bytes)
{
    wchar_t buf[64] = {};
    if (bytes < 1024ULL)
    {
        swprintf_s(buf, L"%llu B", bytes);
    }
    else if (bytes < 1024ULL * 1024ULL)
    {
        swprintf_s(buf, L"%.1f KB", static_cast<double>(bytes) / 1024.0);
    }
    else if (bytes < 1024ULL * 1024ULL * 1024ULL)
    {
        swprintf_s(buf, L"%.1f MB", static_cast<double>(bytes) / (1024.0 * 1024.0));
    }
    else
    {
        swprintf_s(buf, L"%.2f GB", static_cast<double>(bytes) / (1024.0 * 1024.0 * 1024.0));
    }
    return buf;
}

std::wstring Utf8ToWide(const std::string& utf8)
{
    if (utf8.empty())
        return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0)
        return {};
    std::wstring wide(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), &wide[0], needed);
    return wide;
}

struct PreviewEntry
{
    bool isDir = false;
    std::wstring path;
    unsigned long long bytes = 0;
};

struct PreviewResult
{
    bool ok = false;
    bool encrypted = false;
    unsigned long long total = 0;
    std::vector<PreviewEntry> entries;
};

bool ParsePreviewOutput(const std::string& raw, PreviewResult& out)
{
    out = PreviewResult{};
    size_t pos = 0;
    while (pos < raw.size())
    {
        size_t eol = raw.find('\n', pos);
        std::string line = (eol == std::string::npos) ? raw.substr(pos) : raw.substr(pos, eol - pos);
        pos = (eol == std::string::npos) ? raw.size() : (eol + 1);
        if (!line.empty() && line.back() == '\r')
            line.pop_back();
        if (line.empty())
            continue;

        if (line == "ENCRYPTED")
        {
            out.encrypted = true;
            out.ok = true;
            return true;
        }
        if (line.rfind("TOTAL|", 0) == 0)
        {
            out.total = _strtoui64(line.c_str() + 6, nullptr, 10);
            out.ok = true;
            continue;
        }
        if (line.rfind("D|", 0) == 0)
        {
            PreviewEntry e;
            e.isDir = true;
            e.path = Utf8ToWide(line.substr(2));
            if (!e.path.empty())
                out.entries.push_back(std::move(e));
            continue;
        }
        if (line.rfind("F|", 0) == 0)
        {
            size_t sep = line.rfind('|');
            if (sep != std::string::npos && sep > 2)
            {
                PreviewEntry e;
                e.isDir = false;
                e.path = Utf8ToWide(line.substr(2, sep - 2));
                e.bytes = _strtoui64(line.c_str() + sep + 1, nullptr, 10);
                if (!e.path.empty())
                    out.entries.push_back(std::move(e));
            }
        }
    }
    return out.ok;
}

bool QueryArchivePreview(const std::wstring& archivePath, PreviewResult& out)
{
    std::wstring dir;
    if (!GetModuleDirectory(dir))
        return false;

    std::wstring exePath = dir + L"\\jz.exe";
    DWORD attr = GetFileAttributesW(exePath.c_str());
    if (attr == INVALID_FILE_ATTRIBUTES || (attr & FILE_ATTRIBUTE_DIRECTORY) != 0)
        return false;

    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;

    HANDLE hReadRaw = nullptr;
    HANDLE hWriteRaw = nullptr;
    if (!CreatePipe(&hReadRaw, &hWriteRaw, &sa, 0))
        return false;

    UniqueHandle hRead(hReadRaw);
    UniqueHandle hWrite(hWriteRaw);
    if (!SetHandleInformation(hRead.h, HANDLE_FLAG_INHERIT, 0))
        return false;

    // 只让子进程继承管道写端：宿主是 explorer，不能把它的其他可继承句柄带出去
    SIZE_T attrSize = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &attrSize);
    if (attrSize == 0)
        return false;
    std::vector<unsigned char> attrBuffer(attrSize);
    auto attrList = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attrBuffer.data());
    if (!InitializeProcThreadAttributeList(attrList, 1, 0, &attrSize))
        return false;
    struct AttrListGuard
    {
        LPPROC_THREAD_ATTRIBUTE_LIST list;
        ~AttrListGuard() { DeleteProcThreadAttributeList(list); }
    } attrGuard{ attrList };

    HANDLE inherited[] = { hWrite.h };
    if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
            inherited, sizeof(inherited), nullptr, nullptr))
        return false;

    STARTUPINFOEXW si{};
    si.StartupInfo.cb = sizeof(si);
    si.StartupInfo.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
    si.StartupInfo.wShowWindow = SW_HIDE;
    si.StartupInfo.hStdOutput = hWrite.h;
    // 子进程不读输入，错误输出丢弃
    si.StartupInfo.hStdError = nullptr;
    si.StartupInfo.hStdInput = nullptr;
    si.lpAttributeList = attrList;

    std::wstring cmdLine = QuoteArg(exePath) + L" preview " + QuoteArg(archivePath) + L" --max 12";
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(
            exePath.c_str(),
            &cmdLine[0],
            nullptr,
            nullptr,
            TRUE,
            CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT,
            nullptr,
            nullptr,
            &si.StartupInfo,
            &pi))
    {
        return false;
    }

    UniqueHandle hProc(pi.hProcess);
    UniqueHandle hThread(pi.hThread);
    // 父进程必须立即关闭写端，否则 ReadFile 无法感知 EOF
    hWrite.reset();

    const ULONGLONG startMs = GetTickCount64();
    const DWORD kTimeoutMs = 350;
    const size_t kMaxPreviewBytes = 16384;

    std::string raw;
    char buf[2048];
    auto drainPipe = [&]()
    {
        while (raw.size() < kMaxPreviewBytes)
        {
            DWORD avail = 0;
            if (!PeekNamedPipe(hRead.h, nullptr, 0, nullptr, &avail, nullptr) || avail == 0)
                break;
            size_t remaining = kMaxPreviewBytes - raw.size();
            DWORD toRead = static_cast<DWORD>((avail < sizeof(buf)) ? avail : sizeof(buf));
            if (toRead > remaining)
                toRead = static_cast<DWORD>(remaining);
            DWORD bytesRead = 0;
            if (!ReadFile(hRead.h, buf, toRead, &bytesRead, nullptr) || bytesRead == 0)
                break;
            raw.append(buf, bytesRead);
        }
    };

    while (raw.size() < kMaxPreviewBytes)
    {
        DWORD avail = 0;
        if (!PeekNamedPipe(hRead.h, nullptr, 0, nullptr, &avail, nullptr))
        {
            // 管道已断开（如 ERROR_BROKEN_PIPE）
            break;
        }
        if (avail > 0)
        {
            size_t remaining = kMaxPreviewBytes - raw.size();
            DWORD toRead = static_cast<DWORD>((avail < sizeof(buf)) ? avail : sizeof(buf));
            if (toRead > remaining)
                toRead = static_cast<DWORD>(remaining);
            DWORD bytesRead = 0;
            if (!ReadFile(hRead.h, buf, toRead, &bytesRead, nullptr) || bytesRead == 0)
                break;
            raw.append(buf, bytesRead);
            continue;
        }

        DWORD waitRes = WaitForSingleObject(hProc.h, 15);
        if (waitRes == WAIT_OBJECT_0)
        {
            drainPipe();
            break;
        }
        if (waitRes != WAIT_TIMEOUT)
            return false;

        if (GetTickCount64() - startMs >= kTimeoutMs)
        {
            TerminateProcess(hProc.h, 1);
            return false;
        }
    }

    return ParsePreviewOutput(raw, out);
}

// 取同目录 JustZip.exe 的小图标，画成菜单用的 32 位带透明通道位图；失败返回 nullptr（只是没有图标）
HBITMAP CreateMenuIconBitmap()
{
    std::wstring dir;
    if (!GetModuleDirectory(dir))
        return nullptr;
    const std::wstring exePath = dir + L"\\JustZip.exe";

    const int size = GetSystemMetrics(SM_CXSMICON);
    HICON icon = nullptr;
    if (SHDefExtractIconW(exePath.c_str(), 0, 0, &icon, nullptr, static_cast<UINT>(size)) != S_OK || !icon)
        return nullptr;

    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(info.bmiHeader);
    info.bmiHeader.biWidth = size;
    info.bmiHeader.biHeight = -size; // 自上而下
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HBITMAP bitmap = CreateDIBSection(nullptr, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    HDC dc = bitmap ? CreateCompatibleDC(nullptr) : nullptr;
    bool drawn = false;
    if (dc)
    {
        HGDIOBJ previous = SelectObject(dc, bitmap);
        drawn = DrawIconEx(dc, 0, 0, icon, size, size, 0, nullptr, DI_NORMAL) != FALSE;
        SelectObject(dc, previous);
        DeleteDC(dc);
    }
    DestroyIcon(icon);
    if (bitmap && !drawn)
    {
        DeleteObject(bitmap);
        bitmap = nullptr;
    }
    return bitmap;
}

class DECLSPEC_UUID("A2CEA23F-D922-41C6-97ED-D8ABE3FF6A84") JustZipContextMenu final
    : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IShellExtInit, IContextMenu>
{
public:
    IFACEMETHODIMP Initialize(PCIDLIST_ABSOLUTE, IDataObject* pdtobj, HKEY) override
    {
        try
        {
            _paths.clear();
            _actions.clear();
            _kind = SelectionKind::None;
            _firstName.clear();
            _parentDirName.clear();
            _firstIsDir = false;

            if (!pdtobj)
                return E_INVALIDARG;

            FORMATETC fmt = { CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL };
            STGMEDIUM stg{};
            HRESULT hr = pdtobj->GetData(&fmt, &stg);
            if (FAILED(hr))
                return hr;

            struct StgGuard
            {
                STGMEDIUM* m;
                ~StgGuard() { ReleaseStgMedium(m); }
            } stgGuard{ &stg };

            HDROP hDrop = static_cast<HDROP>(GlobalLock(stg.hGlobal));
            if (!hDrop)
                return E_FAIL;

            struct LockGuard
            {
                HGLOBAL g;
                ~LockGuard() { GlobalUnlock(g); }
            } lockGuard{ stg.hGlobal };

            UINT count = DragQueryFileW(hDrop, 0xFFFFFFFF, nullptr, 0);
            if (count == 0)
                return S_OK;

            bool allArchives = true;
            for (UINT i = 0; i < count; ++i)
            {
                UINT len = DragQueryFileW(hDrop, i, nullptr, 0);
                if (len == 0)
                    continue;
                std::wstring path(len + 1, L'\0');
                UINT copied = DragQueryFileW(hDrop, i, &path[0], len + 1);
                if (copied == 0)
                    continue;
                path.resize(copied);
                if (path.empty())
                    continue;

                DWORD attr = GetFileAttributesW(path.c_str());
                if (attr == INVALID_FILE_ATTRIBUTES)
                    return S_OK;

                bool isDir = (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
                if (isDir || !IsArchiveExt(path.c_str()))
                    allArchives = false;

                if (_paths.empty())
                {
                    _firstIsDir = isDir;
                    size_t sep = path.find_last_of(L"\\/");
                    _firstName = (sep == std::wstring::npos) ? path : path.substr(sep + 1);
                    if (sep != std::wstring::npos)
                    {
                        std::wstring parentPath = path.substr(0, sep);
                        size_t psep = parentPath.find_last_of(L"\\/");
                        _parentDirName = (psep == std::wstring::npos) ? parentPath : parentPath.substr(psep + 1);
                    }
                }
                _paths.push_back(std::move(path));
            }

            if (_paths.empty())
            {
                _kind = SelectionKind::None;
            }
            else if (allArchives)
            {
                _kind = SelectionKind::Archive;
            }
            else if (_paths.size() == 1 && !_firstIsDir && IsMediaExt(_paths[0].c_str()))
            {
                _kind = SelectionKind::MediaSingle;
            }
            else
            {
                _kind = SelectionKind::Compressible;
            }

            return S_OK;
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP QueryContextMenu(
        HMENU hmenu,
        UINT indexMenu,
        UINT idCmdFirst,
        UINT idCmdLast,
        UINT uFlags) override
    {
        try
        {
            if (!hmenu)
                return E_INVALIDARG;
            if ((uFlags & CMF_DEFAULTONLY) != 0 || _kind == SelectionKind::None || _paths.empty())
                return MAKE_HRESULT(SEVERITY_SUCCESS, 0, 0);

            struct MenuGuard
            {
                HMENU handle = nullptr;
                ~MenuGuard()
                {
                    if (handle)
                        DestroyMenu(handle);
                }
                HMENU release()
                {
                    HMENU tmp = handle;
                    handle = nullptr;
                    return tmp;
                }
            };

            _actions.clear();
            MenuGuard hSubGuard{ CreatePopupMenu() };
            HMENU hSub = hSubGuard.handle;
            if (!hSub)
                return E_FAIL;

            bool hasAnyItem = false;
            bool pendingSeparator = false;

            auto flushSeparator = [&]()
            {
                if (pendingSeparator && hasAnyItem)
                {
                    InsertMenuW(hSub, static_cast<UINT>(-1), MF_BYPOSITION | MF_SEPARATOR, 0, nullptr);
                }
                pendingSeparator = false;
            };

            auto addCmd = [&](SubAction action, const std::wstring& label) -> bool
            {
                UINT offset = static_cast<UINT>(_actions.size());
                if (idCmdFirst > idCmdLast || offset > idCmdLast - idCmdFirst)
                    return false;
                flushSeparator();
                std::wstring escaped = EscapeMenuText(label);
                if (!InsertMenuW(hSub, static_cast<UINT>(-1), MF_BYPOSITION | MF_STRING, idCmdFirst + offset, escaped.c_str()))
                    return false;
                _actions.push_back(action);
                hasAnyItem = true;
                return true;
            };

            auto addAction = [&](SubAction action, const std::wstring& label) -> bool
            {
                if (!IsActionEnabled(action))
                    return true;
                return addCmd(action, label);
            };

            auto addDisabled = [&](const std::wstring& label)
            {
                flushSeparator();
                std::wstring escaped = EscapeMenuText(label);
                if (InsertMenuW(hSub, static_cast<UINT>(-1), MF_BYPOSITION | MF_STRING | MF_GRAYED, 0, escaped.c_str()))
                    hasAnyItem = true;
            };

            auto addSeparator = [&]()
            {
                if (hasAnyItem)
                    pendingSeparator = true;
            };

            if (_kind == SelectionKind::Archive)
            {
                addAction(SubAction::QuickSmart, L"智能解压到此处");
                std::wstring folderTitle = (_paths.size() > 1 || _firstName.empty())
                    ? L"解压到各自文件夹"
                    : (L"解压到 \"" + justzip::GetArchiveBaseName(_firstName) + L"\\\"");
                addAction(SubAction::QuickFolder, folderTitle);
                addAction(SubAction::AppExtractDialog, L"解压到…");
                if (_paths.size() == 1)
                    addAction(SubAction::AppOpen, L"用 JustZip 打开");
                addAction(SubAction::AppCompressDialog, L"添加到压缩包…");

                if (_paths.size() == 1 && _paths[0].rfind(L"\\\\", 0) != 0 && IsPreviewInContextMenuEnabled())
                {
                    PreviewResult preview;
                    if (QueryArchivePreview(_paths[0], preview))
                    {
                        addSeparator();
                        if (preview.encrypted)
                        {
                            addDisabled(L"\U0001F512 压缩包已加密（文件名受保护）");
                        }
                        else
                        {
                            wchar_t hdr[96] = {};
                            swprintf_s(hdr, L"── 预览（共 %llu 项）──", preview.total);
                            addDisabled(hdr);

                            for (const auto& e : preview.entries)
                            {
                                std::wstring shortPath = TruncatePreviewPath(e.path, 48);
                                std::wstring itemText = e.isDir
                                    ? (L"[目录] " + shortPath)
                                    : (shortPath + L" (" + FormatPreviewSize(e.bytes) + L")");
                                if (!addCmd(SubAction::AppOpen, itemText))
                                    break;
                            }

                            if (preview.total > preview.entries.size())
                            {
                                unsigned long long remaining = preview.total - preview.entries.size();
                                wchar_t moreBuf[128] = {};
                                swprintf_s(moreBuf, L"… 还有 %llu 项（点击“用 JustZip 打开”查看全部）", remaining);
                                addDisabled(moreBuf);
                            }
                        }
                    }
                }
            }
            else if (_kind == SelectionKind::MediaSingle)
            {
                addAction(SubAction::AppScan, L"检测隐藏压缩包");
                addSeparator();
                std::wstring base = justzip::SuggestCompressBaseName(_firstName, _firstIsDir, _paths.size(), _parentDirName);
                addAction(SubAction::QuickZip, L"压缩为 \"" + base + L".zip\"");
                addAction(SubAction::Quick7z, L"压缩为 \"" + base + L".7z\"");
                addAction(SubAction::AppCompressDialog, L"添加到压缩包…");
            }
            else
            {
                std::wstring base = justzip::SuggestCompressBaseName(_firstName, _firstIsDir, _paths.size(), _parentDirName);
                addAction(SubAction::QuickZip, L"压缩为 \"" + base + L".zip\"");
                addAction(SubAction::Quick7z, L"压缩为 \"" + base + L".7z\"");
                addAction(SubAction::AppCompressDialog, L"添加到压缩包…");
            }

            if (_actions.empty())
                return MAKE_HRESULT(SEVERITY_SUCCESS, 0, 0);

            if (!InsertMenuW(hmenu, indexMenu, MF_BYPOSITION | MF_POPUP | MF_STRING, reinterpret_cast<UINT_PTR>(hSub), L"JustZip"))
                return E_FAIL;

            hSubGuard.release();

            // 菜单不接管位图所有权，由本对象持有到析构
            if (!_menuIcon)
                _menuIcon = CreateMenuIconBitmap();
            if (_menuIcon)
            {
                MENUITEMINFOW item{};
                item.cbSize = sizeof(item);
                item.fMask = MIIM_BITMAP;
                item.hbmpItem = _menuIcon;
                SetMenuItemInfoW(hmenu, indexMenu, TRUE, &item);
            }
            return MAKE_HRESULT(SEVERITY_SUCCESS, 0, static_cast<UINT>(_actions.size()));
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP InvokeCommand(LPCMINVOKECOMMANDINFO pici) override
    {
        try
        {
            if (!pici || pici->cbSize < sizeof(CMINVOKECOMMANDINFO) || HIWORD(pici->lpVerb) != 0)
                return E_INVALIDARG;

            UINT offset = LOWORD(pici->lpVerb);
            if (offset >= _actions.size())
                return E_INVALIDARG;

            return ExecuteSubAction(_actions[offset], _paths);
        }
        catch (...) { return E_FAIL; }
    }

    IFACEMETHODIMP GetCommandString(UINT_PTR, UINT uFlags, UINT*, CHAR* pszName, UINT cchMax) override
    {
        try
        {
            if (pszName && cchMax > 0)
            {
                if ((uFlags & GCS_UNICODE) != 0)
                    reinterpret_cast<wchar_t*>(pszName)[0] = L'\0';
                else
                    pszName[0] = '\0';
            }
            return E_NOTIMPL;
        }
        catch (...) { return E_FAIL; }
    }

public:
    ~JustZipContextMenu()
    {
        if (_menuIcon)
            DeleteObject(_menuIcon);
    }

private:
    HBITMAP _menuIcon = nullptr;
    std::vector<std::wstring> _paths;
    std::vector<SubAction> _actions;
    SelectionKind _kind = SelectionKind::None;
    std::wstring _firstName;
    std::wstring _parentDirName;
    bool _firstIsDir = false;
};

CoCreatableClass(JustZipRootCommand);
CoCreatableClass(JustZipContextMenu);

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hModule = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllGetClassObject(_In_ REFCLSID rclsid, _In_ REFIID riid, _Outptr_ void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    return Module<InProc>::GetModule().GetClassObject(rclsid, riid, ppv);
}

STDAPI DllCanUnloadNow()
{
    return Module<InProc>::GetModule().Terminate() ? S_OK : S_FALSE;
}
