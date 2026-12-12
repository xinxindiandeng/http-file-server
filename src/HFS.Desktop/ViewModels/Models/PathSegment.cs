using System;
using CommunityToolkit.Mvvm.Input;

namespace HFS.Desktop.ViewModels
{
    /// <summary>面包屑的一段。命令挂在段上，XAML 里不必写祖先绑定。</summary>
    public sealed class PathSegment
    {
        public PathSegment(string name, string path, Action<string>? open)
        {
            Name = name;
            Path = path;
            Command = open == null ? null : new RelayCommand(() => open(path));
        }

        public string Name { get; }
        public string Path { get; }

        public IRelayCommand? Command { get; }
    }
}
