using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HFS.Bootstrapper;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Hosting;

namespace HFS.Server
{
    /// <summary>
    /// 控制台宿主。
    /// 只负责"启动 / 报告 / 退出码"，配置解析与管道装配全部交给 HfsWebHost，
    /// 避免宿主与库各读一份配置导致行为不一致。
    /// </summary>
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            var webHost = new HfsWebHost();

            try
            {
                var app = webHost.Build(args);
                await app.StartAsync();

                Console.WriteLine("HFS HTTP File Server");
                Console.WriteLine("  数据目录 : " + HFS.Core.HfsPaths.DataDirectory);
                Console.WriteLine("  共享目录 : " + webHost.ResolvedRootPath);
                Console.WriteLine("  监听地址 : " + string.Join(", ", webHost.ResolvedUrls));

                if (Directory.Exists(webHost.ResolvedRootPath))
                {
                    var count = 0;
                    try
                    {
                        count = Directory.GetFileSystemEntries(webHost.ResolvedRootPath).Length;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // 仅用于展示
                    }
                    Console.WriteLine($"  根目录条目: {count}");
                }

                foreach (var account in webHost.AccountSummary)
                    Console.WriteLine("  账号     : " + account);

                if (webHost.PluginSummary.Count > 0)
                {
                    Console.WriteLine("  插件     : " + string.Join(", ", webHost.PluginSummary.Select(p =>
                        p.Error is null ? $"{p.Name}{(p.Version is null ? "" : " " + p.Version)}" : $"{p.Name}(失败)")));
                }

                foreach (var warning in webHost.StartupWarnings)
                    Console.WriteLine("  [警告] " + warning);

                Console.WriteLine();
                Console.WriteLine("按 Ctrl+C 停止。");
                Console.WriteLine();

                await app.WaitForShutdownAsync();
                return 0;
            }
            catch (Exception e) when (e is IOException && e.InnerException is AddressInUseException)
            {
                // 端口被占用是最常见的启动失败：给出可操作的提示，而不是一屏堆栈后进程消失
                Console.Error.WriteLine("启动失败：监听端口已被占用。");
                Console.Error.WriteLine("请关闭占用该端口的程序，或修改 appsettings.json 的 Hfs:Port / Hfs:BindAddress。");
                Console.Error.WriteLine("（也可用环境变量 HFS_Hfs__Port 临时指定端口）");
                return 2;
            }
            catch (HFS.Bootstrapper.Security.InvalidBindAddressException e)
            {
                // 监听地址写错（最常见：把域名填进了 BindAddress）时，
                // 静默回落"所有接口"会把内网服务暴露到全网，所以这里必须硬失败
                Console.Error.WriteLine("启动失败：" + e.Message);
                Console.Error.WriteLine("修改 appsettings.json 的 Hfs:BindAddress，或环境变量 HFS_Hfs__BindAddress。");
                return 2;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("启动失败：" + e.Message);
                return 1;
            }
        }
    }
}
