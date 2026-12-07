// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Windows;
using JustZip.App.ViewModels;

namespace JustZip.App.Views;

public partial class ExtractDialog : Window
{
    private readonly ExtractDialogViewModel _viewModel;

    public ExtractDialog(ExtractDialogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.ValidateAndSaveHistory(out string? error))
        {
            MessageBox.Show(this, error, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
