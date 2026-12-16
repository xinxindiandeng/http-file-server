using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Settings;
using HFS.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HFS.Bootstrapper.Web
{
    /// <summary>请求管道：异常兜底、安全头、静态资源、路由与 SPA 回退。</summary>
    internal static class WebHostPipeline
    {
        public static void Configure(
            WebApplication app, HfsOptions options, ServerRuntime runtime, bool httpsActive,
            System.Collections.Generic.List<string> warnings, Plugins.PluginHost? plugins = null)
        {
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HFS");

            // 必须放在最前：后续限流、审计、HTTPS 判断都依赖真实的客户端 IP / 协议
            ConfigureForwardedHeaders(app, options, logger);
            ConfigureExceptionHandler(app, logger);
            ConfigureHttps(app, options, runtime, httpsActive, warnings);
            ConfigureGeoFirewall(app, options, logger);

            app.UseResponseCompression();
            ConfigureStaticFiles(app);

            // 虚拟主机：必须在任何文件接口之前生效，按 Host 切换共享根
            ConfigureVirtualHosts(app, options);

            // 插件中间件：在虚拟主机之后、路由之前——能看到正确的共享根，
            // 也能短路请求，但不能再注册端点（路由表此时已冻结）
            plugins?.Configure(app);

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();

            app.MapControllers();

            ConfigureSpaFallback(app);
        }

        /// <summary>
        /// 地理防火墙：按来源国家放行/拒绝。名单为空时完全不挂中间件（每个请求零开销）。
        /// 数据文件与名单都是启动期配置，修改后重启生效——与 VFS 挂载一致。
        /// </summary>
        private static void ConfigureGeoFirewall(WebApplication app, HfsOptions options, ILogger logger)
        {
            var blocked = GeoIpFirewall.ParseCountries(options.GeoBlockedCountries);
            var allowed = GeoIpFirewall.ParseCountries(options.GeoAllowedCountries);
            if (blocked.Count == 0 && allowed.Count == 0) return;

            if (string.IsNullOrWhiteSpace(options.GeoIpDataFile))
            {
                logger.LogWarning("配置了地理防火墙名单，但未设置 Hfs:GeoIpDataFile，规则不会生效。");
                return;
            }

            var configured = options.GeoIpDataFile!.Trim();
            var path = Path.IsPathRooted(configured) ? Path.GetFullPath(configured) : HfsPaths.Get(configured);
            var database = GeoIpFirewall.TryLoad(path, out var error);
            if (database is null)
            {
                // 配了名单却静默放行是最坏的结果，这里降级为"不启用"并明确报警
                logger.LogError("地理防火墙未启用：{Error}", error);
                return;
            }

            logger.LogInformation(
                "已启用地理防火墙：{Segments} 条 IPv4 段，白名单 [{Allowed}]，黑名单 [{Blocked}]",
                database.Count, string.Join(",", allowed), string.Join(",", blocked));

            app.Use(async (context, next) =>
            {
                var address = context.Connection.RemoteIpAddress;
                if (address is not null && database.IsBlocked(address, blocked, allowed))
                {
                    logger.LogWarning("地理防火墙拒绝 {Ip}（{Country}）请求 {Path}",
                        address, database.FindCountry(address) ?? "未知", context.Request.Path);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "application/problem+json; charset=utf-8";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        type = "about:blank",
                        title = "该地区禁止访问",
                        status = StatusCodes.Status403Forbidden,
                        traceId = context.TraceIdentifier
                    });
                    return;
                }

                await next(context);
            });
        }

        /// <summary>
        /// 按 Host 切换共享根。只用显式配置映射，未匹配的主机继续用默认根；
        /// 只影响文件接口（FileSystemService），Web UI 静态资源始终来自程序目录。
        /// </summary>
        private static void ConfigureVirtualHosts(WebApplication app, HfsOptions options)
        {
            var files = app.Services.GetRequiredService<FileSystemService>();

            // 始终挂中间件：虚拟主机可以在设置页热开启，管道建好后不能再补注册。
            // 列表为空时每请求只做一次空判断，开销可忽略。
            app.Use(async (context, next) =>
            {
                if (options.VirtualHosts is not { Count: > 0 })
                {
                    await next(context);
                    return;
                }

                var root = VirtualHostRule.Resolve(options.VirtualHosts, context.Request.Host.Host);
                if (root is null)
                {
                    await next(context);
                    return;
                }

                // 必须用 using：AsyncLocal 会随执行上下文流动，不还原会污染后续请求
                using (files.UseRoot(root))
                {
                    await next(context);
                }
            });
        }

        /// <summary>
        /// 只有显式配置了可信代理才采信 <c>X-Forwarded-*</c>。
        /// <para>
        /// 默认不信任任何来源：转发头是纯文本，任何人都能伪造；
        /// 若默认开启，攻击者可以用 <c>X-Forwarded-For</c> 轮换 IP 绕过登录限流。
        /// </para>
        /// </summary>
        private static void ConfigureForwardedHeaders(WebApplication app, HfsOptions options, ILogger logger)
        {
            var entries = (options.TrustedProxies ?? new System.Collections.Generic.List<string>())
                .Select(item => item?.Trim())
                .Where(item => !string.IsNullOrEmpty(item))
                .ToList();
            if (entries.Count == 0) return;

            var forwarded = new ForwardedHeadersOptions
            {
                // 不处理 X-Forwarded-Host：Host 头能影响生成的绝对链接，信任范围越小越安全
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            };
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();

            foreach (var entry in entries)
            {
                if (IPAddress.TryParse(entry, out var address))
                {
                    forwarded.KnownProxies.Add(address);
                }
                else if (System.Net.IPNetwork.TryParse(entry, out var network))
                {
                    forwarded.KnownIPNetworks.Add(network);
                }
                else
                {
                    logger.LogWarning("忽略无法解析的可信代理地址：{Entry}", entry);
                }
            }

            logger.LogInformation("已启用反向代理转发头，可信代理：{Proxies}", string.Join(", ", entries));
            app.UseForwardedHeaders(forwarded);
        }

        /// <summary>全局异常兜底：只回 ProblemDetails，绝不把 ex.Message/堆栈回给客户端。</summary>
        private static void ConfigureExceptionHandler(WebApplication app, ILogger logger)
        {
            app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
            {
                var feature = context.Features.Get<IExceptionHandlerFeature>();
                var ex = feature?.Error;

                var status = ex switch
                {
                    // 401 与 403 必须分开：前端只对 401 弹登录框
                    AuthenticationRequiredException => StatusCodes.Status401Unauthorized,
                    UnauthorizedAccessException => StatusCodes.Status403Forbidden,
                    FileNotFoundException => StatusCodes.Status404NotFound,
                    ArgumentException => StatusCodes.Status400BadRequest,
                    InvalidOperationException => StatusCodes.Status409Conflict,
                    OperationCanceledException => StatusCodes.Status499ClientClosedRequest,
                    _ => StatusCodes.Status500InternalServerError
                };

                // 4xx 是鉴权与参数校验的正常出口，不是“未处理异常”：
                // 一个没有 /docs 权限的账号只要停在页面上，每个请求都会打一条堆栈，
                // 真正需要看的 500 反而被淹掉。这里按状态分级，且 4xx 不带堆栈。
                if (status >= StatusCodes.Status500InternalServerError)
                {
                    logger.LogError(ex, "请求失败 {Method} {Path} → {Status}",
                        context.Request.Method, context.Request.Path, status);
                }
                else if (status == StatusCodes.Status499ClientClosedRequest)
                {
                    // 浏览器取消下载（关标签页、按停止）走这里，是正常行为
                    logger.LogDebug("客户端已断开 {Method} {Path}", context.Request.Method, context.Request.Path);
                }
                else
                {
                    logger.LogWarning("请求被拒绝 {Method} {Path} → {Status}: {Reason}",
                        context.Request.Method, context.Request.Path, status, ex?.Message);
                }

                context.Response.Clear();
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/problem+json; charset=utf-8";

                var title = status switch
                {
                    401 => "需要登录",
                    403 => "无权访问该路径",
                    404 => "路径不存在",
                    400 => "请求参数不合法",
                    409 => "操作冲突（目标名称已存在等）",
                    499 => "客户端已断开",
                    _ => "服务器内部错误"
                };

                await context.Response.WriteAsJsonAsync(new
                {
                    type = "about:blank",
                    title,
                    status,
                    traceId = context.TraceIdentifier
                });
            }));
        }

        private static void ConfigureHttps(
            WebApplication app, HfsOptions options, ServerRuntime runtime, bool httpsActive,
            System.Collections.Generic.List<string> warnings)
        {
            // HSTS：只有“HTTPS 是唯一/主要通道”且证书可信时才发。
            // 自签名 + HSTS 会让浏览器一年内拒绝访问该主机（连“继续访问”都不给），
            // 而自签名恰恰是内网部署的默认状态——默认发等于把用户锁在门外。
            var selfSigned = runtime.CertificateSelfSigned;
            var hsts = options.HstsEnabled
                       ?? (httpsActive && !selfSigned && (options.HttpsOnly || options.UseHttpsRedirection));

            if (!hsts && httpsActive && selfSigned && (options.HttpsOnly || options.UseHttpsRedirection))
            {
                warnings.Add(
                    "未发送 HSTS：当前使用自签名证书，开启 HSTS 会让浏览器长期拒绝访问本机。换成正式证书后可用 Hfs:HstsEnabled=true 打开。");
            }

            app.UseHfsSecurityHeaders(enableHsts: hsts);

            if (options.UseHttpsRedirection && httpsActive && !options.HttpsOnly)
            {
                // 端口在 ConfigureServices 里通过 AddHttpsRedirection 配置（这个重载在 .NET 10 里已不存在）
                app.UseHttpsRedirection();
            }
        }

        private static void ConfigureStaticFiles(WebApplication app)
        {
            // 静态资源：HTML 不缓存（改版立即生效），带指纹的库文件长缓存
            app.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = ctx =>
                {
                    var headers = ctx.Context.Response.Headers;
                    var path = ctx.Context.Request.Path.Value ?? string.Empty;

                    if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path is "/" or "")
                        headers["Cache-Control"] = "no-cache, must-revalidate";
                    else if (path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase))
                        headers["Cache-Control"] = "public, max-age=604800";   // 7 天
                    else
                        // 自己的 js/css 没有指纹，长缓存会让升级后的页面继续跑旧脚本
                        headers["Cache-Control"] = "no-cache, must-revalidate";
                }
            });

            // 主题覆盖：把 theme.css 放进 <数据目录>/custom/ 即可生效，升级不会覆盖。
            // 只暴露 custom 子目录——直接挂数据目录会把设置文件、JWT 密钥、审计日志一并公开。
            try
            {
                var customDir = HfsPaths.Get("custom");
                Directory.CreateDirectory(customDir);
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(customDir),
                    RequestPath = "/custom",
                    OnPrepareResponse = ctx =>
                        ctx.Context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate"
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 主题目录不可用只是少一项定制能力，不该让服务起不来
            }
        }

        /// <summary>
        /// SPA 回退。只对非 /api 路径生效——
        /// 否则未实现的 API 会被 index.html 顶成 200 HTML，客户端拿到“成功”的空解析。
        /// </summary>
        private static void ConfigureSpaFallback(WebApplication app)
        {
            var indexPath = Path.Combine(app.Environment.WebRootPath ?? AppContext.BaseDirectory, "index.html");
            app.MapFallback(async context =>
            {
                var path = context.Request.Path;
                var isApi = path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);

                // 缺失的静态资源（/lib、/custom 或带扩展名的路径）必须回 404：
                // 回 200 + index.html 会让浏览器把 HTML 当脚本解析，报错指向语法而不是“文件不存在”
                var looksLikeAsset = path.StartsWithSegments("/lib", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/custom", StringComparison.OrdinalIgnoreCase)
                    || Path.HasExtension(path.Value ?? string.Empty);

                if (isApi || looksLikeAsset)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    context.Response.ContentType = "application/problem+json; charset=utf-8";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        type = "about:blank",
                        title = isApi ? "接口不存在" : "资源不存在",
                        status = 404,
                        traceId = context.TraceIdentifier
                    });
                    return;
                }

                var info = new FileInfo(indexPath);
                if (!info.Exists)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                // 首页是每次导航与刷新都要请求的唯一"没有验证器"的资源：静态文件和 API
                // 都带 ETag，只有它每次整份重传。补上大小+时间派生的 ETag 与 Last-Modified，
                // 未改动时回 304（浏览器连 HTML 都不重新解析）。
                var lastModified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                var etag = ConditionalRequest.BuildETag(info.Length, lastModified);
                var headers = context.Response.Headers;
                headers["Cache-Control"] = "no-cache, must-revalidate";
                headers["ETag"] = etag;
                headers["Last-Modified"] = lastModified.ToString("R");

                if (ConditionalRequest.IsNotModified(
                        context.Request.Headers.IfNoneMatch.ToString(),
                        context.Request.Headers.IfModifiedSince.ToString(),
                        etag, lastModified))
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }

                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.SendFileAsync(indexPath);
            });
        }
    }
}
