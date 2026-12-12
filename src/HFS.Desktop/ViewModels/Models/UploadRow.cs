using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 本机正在跑的上传任务。上传没有"清单"这一步（拖进来就开始），
    /// 所以不塞进 <see cref="DownloadItem"/>，单独的轻量行更直接。
    /// </summary>
    public sealed partial class UploadRow : ObservableObject
    {
        private readonly Action<UploadRow>? _cancel;

        public UploadRow(string name, string targetPath, long size, Action<UploadRow>? cancel = null)
        {
            Name = name;
            TargetPath = targetPath;
            Size = size;
            SizeText = FileRow.FormatSize(size);
            _cancel = cancel;
            CancelCommand = new RelayCommand(() => _cancel?.Invoke(this));
        }

        public string Name { get; }
        public string TargetPath { get; }
        public long Size { get; }
        public string SizeText { get; }

        [ObservableProperty]
        private double _progress;

        [ObservableProperty]
        private string _progressText = "准备中";

        [ObservableProperty]
        private string _speedText = string.Empty;

        [ObservableProperty]
        private string _stateText = "排队";

        [ObservableProperty]
        private bool _isActive = true;

        public IRelayCommand CancelCommand { get; }

        public void Update(long done, double bytesPerSecond)
        {
            var percent = Size > 0 ? Math.Min(100, done * 100.0 / Size) : 0;
            Progress = percent;
            ProgressText = percent.ToString("0") + "%";
            SpeedText = bytesPerSecond > 0 ? FileRow.FormatSize((long)bytesPerSecond) + "/s" : string.Empty;
            StateText = "上传中";
        }

        public void MarkDone()
        {
            IsActive = false;
            Progress = 100;
            ProgressText = "100%";
            SpeedText = string.Empty;
            StateText = "已完成";
        }

        public void MarkFailed(string reason)
        {
            IsActive = false;
            StateText = reason;
            SpeedText = string.Empty;
        }
    }
}
