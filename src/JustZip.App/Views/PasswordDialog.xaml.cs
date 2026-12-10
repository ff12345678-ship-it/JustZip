// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Windows;

namespace JustZip.App.Views;

public partial class PasswordDialog : Window
{
    public string Password => ShowPasswordCheck.IsChecked == true
        ? PlainTextBox.Text
        : PwdBox.Password;

    public bool RememberPassword => RememberPasswordCheck.IsChecked == true;

    public PasswordDialog(string archiveFileName)
    {
        InitializeComponent();
        PromptText.Text = $"压缩包“{archiveFileName}”已加密，请输入解压密码：";
        Loaded += (_, _) =>
        {
            // 从右键快速解压交接过来时本进程没有前台权限，临时置顶一下确保密码框不会被盖住
            Topmost = true;
            Activate();
            Topmost = false;
            PwdBox.Focus();
        };
    }

    private void OnShowPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ShowPasswordCheck.IsChecked == true)
        {
            PlainTextBox.Text = PwdBox.Password;
            PwdBox.Visibility = Visibility.Collapsed;
            PlainTextBox.Visibility = Visibility.Visible;
            PlainTextBox.Focus();
            PlainTextBox.CaretIndex = PlainTextBox.Text.Length;
        }
        else
        {
            PwdBox.Password = PlainTextBox.Text;
            PlainTextBox.Visibility = Visibility.Collapsed;
            PwdBox.Visibility = Visibility.Visible;
            PwdBox.Focus();
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
