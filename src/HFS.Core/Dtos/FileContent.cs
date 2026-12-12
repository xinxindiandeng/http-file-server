using System;
using System.Collections.Generic;
using System.IO;

namespace HFS.Core.Dtos
{
    /// <summary>
    /// 一次下载所需的全部信息。用它避免"先查节点、再开流"的两次文件系统访问（TOCTOU 窗口）。
    /// 只装调用方真正会用到的四样东西：流、展示用文件名、内容类型、以及"谁负责 Dispose"的约定。
    /// </summary>
    public sealed class FileContent : IDisposable
    {
        public FileContent(Stream stream, string fileName, string contentType,
            DateTimeOffset lastModified = default)
        {
            Stream = stream;
            FileName = fileName;
            ContentType = contentType;
            LastModified = lastModified;
        }

        public Stream Stream { get; }
        public string FileName { get; }
        public string ContentType { get; }

        /// <summary>文件最后修改时间（UTC）；用于 Last-Modified / ETag 条件请求</summary>
        public DateTimeOffset LastModified { get; }

        public void Dispose() => Stream.Dispose();
    }

    /// <summary>
    /// 轻量 MIME 映射。不引入 ASP.NET 的 FileExtensionContentTypeProvider，
    /// 以保持 Core 不依赖 Web 框架。
    /// </summary>
    public static class MimeTypes
    {
        public const string Default = "application/octet-stream";

        private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            [".txt"] = "text/plain; charset=utf-8",
            [".log"] = "text/plain; charset=utf-8",
            [".md"] = "text/plain; charset=utf-8",
            [".csv"] = "text/csv; charset=utf-8",
            [".htm"] = "text/html; charset=utf-8",
            [".html"] = "text/html; charset=utf-8",
            [".css"] = "text/css; charset=utf-8",
            [".js"] = "text/javascript; charset=utf-8",
            [".mjs"] = "text/javascript; charset=utf-8",
            [".json"] = "application/json; charset=utf-8",
            [".xml"] = "application/xml; charset=utf-8",
            [".yml"] = "text/yaml; charset=utf-8",
            [".yaml"] = "text/yaml; charset=utf-8",
            [".ini"] = "text/plain; charset=utf-8",
            [".pdf"] = "application/pdf",
            [".zip"] = "application/zip",
            [".7z"] = "application/x-7z-compressed",
            [".rar"] = "application/vnd.rar",
            [".gz"] = "application/gzip",
            [".tar"] = "application/x-tar",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".avif"] = "image/avif",
            [".bmp"] = "image/bmp",
            [".ico"] = "image/x-icon",
            [".svg"] = "image/svg+xml",
            [".mp3"] = "audio/mpeg",
            [".wav"] = "audio/wav",
            [".flac"] = "audio/flac",
            [".ogg"] = "audio/ogg",
            [".m4a"] = "audio/mp4",
            [".mp4"] = "video/mp4",
            [".webm"] = "video/webm",
            [".mkv"] = "video/x-matroska",
            [".mov"] = "video/quicktime",
            [".avi"] = "video/x-msvideo",
            [".woff"] = "font/woff",
            [".woff2"] = "font/woff2",
            [".ttf"] = "font/ttf",
            [".otf"] = "font/otf",
            [".doc"] = "application/msword",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xls"] = "application/vnd.ms-excel",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".ppt"] = "application/vnd.ms-powerpoint",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            [".exe"] = "application/vnd.microsoft.portable-executable",
            [".apk"] = "application/vnd.android.package-archive",
            [".iso"] = "application/x-iso9660-image",
        };

        public static string FromFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return Default;
            var ext = Path.GetExtension(fileName);
            // 使用 OrdinalIgnoreCase 字典，避免 ToLower() 在土耳其语区域设置下的 I/i 差异
            return Map.TryGetValue(ext, out var mime) ? mime : Default;
        }

        /// <summary>
        /// 浏览器可内联展示的类型。这些类型允许 inline，其余一律 attachment 强制下载，
        /// 防止用户上传的 .html 在共享域下被当作页面执行（存储型 XSS 的升级路径）。
        /// </summary>
        public static bool IsInlineSafe(string contentType)
        {
            if (string.IsNullOrEmpty(contentType)) return false;
            return contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                || contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                || contentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase)
                || contentType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase);
        }
    }
}
