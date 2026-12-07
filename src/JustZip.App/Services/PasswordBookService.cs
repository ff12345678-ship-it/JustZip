// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;
using JustZip.Core.Passwords;

namespace JustZip.App.Services;

/// <summary>
/// 密码本访问封装：
/// - 所有写入一律走 PasswordBook.Update(...)，跨进程加锁并在锁内重新读取，绝不拿旧快照覆盖；
/// - 密码本为空时快速返回，避免多余磁盘/7z 开销。
/// </summary>
public static class PasswordBookService
{
    /// <summary>读取当前密码本全部条目快照（仅用于展示/候选读取，禁止直接对此快照调用 Save）。</summary>
    public static IReadOnlyList<PasswordEntry> LoadEntriesSnapshot()
    {
        try
        {
            PasswordBook book = PasswordBook.Load();
            return book.Entries.ToArray();
        }
        catch
        {
            return Array.Empty<PasswordEntry>();
        }
    }

    /// <summary>获取候选密码列表（最近使用优先）。为空时不产生额外开销。</summary>
    public static string[] GetCandidatePasswords()
    {
        IReadOnlyList<PasswordEntry> entries = LoadEntriesSnapshot();
        if (entries.Count == 0)
            return Array.Empty<string>();

        var result = new List<string>(entries.Count);
        foreach (PasswordEntry entry in entries)
        {
            if (!string.IsNullOrEmpty(entry.Password))
                result.Add(entry.Password);
        }
        return result.ToArray();
    }

    /// <summary>
    /// 使用密码本自动尝试打开/验证指定压缩包（或单个条目）。
    /// 若密码本为空，直接返回 null（不调用 PasswordFinder.Find）。
    /// 命中时自动通过 PasswordBook.Update 标记最近使用并保存。
    /// </summary>
    public static string? TryFindPassword(
        string archivePath,
        OpenOptions? options,
        CancellationToken ct,
        uint? entryIndex = null)
    {
        ct.ThrowIfCancellationRequested();

        string[] candidates = GetCandidatePasswords();
        if (candidates.Length == 0)
            return null;

        PasswordFindResult findResult;
        try
        {
            findResult = PasswordFinder.Find(archivePath, candidates, options, ct, entryIndex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (findResult.Status == PasswordFindStatus.Found && !string.IsNullOrEmpty(findResult.Password))
        {
            MarkUsedAndSave(findResult.Password);
            return findResult.Password;
        }

        return null;
    }

    /// <summary>跨进程安全记录密码使用时间并保存。</summary>
    public static void MarkUsedAndSave(string password)
    {
        if (string.IsNullOrEmpty(password))
            return;

        try
        {
            PasswordBook.Update(book => book.MarkUsed(password));
        }
        catch
        {
            // 后台标记使用时间失败不影响正常解压/浏览
        }
    }

    /// <summary>跨进程安全将验证成功的新密码加入密码本（同时标记最近使用）并保存。</summary>
    public static void RememberVerifiedPassword(string password, string? note = null)
    {
        if (string.IsNullOrEmpty(password))
            return;

        try
        {
            PasswordBook.Update(book =>
            {
                book.Add(password, note);
                book.MarkUsed(password);
            });
        }
        catch
        {
            // 忽略磁盘只读或锁超时异常
        }
    }

    /// <summary>跨进程安全保存新密码与备注到密码本（Add + Save，供新建压缩包后调用；失败时抛出异常由调用方提示）。</summary>
    public static void AddAndSave(string password, string? note)
    {
        if (string.IsNullOrEmpty(password))
            return;

        PasswordBook.Update(book => book.Add(password, note));
    }

    /// <summary>跨进程安全地仅应用用户实际做过的增/删/改备注（供设置窗口提交变更）。</summary>
    public static void ApplyEdits(
        IReadOnlyCollection<string> removedPasswords,
        IReadOnlyCollection<(string Password, string? Note)> addedOrUpdated)
    {
        if (removedPasswords.Count == 0 && addedOrUpdated.Count == 0)
            return;

        PasswordBook.Update(book =>
        {
            foreach (string pwd in removedPasswords)
            {
                if (!string.IsNullOrEmpty(pwd))
                    book.Remove(pwd);
            }
            foreach (var (pwd, note) in addedOrUpdated)
            {
                if (!string.IsNullOrEmpty(pwd))
                    book.Add(pwd, note);
            }
        });
    }
}
