using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Core;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>日志页：读服务端审计日志（谁在什么时候动了哪个文件）。</summary>
    public partial class LogsViewModel : ObservableObject
    {
        private readonly SessionIdentity _identity;
        private AuditLogReader? _reader;
        private string? _directory;

        public LogsViewModel(SessionIdentity identity)
        {
            _identity = identity;
        }

        public ObservableCollection<AuditRow> AuditRows { get; } = new();

        [ObservableProperty]
        private string _auditStatus = "尚未加载";

        [ObservableProperty]
        private string _auditSource = "—";

        [ObservableProperty]
        private bool _hasAuditRows;

        public void Attach(AuditLogReader reader)
        {
            _reader = reader;
            _directory = HfsPaths.Get("logs");
            _ = RefreshAsync();
        }

        [RelayCommand]
        public async Task RefreshAsync()
        {
            if (_reader == null) return;

            try
            {
                var tail = await _reader
                    .ReadRecentAsync(_directory, _identity.Account, 300)
                    .ConfigureAwait(true);

                AuditRows.Clear();
                foreach (var row in tail.Rows) AuditRows.Add(row);

                HasAuditRows = AuditRows.Count > 0;
                AuditSource = string.IsNullOrEmpty(tail.FileName) ? "无审计文件" : tail.FileName;
                AuditStatus = AuditRows.Count == 0
                    ? "还没有操作记录。"
                    : string.Format("最近 {0} 条", AuditRows.Count);
            }
            catch (Exception e)
            {
                AuditStatus = "读取失败：" + e.Message;
            }
        }
    }
}
