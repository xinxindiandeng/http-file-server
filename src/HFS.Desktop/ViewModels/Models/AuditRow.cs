using System;
using System.Collections.Generic;

namespace HFS.Desktop.ViewModels
{
    /// <summary>审计日志一行（JSONL 解析后的展示形态）</summary>
    public sealed class AuditRow
    {
        public AuditRow(string time, string action, string user, string ip, string path,
            string result, string detail)
        {
            TimeText = time;
            Action = action;
            User = user;
            Ip = ip;
            Path = path;
            Result = result;
            Detail = detail;
        }

        public string TimeText { get; }
        public string Action { get; }
        public string User { get; }
        public string Ip { get; }
        public string Path { get; }
        public string Result { get; }
        public string Detail { get; }

        public bool IsDenied => string.Equals(Result, "denied", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(Result, "error", StringComparison.OrdinalIgnoreCase);

        /// <summary>动作标识翻译成中文：审计文件里存的是稳定标识，界面不该直接显示 login.success</summary>
        public string ActionText => Action switch
        {
            "login.success" => "登录成功",
            "login.fail" => "登录失败",
            "login.locked" => "登录被锁",
            "logout" => "退出登录",
            "upload" => "上传",
            "download" => "下载",
            "delete" => "删除",
            "mkdir" => "新建目录",
            "rename" => "重命名",
            "move" => "移动",
            "settings.change" => "修改设置",
            "settings.users" => "修改账号",
            "password.change" => "修改口令",
            "transfer.cancel" => "取消传输",
            _ => Action
        };

        public string Summary
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(Path)) parts.Add(Path);
                if (!string.IsNullOrWhiteSpace(Detail)) parts.Add(Detail);
                return parts.Count == 0 ? "—" : string.Join(" · ", parts);
            }
        }
    }
}
