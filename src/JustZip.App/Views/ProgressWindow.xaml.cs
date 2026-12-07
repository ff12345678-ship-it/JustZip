// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Windows;
using JustZip.App.ViewModels;

namespace JustZip.App.Views;

public partial class ProgressWindow : Window
{
    private readonly ProgressViewModel _viewModel;

    public bool AllowClose { get; set; }

    public ProgressWindow(ProgressViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            // 点击右上角关闭按钮等同于点击“取消”，等待后台线程安全退出后再关闭窗口
            e.Cancel = true;
            if (_viewModel.CancelCommand.CanExecute(null))
                _viewModel.CancelCommand.Execute(null);
            return;
        }
        base.OnClosing(e);
    }
}
