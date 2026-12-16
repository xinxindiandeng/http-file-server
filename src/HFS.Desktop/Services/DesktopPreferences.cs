using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HFS.Core;

namespace HFS.Desktop.Services
{
    /// <summary>
    /// 桌面端的"界面偏好"。与 <c>hfs-settings.json</c> 分开存：
    /// 那份是**服务端**配置（会影响别人怎么访问），这份是本机使用习惯
    /// （关窗口要不要退到托盘、上次下载到哪个目录）。混在一起的话，
    /// 换一台机器搬配置会把"托盘"这种事一起带过去。
    /// </summary>
    public sealed class DesktopPreferences
    {
        /// <summary>关闭窗口时收进托盘而不是退出</summary>
        public bool MinimizeToTray { get; set; } = true;

        /// <summary>下载清单"开始下载"的默认落地目录</summary>
        public string DownloadFolder { get; set; } = string.Empty;

        /// <summary>上次停留的页面索引（0 概览 / 1 文件 / 2 传输 / 3 日志 / 4 设置）</summary>
        public int LastPage { get; set; }

        [JsonIgnore]
        public static string FilePath => HfsPaths.Get("hfs-desktop.json");

        public static DesktopPreferences Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new DesktopPreferences();
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<DesktopPreferences>(json) ?? new DesktopPreferences();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // 配置读不出来就用默认值：一个坏掉的偏好文件不该让客户端起不来
                return new DesktopPreferences();
            }
        }

        public void Save()
        {
            string? temp = null;
            try
            {
                var json = JsonSerializer.Serialize(this, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });

                // 先写唯一临时文件再改名：写到一半崩溃不会留下半截 JSON 把偏好清空
                temp = FilePath + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
                temp = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 数据目录不可写（装在 Program Files）时静默失败：偏好本来就该是"尽力记住"
            }
            finally
            {
                if (temp != null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }
}
