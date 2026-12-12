using System;
using System.IO;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 把文件或文件夹打包成 ZIP 流式下载。
    /// 不落临时文件：磁盘上再写一份等于把大目录复制一次，且要等打包完才能开始下载。
    /// 从控制器拆出，控制器只保留“参数校验 + 权限判断”这一层。
    /// </summary>
    internal static class ZipStreamResponder
    {
        /// <summary>返回 false 表示路径不存在或为空，此时尚未写响应，调用方可以正常回 404。</summary>
        public static async Task<bool> WriteAsync(
            HttpResponse response, FileSystemService files, string path, CancellationToken cancellationToken)
        {
            var entries = files.EnumerateForZip(path).GetEnumerator();

            // 先探一个：空结果说明路径不存在，此时还能正常回 404（一旦开始写 zip 响应就改不了了）
            if (!entries.MoveNext())
            {
                entries.Dispose();
                return false;
            }

            var baseName = path.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty;
            if (baseName.Length == 0) baseName = "root";
            var zipName = baseName + ".zip";

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(zipName);

            response.ContentType = "application/zip";
            response.Headers.ContentDisposition = disposition.ToString();
            response.Headers.CacheControl = "no-store";
            // 没有 Content-Length（边压边发），明确告知客户端不是被截断的错误响应
            response.Headers["X-Content-Type-Options"] = "nosniff";

            // ZipArchive 关闭条目时会做同步写（DeflateStream.PurgeBuffers → Stream.Write），
            // 而 Kestrel 默认禁止同步 IO，直接把 Response.Body 交给它会在每个条目收尾时抛
            // "Synchronous operations are disallowed"。
            // 用 Pipe 转一手：压缩侧写内存管道（允许同步），响应侧仍是纯异步拷贝，
            // 且管道有水位上限，客户端慢下来时压缩侧会自然阻塞，不会把整个包攒进内存。
            var pipe = new Pipe(new PipeOptions(
                pauseWriterThreshold: 1024 * 1024,
                resumeWriterThreshold: 512 * 1024));

            async Task ProduceAsync()
            {
                try
                {
                    var archive = new ZipArchive(
                        pipe.Writer.AsStream(leaveOpen: true), ZipArchiveMode.Create, leaveOpen: true);

                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var current = entries.Current;      // 必须每轮取：MoveNext 之后 Current 才换成下一个
                        await WriteEntryAsync(archive, current.EntryName, current.FullPath, cancellationToken);
                    }
                    while (entries.MoveNext());

                    archive.Dispose();      // 写出中央目录
                }
                catch (Exception)
                {
                    // 客户端断开 / 条目失败：让下面的 CompleteAsync 结束读端，异常不再重复抛
                }
                finally
                {
                    entries.Dispose();
                    await pipe.Writer.CompleteAsync();
                }
            }

            var producer = Task.Run(ProduceAsync);

            try
            {
                await pipe.Reader.AsStream().CopyToAsync(response.Body, 64 * 1024, cancellationToken);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                // 客户端中止下载：正常路径
            }
            finally
            {
                await pipe.Reader.CompleteAsync();
                await producer;
            }

            return true;
        }

        private static async Task WriteEntryAsync(
            ZipArchive archive, string entryName, string? fullPath, CancellationToken cancellationToken)
        {
            if (fullPath == null)
            {
                // 目录条目：以 / 结尾且内容为空，解压工具据此创建空目录
                archive.CreateEntry(entryName);
                return;
            }

            try
            {
                var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                entry.LastWriteTime = File.GetLastWriteTime(fullPath);

                await using var source = new FileStream(
                    fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 64 * 1024, options: FileOptions.Asynchronous | FileOptions.SequentialScan);

                await using var target = entry.Open();
                await source.CopyToAsync(target, 64 * 1024, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 单个文件打不开（被独占/已删除）不该让整个压缩包失败：
                // 跳过它，其余文件照常打包——这比“整包 500”对用户有用得多
            }
        }
    }
}
