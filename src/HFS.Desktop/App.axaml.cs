using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CommunityToolkit.Mvvm.Input;
using HFS.Desktop.ViewModels;
using HFS.Desktop.Views;

namespace HFS.Desktop
{
    /// <summary>
    /// Avalonia 应用入口：窗口、托盘，以及启动内嵌 Web 服务。
    /// 服务生命周期在 <see cref="Services.ServerSession"/>，这里只做宿主该做的事。
    /// </summary>
    public partial class App : Avalonia.Application
    {
        private ShellViewModel? _viewModel;
        private MainWindow? _window;
        private TrayIcon? _tray;

        /// <summary>真正的退出（托盘菜单/截图钩子）。没有它，关闭窗口时"收进托盘"会把退出也拦下来</summary>
        private volatile bool _exitRequested;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                _viewModel = new ShellViewModel();

                _window = new MainWindow { DataContext = _viewModel };
                desktop.MainWindow = _window;
                _window.Show();

                // 关闭按钮默认不退出：隐藏窗口继续在后台提供文件服务，
                // 只有托盘菜单的"退出"才真正结束进程（设置里可关掉这个行为）
                _window.Closing += (_, e) =>
                {
                    if (_exitRequested || !_viewModel.MinimizeToTray) return;
                    e.Cancel = true;
                    _window.Hide();
                    _viewModel.Log("已隐藏到托盘，文件服务继续运行。");
                };

                CreateTray(desktop);

                // 关闭时先优雅停止 Web 服务（让进行中的下载收尾），再退出进程
                desktop.ShutdownRequested += OnShutdownRequested;

                ScheduleSelfCheckIfRequested(desktop);

                _viewModel.Start();
            }

            base.OnFrameworkInitializationCompleted();
        }

        /// <summary>
        /// 托盘图标：双击/左键回到主窗口，右键菜单提供打开网页与退出。
        /// 用代码创建而不是 XAML，是因为它与窗口生命周期绑在一起，重建时不容易残留第二个图标。
        /// </summary>
        private void CreateTray(IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                _tray = new TrayIcon
                {
                    Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://HFS.Desktop/Assets/icon.png"))),
                    ToolTipText = "HFS 文件服务器",
                    IsVisible = true,
                    Command = new RelayCommand(ShowMainWindow)
                };

                var menu = new NativeMenu();

                var open = new NativeMenuItem("打开主窗口");
                open.Click += (_, _) => ShowMainWindow();

                var browser = new NativeMenuItem("在浏览器中打开");
                browser.Click += (_, _) => _viewModel?.OpenBrowserCommand.Execute(null);

                var exit = new NativeMenuItem("退出 HFS");
                exit.Click += (_, _) =>
                {
                    _exitRequested = true;
                    desktop.Shutdown();
                };

                menu.Items.Add(open);
                menu.Items.Add(browser);
                menu.Items.Add(new NativeMenuItemSeparator());
                menu.Items.Add(exit);

                _tray.Menu = menu;
                TrayIcon.SetIcons(this, new TrayIcons { _tray });
            }
            catch (Exception ex)
            {
                // 某些精简版 Windows 没有通知区域：托盘失败不能连累主窗口
                _viewModel?.Log("托盘图标创建失败：" + ex.Message);
            }
        }

        private void ShowMainWindow()
        {
            if (_window == null) return;

            _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
        {
            _exitRequested = true;
            if (_tray != null) _tray.IsVisible = false;

            // ShutdownRequested 是同步回调，这里阻塞最多 5 秒等 Web 服务停止
            _viewModel?.Shutdown(TimeSpan.FromSeconds(5));
        }

        /// <summary>
        /// 无人值守验收钩子：设置 <c>HFS_DESKTOP_SHOT</c> 指向一个 png 路径时，
        /// 窗口出现 3 秒后把自己渲染成图片（可选先切到某个页签），然后退出。
        /// <para>
        /// 为什么留在生产代码里：桌面端"界面有没有画出来"没法用 HTTP 探针验证，
        /// 而这个钩子只依赖 Avalonia 自带的 RenderTargetBitmap，未设置环境变量时一行都不会执行。
        /// </para>
        /// </summary>
        private void ScheduleSelfCheckIfRequested(IClassicDesktopStyleApplicationLifetime desktop)
        {
            var path = Environment.GetEnvironmentVariable("HFS_DESKTOP_SHOT");
            if (string.IsNullOrWhiteSpace(path)) return;

            var tabIndex = int.TryParse(Environment.GetEnvironmentVariable("HFS_DESKTOP_SHOT_TAB"), out var parsed)
                ? parsed
                : -1;
            var keepRunning = Environment.GetEnvironmentVariable("HFS_DESKTOP_SHOT_KEEP") == "1";

            // 离屏截图拿不到系统模糊层：先换成实底，否则压在透明底上的文字会缺半截。
            // 放在这里而不是 Capture 里，是为了留出几帧让新底色真正完成一次布局与绘制。
            if (desktop.MainWindow is MainWindow solid)
                solid.UseSolidBackdrop();

            void Capture()
            {
                try
                {
                    var window = desktop.MainWindow;
                    if (window == null) return;

                    var width = (int)Math.Max(1, window.Bounds.Width);
                    var height = (int)Math.Max(1, window.Bounds.Height);

                    using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                    bitmap.Render(window);
                    bitmap.Save(path);

                    // 可选的"点一下保存"校验：命令绑定写错时按钮照样能点，只是什么都不发生。
                    // 把执行结果写出来，才能证明这条链路真的通了。
                    if (Environment.GetEnvironmentVariable("HFS_DESKTOP_SAVE") == "1" && _viewModel != null)
                    {
                        _viewModel.Settings.SaveSettingsCommand.Execute(null);
                        System.IO.File.WriteAllText(path + ".vm.txt", _viewModel.Settings.SettingsMessage);
                    }
                }
                catch (Exception ex)
                {
                    try { System.IO.File.WriteAllText(path + ".error.txt", ex.ToString()); } catch { /* 尽力而为 */ }
                }
                finally
                {
                    if (!keepRunning)
                    {
                        _exitRequested = true;
                        desktop.Shutdown();
                    }
                }
            }

            DispatcherTimer.RunOnce(() =>
            {
                if (tabIndex >= 0 && _viewModel != null)
                {
                    _viewModel.ShowPageIndex(tabIndex);
                    // 切页后要过一帧才有新的布局结果，立刻截图会拿到上一页
                    DispatcherTimer.RunOnce(Capture, TimeSpan.FromMilliseconds(700));
                    return;
                }

                Capture();
            }, TimeSpan.FromSeconds(3));
        }
    }
}
