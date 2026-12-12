using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using HFS.Desktop.ViewModels;

namespace HFS.Desktop.Views
{
    /// <summary>
    /// 文件页的少量交互必须写在代码里：树的选中、列表双击、拖拽上传、目录选择器——
    /// 这些是控件事件，不是可绑定的状态。
    /// </summary>
    public partial class FilesView : UserControl
    {
        public FilesView()
        {
            InitializeComponent();

            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragEnterEvent, OnDragOver);
            AddHandler(DragDrop.DragOverEvent, OnDragOver);
            AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            AddHandler(DragDrop.DropEvent, OnDrop);
        }

        private FilesViewModel? Vm => DataContext as FilesViewModel;

        private void OnFolderSelected(object? sender, SelectionChangedEventArgs e)
        {
            if (FolderTree.SelectedItem is not FolderNode node || node.IsPlaceholder) return;

            // 选中即展开：用户点目录是"想看里面"，不是"选中它备着"
            node.IsExpanded = true;
            Vm?.OpenFolder(node.VirtualPath);
        }

        private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
        {
            if (FileList.SelectedItem is FileRow { IsFolder: true } row) Vm?.OpenFolder(row.VirtualPath);
        }

        private async void OnPickDownloadFolder(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (Vm == null) return;
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider == null) return;

            var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择下载保存目录",
                AllowMultiple = false
            });

            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path)) Vm.Downloads.DownloadFolder = path;
        }

        /// <summary>点击"拖放提示条"等价于选择文件上传，拖拽之外的补充入口</summary>
        private async void OnPickUploadFiles(object? sender, PointerPressedEventArgs e)
        {
            if (Vm is not { CanTransfer: true, CanWriteHere: true }) return;
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider == null) return;

            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要上传的文件",
                AllowMultiple = true
            });

            var paths = files
                .Select(item => item.TryGetLocalPath())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!)
                .ToList();

            if (paths.Count > 0) await Vm.UploadLocalFilesAsync(paths);
        }

        // ------------------------------------------------------------ 拖拽上传

        /// <summary>只有当前身份可写、当前目录可写、且拖的确实是文件时才接受</summary>
        private bool CanAccept(DragEventArgs e)
            => Vm is { CanTransfer: true, CanWriteHere: true } && e.DataTransfer.Contains(DataFormat.File);

        private void OnDragOver(object? sender, DragEventArgs e)
        {
            var accept = CanAccept(e);
            e.DragEffects = accept ? DragDropEffects.Copy : DragDropEffects.None;
            if (Vm != null) Vm.IsDragOver = accept;
            e.Handled = true;
        }

        private void OnDragLeave(object? sender, DragEventArgs e)
        {
            if (Vm != null) Vm.IsDragOver = false;
        }

        private async void OnDrop(object? sender, DragEventArgs e)
        {
            if (Vm == null) return;

            Vm.IsDragOver = false;
            if (!CanAccept(e)) return;

            var paths = e.DataTransfer.TryGetFiles()
                ?.Select(item => item.TryGetLocalPath())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!)
                .ToList();

            if (paths is { Count: > 0 }) await Vm.UploadLocalFilesAsync(paths);
        }
    }
}
