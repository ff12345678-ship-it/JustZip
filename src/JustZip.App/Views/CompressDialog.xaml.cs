// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Windows;
using JustZip.App.ViewModels;
using JustZip.Core;

namespace JustZip.App.Views;

public partial class CompressDialog : Window
{
    private readonly CompressDialogViewModel _viewModel;
    private bool _syncingPassword;

    public CreateOptions? ResultOptions { get; private set; }

    public CompressDialog(CompressDialogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CompressDialogViewModel.ShowPassword) && !_viewModel.ShowPassword)
            {
                _syncingPassword = true;
                try
                {
                    PwdBox.Password = _viewModel.Password;
                }
                finally
                {
                    _syncingPassword = false;
                }
            }
        };
    }

    private void OnPasswordBoxChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword)
            return;
        _viewModel.Password = PwdBox.Password;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.TryBuildOptions(out CreateOptions? options, out string? error))
        {
            MessageBox.Show(this, error ?? "压缩参数无效。", "JustZip", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultOptions = options;
        DialogResult = true;
    }
}
