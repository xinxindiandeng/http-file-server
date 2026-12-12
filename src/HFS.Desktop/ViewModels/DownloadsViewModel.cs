using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Bootstrapper.Security;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 下载清单与下载执行。文件页负责"选哪些"，这里负责"排队、下载到哪、进度如何"。
    /// 拆开是因为两件事的生命周期不同：清单跟着浏览走，下载任务跨目录存在。
    /// </summary>
    public partial class DownloadsViewModel : ObservableObject
    {
        private readonly ClientTransfer _transfer = new();
        private readonly SessionIdentity _identity;
        private readonly Func<string?> _baseUrl;
        private readonly Func<bool> _isRunning;
        private AccountStore? _accounts;
        private JwtTokenService? _tokens;
        private DesktopPreferences _prefs = new();
        private CancellationTokenSource? _downloadCts;

        public DownloadsViewModel(SessionIdentity identity, Func<string?> baseUrl, Func<bool> isRunning)
        {
            _identity = identity;
            _baseUrl = baseUrl;
            _isRunning = isRunning;

            DownloadFolder = string.IsNullOrWhiteSpace(DesktopPreferences.Load().DownloadFolder)
                ? Path.Combine(DefaultDownloadBase(), "HFS 下载")
                : DesktopPreferences.Load().DownloadFolder;
        }

        /// <summary>下载清单（按目录分组，形成一棵"要下载哪些路径下的文件"的树）</summary>
        public ObservableCollection<DownloadGroup> DownloadGroups { get; } = new();

        /// <summary>清单变化时通知文件页刷新"已在清单"标记</summary>
        public event Action? QueueChanged;

        public event Action<string>? Log;

        [ObservableProperty]
        private string _downloadFolder = string.Empty;

        [ObservableProperty]
        private bool _isDownloading;

        [ObservableProperty]
        private string _downloadStatus = "勾选文件后加入清单，再选择保存目录开始下载。";

        [ObservableProperty]
        private bool _hasDownloads;

        [ObservableProperty]
        private string _queueSummary = "清单是空的";

        public void Attach(ServerCatalog catalog, DesktopPreferences prefs)
        {
            _accounts = catalog.Accounts;
            _tokens = catalog.Tokens;
            _prefs = prefs;

            if (!string.IsNullOrWhiteSpace(prefs.DownloadFolder)) DownloadFolder = prefs.DownloadFolder;
        }

        public bool Contains(string virtualPath)
            => DownloadGroups.SelectMany(g => g.Items)
                .Any(i => string.Equals(i.VirtualPath, virtualPath, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// 把勾选的文件加入清单。文件夹不自动展开——那会在服务端炸出几千次列举。
        /// 返回给用户的一句结果说明。
        /// </summary>
        public string Add(IEnumerable<(string VirtualPath, string Name, long Size)> files, int folderCount)
        {
            var added = 0;
            var duplicated = 0;

            foreach (var file in files)
            {
                var group = EnsureGroup(Path.GetDirectoryName(file.VirtualPath)?.Replace('\\', '/') ?? "/");
                if (group.Items.Any(i => i.VirtualPath == file.VirtualPath))
                {
                    duplicated++;
                    continue;
                }

                var item = new DownloadItem(file.VirtualPath, file.Name, file.Size);
                item.RemoveCommand = new RelayCommand(() => RemoveItem(item));
                group.Items.Add(item);
                group.RefreshSummary();
                added++;
            }

            UpdateQueueSummary();
            QueueChanged?.Invoke();

            DownloadStatus = (added > 0 ? "已加入 " + added + " 个文件" : "没有新增文件")
                             + (duplicated > 0 ? "，" + duplicated + " 个已在清单里" : "")
                             + (folderCount > 0 ? "；文件夹请进入后再选（不自动递归）" : "");
            return DownloadStatus;
        }

        private DownloadGroup EnsureGroup(string virtualPath)
        {
            var normalized = string.IsNullOrWhiteSpace(virtualPath) ? "/" : virtualPath.Replace('\\', '/');
            var group = DownloadGroups.FirstOrDefault(g =>
                string.Equals(g.VirtualPath, normalized, StringComparison.OrdinalIgnoreCase));
            if (group != null) return group;

            group = new DownloadGroup(normalized) { RemoveCommand = new RelayCommand(() => RemoveGroup(group)) };
            DownloadGroups.Add(group);
            return group;
        }

        private void UpdateQueueSummary()
        {
            var all = DownloadGroups.SelectMany(g => g.Items).ToList();
            HasDownloads = all.Count > 0;
            QueueSummary = all.Count == 0
                ? "清单是空的"
                : string.Format("{0} 个文件 · {1} · 已完成 {2}",
                    all.Count, FileRow.FormatSize(all.Sum(i => i.Size)),
                    all.Count(i => i.State == LocalJobState.Done));
        }

        [RelayCommand]
        private void ClearQueue()
        {
            DownloadGroups.Clear();
            UpdateQueueSummary();
            QueueChanged?.Invoke();
            DownloadStatus = "清单已清空。";
        }

        [RelayCommand]
        private void RemoveGroup(DownloadGroup? group)
        {
            if (group == null) return;
            DownloadGroups.Remove(group);
            UpdateQueueSummary();
            QueueChanged?.Invoke();
        }

        [RelayCommand]
        private void RemoveItem(DownloadItem? item)
        {
            if (item == null) return;

            foreach (var group in DownloadGroups.ToList())
            {
                if (!group.Items.Remove(item)) continue;
                if (group.Items.Count == 0) DownloadGroups.Remove(group);
                else group.RefreshSummary();
                break;
            }

            UpdateQueueSummary();
            QueueChanged?.Invoke();
        }

        // ---------------------------------------------------------------- 下载

        /// <summary>开始下载清单里勾选的项。并发 2 条，与浏览器多开两个下载页的观感一致。</summary>
        [RelayCommand]
        private async Task StartDownloads()
        {
            if (IsDownloading) return;

            if (!_identity.CanTransfer)
            {
                DownloadStatus = "当前是预览身份，只能看不能下载。切回管理员再操作。";
                return;
            }

            var items = DownloadGroups.SelectMany(g => g.Items)
                .Where(i => i.IsSelected && i.State != LocalJobState.Done)
                .ToList();

            if (items.Count == 0)
            {
                DownloadStatus = "清单里没有待下载的文件（已完成的不会重复下）。";
                return;
            }

            if (string.IsNullOrWhiteSpace(DownloadFolder))
            {
                DownloadStatus = "先选择保存目录。";
                return;
            }

            var baseUrl = _baseUrl();
            if (string.IsNullOrWhiteSpace(baseUrl) || !_isRunning())
            {
                DownloadStatus = "服务未启动，无法下载。";
                return;
            }

            try
            {
                Directory.CreateDirectory(DownloadFolder);
            }
            catch (Exception e)
            {
                DownloadStatus = "保存目录不可用：" + e.Message;
                return;
            }

            _downloadCts?.Dispose();
            _downloadCts = new CancellationTokenSource();
            var token = _downloadCts.Token;
            var auth = IssueAdminToken();

            IsDownloading = true;
            DownloadStatus = string.Format("正在下载 {0} 个文件…", items.Count);

            var gate = new SemaphoreSlim(2);
            var done = 0;
            var failed = 0;

            try
            {
                var tasks = items.Select(async item =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(true);
                    try
                    {
                        item.MarkRunning();
                        var clock = Stopwatch.StartNew();

                        var progress = new Progress<TransferProgress>(p =>
                        {
                            // 回调来自 IO 线程：绑定属性必须在 UI 线程改
                            Dispatcher.UIThread.Post(() => item.Update(p.Done, p.BytesPerSecond));
                        });

                        var local = await _transfer.DownloadAsync(
                            baseUrl!, auth, item.VirtualPath, item.Size, DownloadFolder, progress, token)
                            .ConfigureAwait(true);

                        clock.Stop();
                        item.MarkDone(local, clock.Elapsed.TotalSeconds);
                        Interlocked.Increment(ref done);
                        Log?.Invoke("已下载：" + item.VirtualPath + " → " + local);
                    }
                    catch (OperationCanceledException)
                    {
                        item.MarkCanceled();
                    }
                    catch (Exception e)
                    {
                        item.MarkFailed("失败：" + Short(e.Message));
                        Interlocked.Increment(ref failed);
                        Log?.Invoke("下载失败：" + item.VirtualPath + " —— " + e.Message);
                    }
                    finally
                    {
                        gate.Release();
                        Dispatcher.UIThread.Post(UpdateQueueSummary);
                    }
                }).ToList();

                await Task.WhenAll(tasks).ConfigureAwait(true);

                DownloadStatus = token.IsCancellationRequested
                    ? "已取消。已下载的部分文件保留在本地。"
                    : string.Format("下载结束：成功 {0} 个{1}。", done,
                        failed > 0 ? "，失败 " + failed + " 个（见日志）" : "");
            }
            finally
            {
                gate.Dispose();
                IsDownloading = false;
                UpdateQueueSummary();
            }
        }

        [RelayCommand]
        private void CancelDownloads()
        {
            _downloadCts?.Cancel();
            DownloadStatus = "正在取消…";
        }

        [RelayCommand]
        private void ResetQueue()
        {
            foreach (var item in DownloadGroups.SelectMany(g => g.Items))
            {
                if (item.State is LocalJobState.Failed or LocalJobState.Canceled or LocalJobState.Done)
                    item.Reset();
            }

            UpdateQueueSummary();
            DownloadStatus = "已重置为待下载。";
        }

        /// <summary>
        /// 签发管理员令牌。客户端下载/上传走真实 HTTP，所以要带令牌；
        /// 身份预览是只读的，不参与这里——否则"切到访客还能下载"就是一次权限绕过。
        /// </summary>
        internal string? IssueAdminToken()
        {
            if (_tokens == null || _accounts == null) return null;

            var admin = _accounts.Accounts.FirstOrDefault(a => a.IsAdmin);
            if (admin == null) return null;

            var (token, _) = _tokens.CreateToken(admin.Username, new[] { "Admin" }, admin.PasswordVersion);
            return token;
        }

        /// <summary>记住上一次选择的保存目录：下次启动直接接着用</summary>
        partial void OnDownloadFolderChanged(string value)
        {
            _prefs.DownloadFolder = value;
            _prefs.Save();
        }

        [RelayCommand]
        private void OpenDownloadFolder()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(DownloadFolder)) return;
                Directory.CreateDirectory(DownloadFolder);
                Process.Start(new ProcessStartInfo(DownloadFolder) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Log?.Invoke("打开下载目录失败：" + e.Message);
            }
        }

        /// <summary>默认下载基目录：优先"文档"，取不到（部分精简系统）再退回用户目录</summary>
        private static string DefaultDownloadBase()
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return string.IsNullOrWhiteSpace(documents)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : documents;
        }

        private static string Short(string message)
            => message.Length > 120 ? message[..120] + "…" : message;
    }
}
