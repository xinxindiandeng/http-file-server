using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Core;
using HFS.Core.Dtos;

namespace HFS.Desktop.Services
{
    /// <summary>
    /// 客户端列目录。走的是服务端同一个 <see cref="FileSystemService"/>，
    /// 但必须按"当前预览身份"再裁一遍——否则切到访客后，树里仍会列出他没权限的目录名。
    /// </summary>
    public sealed class FileBrowser
    {
        private readonly FileSystemService _files;
        private readonly SessionIdentity _identity;

        public FileBrowser(FileSystemService files, SessionIdentity identity)
        {
            _files = files;
            _identity = identity;
        }

        public async Task<IReadOnlyList<NodeDto>> ListAsync(string path, CancellationToken cancellationToken)
        {
            var dto = await _files
                .ListAsync(path, new ListOptions { PageSize = 500, Sort = NodeSort.Name }, cancellationToken)
                .ConfigureAwait(true);

            var children = dto?.Children ?? (IReadOnlyList<NodeDto>)Array.Empty<NodeDto>();
            var account = _identity.Account;
            if (account == null || account.IsAdmin) return children;
            return children.Where(c => account.CanSee(c.VirtualPath, c.IsFolder)).ToList();
        }

        public Task<IReadOnlyList<NodeDto>> ListAsync(string path)
            => ListAsync(path, CancellationToken.None);
    }
}
