using Avalonia.Controls;

namespace HFS.Desktop.Views
{
    // 纯展示页面没有交互逻辑，构造函数放在一起，避免五个几乎为空的 .cs 文件散落各处
    public partial class OverviewView : UserControl
    {
        public OverviewView() => InitializeComponent();
    }

    public partial class TransfersView : UserControl
    {
        public TransfersView() => InitializeComponent();
    }

    public partial class LogsView : UserControl
    {
        public LogsView() => InitializeComponent();
    }

    public partial class SettingsView : UserControl
    {
        public SettingsView() => InitializeComponent();
    }
}
