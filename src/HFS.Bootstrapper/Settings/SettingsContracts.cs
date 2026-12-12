using System.Collections.Generic;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>
    /// 设置页的数据契约。
    /// <para>
    /// 分四个小节而不是一个大对象：页面上就是四张卡片，字段一变用户能立刻定位到哪一块受影响；
    /// 后端校验也能按节给出更准确的错误（"端口不合法" vs "限速不合法"）。
    /// </para>
    /// <para>
    /// 所有可写字段在更新请求里都是可空类型：<c>null</c> 表示"这一项没改"。
    /// 用"必须回传全量"的写法会让前端每次加字段都要同步升级，漏一个就把别人的设置清成默认值。
    /// </para>
    /// </summary>
    public sealed class SettingsDto
    {
        public string Version { get; set; } = "dev";
        public RuntimeDto Runtime { get; set; } = new();
        public CertificateDto Certificate { get; set; } = new();
        public SecurityDto Security { get; set; } = new();
        public ServerDto Server { get; set; } = new();
        public TransferDto Transfer { get; set; } = new();
        public DdnsDto Ddns { get; set; } = new();
        public BehaviorDto Behavior { get; set; } = new();
        public PersistenceDto Persistence { get; set; } = new();
        public List<UserDto> Users { get; set; } = new();
    }

    public sealed class RuntimeDto
    {
        public List<string> Urls { get; set; } = new();

        /// <summary>对外访问地址（配了域名时是域名形式）</summary>
        public List<string> PublicUrls { get; set; } = new();

        /// <summary>监听地址的人类可读描述（全部接口 / 仅本机 / IPv4 / IPv6）</summary>
        public string BindSummary { get; set; } = string.Empty;

        public bool HttpsActive { get; set; }
        public string RootPath { get; set; } = string.Empty;
        public string BaseDirectory { get; set; } = string.Empty;
        public string SettingsFile { get; set; } = string.Empty;
        public string AuditDirectory { get; set; } = string.Empty;
        public List<string> PendingRestart { get; set; } = new();
    }

    public sealed class CertificateDto
    {
        public string Subject { get; set; } = string.Empty;
        public string Issuer { get; set; } = string.Empty;
        public string NotAfter { get; set; } = string.Empty;
        public string Thumbprint { get; set; } = string.Empty;
        public bool SelfSigned { get; set; }
        public string Path { get; set; } = string.Empty;
        public bool Present { get; set; }
    }

    public sealed class SecurityDto
    {
        public bool AdminConfigured { get; set; }
        public bool DefaultPassword { get; set; }
        public bool PlaintextPassword { get; set; }
        public bool HttpsActive { get; set; }
        public bool AuditEnabled { get; set; }
        public bool LockoutEnabled { get; set; }
        public int LockoutThreshold { get; set; }
        public int LockoutMinutes { get; set; }
        public int RateLimitPerMinute { get; set; }
        public bool AnonymousRead { get; set; }

        /// <summary>可信反向代理（IP / CIDR）；空表示不采信任何转发头</summary>
        public List<string> TrustedProxies { get; set; } = new();

        /// <summary>需要提醒用户的风险项（前端直接列出来，不在页面里写死判断）</summary>
        public List<string> Warnings { get; set; } = new();
    }

    public sealed class ServerDto
    {
        public string RootPath { get; set; } = string.Empty;
        public int Port { get; set; }
        public string BindAddress { get; set; } = "*";

        /// <summary>对外访问域名。留空表示按监听地址推导（只影响展示与分享链接）</summary>
        public string PublicHost { get; set; } = string.Empty;

        /// <summary>虚拟主机：每行 <c>域名=根目录</c>；空表示共用主根目录</summary>
        public List<string> VirtualHosts { get; set; } = new();

        /// <summary>off / both / https-only</summary>
        public string HttpsMode { get; set; } = "off";

        public int HttpsPort { get; set; }
        public bool UseHttpsRedirection { get; set; }
        public string CertificatePath { get; set; } = string.Empty;

        /// <summary>是否已设置证书口令（不回传口令本身）</summary>
        public bool HasCertificatePassword { get; set; }

        /// <summary>
        /// 额外共享路径（挂在根目录下的虚拟目录）。空列表表示只有根目录一个共享点。
        /// </summary>
        public List<VirtualFolderDto> VirtualFolders { get; set; } = new();
    }

    /// <summary>
    /// 一条额外共享路径。<see cref="Exists"/> 是"当前磁盘上还在不在"，
    /// 与配置分成两个字段——目录被移走后配置仍在，页面要能提示"路径已失效"
    /// 而不是假装它还好，也不能因此让整份设置读不出来。
    /// </summary>
    public sealed class VirtualFolderDto
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public bool Exists { get; set; }
    }

    public sealed class TransferDto
    {
        public long MaxUploadBytes { get; set; }
        public long MaxDownloadSpeed { get; set; }
        public long MaxUploadSpeed { get; set; }
        public int UploadChunkSize { get; set; }
        public long ResumableThreshold { get; set; }
        public int SearchLimit { get; set; }

        // 并发与队列：限速管"单条多快"，这几项管"同时几条"
        public int MaxConcurrentDownloads { get; set; }
        public int MaxDownloadsPerUser { get; set; }
        public int MaxQueuedDownloads { get; set; }
        public int DownloadQueueTimeoutSeconds { get; set; }

        public int MaxConcurrentUploads { get; set; }
        public int MaxUploadsPerUser { get; set; }
        public int MaxQueuedUploads { get; set; }
        public int UploadQueueTimeoutSeconds { get; set; }
    }

    public sealed class DdnsDto
    {
        public bool Enabled { get; set; }
        public string UpdateUrl { get; set; } = string.Empty;
        public int IntervalMinutes { get; set; }

        // 运行态（只读，来自 DdnsState）
        public bool LastSuccess { get; set; }
        public string LastStatus { get; set; } = string.Empty;
        public string LastDetail { get; set; } = string.Empty;
        public string LastRunAt { get; set; } = string.Empty;
    }

    public sealed class BehaviorDto
    {        public bool AllowAnonymousRead { get; set; }
        public bool FollowSymlinks { get; set; }
        public bool ServeHtmlInline { get; set; }
        public int TokenLifetimeDays { get; set; }
        public int UploadSessionHours { get; set; }
        public bool AuditEnabled { get; set; }
        public int RateLimitPerMinute { get; set; }
    }

    public sealed class PersistenceDto
    {
        public bool SaveDataSettings { get; set; }
        public bool SaveUserSettings { get; set; }
        public string SettingsFile { get; set; } = string.Empty;
    }

    public sealed class UserDto
    {
        public string Username { get; set; } = string.Empty;
        public bool IsAdmin { get; set; }

        /// <summary>访客条目（不可登录，只定义未登录时的权限）</summary>
        public bool IsAnonymous { get; set; }

        public bool HasPassword { get; set; }

        /// <summary>口令是否为出厂默认值（仅管理员有意义）</summary>
        public bool IsDefaultPassword { get; set; }

        public int PasswordVersion { get; set; }

        /// <summary>规则并集的最大权限，展示用</summary>
        public string MaxAccess { get; set; } = "none";

        public List<RuleDto> Rules { get; set; } = new();
    }

    public sealed class RuleDto
    {
        public string Path { get; set; } = "/";
        public string Access { get; set; } = "read";
    }

    // ---------------------------------------------------------------- 写入请求

    public sealed class UpdateSettingsRequest
    {
        public string? RootPath { get; set; }
        public int? Port { get; set; }
        public string? BindAddress { get; set; }
        public string? PublicHost { get; set; }
        public string? HttpsMode { get; set; }
        public int? HttpsPort { get; set; }
        public bool? UseHttpsRedirection { get; set; }
        public string? CertificatePath { get; set; }

        /// <summary>空字符串表示"保持原口令不变"</summary>
        public string? CertificatePassword { get; set; }

        public long? MaxUploadBytes { get; set; }
        public long? MaxDownloadSpeed { get; set; }
        public long? MaxUploadSpeed { get; set; }
        public int? MaxConcurrentDownloads { get; set; }
        public int? MaxDownloadsPerUser { get; set; }
        public int? MaxQueuedDownloads { get; set; }
        public int? DownloadQueueTimeoutSeconds { get; set; }
        public int? MaxConcurrentUploads { get; set; }
        public int? MaxUploadsPerUser { get; set; }
        public int? MaxQueuedUploads { get; set; }
        public int? UploadQueueTimeoutSeconds { get; set; }
        public int? UploadChunkSize { get; set; }
        public long? ResumableThreshold { get; set; }
        public int? SearchLimit { get; set; }

        public bool? AllowAnonymousRead { get; set; }
        public bool? FollowSymlinks { get; set; }

        /// <summary>可信反向代理（IP / CIDR）。null=不改；空数组=清空。</summary>
        public List<string>? TrustedProxies { get; set; }
        public List<string>? VirtualHosts { get; set; }
        public bool? ServeHtmlInline { get; set; }
        public int? TokenLifetimeDays { get; set; }
        public int? UploadSessionHours { get; set; }
        public bool? AuditEnabled { get; set; }
        public int? RateLimitPerMinute { get; set; }

        public bool? LoginLockoutEnabled { get; set; }
        public int? LoginLockoutThreshold { get; set; }
        public int? LoginLockoutMinutes { get; set; }

        public bool? DdnsEnabled { get; set; }
        public string? DdnsUpdateUrl { get; set; }
        public int? DdnsIntervalMinutes { get; set; }

        public bool? SaveDataSettings { get; set; }
        public bool? SaveUserSettings { get; set; }

        /// <summary>
        /// 额外共享路径。传 null 表示"不改"；传空数组表示"删掉所有额外路径"。
        /// 用空数组而不是 null 来表达"清空"，否则用户永远删不掉最后一个挂载点。
        /// </summary>
        public List<VirtualFolderWriteDto>? VirtualFolders { get; set; }
    }

    /// <summary>写入用的共享路径条目（与读取 DTO 分开：这里没有 Exists 这种派生字段）</summary>
    public sealed class VirtualFolderWriteDto
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
    }

    public sealed class UpdateUsersRequest
    {
        public List<UserWriteDto> Users { get; set; } = new();
    }

    public sealed class UserWriteDto
    {
        public string Username { get; set; } = string.Empty;

        /// <summary>新口令。留空表示沿用原口令（新增账号留空则不能登录）。</summary>
        public string? Password { get; set; }

        public List<RuleDto> Permissions { get; set; } = new();
    }

    public sealed class ChangePasswordRequest
    {
        public string CurrentPassword { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
    }
}
