using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HFS.Desktop.ViewModels
{
    /// <summary>本机传输（上传/下载）的状态</summary>
    public enum LocalJobState
    {
        Pending,
        Running,
        Done,
        Failed,
        Canceled
    }

    /// <summary>
    /// 下载清单里的一项。同时也是"本机任务"的进度载体——
    /// 下载时不再另建一行，否则"清单里这项"和"传输页那行"会各说各话。
    /// </summary>
    public sealed partial class DownloadItem : ObservableObject
    {
        public DownloadItem(string virtualPath, string name, long size)
        {
            VirtualPath = virtualPath;
            Name = name;
            Size = size;
            SizeText = FileRow.FormatSize(size);
        }

        public string VirtualPath { get; }
        public string Name { get; }
        public long Size { get; }
        public string SizeText { get; }

        /// <summary>从清单中移除。命令挂在项上，XAML 里避免祖先绑定。</summary>
        public IRelayCommand? RemoveCommand { get; set; }

        /// <summary>本地保存路径（下载成功后填，供"打开所在文件夹"用）</summary>
        [ObservableProperty]
        private string? _localPath;

        [ObservableProperty]
        private bool _isSelected = true;

        [ObservableProperty]
        private LocalJobState _state = LocalJobState.Pending;

        [ObservableProperty]
        private double _progress;

        [ObservableProperty]
        private string _progressText = "待下载";

        [ObservableProperty]
        private string _speedText = string.Empty;

        [ObservableProperty]
        private string _stateText = "待下载";

        public bool IsActive => State == LocalJobState.Running;

        public void MarkRunning()
        {
            State = LocalJobState.Running;
            StateText = "下载中";
            ProgressText = "0%";
        }

        public void Update(long done, double bytesPerSecond)
        {
            var percent = Size > 0 ? Math.Min(100, done * 100.0 / Size) : 0;
            Progress = percent;
            ProgressText = percent.ToString("0") + "%";
            SpeedText = bytesPerSecond > 0 ? FileRow.FormatSize((long)bytesPerSecond) + "/s" : string.Empty;
            StateText = "下载中";
        }

        public void MarkDone(string localPath, double seconds)
        {
            State = LocalJobState.Done;
            Progress = 100;
            ProgressText = "100%";
            SpeedText = string.Empty;
            StateText = seconds > 0.1 ? "已完成 " + seconds.ToString("0.0") + " 秒" : "已完成";
            LocalPath = localPath;
        }

        public void MarkFailed(string reason)
        {
            State = LocalJobState.Failed;
            StateText = reason;
            SpeedText = string.Empty;
        }

        public void MarkCanceled()
        {
            State = LocalJobState.Canceled;
            StateText = "已取消";
            SpeedText = string.Empty;
        }

        public void Reset()
        {
            State = LocalJobState.Pending;
            StateText = "待下载";
            ProgressText = "待下载";
            Progress = 0;
            SpeedText = string.Empty;
        }
    }
}
