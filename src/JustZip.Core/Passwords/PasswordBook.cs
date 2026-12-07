// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

// 密码本接口约定（公开签名不得修改）。
namespace JustZip.Core.Passwords;

/// <summary>密码本中的一条记录。</summary>
public sealed record PasswordEntry(string Password, string? Note, DateTime? LastUsedUtc);

/// <summary>
/// 常用密码本。整个文件用 Windows DPAPI（当前用户）加密保存，默认位于 %APPDATA%\JustZip\passwords.dat。
/// </summary>
public sealed partial class PasswordBook
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    private readonly string _path;
    private readonly List<PasswordEntry> _entries = new();
    private bool _hadCorruptOrUndecryptableFile;

    private PasswordBook(string path, bool hadCorruptOrUndecryptableFile = false)
    {
        _path = path;
        _hadCorruptOrUndecryptableFile = hadCorruptOrUndecryptableFile;
    }

    /// <summary>默认保存路径。</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JustZip", "passwords.dat");

    /// <summary>读取密码本。文件不存在、损坏或无法解密时返回空密码本，不抛异常。</summary>
    public static PasswordBook Load(string? path = null)
    {
        string targetPath = string.IsNullOrEmpty(path) ? DefaultPath : path;
        if (!File.Exists(targetPath))
            return new PasswordBook(targetPath);

        try
        {
            byte[] encrypted = File.ReadAllBytes(targetPath);
            if (encrypted.Length == 0)
                return new PasswordBook(targetPath, hadCorruptOrUndecryptableFile: true);

            byte[] plain = Unprotect(encrypted);
            try
            {
                var book = new PasswordBook(targetPath);
                DeserializeInto(plain, book._entries);
                return book;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch
        {
            return new PasswordBook(targetPath, hadCorruptOrUndecryptableFile: true);
        }
    }

    /// <summary>
    /// 跨进程安全地修改密码本：加锁 → 重新读取 → 应用修改 → 保存。
    /// 主程序、快速解压、命令行的写入都必须走这里，避免用旧快照覆盖别的进程的修改。
    /// </summary>
    /// <exception cref="IOException">等待锁超时或写入失败</exception>
    public static PasswordBook Update(Action<PasswordBook> change, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        using var mutex = new Mutex(false, @"Local\JustZip.PasswordBook");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                throw new IOException("密码本正被其他进程占用。");
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者异常退出；锁已归本线程。文件是原子替换的，可以继续
        }

        try
        {
            PasswordBook book = Load(path);
            change(book);
            book.Save();
            return book;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>全部记录：最近使用的排在前面，从未使用过的按添加顺序排在后面。</summary>
    public IReadOnlyList<PasswordEntry> Entries => _entries
        .OrderByDescending(static e => e.LastUsedUtc.HasValue)
        .ThenByDescending(static e => e.LastUsedUtc)
        .ToList();

    /// <summary>添加密码；已存在（区分大小写）时只更新备注（note 为 null 则保留原备注）。空字符串忽略。</summary>
    public void Add(string password, string? note = null)
    {
        if (string.IsNullOrEmpty(password))
            return;

        int index = FindIndex(password);
        if (index >= 0)
        {
            if (note != null)
                _entries[index] = _entries[index] with { Note = note };
            return;
        }

        _entries.Add(new PasswordEntry(password, note, null));
    }

    /// <summary>删除密码；不存在返回 false。</summary>
    public bool Remove(string password)
    {
        if (string.IsNullOrEmpty(password))
            return false;

        int index = FindIndex(password);
        if (index < 0)
            return false;

        _entries.RemoveAt(index);
        return true;
    }

    /// <summary>记录一次成功使用；不存在则忽略。</summary>
    public void MarkUsed(string password)
    {
        if (string.IsNullOrEmpty(password))
            return;

        int index = FindIndex(password);
        if (index >= 0)
            _entries[index] = _entries[index] with { LastUsedUtc = DateTime.UtcNow };
    }

    /// <summary>原子写回 Load 时的路径（自动创建目录）。</summary>
    public void Save()
    {
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // 若加载时发现旧文件损坏或无法解密，覆盖前先备份为 .bak，避免静默丢失。
        if (_hadCorruptOrUndecryptableFile && File.Exists(_path))
        {
            File.Move(_path, _path + ".bak", overwrite: true);
            _hadCorruptOrUndecryptableFile = false;
        }

        byte[] plain = Serialize(_entries);
        byte[] encrypted;
        try
        {
            encrypted = Protect(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        string tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, encrypted);
            File.Move(tempPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private int FindIndex(string password)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Password, password, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static byte[] Serialize(List<PasswordEntry> entries)
    {
        // 固定足够大的缓冲，避免扩容时把明文副本留在托管堆上
        int capacity = 256;
        foreach (var e in entries)
            capacity += 128 + (e.Password.Length + (e.Note?.Length ?? 0)) * 6;
        using var ms = new MemoryStream(new byte[capacity], 0, capacity, writable: true, publiclyVisible: true);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteStartArray("entries");
            foreach (var entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteString("password", entry.Password);
                if (entry.Note != null)
                    writer.WriteString("note", entry.Note);
                else
                    writer.WriteNull("note");

                if (entry.LastUsedUtc.HasValue)
                    writer.WriteString("lastUsedUtc", entry.LastUsedUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                else
                    writer.WriteNull("lastUsedUtc");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        int length = (int)ms.Position;
        byte[] result = ms.GetBuffer().AsSpan(0, length).ToArray();
        CryptographicOperations.ZeroMemory(ms.GetBuffer());
        return result;
    }

    private static void DeserializeInto(byte[] jsonBytes, List<PasswordEntry> target)
    {
        using var doc = JsonDocument.Parse(jsonBytes);
        if (!doc.RootElement.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid password book format.");

        foreach (var item in entriesEl.EnumerateArray())
        {
            if (!item.TryGetProperty("password", out var pwEl) || pwEl.ValueKind != JsonValueKind.String)
                continue;

            string? password = pwEl.GetString();
            if (string.IsNullOrEmpty(password))
                continue;

            string? note = null;
            if (item.TryGetProperty("note", out var noteEl) && noteEl.ValueKind == JsonValueKind.String)
                note = noteEl.GetString();

            DateTime? lastUsedUtc = null;
            if (item.TryGetProperty("lastUsedUtc", out var dtEl) && dtEl.ValueKind == JsonValueKind.String)
            {
                if (DateTime.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                    lastUsedUtc = parsed.ToUniversalTime();
            }

            target.Add(new PasswordEntry(password, note, lastUsedUtc));
        }
    }

    private static unsafe byte[] Protect(byte[] plain)
    {
        var dataIn = new DATA_BLOB();
        var dataOut = new DATA_BLOB();
        fixed (byte* pIn = plain)
        {
            dataIn.cbData = (uint)plain.Length;
            dataIn.pbData = (nint)pIn;

            if (!CryptProtectData(ref dataIn, 0, 0, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, ref dataOut))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"CryptProtectData failed with Win32 error {err}.");
            }
        }

        try
        {
            byte[] result = new byte[dataOut.cbData];
            if (dataOut.cbData > 0)
                Marshal.Copy(dataOut.pbData, result, 0, (int)dataOut.cbData);
            return result;
        }
        finally
        {
            if (dataOut.pbData != 0)
                LocalFree(dataOut.pbData);
        }
    }

    private static unsafe byte[] Unprotect(byte[] encrypted)
    {
        // 解密结果的原生缓冲在释放前清零
        var dataIn = new DATA_BLOB();
        var dataOut = new DATA_BLOB();
        fixed (byte* pIn = encrypted)
        {
            dataIn.cbData = (uint)encrypted.Length;
            dataIn.pbData = (nint)pIn;

            if (!CryptUnprotectData(ref dataIn, 0, 0, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, ref dataOut))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"CryptUnprotectData failed with Win32 error {err}.");
            }
        }

        try
        {
            byte[] result = new byte[dataOut.cbData];
            if (dataOut.cbData > 0)
                Marshal.Copy(dataOut.pbData, result, 0, (int)dataOut.cbData);
            return result;
        }
        finally
        {
            if (dataOut.pbData != 0)
            {
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)dataOut.pbData, (int)dataOut.cbData));
                LocalFree(dataOut.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public uint cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        nint szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        ref DATA_BLOB pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        ref DATA_BLOB pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);
}
