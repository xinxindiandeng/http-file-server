using System;
using System.Collections.Generic;

namespace HFS.Core.Dtos
{
    /// <summary>
    /// 对外传输模型。
    /// 不让响应直接暴露文件系统对象，是为了让三件事在类型层面成立、而不是靠"记得别写"：
    /// 1. 物理路径根本不存在于这个类型上，所以不可能泄露；
    /// 2. 没有父子互相引用，序列化不需要 ReferenceHandler；
    /// 3. Size / Modified 一定被序列化——JSON 按"声明类型"取成员，
    ///    用基类集合装派生类会静默丢掉派生属性（旧实现的 size 一直缺失就是这个原因）。
    /// </summary>
    public sealed class NodeDto
    {
        public string Name { get; init; } = string.Empty;

        /// <summary>虚拟路径，始终以 / 开头</summary>
        public string VirtualPath { get; init; } = string.Empty;

        public bool IsFolder { get; init; }

        /// <summary>文件字节数；文件夹恒为 0（不做递归求和，避免深树枚举）</summary>
        public long Size { get; init; }

        /// <summary>最后修改时间（UTC）</summary>
        public DateTimeOffset? Modified { get; init; }

        /// <summary>该目录项是 VFS 挂载点（指向站外物理目录），前端换个图标提示</summary>
        public bool IsMount { get; init; }

        /// <summary>descript.ion 里的注释；没有注释时为 null</summary>
        public string? Description { get; init; }
    }

    /// <summary>
    /// 目录清单。Total 是"过滤后、分页前"的总数，供前端渲染分页器。
    /// </summary>
    public sealed class FolderDto
    {
        public string Name { get; init; } = string.Empty;

        public string VirtualPath { get; init; } = "/";

        public IReadOnlyList<NodeDto> Children { get; init; } = Array.Empty<NodeDto>();

        /// <summary>匹配项总数（分页前）</summary>
        public int Total { get; init; }

        /// <summary>当前页码（从 1 开始）</summary>
        public int Page { get; init; } = 1;

        public int PageSize { get; init; } = 200;
    }

    /// <summary>目录列举的排序字段</summary>
    public enum NodeSort
    {
        Name = 0,
        Size = 1,
        Modified = 2
    }

    /// <summary>
    /// 目录列举选项。分页在服务端完成，避免大目录把整棵树塞进响应体。
    /// </summary>
    public sealed class ListOptions
    {
        public const int MaxPageSize = 1000;

        private int _page = 1;
        private int _pageSize = 200;

        public int Page
        {
            get => _page;
            set => _page = value < 1 ? 1 : value;
        }

        public int PageSize
        {
            get => _pageSize;
            set => _pageSize = value < 1 ? 200 : (value > MaxPageSize ? MaxPageSize : value);
        }

        public NodeSort Sort { get; set; } = NodeSort.Name;

        public bool Descending { get; set; }

        /// <summary>可选的名称过滤（服务端做，避免把 10 万条传到浏览器再过滤）</summary>
        public string? Filter { get; set; }

        /// <summary>
        /// 可选的可见性判断（虚拟路径、是否文件夹）。在排序与分页之前执行，
        /// 因此 <see cref="FolderDto.Total"/> 与分页都是"过滤后"的结果——
        /// 权限裁剪若留在拿到页数据之后，受限账号的 Total 会等于当前页可见数，第二页永远翻不到。
        /// 由宿主层传入（Core 不依赖账号模型）；为 null 表示全部可见。
        /// </summary>
        public Func<string, bool, bool>? Visible { get; set; }
    }
}
