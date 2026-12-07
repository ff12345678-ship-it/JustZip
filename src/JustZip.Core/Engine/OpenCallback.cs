// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;
using JustZip.Core.Streams;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Engine;

/// <summary>
/// 打开阶段的回调：密码、分卷、取消。所有方法 try/catch 全包，绝不让异常穿越 COM 边界。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class OpenCallback : IArchiveOpenCallback, ICryptoGetTextPassword, IArchiveOpenVolumeCallback
{
    private readonly string _archiveFileName;
    private readonly string _directory;
    private readonly PasswordBox _password;
    private readonly List<SafeFileHandle> _extraHandles;
    private readonly CancellationToken _ct;

    public OpenCallback(string archiveFileName, string directory, PasswordBox password,
        List<SafeFileHandle> extraHandles, CancellationToken ct)
    {
        _archiveFileName = archiveFileName;
        _directory = directory;
        _password = password;
        _extraHandles = extraHandles;
        _ct = ct;
    }

    public int SetTotal(ulong* files, ulong* bytes) => CheckCancel();

    public int SetCompleted(ulong* files, ulong* bytes) => CheckCancel();

    public int CryptoGetTextPassword(nint* password)
    {
        try
        {
            if (password == null)
                return HResult.E_INVALIDARG;

            string? pw = _password.Get();
            if (pw == null)
                return HResult.E_ABORT;

            // BSTR 所有权交给 7z.dll（它用 SysFreeString 释放）。
            *password = Marshal.StringToBSTR(pw);
            return HResult.S_OK;
        }
        catch (Exception)
        {
            return HResult.E_FAIL;
        }
    }

    public int GetProperty(uint propId, PropVariant* value)
    {
        try
        {
            if (value == null)
                return HResult.E_INVALIDARG;

            if (propId == PropId.Name)
            {
                *value = PropVariant.FromString(_archiveFileName);
                return HResult.S_OK;
            }

            *value = default; // VT_EMPTY
            return HResult.S_OK;
        }
        catch (Exception)
        {
            return HResult.E_FAIL;
        }
    }

    public int GetStream([MarshalAs(UnmanagedType.LPWStr)] string name, out IInStream? inStream)
    {
        inStream = null;
        try
        {
            if (_ct.IsCancellationRequested)
                return HResult.E_ABORT;

            if (string.IsNullOrWhiteSpace(name))
                return HResult.S_FALSE;

            // 分卷名只允许单一合法文件名（不含分隔符、冒号、不含 ".."）
            if (name.Contains('/') || name.Contains('\\') || name.Contains(':') || name == "." ||
                name.Contains("..") || Path.IsPathRooted(name))
                return HResult.S_FALSE;

            string baseDir = Path.GetFullPath(_directory);
            if (!baseDir.EndsWith(Path.DirectorySeparatorChar))
                baseDir += Path.DirectorySeparatorChar;

            string full = Path.GetFullPath(Path.Combine(baseDir, name));
            if (!full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
                return HResult.S_FALSE;
            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (IOException)
            {
                return HResult.S_FALSE;
            }
            catch (UnauthorizedAccessException)
            {
                return HResult.S_FALSE;
            }

            // 用句柄校验真实路径，防止符号链接/重解析点逃逸出压缩包目录
            string? realPath = GetFinalPath(handle);
            string? realBase = GetFinalDirectoryPath(baseDir);
            if (realPath == null || realBase == null ||
                !realPath.StartsWith(realBase, StringComparison.OrdinalIgnoreCase))
            {
                handle.Dispose();
                return HResult.S_FALSE;
            }

            lock (_extraHandles)
            {
                _extraHandles.Add(handle); // 句柄由会话统一持有，Dispose 时关闭
            }

            long length = RandomAccess.GetLength(handle);
            inStream = new OffsetInStream(handle, 0, length);
            return HResult.S_OK;
        }
        catch (Exception)
        {
            inStream = null;
            return HResult.E_FAIL;
        }
    }

    internal static string? GetFinalPath(SafeFileHandle handle)
    {
        Span<char> buf = stackalloc char[512];
        uint len = NativeVolumePath.GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, 0);
        if (len == 0)
            return null;
        if (len >= buf.Length)
        {
            char[] rented = new char[len + 1];
            len = NativeVolumePath.GetFinalPathNameByHandleW(handle, rented, (uint)rented.Length, 0);
            if (len == 0 || len >= rented.Length)
                return null;
            return new string(rented, 0, (int)len);
        }
        return new string(buf[..(int)len]);
    }

    internal static string? GetFinalDirectoryPath(string dirPath)
    {
        try
        {
            string trimmed = dirPath.TrimEnd(Path.DirectorySeparatorChar);
            if (trimmed.Length == 2 && trimmed[1] == ':')
                trimmed += Path.DirectorySeparatorChar; // 盘符根目录如 C:\

            using SafeFileHandle dirHandle = NativeVolumePath.CreateFileW(
                trimmed,
                0, // 仅查询路径属性，无需读写权限
                0x00000001 | 0x00000002 | 0x00000004, // FILE_SHARE_READ | WRITE | DELETE
                nint.Zero,
                3, // OPEN_EXISTING
                0x02000000, // FILE_FLAG_BACKUP_SEMANTICS
                nint.Zero);
            if (dirHandle.IsInvalid)
                return null;

            string? real = GetFinalPath(dirHandle);
            if (real == null)
                return null;
            return real.EndsWith(Path.DirectorySeparatorChar) ? real : real + Path.DirectorySeparatorChar;
        }
        catch
        {
            return null;
        }
    }
    private int CheckCancel()
    {
        try
        {
            return _ct.IsCancellationRequested ? HResult.E_ABORT : HResult.S_OK;
        }
        catch
        {
            return HResult.E_FAIL;
        }
    }
}

internal static partial class NativeVolumePath
{
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        Span<char> lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}
