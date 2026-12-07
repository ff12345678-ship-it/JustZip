// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;

namespace JustZip.Core.Interop;

/// <summary>Windows PROPVARIANT（x64/ARM64 下 24 字节）。只处理 7z.dll 实际会返回的类型。</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
public unsafe struct PropVariant
{
    [FieldOffset(0)] public ushort VarType;
    [FieldOffset(8)] public long Int64Value;
    [FieldOffset(8)] public ulong UInt64Value;
    [FieldOffset(8)] public uint UInt32Value;
    [FieldOffset(8)] public int Int32Value;
    [FieldOffset(8)] public short BoolValue;   // VARIANT_BOOL: -1 = true
    [FieldOffset(8)] public nint PointerValue; // BSTR 等

    public const ushort VT_EMPTY = 0, VT_I2 = 2, VT_I4 = 3, VT_BSTR = 8, VT_BOOL = 11,
        VT_UI1 = 17, VT_UI2 = 18, VT_UI4 = 19, VT_I8 = 20, VT_UI8 = 21, VT_FILETIME = 64;

    public readonly bool IsEmpty => VarType == VT_EMPTY;

    public readonly string? AsString() =>
        VarType == VT_BSTR && PointerValue != 0 ? Marshal.PtrToStringBSTR(PointerValue) : null;

    /// <summary>7z.dll 用 BSTR 承载二进制（如格式 ClassID、签名），按字节长度读取。</summary>
    public readonly byte[]? AsBinaryBstr()
    {
        if (VarType != VT_BSTR || PointerValue == 0) return null;
        int len = *(int*)(PointerValue - 4); // BSTR 前缀：字节长度
        var bytes = new byte[len];
        Marshal.Copy(PointerValue, bytes, 0, len);
        return bytes;
    }

    public readonly bool AsBool() => VarType == VT_BOOL && BoolValue != 0;

    public readonly ulong? AsUInt64() => VarType switch
    {
        VT_UI1 => (byte)UInt32Value,
        VT_UI2 => (ushort)UInt32Value,
        VT_UI4 => UInt32Value,
        VT_UI8 => UInt64Value,
        VT_I4 => (ulong)Int32Value,
        VT_I8 => (ulong)Int64Value,
        _ => null,
    };

    public readonly uint? AsUInt32() => AsUInt64() is { } v ? (uint)v : null;

    public readonly DateTime? AsFileTime() =>
        VarType == VT_FILETIME && Int64Value > 0 ? DateTime.FromFileTimeUtc(Int64Value) : null;

    public static PropVariant FromUInt32(uint v) => new() { VarType = VT_UI4, UInt32Value = v };
    public static PropVariant FromUInt64(ulong v) => new() { VarType = VT_UI8, UInt64Value = v };
    public static PropVariant FromBool(bool v) => new() { VarType = VT_BOOL, BoolValue = (short)(v ? -1 : 0) };
    public static PropVariant FromFileTime(DateTime utc) => new()
    {
        VarType = VT_FILETIME,
        Int64Value = utc.Kind == DateTimeKind.Utc ? utc.ToFileTimeUtc() : utc.ToUniversalTime().ToFileTimeUtc(),
    };

    /// <summary>写入回调输出参数（如 IArchiveOpenVolumeCallback.GetProperty）用。</summary>
    public static PropVariant FromString(string s) => new() { VarType = VT_BSTR, PointerValue = Marshal.StringToBSTR(s) };

    public void Clear()
    {
        fixed (PropVariant* p = &this) NativeMethods.PropVariantClear(p);
    }
}

internal static unsafe partial class NativeMethods
{
    [LibraryImport("ole32.dll")]
    internal static partial int PropVariantClear(PropVariant* pvar);
}
