using System.Reflection;
using HFS.Bootstrapper.Security;
using Microsoft.AspNetCore.Mvc;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 面向浏览器的运行时配置。
    /// <para>
    /// 前端需要知道"能传多大""分片多大""搜索返回多少条"，否则只能在客户端再写死一份常量，
    /// 结果就是配置改了前端不跟着改（超限上传被 413 掐断，用户只看到"失败"）。
    /// 只输出前端真正读取的字段——没人消费的字段不算契约，却要一直维护。
    /// 绝不包含根目录物理路径、密钥、账号。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class ConfigController : ControllerBase
    {
        private readonly HfsOptions _options;
        private readonly AccountStore _accounts;
        private readonly ServerRuntime _runtime;

        public ConfigController(HfsOptions options, AccountStore accounts, ServerRuntime runtime)
        {
            _options = options;
            _accounts = accounts;
            _runtime = runtime;
        }

        /// <summary>读取前端所需的运行时参数</summary>
        [HttpGet]
        public IActionResult Get()
        {
            var version = typeof(ConfigController).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            // 三个“安全事实”只对管理员如实下发：它们会直接告诉匿名访问者
            // “出厂口令还能用 / 匿名可写”，等于给攻击者做侦察。前端的安全提示条也只对管理员展示，
            // 登录成功后网页会重新拉一次配置（HFS.loadConfig）。
            var isAdmin = User.IsInRole("Admin");

            return Ok(new
            {
                version = string.IsNullOrWhiteSpace(version) ? "dev" : version,

                // 0 表示不限制
                maxUploadBytes = _options.MaxUploadBytes,
                searchLimit = _options.SearchLimit,

                // 没配口令时任何人都无法登录，前端据此隐藏写操作入口，而不是等点了才 401
                adminConfigured = _accounts.HasCredential,

                // 断点续传参数：阈值决定哪些文件走分片，分片大小由服务端建议
                resumableThreshold = _options.ResumableThreshold > 0 ? _options.ResumableThreshold : 8L * 1024 * 1024,
                uploadChunkSize = _options.UploadChunkSize > 0 ? _options.UploadChunkSize : 8 * 1024 * 1024,

                maxDownloadSpeed = _options.MaxDownloadSpeed,
                httpsEnabled = _options.HttpsEnabled,

                // 安全提示：这些事实只有服务端知道，前端不该自己猜（猜错就是"以为安全了"）。
                // 只输出布尔与枚举，不涉及任何路径、账号或密钥。
                httpsActive = _runtime.HttpsActive,
                httpsMode = Settings.SettingsService.HttpsModeOf(_options),
                defaultPassword = isAdmin && _accounts.IsDefaultPassword,
                plaintextPassword = isAdmin && _accounts.UsesPlaintextPassword,
                auditEnabled = _options.AuditEnabled,
                anonymousWritable = isAdmin && _accounts.Anonymous.MaxAccess.HasFlag(Access.Write)
            });
        }
    }
}
