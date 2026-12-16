using System;
using System.IO;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Services;
using HFS.Core;
using HFS.Core.Transfers;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>
    /// 设置的对外入口（薄门面）。
    /// <para>
    /// 这里是唯一允许改 <see cref="HfsOptions"/> 的地方。具体职责拆给：
    /// 快照（读）、校验、应用（写）、账号（写）。门面只负责组装与转发，
    /// 控制器和其它调用方不用关心内部怎么分。
    /// </para>
    /// </summary>
    public sealed class SettingsService
    {
        private readonly SettingsSnapshotReader _snapshot;
        private readonly SettingsUpdater _updater;
        private readonly AccountSettingsService _accounts;

        public SettingsService(
            HfsOptions options, AccountStore accounts, SettingsStore store,
            ServerRuntime runtime, AuditLog audit, DownloadScheduler? downloads = null,
            UploadScheduler? uploads = null, FileSystemService? files = null, DdnsState? ddns = null)
        {
            var validator = new SettingsValidator(options, runtime);

            _snapshot = new SettingsSnapshotReader(options, accounts, store, runtime, ddns);
            _updater = new SettingsUpdater(options, accounts, store, runtime, audit, validator, downloads, uploads, files);
            _accounts = new AccountSettingsService(options, accounts, store, audit);
        }

        /// <summary>口令最短长度。本地文件服务器也别用 4 位数字——它挡不住隔壁工位。</summary>
        public const int MinPasswordLength = 8;

        public SettingsDto Snapshot(string version) => _snapshot.Build(version);

        public SettingsResult Update(UpdateSettingsRequest request, string actor, string? ip)
            => _updater.Update(request, actor, ip);

        public SettingsResult UpdateUsers(UpdateUsersRequest request, string actor, string? ip)
            => _accounts.UpdateUsers(request, actor, ip);

        public SettingsResult ChangePassword(string username, ChangePasswordRequest request)
            => _accounts.ChangePassword(username, request);

        /// <summary>证书上传成功后应用：走与普通设置相同的落盘/待重启/审计通道。</summary>
        public bool ApplyUploadedCertificate(
            string certificatePath, string? password, string detail, string actor, string? ip)
            => _updater.ApplyUploadedCertificate(certificatePath, password, detail, actor, ip);

        /// <summary>把当前“数据”设置落盘。</summary>
        public bool PersistDataSettings() => _updater.PersistDataSettings();

        public static string HttpsModeOf(HfsOptions options) => SettingsSnapshotReader.HttpsModeOf(options);
    }
}
