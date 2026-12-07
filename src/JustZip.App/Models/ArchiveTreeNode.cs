// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;

namespace JustZip.App.Models;

/// <summary>由扁平 ArchiveEntry 构建的内存目录树节点。</summary>
public sealed class ArchiveTreeNode
{
    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public ArchiveEntry? Entry { get; set; }
    public ArchiveTreeNode? Parent { get; }
    public List<ArchiveTreeNode> Children { get; } = new();

    private Dictionary<string, ArchiveTreeNode>? _childMap;

    public ArchiveTreeNode(string name, string fullPath, bool isDirectory, ArchiveTreeNode? parent, ArchiveEntry? entry = null)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        Parent = parent;
        Entry = entry;
    }

    public ulong Size => Entry?.Size ?? 0;
    public ulong? PackedSize => Entry?.PackedSize;
    public DateTime? LastWriteTimeLocal => Entry?.LastWriteTimeUtc?.ToLocalTime();
    public bool IsEncrypted => Entry?.IsEncrypted ?? false;

    /// <summary>返回用于 ExtractOptions.StripPathPrefix 的目录前缀（根目录返回 null）。</summary>
    public string? GetStripPrefix()
    {
        if (Parent is null || string.IsNullOrEmpty(FullPath))
            return null;
        return FullPath.EndsWith('/') ? FullPath : FullPath + "/";
    }

    /// <summary>收集当前节点及其所有后代对应的 ArchiveEntry.Index。</summary>
    public void CollectEntryIndices(HashSet<uint> target)
    {
        if (Entry is not null)
            target.Add(Entry.Index);

        foreach (ArchiveTreeNode child in Children)
            child.CollectEntryIndices(target);
    }

    /// <summary>查找指定相对路径（如 "a/b"）对应的目录节点，找不到则返回 null。</summary>
    public ArchiveTreeNode? FindDirectory(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return this;

        string[] parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        ArchiveTreeNode current = this;
        foreach (string part in parts)
        {
            if (current._childMap is null || !current._childMap.TryGetValue(part, out ArchiveTreeNode? next) || !next.IsDirectory)
                return null;
            current = next;
        }
        return current;
    }

    /// <summary>根据扁平条目列表构建目录树。</summary>
    public static ArchiveTreeNode BuildTree(IReadOnlyList<ArchiveEntry> entries)
    {
        var root = new ArchiveTreeNode("根目录", string.Empty, true, null);

        foreach (ArchiveEntry entry in entries)
        {
            string normalized = entry.Path.Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(normalized))
                continue;

            string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            ArchiveTreeNode current = root;
            for (int i = 0; i < parts.Length; i++)
            {
                bool isLast = i == parts.Length - 1;
                bool isDir = !isLast || entry.IsDirectory;
                string segment = parts[i];
                string fullPath = string.IsNullOrEmpty(current.FullPath)
                    ? segment
                    : $"{current.FullPath}/{segment}";

                current._childMap ??= new Dictionary<string, ArchiveTreeNode>(StringComparer.OrdinalIgnoreCase);

                if (isDir)
                {
                    if (!current._childMap.TryGetValue(segment, out ArchiveTreeNode? dirNode))
                    {
                        dirNode = new ArchiveTreeNode(segment, fullPath, true, current, isLast ? entry : null);
                        current._childMap[segment] = dirNode;
                        current.Children.Add(dirNode);
                    }
                    else if (isLast && dirNode.Entry is null)
                    {
                        dirNode.Entry = entry;
                    }
                    current = dirNode;
                }
                else
                {
                    var fileNode = new ArchiveTreeNode(segment, fullPath, false, current, entry);
                    current.Children.Add(fileNode);
                }
            }
        }

        return root;
    }
}
