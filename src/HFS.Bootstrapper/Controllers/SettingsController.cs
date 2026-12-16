using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Settings;
using HFS.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 设置 API。所有写操作都要求管理员——"改服务器监听端口"和"加一个能删文件的账号"
    /// 是同等级别的权限，不该让普通登录用户碰到。
    /// <para>
    /// 读接口也只给管理员：它包含共享目录的物理路径、证书主题与待生效项，
    /// 这些是攻击者的侦察信息，对普通用户没有任何用处。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/settings")]
    [Authorize]
    public class SettingsController : ControllerBase
    {
        private readonly SettingsService _settings;
        private readonly ServerRuntime _runtime;

        public SettingsController(SettingsService settings, ServerRuntime runtime)
        {
            _settings = settings;
            _runtime = runtime;
        }

        private string Actor => User.Identity?.Name ?? "unknown";
        private string? ClientIp => HttpContext.Connection.RemoteIpAddress?.ToString();

        /// <summary>
        /// 版本号只有一个来源。PUT 返回的快照也要带上它——否则保存一次之后，
        /// 面板标题上的版本就会从 v1.0.0 变成 vdev（前端是从快照里读的）。
        /// </summary>
        private static string Version
        {
            get
            {
                var version = typeof(SettingsController).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                return string.IsNullOrWhiteSpace(version) ? "dev" : version;
            }
        }

        [HttpGet]
        [Authorize(Roles = "Admin")]
        public ActionResult<SettingsDto> Get() => Ok(_settings.Snapshot(Version));

        [HttpPut]
        [Authorize(Roles = "Admin")]
        public IActionResult Update([FromBody] UpdateSettingsRequest request)
        {
            var result = _settings.Update(request, Actor, ClientIp);
            if (!result.Ok) return BadRequest(new { title = result.Error, status = 400 });

            return Ok(new
            {
                changed = result.Changed,
                restartRequired = result.RestartRequired,
                saved = result.Saved,
                settings = _settings.Snapshot(Version)
            });
        }

        [HttpPut("users")]
        [Authorize(Roles = "Admin")]
        public IActionResult UpdateUsers([FromBody] UpdateUsersRequest request)
        {
            var result = _settings.UpdateUsers(request, Actor, ClientIp);
            if (!result.Ok) return BadRequest(new { title = result.Error, status = 400 });

            return Ok(new
            {
                saved = result.Saved,
                users = _settings.Snapshot(Version).Users
            });
        }

        /// <summary>
        /// 修改自己的口令。不需要管理员——每个登录用户都该能换自己的口令。
        /// <para>
        /// 成功后旧令牌全部作废（口令版本递增）。前端应重新登录，否则下一次请求就是 401。
        /// </para>
        /// </summary>
        [HttpPost("password")]
        public IActionResult ChangePassword([FromBody] ChangePasswordRequest request)
        {
            // 这里的身份必须来自令牌而不是请求体：允许"改别人的口令"就等于允许接管账号
            if (User.Identity?.IsAuthenticated != true)
                return Unauthorized(new { title = "需要登录后才能修改口令", status = 401 });

            var result = _settings.ChangePassword(User.Identity!.Name ?? string.Empty, request);
            if (!result.Ok) return BadRequest(new { title = result.Error, status = 400 });

            return Ok(new { saved = result.Saved, reauthRequired = true });
        }

        /// <summary>
        /// 上传 PFX 证书。
        /// <para>
        /// 先在内存里试加载一次再落盘：证书文件与口令不匹配时，Kestrel 只会在下次启动时
        /// 报"证书装配失败，已回落到纯 HTTP"——那时服务已经在裸奔，用户还不一定看日志。
        /// 在这里拒绝，问题就停在设置页上。
        /// </para>
        /// </summary>
        [HttpPost("certificate")]
        [Authorize(Roles = "Admin")]
        [RequestSizeLimit(2 * 1024 * 1024)]
        public async Task<IActionResult> UploadCertificate(
            IFormFile? file, [FromForm] string? password)
        {
            if (file == null || file.Length == 0)
                return BadRequest(new { title = "未收到证书文件", status = 400 });

            if (file.Length > 1024 * 1024)
                return BadRequest(new { title = "证书文件不应超过 1 MB", status = 400 });

            byte[] bytes;
            await using (var source = file.OpenReadStream())
            await using (var buffer = new MemoryStream())
            {
                await source.CopyToAsync(buffer, HttpContext.RequestAborted);
                bytes = buffer.ToArray();
            }

            X509Certificate2 probe;
            try
            {
                probe = X509CertificateLoader.LoadPkcs12(bytes, password);
            }
            catch (CryptographicException e)
            {
                return BadRequest(new { title = "证书无法加载（口令错误或不是有效的 PFX）：" + e.Message, status = 400 });
            }

            var target = HfsPaths.Get("hfs-cert-upload.pfx");
            var temp = target + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                // 先写唯一临时文件再原子替换：直接覆盖固定目标时，写到一半失败会把
                // 原本可用的证书截成半个文件，下次启动只能回落到纯 HTTP
                await System.IO.File.WriteAllBytesAsync(temp, bytes, HttpContext.RequestAborted);
                System.IO.File.Move(temp, target, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                probe.Dispose();
                return BadRequest(new { title = "证书无法保存：" + e.Message, status = 400 });
            }

            // 通过 SettingsService 统一应用：待重启登记、保存开关与审计都由 SettingsUpdater 负责，
            // 控制器不再自己改 options 字段绕过统一通道
            var saved = _settings.ApplyUploadedCertificate(
                target, password, probe.Subject + " | " + probe.NotAfter.ToString("yyyy-MM-dd"), Actor, ClientIp);

            var response = new
            {
                subject = probe.Subject,
                issuer = probe.Issuer,
                notAfter = probe.NotAfter.ToString("yyyy-MM-dd"),
                thumbprint = probe.Thumbprint,
                path = target,
                saved,
                restartRequired = true
            };

            probe.Dispose();
            return Ok(response);
        }

        /// <summary>审计日志尾部（设置页的"最近操作"面板）</summary>
        [HttpGet("audit")]
        [Authorize(Roles = "Admin")]
        public IActionResult Tail([FromQuery] int lines = 100)
        {
            var count = Math.Clamp(lines, 1, 500);
            var file = Path.Combine(_runtime.AuditDirectory, $"audit-{DateTime.Now:yyyyMMdd}.log");

            if (!System.IO.File.Exists(file))
                return Ok(new { file, entries = Array.Empty<object>() });

            var entries = new List<JsonElement>();
            try
            {
                // 只读尾部：审计日志可以很大，不能整份读进内存
                var tail = ReadTail(file, count);
                foreach (var line in tail)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        entries.Add(doc.RootElement.Clone());
                    }
                    catch (JsonException)
                    {
                        // 半行（进程被杀时最后一行的常见形态）：跳过，不要整页失败
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return BadRequest(new { title = "审计日志读取失败：" + e.Message, status = 400 });
            }

            return Ok(new { file, entries });
        }

        /// <summary>
        /// 从文件末尾按块回读，只解析最后 <paramref name="count"/> 行。
        /// 审计日志可以很大，顺序扫全文件会让“看最近 100 条”随日志增长越来越慢。
        /// </summary>
        private static List<string> ReadTail(string file, int count)
        {
            const int blockSize = 64 * 1024;
            if (count <= 0) return new List<string>();

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = stream.Length;
            if (length == 0) return new List<string>();

            var chunks = new List<byte[]>();
            var position = length;
            var newlines = 0;

            // 多要一个换行：保证最后 count 行都完整，缓冲开头那半行会被切掉
            while (position > 0 && newlines < count + 1)
            {
                var size = (int)Math.Min(blockSize, position);
                position -= size;
                var buffer = new byte[size];
                stream.Seek(position, SeekOrigin.Begin);

                var read = 0;
                while (read < size)
                {
                    var n = stream.Read(buffer, read, size - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < size) Array.Resize(ref buffer, read);

                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] == (byte)'\n') newlines++;
                }
                chunks.Add(buffer);
            }

            var total = 0;
            foreach (var chunk in chunks) total += chunk.Length;
            var joined = new byte[total];
            var offset = 0;
            for (var i = chunks.Count - 1; i >= 0; i--)
            {
                Buffer.BlockCopy(chunks[i], 0, joined, offset, chunks[i].Length);
                offset += chunks[i].Length;
            }

            var lines = Encoding.UTF8.GetString(joined).Split('\n');
            var result = new List<string>();
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd('\r');
                if (line.Length > 0) result.Add(line);
            }

            if (result.Count > count) result.RemoveRange(0, result.Count - count);
            return result;
        }
    }
}
