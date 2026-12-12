namespace HFS.Desktop.ViewModels
{
    /// <summary>首页"共享路径"卡片的一行</summary>
    public sealed class SharedRootInfo
    {
        public SharedRootInfo(string name, string virtualPath, string? physical, bool canRead,
            int files, int folders, long bytes, string? problem)
        {
            Name = name;
            VirtualPath = virtualPath;
            Physical = physical ?? "—";
            CanRead = canRead;
            Files = files;
            Folders = folders;
            Bytes = bytes;
            Problem = problem;
        }

        public string Name { get; }
        public string VirtualPath { get; }
        public string Physical { get; }
        public bool CanRead { get; }
        public int Files { get; }
        public int Folders { get; }
        public long Bytes { get; }
        public string? Problem { get; }

        public string CountText => Problem != null
            ? Problem
            : string.Format("{0} 个文件 · {1} 个文件夹 · {2}", Files, Folders, FileRow.FormatSize(Bytes));
    }
}
