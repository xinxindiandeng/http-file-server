using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using HFS.Core.Dtos;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 共享路径树的一个节点。<para>
    /// 子目录按需加载：一次把整棵树 walk 完，在大目录（几万文件的素材盘）上会卡住界面，
    /// 而用户往往只想看根下第一层。
    /// </para>
    /// </summary>
    public sealed partial class FolderNode : ObservableObject
    {
        private readonly Func<string, CancellationToken, Task<System.Collections.Generic.IReadOnlyList<NodeDto>>>? _list;
        private readonly Action<FolderNode>? _onActivated;
        private bool _loaded;
        private int _loading;

        public FolderNode(
            string name, string virtualPath, bool canRead,
            Func<string, CancellationToken, Task<System.Collections.Generic.IReadOnlyList<NodeDto>>>? list = null,
            Action<FolderNode>? onActivated = null,
            string? hint = null,
            bool isPlaceholder = false)
        {
            Name = name;
            VirtualPath = virtualPath;
            CanRead = canRead;
            _list = list;
            _onActivated = onActivated;
            Hint = hint;
            IsPlaceholder = isPlaceholder;
        }

        public string Name { get; }
        public string VirtualPath { get; }

        /// <summary>没有读权限的目录仍然显示（否则用户以为目录不存在），但置灰且不可展开</summary>
        public bool CanRead { get; }

        /// <summary>挂载点的物理路径之类，作为第二行小字</summary>
        public string? Hint { get; }

        /// <summary>占位节点（空目录提示），不参与交互</summary>
        public bool IsPlaceholder { get; }

        public ObservableCollection<FolderNode> Children { get; } = new();

        private bool _isExpanded;
        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (!SetProperty(ref _isExpanded, value)) return;
                if (value) _ = LoadAsync();
            }
        }

        /// <summary>加载失败的提示。直接显示在节点下方，比只写一行日志更容易被看见。</summary>
        [ObservableProperty]
        private string? _error;

        public bool HasChildren => Children.Count > 0;

        public async Task LoadAsync(CancellationToken cancellationToken = default)
        {
            if (_loaded || _list == null || !CanRead) return;

            // 展开/折叠点得快时会并发进来两次，第二次必须直接退出，
            // 否则子项会被加两遍（树里出现重复目录）
            if (Interlocked.Exchange(ref _loading, 1) == 1) return;

            try
            {
                var items = await _list(VirtualPath, cancellationToken).ConfigureAwait(true);
                Children.Clear();

                foreach (var folder in items.Where(i => i.IsFolder)
                             .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    Children.Add(new FolderNode(
                        folder.Name, folder.VirtualPath, canRead: true, _list, _onActivated,
                        hint: folder.IsMount ? "挂载点" : null));
                }

                if (Children.Count == 0)
                {
                    // 空目录给一条提示：展开后一片空白，用户分不清"空"和"没加载出来"
                    Children.Add(new FolderNode("（没有子目录）", string.Empty, false,
                        isPlaceholder: true));
                }

                _loaded = true;
                Error = null;
            }
            catch (Exception e)
            {
                Error = "读取失败：" + e.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _loading, 0);
            }
        }

        /// <summary>强制重新加载（上传完成、删除之后刷新）</summary>
        public void Invalidate() => _loaded = false;

        public void Activate()
        {
            if (IsPlaceholder) return;
            _onActivated?.Invoke(this);
        }
    }
}
