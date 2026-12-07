// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO;
using System.Windows;
using JustZip.App.Services;
using JustZip.Core;

namespace JustZip.App.Views;

public partial class OverwriteDialog : Window
{
    public OverwriteDecision Decision { get; private set; } = OverwriteDecision.Cancel;
    public bool ApplyToAll => ApplyAllCheck.IsChecked == true;

    public OverwriteDialog(string targetPath)
    {
        InitializeComponent();

        // 末尾带分隔符：一个文件挡住了要解压的文件夹，不能覆盖
        if (Path.EndsInDirectorySeparator(targetPath))
        {
            targetPath = Path.TrimEndingDirectorySeparator(targetPath);
            HeaderText.Text = "有一个同名文件挡住了要解压的文件夹：";
            OverwriteButton.Visibility = Visibility.Collapsed;
        }
        FilePathText.Text = targetPath;

        try
        {
            if (File.Exists(targetPath))
            {
                var info = new FileInfo(targetPath);
                FileInfoText.Text = $"现有文件：{FormatHelper.FormatSize((ulong)Math.Max(0, info.Length))} · 修改时间：{info.LastWriteTime:yyyy-MM-dd HH:mm}";
            }
            else
            {
                FileInfoText.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            FileInfoText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnOverwriteClick(object sender, RoutedEventArgs e)
    {
        Decision = OverwriteDecision.Overwrite;
        Close();
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        Decision = OverwriteDecision.Skip;
        Close();
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        Decision = OverwriteDecision.Rename;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Decision = OverwriteDecision.Cancel;
        Close();
    }
}
