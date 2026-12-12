using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.RateLimiting;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Services;
using HFS.Bootstrapper.Settings;
using HFS.Core;
using HFS.Core.Transfers;
using HFS.Core.Uploads;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HFS.Bootstrapper.Web
{
    /// <summary>依赖注册：把“跨请求状态”的对象一次建好并共享。</summary>
    internal static class WebHostServices
    {
        public static AccountStore Configure(
            WebApplicationBuilder builder, HfsOptions options, X509Certificate2? certificate,
            ServerRuntime runtime, List<string> warnings)
        {
            var services = builder.Services;

            // 配置只存在一个实例：绑定一次、解析一次，然后把同一个对象交给所有消费者。
            // 换成 IOptions<HfsOptions> 会让容器再绑一份，而那份的 RootPath 仍是未解析的相对路径
            // ——同一个配置键在两个地方有两个值，这种不一致只会在出问题那天被发现。
            services.AddSingleton(options);

            // 大文件上传是文件服务器的核心场景：Kestrel 默认 30MB 上限会让上传在中途被 413 掐断，
            // 因此把上限与配置对齐（0 = 不限制，与上游 HFS 的行为一致）
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Limits.MaxRequestBodySize = options.MaxUploadBytes > 0 ? options.MaxUploadBytes : null;
                kestrel.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
                kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
            });

            services.AddControllers()
                .AddApplicationPart(typeof(HfsWebHost).Assembly);

            // 文件系统服务：单例（无状态，只持有根路径与挂载表）
            var files = new FileSystemService(options.RootPath, options.FollowSymlinks);

            var mounts = (options.VirtualFolders ?? new List<VirtualFolderOptions>())
                .Select(v => new VirtualMount(v.Name, v.Path))
                .ToList();

            if (mounts.Count > 0)
            {
                foreach (var problem in files.SetMounts(mounts)) warnings.Add(problem);
            }

            services.AddSingleton(files);

            // 断点续传的临时目录放在数据目录下：和证书、密钥放在一起，
            // 用户备份/迁移时不会漏掉半个上传；也不用猜系统临时目录在哪个盘
            var uploadTemp = HfsPaths.Get("uploads-tmp");
            services.AddSingleton(new UploadSessionStore(uploadTemp, options.UploadSessionHours));

            // 下载并发池：单例，因为它持有“谁在传、谁在排队”的跨请求状态。
            // 限额从配置初始化，之后由设置页热更新（改并发上限不需要重启）
            var downloads = new DownloadScheduler();
            downloads.UpdateLimits(new TransferLimits
            {
                MaxConcurrent = options.MaxConcurrentDownloads,
                MaxPerUser = options.MaxDownloadsPerUser,
                MaxQueued = options.MaxQueuedDownloads,
                QueueTimeoutSeconds = options.DownloadQueueTimeoutSeconds,
            });
            services.AddSingleton(downloads);

            // 上传并发池：与下载分开计额，避免一个人开满上传把别人的下载挤进队列。
            // 配置同样热更新，不需要重启。
            var uploads = new UploadScheduler();
            uploads.UpdateLimits(new TransferLimits
            {
                MaxConcurrent = options.MaxConcurrentUploads,
                MaxPerUser = options.MaxUploadsPerUser,
                MaxQueued = options.MaxQueuedUploads,
                QueueTimeoutSeconds = options.UploadQueueTimeoutSeconds,
            });
            services.AddSingleton(uploads);

            // 秒传内容索引 + 上传收尾任务队列：
            // complete 只做零拷贝改名与投递，指纹计算/索引登记交给后台单消费者，
            // 否则大文件"传完还要再读一遍头尾"会卡在最后一个请求上。
            var uploadIndex = new UploadIndex(HfsPaths.Get("upload-index.jsonl"));
            services.AddSingleton(uploadIndex);

            var uploadJobs = new UploadJobQueue(uploadIndex);
            services.AddSingleton(uploadJobs);
            services.AddHostedService(_ => new UploadJobsHost(uploadJobs));

            // 凭证与令牌在“构建期”实例化，而不是放进 DI factory：
            // 放进 factory 的话，启动告警要等到第一次登录才被写进 warnings，
            // 而那时告警早已打印完 —— 等于从未告警。
            var accounts = new AccountStore(options, warnings.Add);
            services.AddSingleton(accounts);
            services.AddSingleton<PermissionService>();

            // 运行期事实、审计、登录锁定、设置存储：全部单例。
            // 它们持有跨请求状态（失败计数、计数快照、写入队列），每次请求新建一份等于没有状态。
            services.AddSingleton(runtime);
            services.AddSingleton(new AuditLog(options, runtime.AuditDirectory, warnings.Add));
            services.AddSingleton(new LoginThrottle(options));

            var settingsStore = new SettingsStore(options);
            services.AddSingleton(settingsStore);
            services.AddSingleton<SettingsService>();

            // 动态 DNS：状态单例给设置页读；后台任务每轮重读配置，改地址/间隔无需重启。
            services.AddSingleton(new DdnsState());
            services.AddHostedService<DdnsUpdater>();

            var keyFilePath = HfsPaths.Get("hfs-jwt.key");
            var resolvedKey = JwtKeyProvider.Resolve(options.JwtSecret, keyFilePath, warnings.Add);
            if (resolvedKey.IsGenerated)
                warnings.Add($"JWT 签名密钥来自 {resolvedKey.Origin}（未在配置中提供，自动生成以保证令牌不可伪造）。");

            services.AddSingleton(new JwtTokenService(resolvedKey.Key, options.TokenLifetimeDays));

            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(jwt =>
                {
                    jwt.RequireHttpsMetadata = false;   // 允许局域网明文 HTTP 部署
                    jwt.SaveToken = false;
                    jwt.TokenValidationParameters = JwtTokenService.BuildValidationParameters(resolvedKey.Key);
                    jwt.Events = new JwtBearerEvents
                    {
                        // 口令版本校验：改过口令之后，签发时带了旧 pv 的令牌立刻作废。
                        // 不做这一步的话，“改口令踢掉所有旧会话”只是心理安慰——
                        // 别人手里那把 7 天有效的令牌照样能用。
                        OnTokenValidated = ctx =>
                        {
                            var name = ctx.Principal?.Identity?.Name;
                            var claim = ctx.Principal?.FindFirst(JwtTokenService.PasswordVersionClaim)?.Value;
                            var current = accounts.PasswordVersionOf(name);

                            if (!int.TryParse(claim, out var version) || version != current)
                                ctx.Fail("口令已变更或账号已删除，令牌作废");

                            return System.Threading.Tasks.Task.CompletedTask;
                        },
                        OnChallenge = ctx =>
                        {
                            // 不返回 WWW-Authenticate 里多余的细节，仅给 401 + 简短说明
                            ctx.HandleResponse();
                            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            ctx.Response.ContentType = "application/problem+json";
                            return ctx.Response.WriteAsync(
                                "{\"title\":\"未认证\",\"status\":401,\"detail\":\"需要登录后才能执行此操作\"}");
                        }
                    };
                });

            services.AddAuthorization();

            if (options.UseHttpsRedirection && certificate != null && !options.HttpsOnly)
            {
                // 307 而不是 301：301 会被浏览器永久缓存，临时关掉 HTTPS 就再也回不来；
                // 且 307 保留请求方法与请求体，上传不会被降级成 GET
                services.AddHttpsRedirection(o =>
                {
                    o.HttpsPort = options.HttpsPort;
                    o.RedirectStatusCode = StatusCodes.Status307TemporaryRedirect;
                });
            }

            ConfigureRateLimiting(services, options);

            // 只压缩文本类响应。二进制/下载不压缩：会破坏 Range 语义且白耗 CPU
            services.AddResponseCompression(o =>
            {
                o.EnableForHttps = true;
                o.MimeTypes = new[]
                {
                    "text/plain", "text/html", "text/css", "text/javascript",
                    "application/javascript", "application/json", "image/svg+xml"
                };
            });

            return accounts;
        }

        /// <summary>
        /// 登录接口限流：固定窗口，按来源 IP 计。
        /// 全局限流跳过静态资源、下载/打包、上传分片——它们的开销在“字节数”而不是“请求数”。
        /// </summary>
        private static void ConfigureRateLimiting(IServiceCollection services, HfsOptions options)
        {
            services.AddRateLimiter(rate =>
            {
                rate.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                rate.AddPolicy(HfsWebHost.LoginRateLimitPolicy, context =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = options.LoginAttemptsPerFiveMinutes > 0
                                ? options.LoginAttemptsPerFiveMinutes
                                : 8,
                            Window = TimeSpan.FromMinutes(5),
                            QueueLimit = 0,
                            AutoReplenishment = true
                        }));

                if (options.RateLimitPerMinute > 0)
                {
                    rate.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    {
                        var path = context.Request.Path;

                        if (!path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                            return RateLimitPartition.GetNoLimiter("static");

                        if (path.StartsWithSegments("/api/filesystem/download", StringComparison.OrdinalIgnoreCase)
                            || path.StartsWithSegments("/api/filesystem/zip", StringComparison.OrdinalIgnoreCase)
                            || path.StartsWithSegments("/api/upload", StringComparison.OrdinalIgnoreCase))
                            return RateLimitPartition.GetNoLimiter("stream");

                        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                        return RateLimitPartition.GetSlidingWindowLimiter(ip, _ =>
                            new SlidingWindowRateLimiterOptions
                            {
                                PermitLimit = options.RateLimitPerMinute,
                                Window = TimeSpan.FromMinutes(1),
                                SegmentsPerWindow = 6,
                                QueueLimit = 0,
                                AutoReplenishment = true
                            });
                    });
                }
            });
        }
        /// <summary>
        /// 把 Core 里的上传任务队列挂到主机生命周期。
        /// Core 是零依赖项目，不认识 IHostedService，所以适配放在这里。
        /// </summary>
        private sealed class UploadJobsHost : IHostedService
        {
            private readonly UploadJobQueue _queue;

            public UploadJobsHost(UploadJobQueue queue) => _queue = queue;

            public Task StartAsync(CancellationToken cancellationToken)
            {
                _queue.Start();
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken) => _queue.StopAsync(cancellationToken);
        }
    }
}
