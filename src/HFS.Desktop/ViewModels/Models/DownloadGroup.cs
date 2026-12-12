using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 下载清单里的一个分组：按所在目录聚合。
    /// 用户选的是散落在多个目录里的文件，平铺成一列看不出"这些是哪个盘上的"，
    /// 而按目录分组正好对上左侧的树。
    /// </summary>
    public sealed partial class DownloadGroup : ObservableObject
    {
        public DownloadGroup(string virtualPath)
        {
            VirtualPath = virtualPath;
        }

        public string VirtualPath { get; }

        public string DisplayPath => string.IsNullOrEmpty(VirtualPath) || VirtualPath == "/"
            ? "共享根目录"
            : VirtualPath;

        public ObservableCollection<DownloadItem> Items { get; } = new();

        /// <summary>移除整组。命令挂在组上，XAML 里避免祖先绑定。</summary>
        public IRelayCommand? RemoveCommand { get; set; }

        public string Summary
        {
            get
            {
                var files = Items.Count;
                var bytes = Items.Sum(i => i.Size);
                var done = Items.Count(i => i.State == LocalJobState.Done);
                var suffix = done > 0 ? " · 已完成 " + done : string.Empty;
                return files + " 个文件 · " + FileRow.FormatSize(bytes) + suffix;
            }
        }

        /// <summary>整组勾选/取消（只影响还没开始的）</summary>
        [ObservableProperty]
        private bool _isSelected = true;

        partial void OnIsSelectedChanged(bool value)
        {
            foreach (var item in Items)
            {
                if (item.State is LocalJobState.Pending or LocalJobState.Failed or LocalJobState.Canceled)
                    item.IsSelected = value;
            }
        }

        public void RefreshSummary() => OnPropertyChanged(nameof(Summary));
    }
}
