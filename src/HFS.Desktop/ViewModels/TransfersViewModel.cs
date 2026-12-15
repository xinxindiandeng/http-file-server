using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Core.Transfers;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 传输页：只读服务端调度器快照，不参与下载调度本身。
    /// 轮询一秒一次——比界面数字刷新更快没有意义，快照本身要遍历活跃表。
    /// </summary>
    public partial class TransfersViewModel : ObservableObject
    {
        private DownloadScheduler? _downloads;
        private DispatcherTimer? _timer;
        private bool _serviceRunning;

        public ObservableCollection<TransferRow> Transfers { get; } = new();
        public ObservableCollection<QueuedRow> Queue { get; } = new();

        /// <summary>摘要变化时通知首页（避免首页再轮询一遍同一个快照）</summary>
        public event Action<int, int, double>? SnapshotChanged;

        public event Action<string>? Log;

        [ObservableProperty]
        private string _transferSummary = "服务未启动";

        [ObservableProperty]
        private string _transferLimitText = string.Empty;

        [ObservableProperty]
        private string _transferCountersText = string.Empty;

        [ObservableProperty]
        private bool _hasTransfers;

        [ObservableProperty]
        private bool _hasQueue;

        public void Attach(DownloadScheduler? downloads)
        {
            _downloads = downloads;

            if (_timer == null)
            {
                _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _timer.Tick += (_, _) => Refresh();
            }

            // 服务重启会再次 Attach：上一次停机把计时器停了，这里必须重新起步
            _timer.Start();
            Refresh();
        }

        public void SetRunning(bool running)
        {
            _serviceRunning = running;

            // 服务停了就没有新快照可读，别让计时器每秒空转一次（笔记本上是白耗电）
            if (running) _timer?.Start();
            else _timer?.Stop();

            Refresh();
        }

        /// <summary>服务停止时清掉残影，否则用户会以为"还有人在下载"</summary>
        public void Clear()
        {
            Transfers.Clear();
            Queue.Clear();
            HasTransfers = false;
            HasQueue = false;
            TransferSummary = "服务未启动";
            SnapshotChanged?.Invoke(0, 0, 0);
        }

        [RelayCommand]
        private void Refresh()
        {
            if (_downloads == null)
            {
                TransferSummary = _serviceRunning ? "正在初始化…" : "服务未启动";
                HasTransfers = false;
                HasQueue = false;
                return;
            }

            var snapshot = _downloads.Snapshot();

            // 增量更新而不是整表重建：重建会让"取消"按钮的点击目标在刷新瞬间失效——
            // 用户点了没反应，因为列表已经换成一批新对象了
            var alive = new HashSet<string>();
            foreach (var entry in snapshot.Active)
            {
                alive.Add(entry.Id);
                var row = Transfers.FirstOrDefault(r => r.Id == entry.Id);
                if (row != null)
                {
                    row.Update(entry);
                    continue;
                }

                var created = new TransferRow(entry);
                created.CancelCommand = new RelayCommand(() => CancelTransfer(created));
                Transfers.Add(created);
            }

            for (var i = Transfers.Count - 1; i >= 0; i--)
            {
                if (!alive.Contains(Transfers[i].Id)) Transfers.RemoveAt(i);
            }

            // 排队列表没有身份可言（还没开始传），整表替换更简单
            Queue.Clear();
            foreach (var waiting in snapshot.Waiting) Queue.Add(new QueuedRow(waiting));

            HasTransfers = Transfers.Count > 0;
            HasQueue = Queue.Count > 0;

            TransferSummary = string.Format("在传 {0} · 排队 {1} · 合计 {2}/s",
                snapshot.ActiveCount, snapshot.QueuedCount,
                TransferRow.FormatBytes(snapshot.TotalBytesPerSecond));

            TransferLimitText = string.Format("并发上限 {0} · 每用户 {1} · 排队上限 {2} · 排队超时 {3}",
                LimitOf(snapshot.MaxConcurrent), LimitOf(snapshot.MaxPerUser),
                LimitOf(snapshot.MaxQueued),
                snapshot.QueueTimeoutSeconds > 0 ? snapshot.QueueTimeoutSeconds + " 秒" : "不限");

            TransferCountersText = string.Format("累计：完成 {0} · 取消 {1} · 失败 {2} · 拒绝 {3} · 超时 {4}",
                snapshot.Completed, snapshot.Canceled, snapshot.Failed, snapshot.Rejected, snapshot.TimedOut);

            SnapshotChanged?.Invoke(snapshot.ActiveCount, snapshot.QueuedCount, snapshot.TotalBytesPerSecond);
        }

        private void CancelTransfer(TransferRow row)
        {
            if (_downloads == null) return;
            if (_downloads.TryCancel(row.Id)) Log?.Invoke("已取消下载：" + row.Path);
            Refresh();
        }

        private static string LimitOf(int value) => value > 0 ? value.ToString() : "不限";
    }
}
