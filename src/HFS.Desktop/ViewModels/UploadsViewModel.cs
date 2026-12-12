using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HFS.Desktop.Services;

namespace HFS.Desktop.ViewModels
{
    /// <summary>一批上传的结果，交给文件页拼一句状态。</summary>
    public readonly record struct UploadReport(int Ok, int Failed, string? Error);

    /// <summary>
    /// 本机上传队列。拖拽与"选择文件"都走这里；
    /// 文件页只负责"传到哪个目录"，上传本身的并发与进度留在这个类。
    /// </summary>
    public partial class UploadsViewModel : ObservableObject
    {
        private readonly ClientTransfer _transfer = new();
        private readonly SessionIdentity _identity;
        private readonly Func<string?> _baseUrl;
        private readonly Func<bool> _isRunning;
        private readonly Func<string?> _token;

        public UploadsViewModel(
            SessionIdentity identity, Func<string?> baseUrl, Func<bool> isRunning, Func<string?> token)
        {
            _identity = identity;
            _baseUrl = baseUrl;
            _isRunning = isRunning;
            _token = token;
        }

        public ObservableCollection<UploadRow> Items { get; } = new();

        public event Action<string>? Log;

        [ObservableProperty]
        private bool _hasItems;

        /// <summary>
        /// 上传一批本机文件到指定目录。并发 2 条：
        /// 再高对机械盘只会增加寻道，反而更慢。
        /// </summary>
        public async Task<UploadReport> RunAsync(IReadOnlyList<string> localFiles, string folder)
        {
            if (!_identity.CanTransfer) return new UploadReport(0, 0, "当前是预览身份，不能上传。");

            var baseUrl = _baseUrl();
            if (string.IsNullOrWhiteSpace(baseUrl) || !_isRunning())
                return new UploadReport(0, 0, "服务未启动，无法上传。");

            var auth = _token();
            var token = CancellationToken.None;

            var queues = new List<(UploadRow Row, string Local)>();
            foreach (var file in localFiles)
            {
                var info = new FileInfo(file);
                var row = new UploadRow(info.Name, folder, info.Length);
                Items.Insert(0, row);
                queues.Add((row, file));
            }

            HasItems = true;
            var ok = 0;
            var failed = 0;
            using var gate = new SemaphoreSlim(2);

            var tasks = queues.Select(async pair =>
            {
                await gate.WaitAsync(token).ConfigureAwait(true);
                try
                {
                    var progress = new Progress<TransferProgress>(p =>
                        Dispatcher.UIThread.Post(() => pair.Row.Update(p.Done, p.BytesPerSecond)));

                    await _transfer.UploadAsync(baseUrl!, auth, pair.Local, folder, progress, token)
                        .ConfigureAwait(true);

                    pair.Row.MarkDone();
                    Interlocked.Increment(ref ok);
                    Log?.Invoke("已上传：" + pair.Local + " → " + folder);
                }
                catch (Exception e)
                {
                    pair.Row.MarkFailed("失败：" + Short(e.Message));
                    Interlocked.Increment(ref failed);
                    Log?.Invoke("上传失败：" + pair.Row.Name + " —— " + e.Message);
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(true);
            return new UploadReport(ok, failed, null);
        }

        [RelayCommand]
        private void Clear()
        {
            foreach (var row in Items.Where(u => !u.IsActive).ToList()) Items.Remove(row);
            HasItems = Items.Count > 0;
        }

        private static string Short(string message)
            => message.Length > 120 ? message[..120] + "…" : message;
    }
}
