using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Core.Transfers;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// "传输"页的一行。
    /// <para>
    /// 与参考实现（demo 的 TransferModel）的差别：这里不做双向绑定以外的职责——
    /// 状态、速度、进度的格式化全部由服务端的真实字节数算出，界面不自己猜
    /// "传了大概多少"。进度条尤其不能猜：猜出来的进度条走得再顺，
    /// 也和实际传输无关。
    /// </para>
    /// </summary>
    public partial class TransferRow : ObservableObject
    {
        public TransferRow(TransferEntry entry)
        {
            Id = entry.Id;
            Update(entry);
        }

        public string Id { get; }

        /// <summary>
        /// 取消这一条。命令挂在行上而不是主视图模型上：XAML 里就不用为了
        /// "取到外层 DataContext"写一长串 RelativeSource/AncestorType，
        /// 那种绑定写错时是静默失效的（点了没反应，也不报错）。
        /// </summary>
        public IRelayCommand? CancelCommand { get; set; }

        [ObservableProperty]
        private string _user = string.Empty;

        [ObservableProperty]
        private string _fileName = string.Empty;

        [ObservableProperty]
        private string _path = string.Empty;

        [ObservableProperty]
        private string _sizeText = "—";

        [ObservableProperty]
        private string _speedText = "—";

        [ObservableProperty]
        private string _progressText = "—";

        /// <summary>0–100，直接绑 ProgressBar</summary>
        [ObservableProperty]
        private double _progress;

        [ObservableProperty]
        private string _etaText = "—";

        /// <summary>
        /// 行尾那一格：还在传就显示"剩 12 秒"，结束了就显示状态。
        /// <para>
        /// 单开一格而不并排两个 TextBlock：并排要么多占宽度，要么得靠
        /// 两个可见性开关互斥——那种互斥一旦写反，出现的就是
        /// "已完成"和"剩 8 秒"同时挂在一行上。
        /// </para>
        /// </summary>
        [ObservableProperty]
        private string _tailText = "—";

        [ObservableProperty]
        private string _stateText = "传输中";

        /// <summary>大小未知时不显示百分比（否则会一直停在 0%）</summary>
        public bool HasSize { get; private set; }

        public void Update(TransferEntry entry)
        {
            User = entry.User;
            Path = entry.Path;
            FileName = FileNameOf(entry.Path);

            HasSize = entry.Size > 0;

            if (HasSize)
            {
                Progress = Math.Clamp(entry.Sent * 100.0 / entry.Size, 0, 100);
                ProgressText = Progress.ToString("0.0") + "%";
                SizeText = FormatBytes(entry.Sent) + " / " + FormatBytes(entry.Size);
            }
            else
            {
                Progress = 0;
                ProgressText = "—";
                SizeText = FormatBytes(entry.Sent);
            }

            SpeedText = entry.BytesPerSecond > 1 ? FormatBytes(entry.BytesPerSecond) + "/s" : "—";

            if (HasSize && entry.BytesPerSecond > 1)
            {
                var remain = (entry.Size - entry.Sent) / entry.BytesPerSecond;
                EtaText = remain > 0 ? FormatDuration(remain) : "—";
            }
            else
            {
                EtaText = "—";
            }

            StateText = entry.State switch
            {
                "completed" => "已完成",
                "canceled" => "已取消",
                "failed" => "失败",
                _ => "传输中",
            };

            TailText = StateText != "传输中"
                ? StateText
                : EtaText == "—" ? "—" : "剩 " + EtaText;
        }

        internal static string FileNameOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            var index = path.LastIndexOf('/');
            return index >= 0 && index < path.Length - 1 ? path[(index + 1)..] : path;
        }

        internal static string FormatBytes(double bytes)
        {
            if (bytes < 1024) return bytes.ToString("0") + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024).ToString("0.0") + " KB";
            if (bytes < 1024d * 1024 * 1024) return (bytes / 1024 / 1024).ToString("0.0") + " MB";
            return (bytes / 1024 / 1024 / 1024).ToString("0.00") + " GB";
        }

        internal static string FormatDuration(double seconds)
        {
            if (seconds < 1) return "不足 1 秒";
            if (seconds < 60) return ((int)seconds) + " 秒";
            if (seconds < 3600) return ((int)(seconds / 60)) + " 分 " + ((int)(seconds % 60)) + " 秒";
            return ((int)(seconds / 3600)) + " 时 " + ((int)((seconds % 3600) / 60)) + " 分";
        }
    }

    /// <summary>排队中的一行：只有"谁、要下什么、等了多久"三件事。</summary>
    public partial class QueuedRow : ObservableObject
    {
        public QueuedRow(QueuedTransfer entry)
        {
            User = entry.User;
            Path = entry.Path;
            FileName = TransferRow.FileNameOf(entry.Path);
            WaitText = "等 " + TransferRow.FormatDuration(entry.WaitedMs / 1000.0);
            SizeText = entry.Size > 0 ? TransferRow.FormatBytes(entry.Size) : "—";
        }

        [ObservableProperty]
        private string _user = string.Empty;

        [ObservableProperty]
        private string _fileName = string.Empty;

        [ObservableProperty]
        private string _path = string.Empty;

        [ObservableProperty]
        private string _waitText = string.Empty;

        [ObservableProperty]
        private string _sizeText = string.Empty;
    }
}
