using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using HFS.Bootstrapper.Security;
using HFS.Core;
using HFS.Plugins.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace HFS.Bootstrapper.Plugins
{
    /// <summary>
    /// 极简插件宿主：扫描目录里每个 dll，找 <see cref="IHfsPlugin"/> 实现并执行两个阶段。
    /// <para>
    /// 单个插件坏掉只记告警并跳过——插件是外部产物，不能成为"服务起不来"的原因。
    /// 加载/实例化/注册各阶段都单独兜异常，定位问题时能看到是哪一步失败。
    /// </para>
    /// <para>
    /// 条目与元数据放在同一个列表里：早先分两个列表各存一半，失败项只进元数据表，
    /// 下标就会错位——后边的正常插件被跳过，错误还会记到别人头上（越界甚至让装配期抛异常）。
    /// </para>
    /// </summary>
    public sealed class PluginHost
    {
        private readonly HfsOptions _options;
        private readonly Action<string> _warn;
        private readonly List<PluginEntry> _entries = new();
        private readonly List<AssemblyLoadContext> _contexts = new();

        public PluginHost(HfsOptions options, Action<string> warn)
        {
            _options = options;
            _warn = warn;
            Directory = ResolveDirectory(options);
        }

        /// <summary>实际扫描的插件目录</summary>
        public string Directory { get; }

        /// <summary>已加载插件（含失败项），按名称排序</summary>
        public IReadOnlyList<PluginInfo> Plugins =>
            _entries.Select(entry => entry.Info).OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>扫描并加载插件目录。目录不存在时创建后返回，不算错误。</summary>
        public void Load()
        {
            if (!_options.PluginsEnabled) return;

            try
            {
                System.IO.Directory.CreateDirectory(Directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _warn($"无法创建插件目录 {Directory}：{e.Message}");
                return;
            }

            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.dll").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var context = new PluginLoadContext(System.IO.Path.GetDirectoryName(file)!);
                    _contexts.Add(context);
                    LoadFromAssembly(context.LoadFromAssemblyPath(System.IO.Path.GetFullPath(file)));
                }
                catch (BadImageFormatException)
                {
                    // 不是托管程序集（比如原生依赖），静默跳过
                }
                catch (Exception e)
                {
                    _entries.Add(new PluginEntry(new PluginInfo
                    {
                        Name = System.IO.Path.GetFileNameWithoutExtension(file),
                        FileName = System.IO.Path.GetFileName(file),
                        Error = e.Message,
                    }, plugin: null));
                    _warn($"插件 {System.IO.Path.GetFileName(file)} 加载失败：{e.Message}");
                }
            }
        }

        /// <summary>
        /// 从一个已加载的程序集里发现插件。单独暴露是为了自检能直接喂程序集，不依赖磁盘布局。
        /// </summary>
        public void LoadFromAssembly(Assembly assembly)
        {
            Type[] types;
            try
            {
                types = assembly.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types.Where(t => t is not null).Cast<Type>().ToArray();
            }

            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface || !typeof(IHfsPlugin).IsAssignableFrom(type)) continue;

                IHfsPlugin plugin;
                try
                {
                    plugin = (IHfsPlugin)Activator.CreateInstance(type)!;
                }
                catch (Exception e)
                {
                    var inner = e.InnerException ?? e;
                    _entries.Add(new PluginEntry(new PluginInfo
                    {
                        Name = type.FullName ?? type.Name,
                        FileName = System.IO.Path.GetFileName(assembly.Location),
                        Error = "实例化失败：" + inner.Message,
                    }, plugin: null));
                    _warn($"插件类型 {type.FullName} 实例化失败：{inner.Message}");
                    continue;
                }

                var info = new PluginInfo
                {
                    Name = string.IsNullOrWhiteSpace(plugin.Name) ? type.Name : plugin.Name,
                    Version = plugin.Version,
                    FileName = System.IO.Path.GetFileName(assembly.Location),
                };

                // 同名插件只留第一个：两个插件抢同一个名字，日志和接口里根本分不清谁是谁
                if (_entries.Any(entry => string.Equals(entry.Info.Name, info.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    _warn($"忽略重复插件 {info.Name}（{info.FileName}）");
                    continue;
                }

                _entries.Add(new PluginEntry(info, plugin));
            }
        }

        /// <summary>让每个插件往容器里注册自己的服务。</summary>
        public void ConfigureServices(IServiceCollection services)
        {
            var context = new HfsPluginContext
            {
                DataDirectory = HfsPaths.DataDirectory,
                PluginsDirectory = Directory,
            };

            foreach (var entry in _entries)
            {
                // 加载/实例化失败的条目没有插件实例，跳过而不是占一个位
                if (entry.Plugin is null) continue;
                if (entry.Info.Error is not null) continue;

                try
                {
                    entry.Plugin.ConfigureServices(services, context);
                }
                catch (Exception e)
                {
                    entry.Info.Error = "注册服务失败：" + e.Message;
                    _warn($"插件 {entry.Info.Name} 注册服务失败：{e.Message}");
                }
            }
        }

        /// <summary>按加载顺序挂插件中间件。调用点决定它们在管道里的位置。</summary>
        public void Configure(IApplicationBuilder app)
        {
            var context = new HfsPluginContext
            {
                DataDirectory = HfsPaths.DataDirectory,
                PluginsDirectory = Directory,
                Services = app.ApplicationServices,
            };

            foreach (var entry in _entries)
            {
                if (entry.Plugin is null || entry.Info.Error is not null) continue;

                try
                {
                    entry.Plugin.Configure(app, context);
                }
                catch (Exception e)
                {
                    entry.Info.Error = "挂载中间件失败：" + e.Message;
                    _warn($"插件 {entry.Info.Name} 挂载中间件失败：{e.Message}");
                }
            }
        }

        private static string ResolveDirectory(HfsOptions options)
        {
            if (!string.IsNullOrWhiteSpace(options.PluginsDirectory))
            {
                // 相对路径基于数据目录，与共享根的处理保持一致
                var configured = options.PluginsDirectory.Trim();
                return System.IO.Path.IsPathRooted(configured)
                    ? System.IO.Path.GetFullPath(configured)
                    : System.IO.Path.GetFullPath(System.IO.Path.Combine(HfsPaths.DataDirectory, configured));
            }

            return HfsPaths.Get("plugins");
        }

        private sealed class PluginEntry
        {
            public PluginEntry(PluginInfo info, IHfsPlugin? plugin)
            {
                Info = info;
                Plugin = plugin;
            }

            public PluginInfo Info { get; }

            /// <summary>加载/实例化失败时为 null</summary>
            public IHfsPlugin? Plugin { get; }
        }

        /// <summary>
        /// 插件隔离上下文：插件私有依赖从它自己的目录找，宿主程序集回落到默认上下文。
        /// HFS.* / System* / Microsoft.* 必须共享——否则同一个接口在两边是两个类型，
        /// 宿主看到的插件类型永远无法转换为 <see cref="IHfsPlugin"/>。
        /// </summary>
        private sealed class PluginLoadContext : AssemblyLoadContext
        {
            private readonly string _directory;

            public PluginLoadContext(string directory) : base(isCollectible: true)
            {
                _directory = directory;
            }

            protected override Assembly? Load(AssemblyName name)
            {
                var simple = name.Name;
                if (simple is null) return null;

                if (simple.StartsWith("HFS.", StringComparison.OrdinalIgnoreCase)
                    || simple.StartsWith("System", StringComparison.Ordinal)
                    || simple.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                    || simple.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
                    return null;

                // ponytail: 只在插件目录按文件名探测，不解析 NuGet 依赖图；
                // 插件需要更复杂的依赖布局时再引入 AssemblyDependencyResolver。
                var candidate = System.IO.Path.Combine(_directory, simple + ".dll");
                return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
            }
        }
    }
}
