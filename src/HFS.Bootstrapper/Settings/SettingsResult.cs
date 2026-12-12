using System.Collections.Generic;

namespace HFS.Bootstrapper.Settings
{
    /// <summary>设置写操作的结果。Error 是“什么都没改”，Warnings 是“改了大部分”。</summary>
    public sealed class SettingsResult
    {
        public bool Ok { get; init; } = true;
        public string? Error { get; init; }
        public bool Saved { get; set; }
        public List<string> Changed { get; } = new();
        public List<string> RestartRequired { get; } = new();

        /// <summary>
        /// 已保存但没能完全生效的项（例如某条共享路径在保存瞬间被删除）。
        /// 与 Error 分开：Error 是“什么都没改”，警告是“改了大部分”。
        /// </summary>
        public List<string> Warnings { get; } = new();

        public static SettingsResult Fail(string error) => new() { Ok = false, Error = error };
    }
}
