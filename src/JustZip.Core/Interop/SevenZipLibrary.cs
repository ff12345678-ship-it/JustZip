// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace JustZip.Core.Interop;

/// <summary>7z.dll 中注册的一个格式（handler）。</summary>
/// <param name="Index">handler 序号（GetHandlerProperty2 的 formatIndex）</param>
/// <param name="Name">格式名，如 "7z" / "zip" / "Rar5"</param>
/// <param name="ClassId">handler 的 CLSID</param>
/// <param name="Extensions">关联扩展名（不含点）</param>
/// <param name="Signature">文件头签名字节；该 handler 没有签名时为 null</param>
/// <param name="SigOffset">签名在文件中的偏移</param>
public sealed record FormatInfo(int Index, string Name, Guid ClassId, string[] Extensions, byte[]? Signature, uint SigOffset);

/// <summary>
/// 7z.dll 的动态加载与格式枚举（NativeAOT 兼容：全部用函数指针 + 源码生成 COM，不用 [ComImport]/反射）。
/// 每个实例持有一份自己的模块引用（NativeLibrary.Load 自带引用计数），Dispose 时释放。
/// </summary>
public sealed unsafe class SevenZipLibrary : IDisposable
{
    /// <summary>全局共享的 ComWrappers；ComObject 包装对象可强转为任意 [GeneratedComInterface] 接口（内部 QI）。</summary>
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    private readonly nint _module;
    private readonly delegate* unmanaged[Stdcall]<Guid*, Guid*, void**, int> _createObject;
    private readonly delegate* unmanaged[Stdcall]<uint*, int> _getNumberOfFormats;
    private readonly delegate* unmanaged[Stdcall]<uint, uint, PropVariant*, int> _getHandlerProperty2;
    private readonly List<FormatInfo> _formats;
    private bool _disposed;

    private SevenZipLibrary(string dllPath, nint module,
        delegate* unmanaged[Stdcall]<Guid*, Guid*, void**, int> createObject,
        delegate* unmanaged[Stdcall]<uint*, int> getNumberOfFormats,
        delegate* unmanaged[Stdcall]<uint, uint, PropVariant*, int> getHandlerProperty2)
    {
        DllPath = dllPath;
        _module = module;
        _createObject = createObject;
        _getNumberOfFormats = getNumberOfFormats;
        _getHandlerProperty2 = getHandlerProperty2;
        _formats = LoadFormats();
    }

    /// <summary>实际加载的 7z.dll 路径。</summary>
    public string DllPath { get; }

    /// <summary>7z.dll 支持的全部格式。</summary>
    public IReadOnlyList<FormatInfo> Formats => _formats;

    /// <summary>加载 7z.dll 并枚举格式。</summary>
    /// <param name="dllPath">null = 程序目录（AppContext.BaseDirectory）下的 7z.dll</param>
    public static SevenZipLibrary Load(string? dllPath = null)
    {
        string path = dllPath ?? Path.Combine(AppContext.BaseDirectory, "7z.dll");
        nint module = 0;
        try
        {
            module = NativeLibrary.Load(path);
            var createObject = (delegate* unmanaged[Stdcall]<Guid*, Guid*, void**, int>)NativeLibrary.GetExport(module, "CreateObject");
            var getNumberOfFormats = (delegate* unmanaged[Stdcall]<uint*, int>)NativeLibrary.GetExport(module, "GetNumberOfFormats");
            var getHandlerProperty2 = (delegate* unmanaged[Stdcall]<uint, uint, PropVariant*, int>)NativeLibrary.GetExport(module, "GetHandlerProperty2");
            return new SevenZipLibrary(path, module, createObject, getNumberOfFormats, getHandlerProperty2);
        }
        catch (Exception ex)
        {
            if (module != 0) NativeLibrary.Free(module);
            throw new JustZipException($"无法加载 7z.dll：{path}（{ex.Message}）", 0, ex);
        }
    }

    /// <summary>按格式名查找 handler（不区分大小写）；找不到返回 null。</summary>
    public FormatInfo? FindByName(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var f in _formats)
        {
            if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                return f;
        }
        return null;
    }

    /// <summary>按扩展名（不含点，忽略大小写）查找 handler；找不到返回 null。</summary>
    public FormatInfo? FindByExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension)) return null;
        string ext = extension.TrimStart('.');
        foreach (var f in _formats)
        {
            foreach (string e in f.Extensions)
            {
                if (string.Equals(e, ext, StringComparison.OrdinalIgnoreCase))
                    return f;
            }
        }
        return null;
    }

    /// <summary>用指定 CLSID 创建 IInArchive。</summary>
    /// <remarks>返回的包装对象支持强转为 ISetProperties / IInArchiveGetStream / IArchiveOpenSeq 等接口；用 <see cref="ReleaseComObject"/> 释放。</remarks>
    public IInArchive CreateInArchive(Guid classId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Guid clsid = classId;
        Guid iid = typeof(IInArchive).GUID;
        void* ptr = null;
        int hr = _createObject(&clsid, &iid, &ptr);
        if (hr != 0 || ptr == null)
            throw new JustZipException($"7z.dll CreateObject 失败（0x{hr:X8}）", hr);

        // ComWrappers 内部已 AddRef，这里释放我们自己那一份引用。
        try
        {
            object obj = ComWrappers.GetOrCreateObjectForComInstance((nint)ptr, CreateObjectFlags.UniqueInstance);
            return (IInArchive)obj;
        }
        finally
        {
            Marshal.Release((nint)ptr);
        }
    }

    private static readonly Guid Rar4ClassId = new("23170F69-40C1-278A-1000-000110030000");
    private static readonly Guid Rar5ClassId = new("23170F69-40C1-278A-1000-000110CC0000");

    /// <summary>用指定 CLSID 创建 IOutArchive（严禁创建 RAR 输出器）。</summary>
    public IOutArchive CreateOutArchive(Guid classId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (classId == Rar4ClassId || classId == Rar5ClassId)
            throw new JustZipException("JustZip 不支持创建 RAR 压缩包");

        foreach (var f in _formats)
        {
            if (f.ClassId == classId &&
                (string.Equals(f.Name, "Rar", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(f.Name, "Rar5", StringComparison.OrdinalIgnoreCase)))
            {
                throw new JustZipException("JustZip 不支持创建 RAR 压缩包");
            }
        }

        Guid clsid = classId;
        Guid iid = typeof(IOutArchive).GUID;
        void* ptr = null;
        int hr = _createObject(&clsid, &iid, &ptr);
        if (hr != 0 || ptr == null)
            throw new JustZipException($"7z.dll CreateObject 失败（0x{hr:X8}）", hr);

        try
        {
            object obj = ComWrappers.GetOrCreateObjectForComInstance((nint)ptr, CreateObjectFlags.UniqueInstance);
            return (IOutArchive)obj;
        }
        finally
        {
            Marshal.Release((nint)ptr);
        }
    }

    /// <summary>释放 CreateInArchive 返回的包装对象（FinalRelease）。</summary>
    public static void ReleaseComObject(object comObject)
    {
        if (comObject is ComObject co)
            co.FinalRelease();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NativeLibrary.Free(_module);
    }

    private List<FormatInfo> LoadFormats()
    {
        uint count = 0;
        int hr = _getNumberOfFormats(&count);
        if (hr != 0)
            throw new JustZipException($"GetNumberOfFormats 失败（0x{hr:X8}）", hr);

        if (count > 4096) count = 4096; // 防御：异常数量
        var list = new List<FormatInfo>((int)count);
        for (uint i = 0; i < count; i++)
        {
            string name = ReadString(i, HandlerPropId.Name) ?? string.Empty;
            var info = new FormatInfo(
                (int)i,
                name,
                ReadClassId(i),
                ReadExtensions(i),
                ReadSignature(i),
                ReadSigOffset(i));
            list.Add(info);
        }
        return list;
    }

    private string? ReadString(uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (_getHandlerProperty2(index, propId, &pv) != 0)
                return null;
            return pv.AsString();
        }
        finally
        {
            pv.Clear();
        }
    }

    private string[] ReadExtensions(uint index)
    {
        string? raw = ReadString(index, HandlerPropId.Extension);
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        // 7-Zip 用空格分隔多个扩展名（个别版本用 ';'），统一拆开。
        string[] parts = raw.Split([' ', ';', ',', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(parts.Length);
        foreach (string p in parts)
        {
            string e = p.TrimStart('.');
            if (e.Length > 0)
                result.Add(e);
        }
        return result.ToArray();
    }

    private Guid ReadClassId(uint index)
    {
        PropVariant pv = default;
        try
        {
            if (_getHandlerProperty2(index, HandlerPropId.ClassId, &pv) != 0)
                return Guid.Empty;
            // ClassID 以 BSTR 承载 16 字节二进制（内存布局即 GUID）。
            byte[]? bytes = pv.AsBinaryBstr();
            return bytes is { Length: 16 } ? new Guid(bytes) : Guid.Empty;
        }
        finally
        {
            pv.Clear();
        }
    }

    private byte[]? ReadSignature(uint index)
    {
        PropVariant pv = default;
        try
        {
            if (_getHandlerProperty2(index, HandlerPropId.Signature, &pv) != 0)
                return null;
            byte[]? sig = pv.AsBinaryBstr();
            return sig is { Length: > 0 } ? sig : null;
        }
        finally
        {
            pv.Clear();
        }
    }

    private uint ReadSigOffset(uint index)
    {
        PropVariant pv = default;
        try
        {
            if (_getHandlerProperty2(index, HandlerPropId.SigOffset, &pv) != 0)
                return 0;
            return pv.AsUInt32() ?? 0;
        }
        finally
        {
            pv.Clear();
        }
    }
}
