// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace JustZip.Core.Engine;

/// <summary>
/// 密码的会话级缓存：打开阶段拿到的密码在解压阶段复用；需要时才调用 PasswordProvider。
/// </summary>
internal sealed class PasswordBox
{
    private readonly string? _fixed;
    private readonly Func<string?>? _provider;

    public PasswordBox(string? password, Func<string?>? provider)
    {
        _fixed = password;
        _provider = provider;
        Password = password;
    }

    /// <summary>当前已知密码（可能为 null）。</summary>
    public string? Password { get; private set; }

    /// <summary>7z.dll 是否向我们要过密码。</summary>
    public bool Asked { get; private set; }

    /// <summary>被要过密码但拿不到（未提供且 Provider 返回 null）。</summary>
    public bool Aborted { get; private set; }

    /// <summary>密码提供器抛出的异常。</summary>
    public Exception? ProviderException { get; private set; }

    /// <summary>每次操作开始时重置状态。</summary>
    public void ResetOperation()
    {
        Asked = false;
        Aborted = false;
        ProviderException = null;
    }

    /// <summary>覆盖当前缓存的密码（用于自动试密码复用同一会话）。</summary>
    internal void OverridePassword(string? password)
    {
        Password = password;
        ResetOperation();
    }

    /// <summary>取密码；拿不到返回 null（调用方应返回 E_ABORT）。</summary>
    public string? Get()
    {
        Asked = true;
        if (Password != null)
            return Password;

        string? pw;
        try
        {
            pw = _fixed ?? _provider?.Invoke();
        }
        catch (Exception ex)
        {
            ProviderException = ex;
            Aborted = true;
            return null;
        }

        if (pw == null)
        {
            Aborted = true;
            return null;
        }

        Password = pw;
        return pw;
    }
}
