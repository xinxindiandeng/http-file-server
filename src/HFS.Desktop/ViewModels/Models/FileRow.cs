using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Core.Dtos;

namespace HFS.Desktop.ViewModels
{
    /// <summary>文件列表里的一行</summary>
    public sealed partial class FileRow : ObservableObject
    {
        public FileRow(NodeDto node, bool canWrite)
        {
            Name = node.Name;
            VirtualPath = node.VirtualPath;
            IsFolder = node.IsFolder;
            Size = node.Size;
            CanWrite = canWrite;
            IsMount = node.IsMount;
            Description = node.Description;

            SizeText = node.IsFolder ? "—" : FormatSize(node.Size);
            ModifiedText = node.Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "—";
            KindText = node.IsFolder ? (node.IsMount ? "挂载目录" : "文件夹") : DescribeKind(node.Name);
        }

        public string Name { get; }
        public string VirtualPath { get; }
        public bool IsFolder { get; }
        public long Size { get; }
        public bool CanWrite { get; }
        public bool IsMount { get; }
        public string? Description { get; }

        public string SizeText { get; }
        public string ModifiedText { get; }
        public string KindText { get; }

        /// <summary>列表左侧的几何字符图标：不依赖图标字体，跨平台不会变成方块</summary>
        public string Glyph => IsFolder ? (IsMount ? "◈" : "▣") : "▤";

        /// <summary>勾选"要下载这个"</summary>
        [ObservableProperty]
        private bool _isSelected;

        /// <summary>是否已在下载清单里（重复加入时提示，而不是加两份）</summary>
        [ObservableProperty]
        private bool _inQueue;

        [RelayCommand]
        private void Toggle() => IsSelected = !IsSelected;

        public static string FormatSize(long bytes)
        {
            if (bytes < 0) return "—";
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            var unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0
                ? bytes + " B"
                : value.ToString(value >= 100 ? "0" : "0.0") + " " + units[unit];
        }

        private static string DescribeKind(string name)
        {
            var ext = Path.GetExtension(name);
            return string.IsNullOrEmpty(ext) ? "文件" : ext.TrimStart('.').ToUpperInvariant() + " 文件";
        }
    }
}
