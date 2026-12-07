// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#pragma once

#include <cwctype>
#include <cstring>
#include <string>

namespace justzip
{
inline bool EndsWithNoCase(const std::wstring& s, const wchar_t* suffix)
{
    size_t slen = wcslen(suffix);
    if (s.size() < slen)
        return false;
    return _wcsicmp(s.c_str() + (s.size() - slen), suffix) == 0;
}

inline std::wstring TrimArchiveBaseName(const std::wstring& s)
{
    size_t start = 0;
    while (start < s.size() && iswspace(s[start]))
        ++start;
    size_t end = s.size();
    while (end > start && iswspace(s[end - 1]))
        --end;
    while (end > start && s[end - 1] == L'.')
        --end;
    std::wstring trimmed = s.substr(start, end - start);
    return trimmed.empty() ? L"archive" : trimmed;
}

inline std::wstring GetArchiveBaseName(const std::wstring& archivePath)
{
    size_t sep = archivePath.find_last_of(L"\\/");
    std::wstring name = (sep == std::wstring::npos) ? archivePath : archivePath.substr(sep + 1);

    static const wchar_t* const kCompoundTar[] = {
        L".tar.gz", L".tar.bz2", L".tar.xz", L".tar.zst", L".tar.lz", L".tar.lzma",
        L".tgz", L".tbz2", L".tbz", L".txz", L".tzst"
    };
    for (const wchar_t* suf : kCompoundTar)
    {
        if (EndsWithNoCase(name, suf))
            return TrimArchiveBaseName(name.substr(0, name.size() - wcslen(suf)));
    }

    // (\.part\d+\.rar|\.(7z|zip|rar)\.\d{3}|\.z\d{2})$
    if (EndsWithNoCase(name, L".rar"))
    {
        std::wstring stem = name.substr(0, name.size() - 4);
        size_t dot = stem.rfind(L'.');
        if (dot != std::wstring::npos && _wcsnicmp(stem.c_str() + dot, L".part", 5) == 0)
        {
            bool allDigits = (stem.size() > dot + 5);
            for (size_t i = dot + 5; i < stem.size(); ++i)
            {
                if (!iswdigit(stem[i]))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
                return TrimArchiveBaseName(stem.substr(0, dot));
        }
    }

    size_t lastDot = name.rfind(L'.');
    if (lastDot != std::wstring::npos)
    {
        std::wstring ext = name.substr(lastDot);
        // \.(7z|zip|rar)\.\d{3}$ (精确三位数字)
        if (ext.size() == 4 && iswdigit(ext[1]) && iswdigit(ext[2]) && iswdigit(ext[3]))
        {
            std::wstring stem = name.substr(0, lastDot);
            if (EndsWithNoCase(stem, L".7z"))
                return TrimArchiveBaseName(stem.substr(0, stem.size() - 3));
            if (EndsWithNoCase(stem, L".zip") || EndsWithNoCase(stem, L".rar"))
                return TrimArchiveBaseName(stem.substr(0, stem.size() - 4));
        }

        // \.z\d{2}$ (精确两位数字)
        if (ext.size() == 4 && (ext[1] == L'z' || ext[1] == L'Z') && iswdigit(ext[2]) && iswdigit(ext[3]))
            return TrimArchiveBaseName(name.substr(0, lastDot));

        return TrimArchiveBaseName(name.substr(0, lastDot));
    }

    return TrimArchiveBaseName(name);
}

inline std::wstring SuggestCompressBaseName(
    const std::wstring& firstName,
    bool firstIsDir,
    size_t count,
    const std::wstring& parentDirName)
{
    if (count <= 1)
    {
        if (firstIsDir)
            return firstName.empty() ? L"archive" : firstName;

        size_t dot = firstName.rfind(L'.');
        if (dot != std::wstring::npos)
        {
            std::wstring stem = firstName.substr(0, dot);
            if (!stem.empty())
                return stem;
        }
        return firstName.empty() ? L"archive" : firstName;
    }

    if (parentDirName.empty())
        return L"archive";

    // 盘符根目录如 C: / C:\ / C:/ 回退为 archive
    if (parentDirName.size() >= 2 && iswalpha(parentDirName[0]) && parentDirName[1] == L':' &&
        (parentDirName.size() == 2 ||
         (parentDirName.size() == 3 && (parentDirName[2] == L'\\' || parentDirName[2] == L'/'))))
    {
        return L"archive";
    }

    return parentDirName;
}
} // namespace justzip
