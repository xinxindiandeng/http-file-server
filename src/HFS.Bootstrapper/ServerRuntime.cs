using System;
using System.Collections.Generic;

namespace HFS.Bootstrapper
{
    /// <summary>
    /// 服务运行期事实：监听地址、证书信息、各类文件位置、以及"改了但还没生效"的项。
    /// <para>
    /// 这些值只有装配阶段（<see cref="HfsWebHost"/>）才知道，而设置页需要展示它们。
    /// 让设置页自己去重新推断一遍是错的：推断逻辑会漂移，用户会看到"页面说 8443、实际听 9443"。
    /// 所以由装配方填一次，读方只读。
    /// </para>
    /// </summary>
    public sealed class ServerRuntime
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _pendingRestart = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>实际监听的完整 URL（含 scheme）</summary>
        public string[] Urls { get; set; } = Array.Empty<string>();

        /// <summary>
        /// 对外访问地址：配了 PublicHost 时是域名形式，否则与 <see cref="Urls"/> 相同。
        /// 分享链接与二维码用它，而不是用监听地址（监听地址可能是 * 或内网 IP）。
        /// </summary>
        public string[] PublicUrls { get; set; } = Array.Empty<string>();

        /// <summary>监听地址的人类可读描述（全部接口 / 仅本机 / IPv4 / IPv6）</summary>
        public string BindSummary { get; set; } = "全部接口";

        /// <summary>HTTPS 是否真的在监听（证书装配成功）</summary>
        public bool HttpsActive { get; set; }

        /// <summary>共享根目录物理路径</summary>
        public string RootPath { get; set; } = string.Empty;

        /// <summary>数据目录（证书、密钥、设置文件、日志都在这里）</summary>
        public string BaseDirectory { get; set; } = HFS.Core.HfsPaths.DataDirectory;

        /// <summary>设置覆盖文件路径</summary>
        public string SettingsFile { get; set; } = string.Empty;

        /// <summary>审计日志目录</summary>
        public string AuditDirectory { get; set; } = string.Empty;

        // ---------------------------------------------------------------- 证书

        public string? CertificateSubject { get; set; }
        public string? CertificateIssuer { get; set; }
        public DateTimeOffset? CertificateNotAfter { get; set; }
        public string? CertificateThumbprint { get; set; }

        /// <summary>是否自签名（浏览器必然报警告，页面要说清楚，而不是让用户以为部署错了）</summary>
        public bool CertificateSelfSigned { get; set; }

        public string? CertificatePath { get; set; }

        // ---------------------------------------------------------------- 待生效

        /// <summary>已保存但需要重启才生效的设置项（给页面显示"重启后生效"）</summary>
        public IReadOnlyCollection<string> PendingRestart
        {
            get { lock (_gate) return new List<string>(_pendingRestart); }
        }

        public void MarkPendingRestart(params string[] keys)
        {
            lock (_gate)
            {
                foreach (var key in keys)
                {
                    if (!string.IsNullOrWhiteSpace(key)) _pendingRestart.Add(key);
                }
            }
        }

        /// <summary>重启后清空（由装配方在启动时调用）</summary>
        public void ClearPendingRestart()
        {
            lock (_gate) _pendingRestart.Clear();
        }
    }
}
