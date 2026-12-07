// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using JustZip.App.Models;
using JustZip.App.ViewModels;

namespace JustZip.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private Point _dragStartPoint;
    private bool _isPotentialDragOut;
    private bool _isDraggingOut;
    private double _lastPreviewWidth = 300;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyPreviewColumnState();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsPreviewPaneOpen))
            ApplyPreviewColumnState();
    }

    private void ApplyPreviewColumnState()
    {
        if (_viewModel.IsPreviewPaneOpen)
        {
            PreviewColumn.MinWidth = 240;
            PreviewColumn.MaxWidth = 680;
            PreviewColumn.Width = new GridLength(Math.Clamp(_lastPreviewWidth, 240, 680));
        }
        else
        {
            if (PreviewColumn.ActualWidth >= 240)
                _lastPreviewWidth = PreviewColumn.ActualWidth;
            PreviewColumn.MinWidth = 0;
            PreviewColumn.Width = new GridLength(0);
        }
    }

    /// <summary>“名称”列占满其余固定列之后的宽度，避免预览面板打开时出现横向滚动条。</summary>
    private void OnListViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || ArchiveListView.View is not GridView grid)
            return;

        double others = grid.Columns.Where(c => c != NameColumn).Sum(c => c.Width);
        const double reserved = 32; // 垂直滚动条与行内边距
        NameColumn.Width = Math.Max(180, e.NewSize.Width - others - reserved);
    }

    private void OnListViewSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = new List<ArchiveItemViewModel>();
        foreach (object? obj in ArchiveListView.SelectedItems)
        {
            if (obj is ArchiveItemViewModel vm)
                selected.Add(vm);
        }
        _viewModel.OnSelectionChanged(selected);
    }

    private void OnPreviewPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_viewModel.IsPreviewPaneOpen || e.NewSize.Width <= 0)
            return;

        if (e.NewSize.Width >= 240)
            _lastPreviewWidth = e.NewSize.Width;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int pixelWidth = (int)Math.Ceiling(Math.Max(e.NewSize.Width - 40, 200) * dpi.DpiScaleX);
        int pixelHeight = (int)Math.Ceiling(Math.Max(e.NewSize.Height - 90, 200) * dpi.DpiScaleY);
        _viewModel.PreviewPanePixelWidth = Math.Clamp(pixelWidth, 320, 2048);
        _viewModel.PreviewPanePixelHeight = Math.Clamp(pixelHeight, 320, 2048);
    }

    private void OnColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader header && header.Tag is string tag)
        {
            if (Enum.TryParse<SortColumn>(tag, out var col))
                _viewModel.SortBy(col);
        }
    }

    private void OnListViewDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) is { DataContext: ArchiveItemViewModel item })
        {
            _viewModel.ActivateItem(item);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_viewModel.OpenFileCommand.CanExecute(null))
                _viewModel.OpenFileCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.SystemKey == Key.P && Keyboard.Modifiers == ModifierKeys.Alt && _viewModel.HasArchive)
        {
            _viewModel.TogglePreviewPaneCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Back && _viewModel.HasArchive && _viewModel.CanGoUp)
        {
            if (e.OriginalSource is not TextBox)
            {
                _viewModel.GoUpCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Enter && ArchiveListView.IsKeyboardFocusWithin && ArchiveListView.SelectedItem is ArchiveItemViewModel item)
        {
            _viewModel.ActivateItem(item);
            e.Handled = true;
        }
    }

    private void OnContextOpenClick(object sender, RoutedEventArgs e)
    {
        if (ArchiveListView.SelectedItem is ArchiveItemViewModel item)
            _viewModel.ActivateItem(item);
    }

    private void OnContextExtractSelectedClick(object sender, RoutedEventArgs e)
    {
        var nodes = GetSelectedNodes();
        if (nodes.Count > 0)
            _viewModel.ExtractSelectedItems(nodes);
    }

    // ---- 拖入处理 ----

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (_isDraggingOut)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            bool shift = (e.KeyStates & DragDropKeyStates.ShiftKey) != 0 ||
                         Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            _viewModel.IsDragOver = true;
            _viewModel.DragOverHint = shift ? "松开以智能解压到原目录" : "松开以打开压缩包";
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        _viewModel.IsDragOver = false;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        _viewModel.IsDragOver = false;
        if (_isDraggingOut)
            return;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            bool shift = (e.KeyStates & DragDropKeyStates.ShiftKey) != 0 ||
                         Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            _ = _viewModel.HandleDroppedFilesAsync(files, shift);
            e.Handled = true;
        }
    }

    // ---- 拖出处理 ----

    private void OnListViewPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(ArchiveListView);
        _isPotentialDragOut = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) is not null;
    }

    private void OnListViewPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPotentialDragOut || _isDraggingOut || e.LeftButton != MouseButtonState.Pressed)
            return;

        Point current = e.GetPosition(ArchiveListView);
        Vector diff = _dragStartPoint - current;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _isPotentialDragOut = false;
        List<ArchiveTreeNode> selectedNodes = GetSelectedNodes();
        if (selectedNodes.Count == 0)
            return;

        _isDraggingOut = true;
        try
        {
            string[]? extractedPaths = _viewModel.PrepareDragOutFiles(selectedNodes);
            if (extractedPaths is { Length: > 0 })
            {
                var data = new DataObject(DataFormats.FileDrop, extractedPaths);
                DragDrop.DoDragDrop(ArchiveListView, data, DragDropEffects.Copy);
            }
        }
        finally
        {
            _isDraggingOut = false;
        }
    }

    private List<ArchiveTreeNode> GetSelectedNodes()
    {
        var list = new List<ArchiveTreeNode>();
        foreach (object? obj in ArchiveListView.SelectedItems)
        {
            if (obj is ArchiveItemViewModel vm)
                list.Add(vm.Node);
        }
        return list;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
