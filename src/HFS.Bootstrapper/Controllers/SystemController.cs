using System;
using System.Linq;
using HFS.Bootstrapper.Network;
using HFS.Bootstrapper.Plugins;
using HFS.Bootstrapper.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 系统信息：本机可用地址、地址族、对外域名。
    /// <para>
    /// 为什么要服务端枚举而不是让前端猜：只有服务端知道自己实际绑在哪个地址族上，
    /// 也只有它能给出"这个地址是不是回环/链路本地"这类判断。前端拿 IP 字符串列表
    /// 自己拼标签，迟早出现"把 IPv6 链路本地地址标成内网"这种事。
    /// </para>
    /// <para>
    /// 枚举逻辑本身在 <see cref="LocalAddressProvider"/>：桌面端不走 HTTP，
    /// 直接调用同一个实现，避免"网页能选 IPv6、客户端选不到"。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/system")]
    [Authorize(Roles = "Admin")]
    public class SystemController : ControllerBase
    {
        private readonly HfsOptions _options;
        private readonly ServerRuntime _runtime;
        private readonly PluginHost _plugins;

        public SystemController(HfsOptions options, ServerRuntime runtime, PluginHost plugins)
        {
            _options = options;
            _runtime = runtime;
            _plugins = plugins;
        }

        /// <summary>监听地址候选列表（含 IPv4 与 IPv6）</summary>
        [HttpGet("addresses")]
        public IActionResult Addresses()
        {
            var candidates = LocalAddressProvider.Enumerate()
                .Select(a => new
                {
                    value = a.Value,
                    label = a.Label,
                    family = a.Family,
                    loopback = a.Loopback,
                    wildcard = a.Wildcard,
                    display = a.ToString(),
                })
                .ToList();

            return Ok(new
            {
                bindAddress = _options.BindAddress,
                bindSummary = _runtime.BindSummary,
                publicHost = _options.PublicHost ?? string.Empty,
                urls = _runtime.Urls,
                publicUrls = _runtime.PublicUrls.Length > 0 ? _runtime.PublicUrls : _runtime.Urls,
                candidates,
            });
        }

        /// <summary>已加载的插件。失败项也返回，便于从网页端确认"放了 dll 却没生效"的原因。</summary>
        [HttpGet("plugins")]
        public IActionResult Plugins()
        {
            return Ok(new
            {
                enabled = _options.PluginsEnabled,
                directory = _plugins.Directory,
                items = _plugins.Plugins.Select(p => new
                {
                    name = p.Name,
                    version = p.Version ?? string.Empty,
                    file = p.FileName,
                    loaded = p.Error is null,
                    error = p.Error,
                }).ToList(),
            });
        }
    }
}
