using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 安全响应头中间件。
    /// <para>
    /// 其中 CSP 是"存储型 XSS 的最后一道闸"：即使前端某处忘了转义，
    /// <c>script-src 'self'</c> 也会挡住内联脚本与外部注入脚本的执行。
    /// </para>
    /// </summary>
    public static class SecurityHeadersExtensions
    {
        /// <summary>
        /// 严格 CSP：只允许同源资源，禁止内联脚本/样式、禁止被 iframe 嵌套、禁止 object 插件。
        /// 前后端因此约定：所有脚本与样式都必须放在独立文件里，不允许 style="..." 属性。
        /// </summary>
        private const string ContentSecurityPolicy =
            "default-src 'self'; " +
            "base-uri 'none'; " +
            "object-src 'none'; " +
            "frame-ancestors 'none'; " +
            "form-action 'self'; " +
            "img-src 'self' data: blob:; " +
            "font-src 'self'; " +
            "style-src 'self'; " +
            "script-src 'self'; " +
            "connect-src 'self'; " +
            "media-src 'self' blob:";

        public static IApplicationBuilder UseHfsSecurityHeaders(this IApplicationBuilder app, bool enableHsts)
        {
            return app.Use(async (context, next) =>
            {
                var headers = context.Response.Headers;

                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=(), payment=()";
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                headers["Cross-Origin-Resource-Policy"] = "same-origin";

                // 下载接口不加 CSP：它返回的是用户文件，加了也没有意义，
                // 反而会让"另存为"外的直接打开行为变得难以预料
                if (!context.Request.Path.StartsWithSegments("/api/filesystem/download", StringComparison.OrdinalIgnoreCase))
                {
                    headers["Content-Security-Policy"] = ContentSecurityPolicy;
                }

                if (enableHsts && context.Request.IsHttps)
                {
                    headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
                }

                // 去掉服务器指纹，减少针对性扫描
                headers.Remove("Server");
                headers.Remove("X-Powered-By");

                await next();
            });
        }
    }
}
