using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Bootstrapper;
using HFS.Bootstrapper.Network;
using HFS.Bootstrapper.Settings;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 设置页：表单 + 保存 + 只读运行信息。
    /// 保存直接调服务端同一个 <see cref="SettingsService"/>，
    /// 不再在客户端里复制一套校验与落盘逻辑——两套迟早给出两个答案。
    /// </summary>
    public partial class SettingsViewModel : ObservableObject
    {
        private readonly DesktopPreferences _prefs;
        private SettingsService? _settings;
        private SettingsSaver? _saver;
        private HfsWebHost? _host;
        private SettingsDto? _snapshot;

        private readonly IBrush _brushRunning = new SolidColorBrush(Color.Parse("#198754"));
        private readonly IBrush _brushIdle = new SolidColorBrush(Color.Parse("#6C757D"));
        private readonly IBrush _brushWarning = new SolidColorBrush(Color.Parse("#B58105"));
        private readonly IBrush _brushDanger = new SolidColorBrush(Color.Parse("#DC3545"));

        public SettingsViewModel(DesktopPreferences prefs)
        {
            _prefs = prefs;

            // 网卡在运行期变化极少，只枚举一次：每次刷设置都重枚举，
            // "下拉里凭空多出一个地址"会变成很难解释的现象
            foreach (var address in LocalAddressProvider.Enumerate()) BindCandidates.Add(address);
        }

        /// <summary>端口 / 证书这类改动只能靠重启生效，交给 Shell 去处理生命周期</summary>
        public event EventHandler? RestartRequested;

        public ObservableCollection<LocalAddress> BindCandidates { get; } = new();

        // ---------------------------------------------------------------- 网络

        [ObservableProperty]
        private string _editPort = string.Empty;

        [ObservableProperty]
        private string _editBind = string.Empty;

        /// <summary>下拉里选一个地址后回填 EditBind，而不是让两个来源互相改写输入框</summary>
        [ObservableProperty]
        private LocalAddress? _selectedBind;

        partial void OnSelectedBindChanged(LocalAddress? value)
        {
            if (value != null) EditBind = value.Value;
        }

        [ObservableProperty]
        private string _editPublicHost = string.Empty;

        /// <summary>0=仅 HTTP，1=HTTP+HTTPS，2=仅 HTTPS</summary>
        [ObservableProperty]
        private int _editHttpsMode;

        [ObservableProperty]
        private string _editHttpsPort = string.Empty;

        [ObservableProperty]
        private string _publicUrlsText = "—";

        // ---------------------------------------------------------------- 共享与客户端

        [ObservableProperty]
        private string _editRootPath = string.Empty;

        /// <summary>额外共享路径（挂载），一行一条「名称=磁盘目录」，与网页端设置抽屉同一套记法</summary>
        [ObservableProperty]
        private string _editVirtualFolders = string.Empty;

        /// <summary>挂在配置里、目录却不在磁盘上的那些名字（换盘 / 改目录名之后）</summary>
        [ObservableProperty]
        private string _mountWarnText = string.Empty;

        [ObservableProperty]
        private bool _hasMountWarnings;

        [ObservableProperty]
        private string _rootPath = string.Empty;

        /// <summary>客户端下载目录：直接读写共享偏好，文件页看到的是同一个值</summary>
        public string DownloadFolder
        {
            get => _prefs.DownloadFolder;
            set
            {
                if (string.Equals(_prefs.DownloadFolder, value, StringComparison.Ordinal)) return;
                _prefs.DownloadFolder = value;
                _prefs.Save();
                OnPropertyChanged();
            }
        }

        public bool MinimizeToTray
        {
            get => _prefs.MinimizeToTray;
            set
            {
                if (_prefs.MinimizeToTray == value) return;
                _prefs.MinimizeToTray = value;
                _prefs.Save();
                OnPropertyChanged();
            }
        }

        // ---------------------------------------------------------------- 传输限制

        [ObservableProperty]
        private string _editUploadLimitMb = "0";

        [ObservableProperty]
        private string _editDownloadKbps = "0";

        [ObservableProperty]
        private string _editUploadKbps = "0";

        [ObservableProperty]
        private string _editMaxConcurrent = "8";

        [ObservableProperty]
        private string _editMaxPerUser = "3";

        [ObservableProperty]
        private string _editMaxQueued = "64";

        [ObservableProperty]
        private string _editQueueTimeout = "30";

        // ---------------------------------------------------------------- 行为

        [ObservableProperty]
        private bool _editAllowAnonymousRead;

        [ObservableProperty]
        private bool _editAuditEnabled;

        [ObservableProperty]
        private bool _editSaveData;

        [ObservableProperty]
        private bool _editSaveUsers;

        // ---------------------------------------------------------------- 运行信息

        [ObservableProperty]
        private string _versionText = "—";

        [ObservableProperty]
        private string _settingsFileText = "—";

        [ObservableProperty]
        private string _certText = "未启用";

        [ObservableProperty]
        private string _securitySummary = string.Empty;

        [ObservableProperty]
        private bool _hasSecurityWarnings;

        [ObservableProperty]
        private string _pendingRestartText = string.Empty;

        [ObservableProperty]
        private bool _hasPendingRestart;

        [ObservableProperty]
        private string _settingsMessage = "改动保存后立即生效；端口、证书、共享目录需重启。";

        [ObservableProperty]
        private IBrush _settingsMessageBrush = new SolidColorBrush(Color.Parse("#6C757D"));

        // ---------------------------------------------------------------- 生命周期

        public void Attach(ServerCatalog catalog, HfsWebHost host)
        {
            _settings = catalog.Settings;
            _saver = catalog.Settings == null ? null : new SettingsSaver(catalog.Settings);
            _host = host;
            RootPath = host.ResolvedRootPath;
            ReloadSettings();
        }

        /// <summary>服务停止后设置页仍显示上一次读到的值，但保存会明确失败</summary>
        public void OnServiceStopped()
        {
            SettingsMessage = "服务已停止，设置暂时无法保存。";
            SettingsMessageBrush = _brushIdle;
        }

        [RelayCommand]
        private void ReloadSettings()
        {
            if (_settings == null || _host == null)
            {
                SettingsMessage = "服务尚未启动，暂时读不到设置。";
                return;
            }

            try
            {
                var snapshot = _settings.Snapshot(_host.Version);
                _snapshot = snapshot;

                EditPort = snapshot.Server.Port.ToString();
                EditBind = snapshot.Server.BindAddress;

                // 让下拉显示"当前正在用的那个地址"：输入框有值、下拉空白，
                // 用户会以为下拉选中项和实际监听不一致
                SelectedBind = BindCandidates.FirstOrDefault(c =>
                    string.Equals(c.Value, snapshot.Server.BindAddress, StringComparison.OrdinalIgnoreCase));

                EditRootPath = snapshot.Server.RootPath;

                EditVirtualFolders = string.Join(Environment.NewLine,
                    snapshot.Server.VirtualFolders.Select(v => v.Name + "=" + v.Path));

                // 目录被移走后挂载仍在配置里：只提醒，不替用户删——换盘重启的机器上自动删配置等于丢数据
                var missingMounts = snapshot.Server.VirtualFolders
                    .Where(v => !v.Exists)
                    .Select(v => v.Name)
                    .ToList();
                HasMountWarnings = missingMounts.Count > 0;
                MountWarnText = HasMountWarnings
                    ? "这些名字对应的目录当前不在磁盘上：" + string.Join("、", missingMounts)
                      + "。挂载仍然有效，把目录放回去就恢复。"
                    : string.Empty;
                EditHttpsMode = snapshot.Server.HttpsMode switch
                {
                    "both" => 1,
                    "https-only" => 2,
                    _ => 0
                };
                EditHttpsPort = snapshot.Server.HttpsPort.ToString();
                EditUploadLimitMb = Math.Round(snapshot.Transfer.MaxUploadBytes / 1024d / 1024d, 2).ToString("0.##");
                EditDownloadKbps = Math.Round(snapshot.Transfer.MaxDownloadSpeed / 1024d).ToString("0");
                EditUploadKbps = Math.Round(snapshot.Transfer.MaxUploadSpeed / 1024d).ToString("0");
                EditMaxConcurrent = snapshot.Transfer.MaxConcurrentDownloads.ToString();
                EditMaxPerUser = snapshot.Transfer.MaxDownloadsPerUser.ToString();
                EditMaxQueued = snapshot.Transfer.MaxQueuedDownloads.ToString();
                EditQueueTimeout = snapshot.Transfer.DownloadQueueTimeoutSeconds.ToString();
                EditPublicHost = snapshot.Server.PublicHost;

                PublicUrlsText = snapshot.Runtime.PublicUrls.Count > 0
                    ? string.Join("  ·  ", snapshot.Runtime.PublicUrls)
                    : "—";

                EditAllowAnonymousRead = snapshot.Behavior.AllowAnonymousRead;
                EditAuditEnabled = snapshot.Behavior.AuditEnabled;
                EditSaveData = snapshot.Persistence.SaveDataSettings;
                EditSaveUsers = snapshot.Persistence.SaveUserSettings;

                VersionText = "v" + snapshot.Version.Split('+')[0];
                SettingsFileText = snapshot.Runtime.SettingsFile;
                CertText = snapshot.Certificate.Present
                    ? snapshot.Certificate.Subject + "（至 " + snapshot.Certificate.NotAfter + "）"
                    : "未启用";

                HasSecurityWarnings = snapshot.Security.Warnings.Count > 0;
                SecuritySummary = string.Join("\n", snapshot.Security.Warnings);

                HasPendingRestart = snapshot.Runtime.PendingRestart.Count > 0;
                PendingRestartText = HasPendingRestart
                    ? "待生效：" + string.Join("、", snapshot.Runtime.PendingRestart)
                    : string.Empty;

                RootPath = snapshot.Runtime.RootPath;
            }
            catch (Exception e)
            {
                Fail("读取设置失败：" + e.Message);
            }
        }

        [RelayCommand]
        private void SaveSettings()
        {
            if (_saver == null)
            {
                Fail("服务尚未启动，无法保存。");
                return;
            }

            var outcome = _saver.Save(this);
            SettingsMessage = outcome.Message;
            SettingsMessageBrush = outcome.Kind switch
            {
                SaveOutcomeKind.Ok => _brushRunning,
                SaveOutcomeKind.Warning => _brushWarning,
                SaveOutcomeKind.Error => _brushDanger,
                _ => _brushIdle
            };

            if (outcome.Kind is SaveOutcomeKind.Ok or SaveOutcomeKind.Warning) ReloadSettings();
        }

        [RelayCommand]
        private void RestartServer() => RestartRequested?.Invoke(this, EventArgs.Empty);

        private void Fail(string message)
        {
            SettingsMessage = message;
            SettingsMessageBrush = _brushDanger;
        }

        // ---------------------------------------------------------------- 快捷操作

        [RelayCommand]
        private void OpenRootFolder()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(RootPath)) return;
                if (!Directory.Exists(RootPath)) Directory.CreateDirectory(RootPath);
                Process.Start(new ProcessStartInfo(RootPath) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Fail("打开共享目录失败：" + e.Message);
            }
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
                Fail("打开下载目录失败：" + e.Message);
            }
        }
    }
}
