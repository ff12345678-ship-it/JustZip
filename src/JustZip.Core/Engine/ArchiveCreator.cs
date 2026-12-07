// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using JustZip.Core.Interop;
using JustZip.Core.Streams;

namespace JustZip.Core.Engine;

/// <summary>
/// 创建压缩包入口：支持 ZIP / 7z / TAR / TAR.GZ / TAR.ZST，支持加密与分卷（永远不支持 RAR 压缩）。
/// </summary>
public static class ArchiveCreator
{
    /// <summary>按给定选项创建压缩包。</summary>
    /// <exception cref="OperationCanceledException">已取消</exception>
    /// <exception cref="JustZipException">输入无效、格式不支持或 7z.dll 返回错误</exception>
    public static CreateResult Create(
        CreateOptions options,
        IProgress<CreateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        ValidateOptions(options);

        string targetPath = ResolveOutputPath(options.OutputPath, options.Format, options.VolumeSizeBytes.HasValue, options.Overwrite);
        string? parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var entries = CollectEntries(options.SourcePaths, targetPath, options.FollowSymlinks, ct, out int filesAdded, out int dirsAdded, out long totalInputBytes);

        using var lib = SevenZipLibrary.Load(options.SevenZipDllPath);

        if (options.Format is CompressFormat.TarGz or CompressFormat.TarZst)
        {
            return CreateTwoStepTarCompressed(lib, options, targetPath, entries, filesAdded, dirsAdded, totalInputBytes, progress, ct);
        }

        string handlerName = options.Format switch
        {
            CompressFormat.Zip => "zip",
            CompressFormat.SevenZip => "7z",
            CompressFormat.Tar => "tar",
            _ => throw new JustZipException($"不支持的压缩格式：{options.Format}")
        };

        var props = BuildProperties(options, options.Format);
        return ExecuteSinglePass(lib, handlerName, targetPath, options.VolumeSizeBytes, options.Overwrite, entries, options.Password, props, filesAdded, dirsAdded, totalInputBytes, progress, ct);
    }

    /// <summary>返回格式对应的默认扩展名（含前导点，如 ".zip"、".tar.gz"）。</summary>
    public static string GetDefaultExtension(CompressFormat format) => format switch
    {
        CompressFormat.Zip => ".zip",
        CompressFormat.SevenZip => ".7z",
        CompressFormat.Tar => ".tar",
        CompressFormat.TarGz => ".tar.gz",
        CompressFormat.TarZst => ".tar.zst",
        _ => ".zip",
    };

    /// <summary>
    /// 根据源路径列表建议默认输出压缩包路径：
    /// 单选文件去掉最后扩展名；单选目录用目录名；多选用共同父目录名（根目录回退 "archive"）。
    /// </summary>
    public static string SuggestOutputPath(
        IReadOnlyList<string> sourcePaths,
        CompressFormat format,
        bool avoidCollision = true)
    {
        if (sourcePaths is null || sourcePaths.Count == 0)
            throw new ArgumentException("至少需要一个源路径。", nameof(sourcePaths));

        string first = Path.GetFullPath(sourcePaths[0]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string parent = Path.GetDirectoryName(first) ?? first;
        string baseName;

        if (sourcePaths.Count == 1)
        {
            string name = Path.GetFileName(first);
            if (Directory.Exists(first))
            {
                baseName = string.IsNullOrWhiteSpace(name) ? "archive" : name;
            }
            else
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                baseName = string.IsNullOrWhiteSpace(stem) ? (string.IsNullOrWhiteSpace(name) ? "archive" : name) : stem;
            }
        }
        else
        {
            string parentName = Path.GetFileName(parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            baseName = string.IsNullOrWhiteSpace(parentName) ? "archive" : parentName;
        }

        string ext = GetDefaultExtension(format);
        string candidate = Path.Combine(parent, baseName + ext);
        if (!avoidCollision)
            return candidate;

        int n = 2;
        while (File.Exists(candidate) || Directory.Exists(candidate) || File.Exists(candidate + ".001"))
        {
            candidate = Path.Combine(parent, $"{baseName} ({n}){ext}");
            n++;
        }
        return candidate;
    }

    private static void ValidateOptions(CreateOptions options)
    {
        if (options.SourcePaths is null || options.SourcePaths.Count == 0)
            throw new JustZipException("至少需要指定一个源文件或目录。");

        foreach (string p in options.SourcePaths)
        {
            if (string.IsNullOrWhiteSpace(p) || (!File.Exists(p) && !Directory.Exists(p)))
                throw new JustZipException($"源路径不存在：{p}");
        }

        if (string.IsNullOrWhiteSpace(options.OutputPath))
            throw new JustZipException("输出路径不能为空。");

        if (options.Level is < 0 or > 9)
            throw new JustZipException($"压缩级别必须在 0..9 之间，当前为：{options.Level}");

        if (options.VolumeSizeBytes.HasValue && options.VolumeSizeBytes.Value < 65536)
            throw new JustZipException("分卷大小不能小于 65536 字节（64 KB）。");

        if (options.Format is CompressFormat.Tar or CompressFormat.TarGz or CompressFormat.TarZst
            && !string.IsNullOrEmpty(options.Password))
        {
            throw new JustZipException($"格式 {options.Format} 不支持密码加密。");
        }
    }

    private static bool VolumeExists(string basePath)
    {
        if (File.Exists(basePath + ".001"))
            return true;

        string? dir = Path.GetDirectoryName(basePath);
        string name = Path.GetFileName(basePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return false;

        foreach (string file in Directory.EnumerateFiles(dir, name + ".*"))
        {
            string suffix = Path.GetFileName(file)[(name.Length + 1)..];
            if (suffix.Length >= 3 && suffix.All(char.IsAsciiDigit))
                return true;
        }
        return false;
    }

    private static string ResolveOutputPath(string outputPath, CompressFormat format, bool isMultiVolume, OverwriteMode overwrite)
    {
        string full = Path.GetFullPath(outputPath);
        bool exists = isMultiVolume
            ? VolumeExists(full)
            : (File.Exists(full) || Directory.Exists(full));

        if (!exists)
            return full;

        switch (overwrite)
        {
            case OverwriteMode.Overwrite:
                return full;
            case OverwriteMode.Skip:
                throw new JustZipException($"目标文件已存在：{full}");
            case OverwriteMode.Rename:
                string dir = Path.GetDirectoryName(full) ?? string.Empty;
                string fileName = Path.GetFileName(full);
                string knownExt = GetDefaultExtension(format);
                string stem;
                string ext;
                if (fileName.EndsWith(knownExt, StringComparison.OrdinalIgnoreCase))
                {
                    stem = fileName[..^knownExt.Length];
                    ext = fileName[^knownExt.Length..];
                }
                else
                {
                    stem = Path.GetFileNameWithoutExtension(fileName);
                    ext = Path.GetExtension(fileName);
                }

                int n = 2;
                string candidate;
                do
                {
                    candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
                    n++;
                }
                while (isMultiVolume
                    ? VolumeExists(candidate)
                    : (File.Exists(candidate) || Directory.Exists(candidate)));

                return candidate;
            default:
                return full;
        }
    }

    private static List<ArchiveInputEntry> CollectEntries(
        IReadOnlyList<string> sourcePaths,
        string targetOutputPath,
        bool followSymlinks,
        CancellationToken ct,
        out int filesAdded,
        out int dirsAdded,
        out long totalInputBytes)
    {
        var entries = new List<ArchiveInputEntry>();
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        filesAdded = 0;
        dirsAdded = 0;
        totalInputBytes = 0;

        foreach (string rawPath in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            string fullPath = NormalizePathPreservingRoot(Path.GetFullPath(rawPath));

            if (IsSameOrVolumePath(fullPath, targetOutputPath))
                continue;

            var attrs = File.GetAttributes(fullPath);
            if (!followSymlinks && (attrs & FileAttributes.ReparsePoint) != 0)
                continue;

            string rootName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(rootName))
                rootName = "root";

            if (!rootNames.Add(rootName))
                throw new JustZipException($"存在重名的顶层源项：{rootName}");

            if (Directory.Exists(fullPath))
            {
                var di = new DirectoryInfo(fullPath);
                entries.Add(new ArchiveInputEntry(
                    rootName,
                    null,
                    true,
                    0,
                    (uint)di.Attributes,
                    di.CreationTimeUtc,
                    di.LastAccessTimeUtc,
                    di.LastWriteTimeUtc));
                dirsAdded++;

                var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string realRoot = ResolveRealPath(fullPath, isDirectory: true);
                ancestors.Add(realRoot);

                CollectDirectoryRecursive(di, rootName, targetOutputPath, followSymlinks, ancestors, ct, entries, ref filesAdded, ref dirsAdded, ref totalInputBytes);
            }
            else if (File.Exists(fullPath))
            {
                var fi = new FileInfo(fullPath);
                entries.Add(new ArchiveInputEntry(
                    rootName,
                    fi.FullName,
                    false,
                    fi.Length,
                    (uint)fi.Attributes,
                    fi.CreationTimeUtc,
                    fi.LastAccessTimeUtc,
                    fi.LastWriteTimeUtc));
                filesAdded++;
                totalInputBytes += fi.Length;
            }
        }

        return entries;
    }

    private static string NormalizePathPreservingRoot(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
            return fullPath;
        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string ResolveRealPath(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo? target = isDirectory
                ? Directory.ResolveLinkTarget(path, returnFinalTarget: true)
                : File.ResolveLinkTarget(path, returnFinalTarget: true);
            return NormalizePathPreservingRoot(Path.GetFullPath(target?.FullName ?? path));
        }
        catch
        {
            return path;
        }
    }

    private static void CollectDirectoryRecursive(
        DirectoryInfo dir,
        string archivePrefix,
        string targetOutputPath,
        bool followSymlinks,
        HashSet<string> ancestorRealPaths,
        CancellationToken ct,
        List<ArchiveInputEntry> entries,
        ref int filesAdded,
        ref int dirsAdded,
        ref long totalInputBytes)
    {
        foreach (var subDir in dir.EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (!followSymlinks && (subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            string realSub = ResolveRealPath(subDir.FullName, isDirectory: true);
            if (!ancestorRealPaths.Add(realSub))
                continue; // 检测到符号链接循环，跳过

            try
            {
                string subArchivePath = $"{archivePrefix}\\{subDir.Name}";
                entries.Add(new ArchiveInputEntry(
                    subArchivePath,
                    null,
                    true,
                    0,
                    (uint)subDir.Attributes,
                    subDir.CreationTimeUtc,
                    subDir.LastAccessTimeUtc,
                    subDir.LastWriteTimeUtc));
                dirsAdded++;

                CollectDirectoryRecursive(subDir, subArchivePath, targetOutputPath, followSymlinks, ancestorRealPaths, ct, entries, ref filesAdded, ref dirsAdded, ref totalInputBytes);
            }
            finally
            {
                ancestorRealPaths.Remove(realSub);
            }
        }

        foreach (var file in dir.EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if (IsSameOrVolumePath(file.FullName, targetOutputPath))
                continue;
            if (!followSymlinks && (file.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            string fileArchivePath = $"{archivePrefix}\\{file.Name}";
            entries.Add(new ArchiveInputEntry(
                fileArchivePath,
                file.FullName,
                false,
                file.Length,
                (uint)file.Attributes,
                file.CreationTimeUtc,
                file.LastAccessTimeUtc,
                file.LastWriteTimeUtc));
            filesAdded++;
            totalInputBytes += file.Length;
        }
    }

    private static bool IsSameOrVolumePath(string path, string targetOutputPath)
    {
        if (string.Equals(path, targetOutputPath, StringComparison.OrdinalIgnoreCase))
            return true;

        if (path.StartsWith(targetOutputPath + ".", StringComparison.OrdinalIgnoreCase))
        {
            string suffix = path[(targetOutputPath.Length + 1)..];
            if (suffix.Length >= 3 && suffix.All(char.IsAsciiDigit))
                return true;
        }
        return false;
    }

    private static List<(string Name, object Value)> BuildProperties(CreateOptions options, CompressFormat format)
    {
        var props = new List<(string Name, object Value)>();
        switch (format)
        {
            case CompressFormat.Zip:
                props.Add(("x", (uint)options.Level));
                props.Add(("cu", true));
                props.Add(("mt", true));
                if (!string.IsNullOrEmpty(options.Password))
                {
                    string em = options.ZipEncryption == ZipEncryptionMethod.ZipCrypto ? "ZipCrypto" : "AES256";
                    props.Add(("em", em));
                }
                break;

            case CompressFormat.SevenZip:
                props.Add(("x", (uint)options.Level));
                props.Add(("s", options.Solid));
                props.Add(("mt", true));
                if (!string.IsNullOrEmpty(options.Password) && options.EncryptFileNames)
                    props.Add(("he", true));
                break;
        }
        return props;
    }

    private static unsafe void ApplyProperties(IOutArchive outArchive, List<(string Name, object Value)> props)
    {
        if (props.Count == 0 || outArchive is not ISetProperties setProps)
            return;

        int count = props.Count;
        nint* names = stackalloc nint[count];
        PropVariant* values = stackalloc PropVariant[count];
        int allocatedNames = 0;
        int allocatedValues = 0;

        try
        {
            for (int i = 0; i < count; i++)
            {
                names[i] = Marshal.StringToCoTaskMemUni(props[i].Name);
                allocatedNames++;

                values[i] = props[i].Value switch
                {
                    uint u => PropVariant.FromUInt32(u),
                    bool b => PropVariant.FromBool(b),
                    string s => PropVariant.FromString(s),
                    _ => throw new NotSupportedException($"不支持的属性值类型：{props[i].Value?.GetType().Name}")
                };
                allocatedValues++;
            }

            int hr = setProps.SetProperties(names, values, (uint)count);
            if (hr != HResult.S_OK)
                throw new JustZipException($"设置压缩属性失败（0x{hr:X8}）", hr);
        }
        finally
        {
            for (int i = 0; i < allocatedNames; i++)
                Marshal.FreeCoTaskMem(names[i]);
            for (int i = 0; i < allocatedValues; i++)
                values[i].Clear();
        }
    }

    private static CreateResult ExecuteSinglePass(
        SevenZipLibrary lib,
        string handlerName,
        string targetPath,
        long? volumeSizeBytes,
        OverwriteMode overwriteMode,
        IReadOnlyList<ArchiveInputEntry> entries,
        string? password,
        List<(string Name, object Value)> props,
        int filesAdded,
        int dirsAdded,
        long totalInputBytes,
        IProgress<CreateProgress>? progress,
        CancellationToken ct)
    {
        if (volumeSizeBytes.HasValue)
        {
            string tempBase = $"{targetPath}.justzip.tmp.{Guid.NewGuid():N}";
            using var mvStream = new MultiVolumeOutStream(tempBase, volumeSizeBytes.Value);
            try
            {
                RunOutArchive(lib, handlerName, mvStream, entries, password, props, progress, ct);
                long totalOut = mvStream.TotalLength;
                string[] tempVols = [.. mvStream.VolumePaths];
                mvStream.FlushAndClose();

                var finalPaths = new string[tempVols.Length];
                bool allowOverwrite = overwriteMode == OverwriteMode.Overwrite;
                for (int i = 0; i < tempVols.Length; i++)
                {
                    string finalVol = $"{targetPath}.{i + 1:D3}";
                    File.Move(tempVols[i], finalVol, overwrite: allowOverwrite);
                    finalPaths[i] = finalVol;
                }
                return new CreateResult(finalPaths, filesAdded, dirsAdded, (ulong)totalInputBytes, (ulong)totalOut);
            }
            catch
            {
                mvStream.DeleteAllVolumes();
                throw;
            }
        }
        else
        {
            string tempPath = $"{targetPath}.justzip.tmp.{Guid.NewGuid():N}";
            try
            {
                long totalOut;
                using (var fs = new FileOutArchiveStream(tempPath))
                {
                    RunOutArchive(lib, handlerName, fs, entries, password, props, progress, ct);
                    totalOut = fs.Length;
                }
                string finalPath = MoveWithOverwriteMode(tempPath, targetPath, overwriteMode);
                return new CreateResult([finalPath], filesAdded, dirsAdded, (ulong)totalInputBytes, (ulong)totalOut);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
    }

    private static CreateResult CreateTwoStepTarCompressed(
        SevenZipLibrary lib,
        CreateOptions options,
        string targetPath,
        IReadOnlyList<ArchiveInputEntry> entries,
        int filesAdded,
        int dirsAdded,
        long totalInputBytes,
        IProgress<CreateProgress>? progress,
        CancellationToken ct)
    {
        using var spill = new SpillToTempStream();
        using (var tarOut = new FileOutArchiveStream(spill, ownsStream: false))
        {
            RunOutArchive(lib, "tar", tarOut, entries, null, [], progress, ct);
        }

        spill.Position = 0;
        string tarEntryName = GetInnerTarEntryName(targetPath);
        DateTime now = DateTime.UtcNow;
        var singleEntry = new ArchiveInputEntry(
            tarEntryName,
            null,
            false,
            spill.Length,
            (uint)FileAttributes.Normal,
            now,
            now,
            now,
            VirtualStream: spill);

        string outerHandler = options.Format == CompressFormat.TarGz ? "gzip" : "zstd";
        int level = Math.Clamp(options.Level, 1, 9);
        var props = new List<(string Name, object Value)>
        {
            ("x", (uint)level)
        };

        return ExecuteSinglePass(lib, outerHandler, targetPath, options.VolumeSizeBytes, options.Overwrite, [singleEntry], null, props, filesAdded, dirsAdded, totalInputBytes, progress, ct);
    }

    private static string GetInnerTarEntryName(string targetPath)
    {
        string name = Path.GetFileName(targetPath);
        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            name = name[..^3];
        else if (name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        if (!name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            name += ".tar";
        return name;
    }

    private static void RunOutArchive(
        SevenZipLibrary lib,
        string handlerName,
        IOutStream outStream,
        IReadOnlyList<ArchiveInputEntry> entries,
        string? password,
        List<(string Name, object Value)> props,
        IProgress<CreateProgress>? progress,
        CancellationToken ct)
    {
        FormatInfo fmt = lib.FindByName(handlerName)
            ?? throw new JustZipException($"7z.dll 不支持格式：{handlerName}");

        IOutArchive outArchive = lib.CreateOutArchive(fmt.ClassId);
        try
        {
            ApplyProperties(outArchive, props);
            using var callback = new UpdateCallback(entries, password, progress, ct);
            int hr = outArchive.UpdateItems(outStream, (uint)entries.Count, callback);
            if (hr == HResult.E_ABORT || ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
            if (hr != HResult.S_OK)
                throw new JustZipException($"创建压缩包失败（0x{hr:X8}）", hr);
        }
        finally
        {
            SevenZipLibrary.ReleaseComObject(outArchive);
        }
    }

    private static string MoveWithOverwriteMode(string tempPath, string targetPath, OverwriteMode overwriteMode)
    {
        if (overwriteMode == OverwriteMode.Overwrite)
        {
            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }

        if (overwriteMode == OverwriteMode.Skip)
        {
            try
            {
                File.Move(tempPath, targetPath, overwrite: false);
                return targetPath;
            }
            catch (IOException ex)
            {
                throw new JustZipException($"目标文件已存在：{targetPath}", ex.HResult);
            }
        }

        // Rename 模式：若并发撞名，递增编号重试最多 100 次
        string candidate = targetPath;
        for (int attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                File.Move(tempPath, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (attempt < 99)
            {
                candidate = Extraction.ConflictResolver.GetUniquePath(targetPath);
            }
        }

        throw new JustZipException($"无法为目标文件生成唯一名称：{targetPath}");
    }
}
