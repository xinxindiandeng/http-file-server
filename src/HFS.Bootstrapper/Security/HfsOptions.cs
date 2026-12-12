using System;
using System.Collections.Generic;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 一个账号。管理员与普通用户共用同一个结构——区别只在 <see cref="IsAdmin"/>，
    /// 而那是"它来自 AdminUser 还是 Users"这个事实派生出来的，不需要单独记住。
    /// </summary>
    public sealed class AccountOptions
    {
        public string Username { get; set; } = "admin";

        /// <summary>
        /// PBKDF2 口令哈希（推荐）。生成方式见 <see cref="PasswordHasher"/>。
        /// 与 Password 同时存在时以本项优先。
        /// </summary>
        public string? PasswordHash { get; set; }

        /// <summary>
        /// 明文口令（兼容旧配置）。仅用于兼容，建议改用 PasswordHash。
        /// 使用明文时启动日志会明确告警。
        /// </summary>
        public string? Password { get; set; }

        /// <summary>
        /// 路径权限规则。留空表示"全站只读"——新账号默认最小权限，
        /// 而不是因为忘了写规则就拿到写权限。
        /// </summary>
        public List<PathRuleOptions> Permissions { get; set; } = new();

        /// <summary>
        /// 口令版本号。每次改口令递增，并写进 JWT 的 pv 声明。
        /// <para>
        /// 令牌是无状态的：只要没过期就一直有效。改口令本应让旧令牌立刻失效，
        /// 但"记得所有已签发令牌"需要服务端存会话表。用一个单调递增的版本号即可——
        /// 校验时比对令牌里的版本与当前版本，不一致就拒绝（改密即全端下线）。
        /// </para>
        /// </summary>
        public int PasswordVersion { get; set; }
    }

    /// <summary>一条路径权限规则。<see cref="Path"/> 是虚拟路径前缀，最深匹配优先。</summary>
    public sealed class PathRuleOptions
    {
        public string Path { get; set; } = "/";

        /// <summary>逗号分隔的权限位：read / write / delete，可组合为 "read,write"。</summary>
        public string Access { get; set; } = "read";
    }

    /// <summary>虚拟目录：把一个站外物理目录挂到共享根下的某个名字上。</summary>
    public sealed class VirtualFolderOptions
    {
        /// <summary>URL 中显示的名字（不能含 / 或 ..）</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>物理路径。相对路径基于共享根目录解析。</summary>
        public string Path { get; set; } = string.Empty;
    }

    /// <summary>
    /// HFS 运行配置（对应 appsettings.json 的 "Hfs" 节）。
    /// 绑定到强类型而不是到处 GetSection["x"] 取字符串，
    /// 避免"配置键打错 → 静默回落默认值"这类难查问题。
    /// </summary>
    public sealed class HfsOptions
    {
        public const string SectionName = "Hfs";

        /// <summary>共享根目录。相对路径基于数据目录（默认 &lt;程序目录&gt;/data）解析。</summary>
        public string RootPath { get; set; } = "./root_share";

        /// <summary>监听端口</summary>
        public int Port { get; set; } = 8080;

        /// <summary>
        /// 监听地址。默认 "*" 表示所有网卡——文件服务器要能被局域网内的手机/其它电脑访问，
        /// 只绑 localhost 会让产品失去意义。仅本机使用请设为 "127.0.0.1"。
        /// <para>
        /// 支持：<c>*</c> / <c>+</c> / <c>0.0.0.0</c> / <c>::</c> / <c>[::]</c>（所有接口，双栈）、
        /// 具体 IPv4（<c>192.168.1.10</c>）、具体 IPv6（<c>::1</c>、<c>fe80::1%12</c>、<c>[::1]</c>）、
        /// <c>localhost</c>（回环）。
        /// </para>
        /// <para>
        /// **不能填域名**：绑定是 socket 层的事，只认地址。域名属于"对外怎么访问"，
        /// 见 <see cref="PublicHost"/>。填了域名会直接报错而不是静默回落"所有接口"——
        /// 后者会让一个"只想绑内网卡"的配置悄悄变成全网卡开放。
        /// </para>
        /// </summary>
        public string BindAddress { get; set; } = "*";

        /// <summary>
        /// 对外访问域名（如 <c>hfs.example.com</c>）。留空则按实际监听地址推导。
        /// <para>
        /// 只影响"展示给用户的 URL / 分享链接 / 证书匹配提示"，不改变实际监听——
        /// 服务端无法也不应该替你把域名解析到自己身上（那是 DNS / DDNS 的事）。
        /// </para>
        /// </summary>
        public string? PublicHost { get; set; }

        /// <summary>
        /// 可信反向代理地址（IP 或 CIDR）。为空表示不信任任何 <c>X-Forwarded-*</c>。
        /// <para>
        /// 只有来自这些地址的请求才会被采信转发头；否则任何人都能伪造
        /// <c>X-Forwarded-For</c> 绕过按 IP 的限流与审计。修改后需重启。
        /// </para>
        /// </summary>
        public List<string> TrustedProxies { get; set; } = new();

        // ---------------------------------------------------------------- 地理防火墙

        /// <summary>
        /// GeoIP 数据文件（CSV 前三列：起始 IP、结束 IP、国家代码）。留空表示禁用地理防火墙。
        /// <para>
        /// 用 IP2Location LITE / DB-IP 的免费国家库即可，本项目不分发数据文件。
        /// 相对路径基于数据目录解析；只支持 IPv4 段。修改后需重启。
        /// </para>
        /// </summary>
        public string? GeoIpDataFile { get; set; }

        /// <summary>拒绝访问的国家代码（ISO 3166-1 alpha-2，如 CN / RU）。与白名单同配时白名单优先。</summary>
        public List<string> GeoBlockedCountries { get; set; } = new();

        /// <summary>
        /// 只允许这些国家访问。非空即为白名单模式：查不到国家的来源也会被拒绝；
        /// 本机与私网地址始终放行，避免误配把管理员锁在门外。
        /// </summary>
        public List<string> GeoAllowedCountries { get; set; } = new();

        /// <summary>
        /// 虚拟主机：每行 <c>域名=根目录</c>。按请求 Host 精确匹配切换共享根；
        /// 为空则所有主机共用 <see cref="RootPath"/>。只影响文件接口，不影响 Web UI 自身。
        /// </summary>
        public List<string> VirtualHosts { get; set; } = new();

        // ---------------------------------------------------------------- 动态 DNS

        /// <summary>是否定时访问动态 DNS 服务商提供的更新地址</summary>
        public bool DdnsEnabled { get; set; }

        /// <summary>
        /// 服务商提供的完整更新地址（可含账号/令牌）。不探测公网 IP：服务商按请求来源 IP 判断。
        /// 建议只填到配置或设置页，不要贴进工单/日志——日志只打印主机名。
        /// </summary>
        public string DdnsUpdateUrl { get; set; } = string.Empty;

        /// <summary>更新间隔（分钟）</summary>
        public int DdnsIntervalMinutes { get; set; } = 10;

        // ---------------------------------------------------------------- HTTPS

        /// <summary>是否同时开启 HTTPS 端点。证书未配置时自动生成自签名证书。</summary>
        public bool HttpsEnabled { get; set; }

        /// <summary>
        /// 只监听 HTTPS（HTTP 端口不再开放）。与 <see cref="UseHttpsRedirection"/> 的区别：
        /// 重定向仍会先建立一个明文连接（请求头已经裸奔过一次），而 only-HTTPS 连这一步都没有。
        /// 内网机器第一次访问需要手动敲 https://，因此默认关闭。
        /// </summary>
        public bool HttpsOnly { get; set; }

        public int HttpsPort { get; set; } = 8443;

        /// <summary>PFX 证书路径。留空则使用数据目录下的 hfs-cert.pfx（不存在则自动生成）。</summary>
        public string? CertificatePath { get; set; }

        public string? CertificatePassword { get; set; }

        /// <summary>是否把 HTTP 请求 301 到 HTTPS。只开 HTTPS 时该值无效。</summary>
        public bool UseHttpsRedirection { get; set; }

        /// <summary>
        /// 是否发送 HSTS 头。留空（null）= 自动判断：只在"HTTPS 是唯一/主要通道"且证书
        /// 不是自签名时才发。
        /// <para>
        /// 自签名证书下开 HSTS 是有害的：浏览器会把这个主机记成"只能用 HTTPS 且证书可信"，
        /// 一年内连"继续访问"的按钮都不给——本机调试立刻变成打不开。所以默认不发。
        /// 用正式证书、或前面有反向代理终结 TLS 时，可以显式设 true。
        /// </para>
        /// </summary>
        public bool? HstsEnabled { get; set; }

        // ---------------------------------------------------------------- 账号

        public AccountOptions AdminUser { get; set; } = new();

        /// <summary>
        /// 普通用户。username 为 "anonymous" 的条目定义"未登录访客"的权限；
        /// 没有该条目时按 <see cref="AllowAnonymousRead"/> 决定。
        /// </summary>
        public List<AccountOptions> Users { get; set; } = new();

        /// <summary>VFS 挂载点</summary>
        public List<VirtualFolderOptions> VirtualFolders { get; set; } = new();

        /// <summary>JWT 签名密钥。留空则自动生成并持久化（推荐留空）。</summary>
        public string? JwtSecret { get; set; }

        /// <summary>令牌有效期（天）</summary>
        public int TokenLifetimeDays { get; set; } = 7;

        // ---------------------------------------------------------------- 行为

        /// <summary>是否允许跟随符号链接/目录联接（默认 false，防止共享内容逃逸出根目录）</summary>
        public bool FollowSymlinks { get; set; }

        /// <summary>
        /// 是否允许 HTML/SVG 内联展示（默认 false，强制下载）。
        /// 打开后浏览器会在共享域下执行上传的页面，等于给存储型 XSS 开门。
        /// </summary>
        public bool ServeHtmlInline { get; set; }

        /// <summary>单次上传大小上限（字节）。0 表示不限制。</summary>
        public long MaxUploadBytes { get; set; }

        /// <summary>搜索返回条数上限</summary>
        public int SearchLimit { get; set; } = 100;

        /// <summary>未登录访客是否可以浏览与下载</summary>
        public bool AllowAnonymousRead { get; set; } = true;

        // ---------------------------------------------------------------- 限速

        /// <summary>单连接下载限速（字节/秒）。0 表示不限。</summary>
        public long MaxDownloadSpeed { get; set; }

        /// <summary>单连接上传限速（字节/秒）。0 表示不限。</summary>
        public long MaxUploadSpeed { get; set; }

        // ---------------------------------------------------------------- 并发与队列

        /// <summary>
        /// 全局同时进行的下载数上限。0 表示不限。
        /// <para>
        /// 限速管"单条连接多快"，这个管"同时有几条"——两者缺一不可：
        /// 十个人各开一条不限速的连接，磁盘寻道被打散，每个人都会变慢。
        /// </para>
        /// </summary>
        public int MaxConcurrentDownloads { get; set; } = 8;

        /// <summary>单个用户同时进行的下载数上限。0 表示不限。防止一个人开满全局配额。</summary>
        public int MaxDownloadsPerUser { get; set; } = 3;

        /// <summary>排队长度上限。0 表示不限。满了直接拒绝，避免请求无限堆积。</summary>
        public int MaxQueuedDownloads { get; set; } = 64;

        /// <summary>排队最长等待秒数。0 表示一直等。超时返回 503 + Retry-After。</summary>
        public int DownloadQueueTimeoutSeconds { get; set; } = 30;

        /// <summary>全局同时进行的上传分片数上限。0 表示不限。</summary>
        public int MaxConcurrentUploads { get; set; } = 8;

        /// <summary>单个用户同时进行的上传分片数上限。0 表示不限。</summary>
        public int MaxUploadsPerUser { get; set; } = 3;

        /// <summary>上传排队长度上限。0 表示不限。满了直接拒绝。</summary>
        public int MaxQueuedUploads { get; set; } = 64;

        /// <summary>上传排队最长等待秒数。0 表示一直等。超时返回 503 + Retry-After。</summary>
        public int UploadQueueTimeoutSeconds { get; set; } = 30;

        // ---------------------------------------------------------------- 断点续传

        /// <summary>建议的分片大小（字节）。客户端据此切片，服务端不强制。</summary>
        public int UploadChunkSize { get; set; } = 8 * 1024 * 1024;

        /// <summary>未完成的上传会话保留时长（小时）。超时后临时文件被清理。</summary>
        public int UploadSessionHours { get; set; } = 24;

        /// <summary>大文件阈值：超过它的文件前端改走分片续传（字节）。</summary>
        public long ResumableThreshold { get; set; } = 8L * 1024 * 1024;

        // ---------------------------------------------------------------- 安全

        /// <summary>
        /// 登录失败锁定：同一 (账号|来源 IP) 连续失败达到阈值后锁定时长。
        /// 与接口级限流互补——限流按 IP 计，挡的是"一个 IP 试很多账号"；
        /// 锁定按账号计，挡的是"很多 IP 试同一个账号"（慢速爆破的典型形态）。
        /// </summary>
        public bool LoginLockoutEnabled { get; set; } = true;

        /// <summary>连续失败达到这个次数即锁定</summary>
        public int LoginLockoutThreshold { get; set; } = 5;

        /// <summary>锁定时长（分钟）</summary>
        public int LoginLockoutMinutes { get; set; } = 5;

        /// <summary>
        /// 同一 IP 每 5 分钟允许的登录尝试次数。
        /// 只在配置文件/环境变量里设，不放进设置页——它属于"部署拓扑"（反向代理后面所有人共用一个 IP，
        /// 需要调大），而不是日常运维会改的东西。
        /// </summary>
        public int LoginAttemptsPerFiveMinutes { get; set; } = 8;

        /// <summary>单 IP 每分钟 /api 请求上限（不含上传分片与下载流）。0 表示不限制。</summary>
        public int RateLimitPerMinute { get; set; } = 600;

        /// <summary>
        /// 是否写审计日志（登录、上传、删除、改配置等落到 logs/audit-yyyyMMdd.log）。
        /// 文件服务器的"谁把东西删了"只能靠它回答。
        /// </summary>
        public bool AuditEnabled { get; set; } = true;

        // ---------------------------------------------------------------- 设置持久化

        /// <summary>
        /// 在网页/客户端改「服务与数据」设置时是否写盘。
        /// 关闭时改动只在本次运行内生效——适合在别人的机器上临时调端口，不想留下痕迹。
        /// </summary>
        public bool SaveDataSettings { get; set; } = true;

        /// <summary>改「账号与权限」时是否写盘。与上一项分开，是为了允许"临时改端口但不固化账号"。</summary>
        public bool SaveUserSettings { get; set; } = true;

        /// <summary>设置覆盖文件路径。留空使用数据目录下的 hfs-settings.json。</summary>
        public string? SettingsFile { get; set; }

        // ---------------------------------------------------------------- 插件

        /// <summary>是否从插件目录加载插件。默认开启；目录为空时什么也不做。</summary>
        public bool PluginsEnabled { get; set; } = true;

        /// <summary>插件目录。留空使用数据目录下的 plugins；相对路径基于数据目录解析。修改后需重启。</summary>
        public string? PluginsDirectory { get; set; }
    }
}
