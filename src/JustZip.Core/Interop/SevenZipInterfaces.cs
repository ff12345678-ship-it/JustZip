// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

// 7-Zip 的 COM 风格接口（与 7-Zip 源码 CPP/7zip/IStream.h、IProgress.h、Archive/IArchive.h、IPassword.h 对齐）。
// 规则：
//  * vtable 顺序必须与锁定版本的头文件完全一致，不可调整方法顺序。
//  * 所有方法 [PreserveSig] 返回 HRESULT，由调用方自行判断；我们实现的回调绝不能抛异常穿越边界。
//  * IID 格式：{23170F69-40C1-278A-0000-000yy0xx0000}，yy=组号，xx=接口号。
//  * 使用 .NET 8+ 源码生成 COM（ComWrappers），兼容 NativeAOT，无需注册 COM。
namespace JustZip.Core.Interop;

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000000050000")]
public unsafe partial interface IProgress
{
    [PreserveSig] int SetTotal(ulong total);
    [PreserveSig] int SetCompleted(ulong* completeValue);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000300010000")]
public unsafe partial interface ISequentialInStream
{
    [PreserveSig] int Read(byte* data, uint size, uint* processedSize);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000300020000")]
public unsafe partial interface ISequentialOutStream
{
    [PreserveSig] int Write(byte* data, uint size, uint* processedSize);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000300030000")]
public unsafe partial interface IInStream : ISequentialInStream
{
    /// <param name="seekOrigin">0=SEEK_SET 1=SEEK_CUR 2=SEEK_END</param>
    [PreserveSig] int Seek(long offset, uint seekOrigin, ulong* newPosition);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000300040000")]
public unsafe partial interface IOutStream : ISequentialOutStream
{
    /// <param name="seekOrigin">0=SEEK_SET 1=SEEK_CUR 2=SEEK_END</param>
    [PreserveSig] int Seek(long offset, uint seekOrigin, ulong* newPosition);
    [PreserveSig] int SetSize(ulong newSize);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000300060000")]
public unsafe partial interface IStreamGetSize
{
    [PreserveSig] int GetSize(ulong* size);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600100000")]
public unsafe partial interface IArchiveOpenCallback
{
    [PreserveSig] int SetTotal(ulong* files, ulong* bytes);
    [PreserveSig] int SetCompleted(ulong* files, ulong* bytes);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600200000")]
public unsafe partial interface IArchiveExtractCallback : IProgress
{
    /// <param name="askExtractMode">见 <see cref="AskMode"/></param>
    [PreserveSig] int GetStream(uint index, out ISequentialOutStream? outStream, int askExtractMode);
    [PreserveSig] int PrepareOperation(int askExtractMode);
    /// <param name="opRes">见 <see cref="OperationResult"/></param>
    [PreserveSig] int SetOperationResult(int opRes);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600300000")]
public unsafe partial interface IArchiveOpenVolumeCallback
{
    [PreserveSig] int GetProperty(uint propId, PropVariant* value);
    /// <returns>S_OK；卷不存在返回 S_FALSE 且 inStream=null</returns>
    [PreserveSig] int GetStream([MarshalAs(UnmanagedType.LPWStr)] string name, out IInStream? inStream);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600400000")]
public unsafe partial interface IInArchiveGetStream
{
    [PreserveSig] int GetStream(uint index, out ISequentialInStream? stream);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000500100000")]
public unsafe partial interface ICryptoGetTextPassword
{
    /// <param name="password">输出 BSTR，用 Marshal.StringToBSTR 分配，所有权交给 7z.dll</param>
    [PreserveSig] int CryptoGetTextPassword(nint* password);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000500110000")]
public unsafe partial interface ICryptoGetTextPassword2
{
    /// <param name="passwordIsDefined">0=不加密，非 0=加密</param>
    /// <param name="password">仅 passwordIsDefined!=0 时用 Marshal.StringToBSTR 分配并交出所有权</param>
    [PreserveSig] int CryptoGetTextPassword2(int* passwordIsDefined, nint* password);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600030000")]
public unsafe partial interface ISetProperties
{
    /// <param name="names">wchar_t* 数组</param>
    [PreserveSig] int SetProperties(nint* names, PropVariant* values, uint numProps);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600600000")]
public unsafe partial interface IInArchive
{
    [PreserveSig] int Open(IInStream stream, ulong* maxCheckStartPosition, IArchiveOpenCallback? openCallback);
    [PreserveSig] int Close();
    [PreserveSig] int GetNumberOfItems(uint* numItems);
    [PreserveSig] int GetProperty(uint index, uint propId, PropVariant* value);
    /// <param name="indices">null + numItems=0xFFFFFFFF 表示全部</param>
    /// <param name="testMode">0=解压 1=测试</param>
    [PreserveSig] int Extract(uint* indices, uint numItems, int testMode, IArchiveExtractCallback extractCallback);
    [PreserveSig] int GetArchiveProperty(uint propId, PropVariant* value);
    [PreserveSig] int GetNumberOfProperties(uint* numProps);
    [PreserveSig] int GetPropertyInfo(uint index, nint* name, uint* propId, ushort* varType);
    [PreserveSig] int GetNumberOfArchiveProperties(uint* numProps);
    [PreserveSig] int GetArchivePropertyInfo(uint index, nint* name, uint* propId, ushort* varType);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600610000")]
public unsafe partial interface IArchiveOpenSeq
{
    [PreserveSig] int OpenSeq(ISequentialInStream stream);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600800000")]
public unsafe partial interface IArchiveUpdateCallback : IProgress
{
    [PreserveSig] int GetUpdateItemInfo(uint index, int* newData, int* newProperties, uint* indexInArchive);
    [PreserveSig] int GetProperty(uint index, uint propId, PropVariant* value);
    [PreserveSig] int GetStream(uint index, out ISequentialInStream? inStream);
    [PreserveSig] int SetOperationResult(int operationResult);
}

[GeneratedComInterface, Guid("23170F69-40C1-278A-0000-000600A00000")]
public unsafe partial interface IOutArchive
{
    [PreserveSig] int UpdateItems(ISequentialOutStream outStream, uint numItems, IArchiveUpdateCallback updateCallback);
    /// <param name="type">0=Windows FILETIME, 1=Unix, 2=DOS</param>
    [PreserveSig] int GetFileTimeType(uint* type);
}

public static class UpdateOperationResult
{
    public const int OK = 0, Error = 1;
}

public static class AskMode
{
    public const int Extract = 0, Test = 1, Skip = 2, ReadExternal = 3;
}

public static class OperationResult
{
    public const int OK = 0, UnsupportedMethod = 1, DataError = 2, CrcError = 3, Unavailable = 4,
        UnexpectedEnd = 5, DataAfterEnd = 6, IsNotArc = 7, HeadersError = 8, WrongPassword = 9;
}

/// <summary>条目属性 ID（kpid*，见 7-Zip PropID.h）。</summary>
public static class PropId
{
    public const uint Path = 3, Name = 4, Extension = 5, IsDir = 6, Size = 7, PackSize = 8, Attrib = 9,
        CTime = 10, ATime = 11, MTime = 12, Solid = 13, Encrypted = 15, Crc = 19, Method = 22,
        Offset = 36, PhySize = 44, PosixAttrib = 53, SymLink = 54, Error = 55,
        CodePage = 83, HardLink = 90; // 83/90 已对照 7-Zip 26.06 PropID.h 枚举顺序核实
    // 其他 ID 用到时对照锁定版本的 PropID.h 再添加，不要凭记忆填写。
}

/// <summary>格式（handler）属性 ID（NArchive::NHandlerPropID）。</summary>
public static class HandlerPropId
{
    public const uint Name = 0, ClassId = 1, Extension = 2, AddExtension = 3, Update = 4, KeepName = 5,
        Signature = 6, MultiSignature = 7, SigOffset = 8, AltStreams = 9, NtSecure = 10, Flags = 11, TimeFlags = 12;
}

public static class HResult
{
    public const int S_OK = 0, S_FALSE = 1;
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_ABORT = unchecked((int)0x80004004);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
}
