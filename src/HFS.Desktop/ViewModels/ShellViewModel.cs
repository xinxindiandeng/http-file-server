using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Bootstrapper;
using HFS.Core;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 主窗口外壳：导航、身份预览、服务状态与日志入口。
    /// 页面内容交给 <see cref="Dashboard"/> / <see cref="Files"/> / <see cref="Transfers"/> /
    /// <see cref="Logs"/> / <see cref="Settings"/>，它们各自只认识自己需要的服务。
    /// </summary>
    public partial class ShellViewModel : ObservableObject
    {
        private static readonly NavItem[] AllNav =
        {
            new(0, "◉", "概览", "共享路径、传输、最近操作一览"),
            new(1, "▤", "文件", "浏览共享目录，勾选要下载的文件"),
            new(2, "⇅", "传输", "正在下载/上传的进度与排队"),
            new(3, "≡", "日志", "操作审计与运行记录", adminOnly: true),
            new(4, "⚙", "设置", "网络、共享路径、并发与账号", adminOnly: true)
        };

        private readonly DesktopPreferences _prefs;
        private readonly ServerSession _session = new();
        private readonly SessionIdentity _identity = new();
        private readonly AuditLogReader _auditReader = new();
        private HfsWebHost? _host;

        private readonly IBrush _brushRunning = new SolidColorBrush(Color.Parse("#10B981"));
        private readonly IBrush _brushIdle = new SolidColorBrush(Color.Parse("#6C757D"));
        private readonly IBrush _brushDanger = new SolidColorBrush(Color.Parse("#DC3545"));

        public ShellViewModel()
        {
            _prefs = DesktopPreferences.Load();
            StatusBrush = _brushIdle;

            Dashboard = new DashboardViewModel(_identity, ShowPageIndex);
            Files = new FilesViewModel(_identity, () => _host?.DisplayUrl, () => _session.IsRunning);
            Transfers = new TransfersViewModel();
            Logs = new LogsViewModel(_identity);
            Settings = new SettingsViewModel(_prefs);

            Transfers.SnapshotChanged += (active, queued, speed) => Dashboard.NotifyTransfer(active, queued, speed);
            Transfers.Log += message => Dashboard.Log(message);
            Dashboard.LogRequested += message => Dashboard.Log(message);
            Settings.RestartRequested += (_, _) => _session.Restart();

            BindSessionEvents();
            Log("界面已就绪。");
        }

        public DashboardViewModel Dashboard { get; }
        public FilesViewModel Files { get; }
        public TransfersViewModel Transfers { get; }
        public LogsViewModel Logs { get; }
        public SettingsViewModel Settings { get; }

        // ---------------------------------------------------------------- 侧栏与状态

        public ObservableCollection<NavItem> NavItems { get; } = new();
        public ObservableCollection<IdentityOption> Identities { get; } = new();

        [ObservableProperty]
        private NavItem? _selectedNav;

        [ObservableProperty]
        private IdentityOption? _selectedIdentity;

        [ObservableProperty]
        private string _statusText = "正在启动…";

        [ObservableProperty]
        private IBrush _statusBrush;

        [ObservableProperty]
        private string _publicUrlsText = "—";

        [ObservableProperty]
        private string _identityBadge = "管理员视图";

        [ObservableProperty]
        private string _identityDescription = "正在读取账号…";

        [ObservableProperty]
        private string _versionText = "—";

        [ObservableProperty]
        private string _pageTitle = "概览";

        [ObservableProperty]
        private string _pageSubtitle = "共享路径、传输、最近操作一览";

        [ObservableProperty]
        private int _currentPageIndex;

        [ObservableProperty]
        private bool _isOverviewPage = true;

        [ObservableProperty]
        private bool _isFilesPage;

        [ObservableProperty]
        private bool _isTransfersPage;

        [ObservableProperty]
        private bool _isLogsPage;

        [ObservableProperty]
        private bool _isSettingsPage;

        [ObservableProperty]
        private bool _isAdminView = true;

        [ObservableProperty]
        private bool _isRunning;

        /// <summary>关闭窗口时是否收进托盘（偏好由设置页维护，这里只读）</summary>
        public bool MinimizeToTray => _prefs.MinimizeToTray;

        // ---------------------------------------------------------------- 生命周期

        public void Start() => _session.Start();

        public void Shutdown(TimeSpan timeout) => _session.StopBlocking(timeout);

        private void BindSessionEvents()
        {
            // 宿主在后台线程报告事件：所有属性与集合的改动都必须回到 UI 线程
            _session.Attached += host => Ui(() => Attach(host));
            _session.Started += () => Ui(MarkStarted);
            _session.Stopped += text => Ui(() => MarkStopped(text));
            _session.Log += message => Dashboard.Log(message);
            _session.Failed += message => Ui(() =>
            {
                MarkStopped("启动失败");
                StatusBrush = _brushDanger;
                Dashboard.Log(message);
            });
        }

        /// <summary>挂上刚装配好的宿主：接通服务、账号、设置与各页面</summary>
        private void Attach(HfsWebHost host)
        {
            _host = host;
            VersionText = "v" + host.Version.Split('+')[0];
            PublicUrlsText = host.PublicUrls.Length > 0 ? string.Join("  ·  ", host.PublicUrls) : "—";

            var catalog = ServerCatalog.From(host);
            if (catalog == null)
            {
                Dashboard.Log("无法从宿主读取文件/账号服务，客户端功能不可用。");
                return;
            }

            Dashboard.Attach(catalog, _auditReader, _prefs);
            Files.Attach(catalog, _prefs);
            Transfers.Attach(catalog.Downloads);
            Logs.Attach(_auditReader);

            Settings.Attach(catalog, host);

            BuildIdentities(catalog);
            ShowPageIndex(_prefs.LastPage);
        }

        private void MarkStarted()
        {
            IsRunning = true;
            StatusText = "运行中";
            StatusBrush = _brushRunning;

            Transfers.SetRunning(true);
            Dashboard.SetServiceState(true, _host?.DisplayUrl);
        }

        private void MarkStopped(string text = "已停止")
        {
            IsRunning = false;
            StatusText = text;
            StatusBrush = _brushIdle;

            // 服务停了，所有连接都会断；清掉残影，否则用户会以为"还有人在下载"
            Transfers.SetRunning(false);
            Transfers.Clear();
            Dashboard.SetServiceState(false);
            Settings.OnServiceStopped();
        }

        private static void Ui(Action action)
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.Post(action);
        }

        // ---------------------------------------------------------------- 身份预览

        private void BuildIdentities(ServerCatalog catalog)
        {
            var previous = SelectedIdentity?.Username;

            Identities.Clear();
            foreach (var account in catalog.Accounts.Accounts)
            {
                Identities.Add(new IdentityOption(
                    account,
                    account.IsAdmin ? account.Username + "（管理员）" : account.Username,
                    account.IsAdmin ? "可访问全部路径，含设置与日志" : account.DescribeRules()));
            }

            var anonymous = catalog.Accounts.Anonymous;
            Identities.Add(new IdentityOption(anonymous, "访客（未登录）", anonymous.DescribeRules()));

            SelectedIdentity = Identities.FirstOrDefault(i =>
                                  string.Equals(i.Username, previous, StringComparison.OrdinalIgnoreCase))
                              ?? Identities.FirstOrDefault(i => i.IsAdmin)
                              ?? Identities.FirstOrDefault();
        }

        partial void OnSelectedIdentityChanged(IdentityOption? value)
        {
            if (value == null) return;

            _identity.Set(value.Account);
            IsAdminView = value.IsAdmin;

            IdentityBadge = value.IsAdmin ? "管理员视图" : "只读预览";
            IdentityDescription = value.IsAdmin
                ? "当前为管理员，可管理设置与文件"
                : value.Label + "：" + value.RuleText + "（只读预览，不能上传下载）";

            RebuildNav();
            Files.OnIdentityChanged();
            Dashboard.OnIdentityChanged();
            if (IsLogsPage) _ = Logs.RefreshAsync();
        }

        // ---------------------------------------------------------------- 导航

        /// <summary>供托盘/截图钩子按序号切页</summary>
        public void ShowPageIndex(int index)
        {
            var target = NavItems.FirstOrDefault(n => n.Index == index);
            if (target != null) SelectedNav = target;
        }

        partial void OnSelectedNavChanged(NavItem? value)
        {
            if (value == null) return;

            CurrentPageIndex = value.Index;
            IsOverviewPage = value.Index == 0;
            IsFilesPage = value.Index == 1;
            IsTransfersPage = value.Index == 2;
            IsLogsPage = value.Index == 3;
            IsSettingsPage = value.Index == 4;

            PageTitle = value.Title;
            PageSubtitle = value.Subtitle;

            _prefs.LastPage = value.Index;
            _prefs.Save();

            // 切到这两页就顺手刷新：用户切过来就是想看"现在"的状态
            if (value.Index == 0) _ = Dashboard.RefreshAsync();
            if (value.Index == 3) _ = Logs.RefreshAsync();
        }

        private void RebuildNav()
        {
            var wanted = CurrentPageIndex;

            NavItems.Clear();
            foreach (var item in AllNav)
            {
                if (item.AdminOnly && !IsAdminView) continue;
                NavItems.Add(item);
            }

            SelectedNav = NavItems.FirstOrDefault(n => n.Index == wanted) ?? NavItems.FirstOrDefault();
        }

        // ---------------------------------------------------------------- 顶栏命令

        [RelayCommand]
        private void OpenBrowser()
        {
            if (!IsRunning || _host == null) return;

            try
            {
                // DisplayUrl 已把通配地址换成 localhost，这里不再做第二遍替换
                Process.Start(new ProcessStartInfo(_host.DisplayUrl) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Log("打开浏览器失败：" + e.Message);
            }
        }

        [RelayCommand]
        private void RestartServer() => _session.Restart();

        /// <summary>打开设置文件所在目录：手工备份/迁移时最直接的一步</summary>
        [RelayCommand]
        private void OpenDataFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo(HfsPaths.DataDirectory) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Log("打开数据目录失败：" + e.Message);
            }
        }

        public void Log(string message) => Dashboard.Log(message);
    }
}
