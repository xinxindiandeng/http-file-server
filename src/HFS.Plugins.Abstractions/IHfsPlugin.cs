using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace HFS.Plugins.Abstractions
{
    /// <summary>
    /// 插件契约。实现类放在插件目录下的 dll 里，宿主启动时自动发现并实例化。
    /// <para>
    /// 两个阶段与 ASP.NET Core 的 Startup 一致：先注册服务（构建容器前），
    /// 再挂中间件（容器已构建、路由之前）。插件不能调用 Map* 注册端点——
    /// 路由表在插件执行前已经冻结。
    /// </para>
    /// </summary>
    public interface IHfsPlugin
    {
        /// <summary>显示名，用于日志、启动清单与 /api/system/plugins</summary>
        string Name { get; }

        /// <summary>可选版本号</summary>
        string? Version { get; }

        /// <summary>注册依赖。抛出异常只会让该插件失效，不影响宿主启动。</summary>
        void ConfigureServices(IServiceCollection services, HfsPluginContext context);

        /// <summary>挂中间件。执行位置在虚拟主机之后、UseRouting 之前。</summary>
        void Configure(IApplicationBuilder app, HfsPluginContext context);
    }

    /// <summary>
    /// 传给插件的宿主信息。只给目录，不暴露宿主内部类型——
    /// 插件编进 HFS.Bootstrapper 会随宿主实现一起漂移，得不偿失。
    /// </summary>
    public sealed class HfsPluginContext
    {
        /// <summary>运行期数据目录（配置、证书、日志、上传临时文件都在其下）</summary>
        public string DataDirectory { get; init; } = string.Empty;

        /// <summary>插件目录（插件自己的附属文件也放这里）</summary>
        public string PluginsDirectory { get; init; } = string.Empty;

        /// <summary>
        /// 宿主服务容器。只在 <see cref="IHfsPlugin.Configure"/> 阶段可用；
        /// ConfigureServices 阶段容器尚未构建，为 null。
        /// </summary>
        public IServiceProvider? Services { get; init; }
    }

    /// <summary>已发现插件（含加载失败项）的只读快照。</summary>
    public sealed class PluginInfo
    {
        public string Name { get; init; } = string.Empty;
        public string? Version { get; init; }
        public string FileName { get; init; } = string.Empty;

        /// <summary>出错原因；为 null 表示加载成功</summary>
        public string? Error { get; set; }
    }
}
