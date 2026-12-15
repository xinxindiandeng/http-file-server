using System;
using System.Collections.Generic;
using System.Linq;
using HFS.Bootstrapper.Settings;

namespace HFS.Desktop.ViewModels
{
    public enum SaveOutcomeKind
    {
        Ok,
        Info,
        Warning,
        Error
    }

    /// <summary>保存设置的结果，展示层只按 Kind 选颜色与提示。</summary>
    public readonly record struct SaveOutcome(string Message, SaveOutcomeKind Kind);

    /// <summary>
    /// 把设置页的文本表单转成请求并交给服务端校验、落盘。
    /// 单独一层，是为了让 ViewModel 只关心"怎么显示"，而不是"怎么解析十个数字"。
    /// </summary>
    public sealed class SettingsSaver
    {
        private readonly SettingsService _settings;

        public SettingsSaver(SettingsService settings) => _settings = settings;

        public SaveOutcome Save(SettingsViewModel form)
        {
            var problems = new List<string>();

            if (!int.TryParse(form.EditPort, out var port) || port is < 1 or > 65535)
                problems.Add("端口必须是 1–65535");

            if (!int.TryParse(form.EditHttpsPort, out var httpsPort) || httpsPort is < 1 or > 65535)
                problems.Add("HTTPS 端口必须是 1–65535");

            if (!double.TryParse(form.EditUploadLimitMb, out var uploadMb) || uploadMb < 0)
                problems.Add("上传上限不能为负");

            if (!long.TryParse(form.EditDownloadKbps, out var downKbps) || downKbps < 0)
                problems.Add("下载限速不能为负");

            if (!long.TryParse(form.EditUploadKbps, out var upKbps) || upKbps < 0)
                problems.Add("上传限速不能为负");

            if (string.IsNullOrWhiteSpace(form.EditBind)) problems.Add("监听地址不能为空");
            if (string.IsNullOrWhiteSpace(form.EditRootPath)) problems.Add("共享目录不能为空");

            if (!int.TryParse(form.EditMaxConcurrent, out var maxConcurrent) || maxConcurrent is < 0 or > 256)
                problems.Add("并发下载上限必须是 0–256（0 表示不限）");

            if (!int.TryParse(form.EditMaxPerUser, out var maxPerUser) || maxPerUser is < 0 or > 64)
                problems.Add("每用户并发上限必须是 0–64（0 表示不限）");

            if (!int.TryParse(form.EditMaxQueued, out var maxQueued) || maxQueued is < 0 or > 4096)
                problems.Add("排队上限必须是 0–4096（0 表示不限）");

            if (!int.TryParse(form.EditQueueTimeout, out var queueTimeout) || queueTimeout is < 0 or > 600)
                problems.Add("排队超时必须是 0–600 秒（0 表示一直等）");

            if (problems.Count > 0)
                return new SaveOutcome(string.Join("；", problems), SaveOutcomeKind.Error);

            // 挂载：一行「名称=磁盘目录」。少了 = 不猜，把整行当名字、路径留空，
            // 交给服务端校验报"没有填写磁盘路径"——界面上静默丢掉一条写错的挂载比报错难查。
            var folders = new List<VirtualFolderWriteDto>();
            foreach (var line in form.EditVirtualFolders.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var at = line.IndexOf('=');
                folders.Add(at < 0
                    ? new VirtualFolderWriteDto { Name = line, Path = string.Empty }
                    : new VirtualFolderWriteDto { Name = line[..at].Trim(), Path = line[(at + 1)..].Trim() });
            }

            var request = new UpdateSettingsRequest
            {
                Port = port,
                BindAddress = form.EditBind.Trim(),
                PublicHost = form.EditPublicHost.Trim(),
                RootPath = form.EditRootPath.Trim(),
                VirtualFolders = folders,
                HttpsMode = form.EditHttpsMode switch { 1 => "both", 2 => "https-only", _ => "off" },
                HttpsPort = httpsPort,
                MaxUploadBytes = (long)Math.Round(uploadMb * 1024 * 1024),
                MaxDownloadSpeed = downKbps * 1024,
                MaxUploadSpeed = upKbps * 1024,
                MaxConcurrentDownloads = maxConcurrent,
                MaxDownloadsPerUser = maxPerUser,
                MaxQueuedDownloads = maxQueued,
                DownloadQueueTimeoutSeconds = queueTimeout,
                AllowAnonymousRead = form.EditAllowAnonymousRead,
                AuditEnabled = form.EditAuditEnabled,
                SaveDataSettings = form.EditSaveData,
                SaveUserSettings = form.EditSaveUsers
            };

            try
            {
                var result = _settings.Update(request, Environment.UserName, "127.0.0.1");

                if (!result.Ok)
                    return new SaveOutcome(result.Error ?? "保存失败", SaveOutcomeKind.Error);

                if (result.Changed.Count == 0)
                    return new SaveOutcome("没有改动。", SaveOutcomeKind.Info);

                return result.RestartRequired.Count > 0
                    ? new SaveOutcome("已保存。需重启生效：" + string.Join("、", result.RestartRequired),
                        SaveOutcomeKind.Warning)
                    : new SaveOutcome("已保存并立即生效。", SaveOutcomeKind.Ok);
            }
            catch (Exception e)
            {
                return new SaveOutcome("保存失败：" + e.Message, SaveOutcomeKind.Error);
            }
        }
    }
}
