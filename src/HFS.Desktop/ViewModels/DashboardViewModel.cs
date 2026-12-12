using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Core;
using HFS.Core.Dtos;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 首页：一眼看到"共享了什么、最近有什么、谁在动、有没有在传"。
    /// 只做汇总与展示，不承担文件操作。
    /// </summary>
    public partial class DashboardViewModel : ObservableObject
    {
        private readonly SessionIdentity _identity;
        private readonly Action<int> _navigate;
        private readonly List<(string Name, string? Hint)> _virtualFolders = new();
        private FileSystemService? _files;
        private AuditLogReader? _auditReader;
        private string? _auditDirectory;
        private string? _resolvedRoot;
        private int _refreshing;

        public DashboardViewModel(SessionIdentity identity, Action<int> navigate)
        {
            _identity = identity;
            _navigate = navigate;
        }

        public event Action<string>? LogRequested;

        /// <summary>共享路径卡片</summary>
        public ObservableCollection<SharedRootInfo> SharedRoots { get; } = new();

        /// <summary>最近改动的文件</summary>
        public ObservableCollection<FileRow> RecentFiles { get; } = new();

        /// <summary>最近操作（只取前 6 条，完整列表在日志页）</summary>
        public ObservableCollection<AuditRow> OverviewAudit { get; } = new();

        /// <summary>运行日志（客户端日志窗口，与服务端 audit 不同：这里记的是进程内发生的事）</summary>
        public ObservableCollection<string> Logs { get; } = new();

        [ObservableProperty]
        private string _statFilesText = "—";

        [ObservableProperty]
        private string _statSizeText = "—";

        [ObservableProperty]
        private string _statRootsText = "—";

        [ObservableProperty]
        private string _statAuditText = "—";

        [ObservableProperty]
        private string _overviewTransferText = "服务未启动";

        [ObservableProperty]
        private string _serverStateText = "未启动";

        [ObservableProperty]
        private string _serverUrlText = string.Empty;

        [ObservableProperty]
        private string _rootPathText = "—";

        [ObservableProperty]
        private bool _hasRecentFiles;

        [ObservableProperty]
        private bool _hasOverviewAudit;

        [ObservableProperty]
        private string _scanStatus = "尚未统计";

        public void Attach(ServerCatalog catalog, AuditLogReader auditReader, DesktopPreferences prefs)
        {
            _files = catalog.Files;
            _auditReader = auditReader;
            _auditDirectory = HfsPaths.Get("logs");
            _resolvedRoot = catalog.ResolvedRoot;

            _virtualFolders.Clear();
            _virtualFolders.AddRange(catalog.VirtualFolders);

            RootPathText = catalog.ResolvedRoot;
            _ = RefreshAsync();
        }

        public void OnIdentityChanged()
        {
            _ = RefreshAsync();
        }

        public void SetServiceState(bool running, string? displayUrl = null)
        {
            ServerStateText = running ? "运行中" : "已停止";
            if (!string.IsNullOrWhiteSpace(displayUrl)) ServerUrlText = displayUrl;
        }

        /// <summary>由传输页推送快照：首页不必再轮询同一个数据源</summary>
        public void NotifyTransfer(int active, int queued, double bytesPerSecond)
        {
            if (active == 0 && queued == 0)
            {
                OverviewTransferText = "当前没有传输任务";
                return;
            }

            OverviewTransferText = string.Format("在传 {0} · 排队 {1} · {2}/s",
                active, queued, FileRow.FormatSize((long)bytesPerSecond));
        }

        public void Log(string message)
        {
            var line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;

            // 日志窗口只保留最近 200 行：整晚运行会积累上万行，界面也没人翻到那么后面
            Dispatcher.UIThread.Post(() =>
            {
                Logs.Add(line);
                while (Logs.Count > 200) Logs.RemoveAt(0);
            });
        }

        [RelayCommand]
        private void ClearLogs() => Logs.Clear();

        [RelayCommand]
        private void GoFiles() => _navigate(1);

        [RelayCommand]
        private void GoTransfers() => _navigate(2);

        [RelayCommand]
        private void OpenRootFolder()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_resolvedRoot)) return;
                Process.Start(new ProcessStartInfo(_resolvedRoot) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                LogRequested?.Invoke("打开共享目录失败：" + e.Message);
            }
        }

        /// <summary>
        /// 汇总根目录第一层：共享根 + 每条额外共享路径。
        /// 不做全盘递归——首页每次切回来都扫一遍磁盘，大目录上会让界面卡死，
        /// "根下有什么"已经足够回答首页要回答的问题。
        /// </summary>
        [RelayCommand]
        public async Task RefreshAsync()
        {
            if (_files == null || Interlocked.Exchange(ref _refreshing, 1) == 1) return;

            try
            {
                var account = _identity.Account;
                var totalFiles = 0;
                var readableRoots = 0;
                long totalBytes = 0;
                var clock = Stopwatch.StartNew();

                SharedRoots.Clear();
                RecentFiles.Clear();
                var recent = new List<FileRow>();

                var roots = new List<(string Name, string Path, string? Physical)>
                {
                    ("共享根目录", "/", _resolvedRoot)
                };
                roots.AddRange(_virtualFolders
                    .Where(v => !string.IsNullOrWhiteSpace(v.Name))
                    .Select(v => (v.Name, "/" + v.Name, v.Hint)));

                foreach (var root in roots)
                {
                    var canRead = account?.CanBrowse(root.Path) ?? true;
                    if (!canRead)
                    {
                        SharedRoots.Add(new SharedRootInfo(root.Name, root.Path, root.Physical, false, 0, 0, 0,
                            "当前身份无权查看"));
                        continue;
                    }

                    try
                    {
                        var nodes = await _files
                            .ListAsync(root.Path, new ListOptions { PageSize = 500 }, CancellationToken.None)
                            .ConfigureAwait(true);

                        // 根本身就是文件（配置错误）或不可读：如实标出来，而不是显示 0 个文件
                        if (nodes == null)
                        {
                            SharedRoots.Add(new SharedRootInfo(root.Name, root.Path, root.Physical, true, 0, 0, 0,
                                "路径不存在或不可读"));
                            continue;
                        }

                        readableRoots++;

                        var visible = nodes.Children ?? (IReadOnlyList<NodeDto>)Array.Empty<NodeDto>();
                        if (account != null && !account.IsAdmin)
                            visible = visible.Where(n => account.CanSee(n.VirtualPath, n.IsFolder)).ToList();

                        var files = visible.Where(n => !n.IsFolder).ToList();
                        var folders = visible.Count(n => n.IsFolder);
                        var bytes = files.Sum(n => n.Size);

                        totalFiles += files.Count;
                        totalBytes += bytes;

                        SharedRoots.Add(new SharedRootInfo(
                            root.Name, root.Path, root.Physical, true, files.Count, folders, bytes, null));

                        recent.AddRange(files.Select(f => new FileRow(f, canWrite: false)));
                    }
                    catch (Exception e)
                    {
                        SharedRoots.Add(new SharedRootInfo(root.Name, root.Path, root.Physical, true, 0, 0, 0,
                            "读取失败：" + e.Message));
                    }
                }

                clock.Stop();
                StatFilesText = totalFiles.ToString("N0");
                StatSizeText = FileRow.FormatSize(totalBytes);
                StatRootsText = readableRoots + " / " + roots.Count;
                ScanStatus = string.Format("统计了 {0} 条共享路径的一级目录 · 用时 {1} ms",
                    roots.Count, clock.ElapsedMilliseconds);

                foreach (var file in recent.OrderByDescending(f => f.ModifiedText).Take(8))
                    RecentFiles.Add(file);

                HasRecentFiles = RecentFiles.Count > 0;

                await RefreshAuditAsync().ConfigureAwait(true);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        }

        /// <summary>首页的"操作动态"只取最近 6 条；完整列表在日志页</summary>
        public async Task RefreshAuditAsync()
        {
            if (_auditReader == null) return;

            var tail = await _auditReader
                .ReadRecentAsync(_auditDirectory, _identity.Account, 6)
                .ConfigureAwait(true);

            OverviewAudit.Clear();
            foreach (var row in tail.Rows) OverviewAudit.Add(row);
            HasOverviewAudit = OverviewAudit.Count > 0;
            StatAuditText = OverviewAudit.Count > 0 ? OverviewAudit.Count + " 条" : "—";
        }
    }
}
