using Avalonia.Controls;
using Avalonia.Media;

namespace HFS.Desktop.Views
{
    /// <summary>主窗口只负责搭壳：导航、顶栏、页面切换全部走绑定。</summary>
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            Opened += OnOpened;
        }

        /// <summary>
        /// 窗口底色是透明的，磨砂效果全靠系统级模糊（Acrylic）。
        /// 系统没给（非 Windows、或远程桌面等场景被禁用）就退回实底，
        /// 否则整个窗口会变成直接透视桌面的文字层。
        /// </summary>
        private void OnOpened(object? sender, System.EventArgs e)
        {
            if (ActualTransparencyLevel != WindowTransparencyLevel.None)
                return;

            UseSolidBackdrop();
        }

        /// <summary>
        /// 把透明底换成实底。
        /// <para>
        /// 除了"系统没有 Acrylic"这条正路，截图钩子也要用：<c>RenderTargetBitmap</c> 是离屏渲染，
        /// 拿不到系统模糊层，压在透明底上的文字会被切掉一半——窗口里看是好的，截出来是坏的。
        /// </para>
        /// </summary>
        public void UseSolidBackdrop()
        {
            if (this.TryFindResource("PageBg", out var fallback) && fallback is IBrush brush)
                Background = brush;
        }
    }
}
