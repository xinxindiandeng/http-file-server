using System;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 导航项。图标用几何字符而不是图标字体：Segoe MDL2 只在 Windows 有，
    /// 装到 Linux 上会变成一排方块，而这个项目本来就要跨平台跑。
    /// </summary>
    public sealed class NavItem
    {
        public NavItem(int index, string glyph, string title, string subtitle, bool adminOnly = false)
        {
            Index = index;
            Glyph = glyph;
            Title = title;
            Subtitle = subtitle;
            AdminOnly = adminOnly;
        }

        public int Index { get; }
        public string Glyph { get; }
        public string Title { get; }

        /// <summary>鼠标悬停说明：一句话讲清"这页是干什么的"</summary>
        public string Subtitle { get; }

        /// <summary>只有管理员能看到的页（设置、日志）</summary>
        public bool AdminOnly { get; }
    }
}
