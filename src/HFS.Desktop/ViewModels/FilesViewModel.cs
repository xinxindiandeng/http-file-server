using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Bootstrapper.Security;
using HFS.Core;
using HFS.Core.Dtos;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 文件页：共享路径树 + 目录清单 + 本机上传。
    /// 下载清单拆到 <see cref="DownloadsViewModel"/>——浏览和下载的生命周期不同。
    /// </summary>
    public partial class FilesViewModel : ObservableObject
    {
        private readonly SessionIdentity _identity;
        private FileBrowser? _browser;
        private AccountStore? _accounts;
        private int _folderLoading;
        private DesktopPreferences _prefs = new();
        private string? _resolvedRoot;
        private readonly List<(string Name, string? Hint)> _virtualFolders = new();

        public FilesViewModel(SessionIdentity identity, Func<string?> baseUrl, Func<bool> isRunning)
        {
            _identity = identity;

            Downloads = new DownloadsViewModel(identity, baseUrl, isRunning);
            Downloads.Log += message => Log?.Invoke(message);
            Downloads.QueueChanged += RefreshQueueFlags;

            Uploads = new UploadsViewModel(identity, baseUrl, isRunning, () => Downloads.IssueAdminToken());
            Uploads.Log += message => Log?.Invoke(message);
        }

        public DownloadsViewModel Downloads { get; }

        /// <summary>本机上传队列（独立 VM，文件页只决定"传到哪"）</summary>
        public UploadsViewModel Uploads { get; }

        public event Action<string>? Log;

        // ---------------------------------------------------------------- 绑定状态

        /// <summary>共享路径树根：共享根 + 每条额外共享路径</summary>
        public ObservableCollection<FolderNode> FileRoots { get; } = new();

        /// <summary>当前目录的面包屑</summary>
        public ObservableCollection<PathSegment> Breadcrumbs { get; } = new();

        /// <summary>当前目录的内容</summary>
        public ObservableCollection<FileRow> CurrentItems { get; } = new();

        [ObservableProperty]
        private string _currentPath = "/";

        [ObservableProperty]
        private string _currentFolderTitle = "共享根目录";

        [ObservableProperty]
        private string _folderStatus = "选择左侧目录查看文件";

        [ObservableProperty]
        private bool _isFolderLoading;

        [ObservableProperty]
        private bool _hasCurrentItems;

        [ObservableProperty]
        private string _selectionText = "未勾选文件";

        /// <summary>当前目录是否可写（决定"拖文件进来上传"是否生效）</summary>
        [ObservableProperty]
        private bool _canWriteHere;

        /// <summary>当前身份能不能操作文件（预览其他身份时是只读的）</summary>
        [ObservableProperty]
        private bool _canTransfer;

        /// <summary>拖动文件到窗口上方时显示"松开即可上传"遮罩</summary>
        [ObservableProperty]
        private bool _isDragOver;

        // ---------------------------------------------------------------- 初始化

        /// <summary>挂上服务后准备文件页：取浏览服务、读偏好、建树</summary>
        public void Attach(ServerCatalog catalog, DesktopPreferences prefs)
        {
            _browser = new FileBrowser(catalog.Files, _identity);
            _accounts = catalog.Accounts;
            _prefs = prefs;
            _resolvedRoot = catalog.ResolvedRoot;

            _virtualFolders.Clear();
            _virtualFolders.AddRange(catalog.VirtualFolders);

            Downloads.Attach(catalog, prefs);
            BuildFileTree();
        }

        public void OnIdentityChanged()
        {
            CanTransfer = _identity.CanTransfer;
            BuildFileTree();
        }

        /// <summary>
        /// 重建共享路径树。根 = 共享根 + 每条额外共享路径；
        /// 额外路径正是"不同路径设置的下载文件"——它们在 URL 里就是根下的一级目录。
        /// </summary>
        private void BuildFileTree()
        {
            if (_browser == null) return;

            var previous = CurrentPath;
            FileRoots.Clear();

            var identity = _identity.Account;
            var canBrowseRoot = identity?.CanBrowse("/") ?? true;

            FileRoots.Add(new FolderNode(
                "共享根目录", "/", canBrowseRoot, ListFolderAsync,
                node => OpenFolder(node.VirtualPath),
                hint: _resolvedRoot));

            foreach (var folder in _virtualFolders)
            {
                var path = "/" + folder.Name;
                FileRoots.Add(new FolderNode(
                    folder.Name, path, identity?.CanBrowse(path) ?? true, ListFolderAsync,
                    node => OpenFolder(node.VirtualPath),
                    hint: string.IsNullOrWhiteSpace(folder.Hint) ? "额外共享路径" : folder.Hint));
            }

            // 重建树会丢掉"当前在哪个目录"，但用户看到的是"树刷新了一下，
            // 右边的列表跳回根了"——所以尽量回到原位置
            if (previous != "/" && FileRoots.Any(r => previous == r.VirtualPath || previous.StartsWith(r.VirtualPath + "/")))
            {
                _ = LoadFolderAsync(previous);
            }
            else if (FileRoots.Count > 1 && canBrowseRoot)
            {
                _ = LoadFolderAsync("/");
            }
            else
            {
                // 根不可读时自动落到第一个可读的共享路径上，而不是留一个空白页
                var firstReadable = FileRoots.FirstOrDefault(r => r.CanRead);
                if (firstReadable != null) _ = LoadFolderAsync(firstReadable.VirtualPath);
                else
                {
                    CurrentItems.Clear();
                    HasCurrentItems = false;
                    FolderStatus = "当前身份没有任何可读的共享路径。";
                }
            }
        }

        // ---------------------------------------------------------------- 列目录

        private async Task<IReadOnlyList<NodeDto>> ListFolderAsync(string path, CancellationToken cancellationToken)
            => _browser == null
                ? Array.Empty<NodeDto>()
                : await _browser.ListAsync(path, cancellationToken).ConfigureAwait(true);

        /// <summary>打开一个目录（树节点点击、列表双击、面包屑都会走这里）</summary>
        public void OpenFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            _ = LoadFolderAsync(path);
        }

        private async Task LoadFolderAsync(string path)
        {
            if (_browser == null) return;

            // 快速连点目录时，慢的那次请求可能后返回，把新的覆盖掉。
            // 用序号判定"我是不是最后一次点击"，不是就直接丢弃结果。
            var ticket = Interlocked.Increment(ref _folderLoading);

            IsFolderLoading = true;
            CurrentPath = path;
            UpdateBreadcrumbs(path);
            CurrentFolderTitle = DescribePath(path);
            FolderStatus = "正在读取…";

            try
            {
                var items = await ListFolderAsync(path, CancellationToken.None);
                if (ticket != Volatile.Read(ref _folderLoading)) return;

                var identity = _identity.Account;
                var canWrite = identity != null && identity.AccessFor(path).HasFlag(Access.Write);

                CurrentItems.Clear();
                foreach (var node in items.OrderByDescending(n => n.IsFolder)
                             .ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var row = new FileRow(node, canWrite);
                    row.InQueue = Downloads.Contains(node.VirtualPath);
                    row.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(FileRow.IsSelected)) UpdateSelectionText();
                    };
                    CurrentItems.Add(row);
                }

                HasCurrentItems = CurrentItems.Count > 0;
                CanWriteHere = canWrite && CanTransfer;
                FolderStatus = CurrentItems.Count == 0
                    ? "这个目录是空的。"
                    : CurrentItems.Count(i => i.IsFolder) + " 个文件夹 · "
                      + CurrentItems.Count(i => !i.IsFolder) + " 个文件";
                UpdateSelectionText();
            }
            catch (Exception e)
            {
                if (ticket != Volatile.Read(ref _folderLoading)) return;
                CurrentItems.Clear();
                HasCurrentItems = false;
                FolderStatus = "读取失败：" + e.Message;
            }
            finally
            {
                if (ticket == Volatile.Read(ref _folderLoading)) IsFolderLoading = false;
            }
        }

        private void UpdateBreadcrumbs(string path)
        {
            Breadcrumbs.Clear();
            Breadcrumbs.Add(new PathSegment("共享", "/", OpenFolder));

            if (path == "/" || string.IsNullOrEmpty(path)) return;

            var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var accumulated = string.Empty;
            foreach (var part in parts)
            {
                accumulated += "/" + part;
                Breadcrumbs.Add(new PathSegment(part, accumulated, OpenFolder));
            }
        }

        private string DescribePath(string path)
        {
            if (path == "/" || string.IsNullOrEmpty(path)) return "共享根目录";
            var name = path.Trim('/');
            var mount = _virtualFolders.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
            return mount.Name != null ? name + "（额外共享路径）" : name;
        }

        private void UpdateSelectionText()
        {
            var selected = CurrentItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
            {
                SelectionText = "未勾选文件";
                return;
            }

            var bytes = selected.Where(i => !i.IsFolder).Sum(i => i.Size);
            var files = selected.Count(i => !i.IsFolder);
            SelectionText = files == selected.Count
                ? string.Format("已勾选 {0} 个文件 · {1}", files, FileRow.FormatSize(bytes))
                : string.Format("已勾选 {0} 项（其中 {1} 个文件 · {2}）",
                    selected.Count, files, FileRow.FormatSize(bytes));
        }

        private void RefreshQueueFlags()
        {
            foreach (var row in CurrentItems) row.InQueue = Downloads.Contains(row.VirtualPath);
        }

        // ---------------------------------------------------------------- 命令

        [RelayCommand]
        private void GoUp()
        {
            if (CurrentPath == "/" || string.IsNullOrEmpty(CurrentPath)) return;
            var slash = CurrentPath.TrimEnd('/').LastIndexOf('/');
            OpenFolder(slash <= 0 ? "/" : CurrentPath[..slash]);
        }

        [RelayCommand]
        private Task RefreshFolder() => LoadFolderAsync(CurrentPath);

        [RelayCommand]
        private void NavigateBreadcrumb(PathSegment? segment)
        {
            if (segment != null) OpenFolder(segment.Path);
        }

        [RelayCommand]
        private void AddSelectionToQueue()
        {
            var selected = CurrentItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
            {
                Downloads.DownloadStatus = "先在上面的列表里勾选文件。";
                return;
            }

            var folders = selected.Count(i => i.IsFolder);
            var files = selected.Where(i => !i.IsFolder)
                .Select(i => (i.VirtualPath, i.Name, i.Size))
                .ToList();

            Downloads.Add(files, folders);

            // 勾选手动清掉：留在原地会让人以为"还没加进去"，从而重复加
            foreach (var row in selected) row.IsSelected = false;
        }

        // ---------------------------------------------------------------- 上传（拖拽）

        /// <summary>
        /// 把本机文件上传到当前目录。<paramref name="targetFolder"/> 为 null 时用当前浏览路径。
        /// 目录不递归：拖一整个盘进来会瞬间产生上万条任务，而这不该是"一个拖放"的后果。
        /// </summary>
        public async Task UploadLocalFilesAsync(IEnumerable<string> localPaths, string? targetFolder = null)
        {
            if (!CanTransfer)
            {
                FolderStatus = "当前是预览身份，不能上传。";
                return;
            }

            var folder = targetFolder ?? CurrentPath;
            if (targetFolder == null && !CanWriteHere)
            {
                FolderStatus = "当前目录不可写，换个目录再拖。";
                return;
            }

            var files = new List<string>();
            var skippedFolders = 0;

            foreach (var path in localPaths)
            {
                if (Directory.Exists(path)) { skippedFolders++; continue; }
                if (File.Exists(path)) files.Add(path);
            }

            if (files.Count == 0)
            {
                FolderStatus = skippedFolders > 0
                    ? "拖进来的是文件夹，暂不支持整个目录上传（可以进入目录后多选文件）。"
                    : "没有可上传的文件。";
                return;
            }

            FolderStatus = string.Format("正在上传 {0} 个文件到 {1}…", files.Count, folder);

            var report = await Uploads.RunAsync(files, folder).ConfigureAwait(true);
            if (report.Error != null)
            {
                FolderStatus = report.Error;
                return;
            }

            FolderStatus = string.Format("上传结束：成功 {0} 个{1}。", report.Ok,
                report.Failed > 0 ? "，失败 " + report.Failed + " 个（见日志）" : "")
                + (skippedFolders > 0 ? " 已跳过 " + skippedFolders + " 个文件夹。" : "");

            await LoadFolderAsync(folder).ConfigureAwait(true);
        }
    }
}
