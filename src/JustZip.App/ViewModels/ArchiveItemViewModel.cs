// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Windows.Media;
using JustZip.App.Models;
using JustZip.App.Services;

namespace JustZip.App.ViewModels;

/// <summary>虚拟化 ListView 中的单行条目视图模型。</summary>
public sealed class ArchiveItemViewModel
{
    private ImageSource? _icon;
    private bool _iconLoaded;

    public ArchiveItemViewModel(ArchiveTreeNode node)
    {
        Node = node;
    }

    public ArchiveTreeNode Node { get; }

    public string Name => Node.Name;
    public bool IsDirectory => Node.IsDirectory;
    public ulong Size => Node.Size;
    public ulong PackedSizeValue => Node.PackedSize ?? 0;
    public DateTime? LastWriteTimeLocal => Node.LastWriteTimeLocal;
    public bool IsEncrypted => Node.IsEncrypted;

    public string SizeText => IsDirectory ? string.Empty : FormatHelper.FormatSize(Size);

    public string PackedSizeText => IsDirectory || Node.PackedSize is null
        ? string.Empty
        : FormatHelper.FormatSize(Node.PackedSize.Value);

    public string ModifiedTimeText => LastWriteTimeLocal is { } dt
        ? dt.ToString("yyyy-MM-dd HH:mm")
        : string.Empty;

    public string EncryptedText => IsEncrypted ? "🔒" : string.Empty;

    /// <summary>按需获取并缓存系统文件/文件夹小图标（零磁盘 I/O）。</summary>
    public ImageSource? Icon
    {
        get
        {
            if (!_iconLoaded)
            {
                _icon = ShellIconService.GetIcon(Name, IsDirectory);
                _iconLoaded = true;
            }
            return _icon;
        }
    }
}
