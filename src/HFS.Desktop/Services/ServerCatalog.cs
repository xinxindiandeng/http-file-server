using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HFS.Bootstrapper;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Settings;
using HFS.Core;
using HFS.Core.Transfers;
using Microsoft.Extensions.DependencyInjection;

namespace HFS.Desktop.Services
{
    /// <summary>
    /// 服务层门面：把内嵌服务里客户端要用的服务一次取齐。
    /// ViewModel 只依赖这个快照，不直接摸 <see cref="HfsWebHost"/> 的容器。
    /// </summary>
    public sealed class ServerCatalog
    {
        public required FileSystemService Files { get; init; }
        public required AccountStore Accounts { get; init; }
        public required JwtTokenService Tokens { get; init; }
        public required DownloadScheduler Downloads { get; init; }
        public SettingsService? Settings { get; init; }
        public required string ResolvedRoot { get; init; }
        public required IReadOnlyList<(string Name, string? Hint)> VirtualFolders { get; init; }

        public static ServerCatalog? From(HfsWebHost host)
        {
            var services = host.Services;
            if (services == null) return null;

            var files = services.GetService<FileSystemService>();
            var accounts = services.GetService<AccountStore>();
            var tokens = services.GetService<JwtTokenService>();
            var downloads = services.GetService<DownloadScheduler>();
            if (files == null || accounts == null || tokens == null || downloads == null) return null;

            var folders = (host.Options?.VirtualFolders ?? new List<VirtualFolderOptions>())
                .Select(v => (v.Name, (string?)v.Path))
                .ToList();

            return new ServerCatalog
            {
                Files = files,
                Accounts = accounts,
                Tokens = tokens,
                Downloads = downloads,
                Settings = services.GetService<SettingsService>(),
                ResolvedRoot = host.ResolvedRootPath,
                VirtualFolders = folders
            };
        }
    }
}
