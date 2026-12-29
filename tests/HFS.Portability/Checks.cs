using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HFS.Portability;

/// <summary>
/// 功能面断言。分两类：
/// <list type="number">
/// <item>平台无关——三平台必须给出<b>完全相同</b>的结果（状态码、字节、哈希）。不一致就是缺陷。</item>
/// <item>平台相关——大小写敏感、文件名非法字符集、超长路径。这些由文件系统决定，
/// 断言的是"HTTP 层与该平台的实测能力一致"，并在报告里标成 <c>diff</c>，
/// 让三平台的差异明明白白摆在一张表上，而不是靠"应该没问题"。</item>
/// </list>
/// </summary>
internal static class Checks
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunHttpAsync(ServerHarness server, PlatformFacts facts, ProbeReport report)
    {
        var client = server.Client;
        var share = server.ShareDirectory;

        // ---------------------------------------------------------------- 素材
        const string ReadmeText = "hello-hfs\n";
        File.WriteAllText(Path.Combine(share, "readme.txt"), ReadmeText, Utf8);
        File.WriteAllText(Path.Combine(share, "中文 文件.txt"), "中文内容\n", Utf8);
        File.WriteAllText(Path.Combine(share, "😀 emoji.txt"), "emoji\n", Utf8);
        File.WriteAllText(Path.Combine(share, "CaseTest.txt"), "case\n", Utf8);
        Directory.CreateDirectory(Path.Combine(share, "sub"));
        File.WriteAllText(Path.Combine(share, "sub", "inner.txt"), "inner\n", Utf8);

        var big = new byte[8 * 1024 * 1024];
        new Random(20261212).NextBytes(big);
        File.WriteAllBytes(Path.Combine(share, "big.bin"), big);
        var bigHash = Sha256(big);

        // ---------------------------------------------------------------- 静态页
        const string GStatic = "静态页";
        var index = await SendAsync(client, Req(HttpMethod.Get, "/"));
        report.Check(GStatic, "首页 200", index.Status == HttpStatusCode.OK, "200", ((int)index.Status).ToString());
        report.Check(GStatic, "首页是 HTML", index.ContentType == "text/html", "text/html", index.ContentType ?? "(null)");
        report.Check(GStatic, "首页含标题 HFS", index.Text.Contains("HFS", StringComparison.Ordinal), "包含 HFS", "见正文");

        var script = await SendAsync(client, Req(HttpMethod.Get, "/js/api.js"));
        report.Check(GStatic, "静态脚本可访问", script.Status == HttpStatusCode.OK
            && script.Text.Contains("/api/filesystem", StringComparison.Ordinal),
            "200 且含接口调用", ((int)script.Status).ToString());

        // 首页是唯一由 SPA 回退下发的资源：它没有 ETag 时，每次导航/刷新都要整份重传
        // （其余静态资源都走 304）。这里断言验证器确实存在且生效。
        report.Check(GStatic, "首页带 ETag", !string.IsNullOrEmpty(index.ETag),
            "有 ETag", index.ETag ?? "(null)");
        var indexCached = await SendAsync(client, WithHeader(Req(HttpMethod.Get, "/"), "If-None-Match", index.ETag));
        report.Check(GStatic, "首页 If-None-Match 命中 304",
            indexCached.Status == HttpStatusCode.NotModified,
            "304", $"{(int)indexCached.Status} / {indexCached.Body.Length} 字节");

        var missingApi = await SendAsync(client, Req(HttpMethod.Get, "/api/no-such-endpoint"));
        report.Check(GStatic, "未知接口 404 而不是回退成首页",
            missingApi.Status == HttpStatusCode.NotFound && missingApi.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true,
            "404 + problem+json", $"{(int)missingApi.Status} / {missingApi.ContentType ?? "(null)"}");

        var missingLib = await SendAsync(client, Req(HttpMethod.Get, "/lib/no-such-lib.js"));
        report.Check(GStatic, "缺失的静态资源 404 而不是回退成首页",
            missingLib.Status == HttpStatusCode.NotFound,
            "404", $"{(int)missingLib.Status} / {missingLib.ContentType ?? "(null)"}");

        // ---------------------------------------------------------------- 目录与下载
        const string GRead = "只读";

        var folder = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2F"));
        var folderNames = Names(folder.Text);
        report.Check(GRead, "根目录清单 200", folder.Status == HttpStatusCode.OK, "200", ((int)folder.Status).ToString());
        report.Check(GRead, "清单含 ASCII 文件", folderNames.Contains("readme.txt"), "清单中有 readme.txt", Join(folderNames));
        report.Check(GRead, "清单含中文文件名（UTF-8）", folderNames.Contains("中文 文件.txt"), "清单中有 中文 文件.txt", Join(folderNames));
        report.Check(GRead, "清单含 emoji 文件名", folderNames.Contains("😀 emoji.txt"), "清单中有 😀 emoji.txt", Join(folderNames));
        report.Check(GRead, "清单区分目录与文件", folderNames.Contains("sub"), "清单中有 sub", Join(folderNames));

        var subFolder = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2Fsub"));
        var subHasInner = Names(subFolder.Text).Contains("inner.txt");
        report.Check(GRead, "子目录清单 200", subFolder.Status == HttpStatusCode.OK && subHasInner,
            "200 且清单中有 inner.txt", $"{(int)subFolder.Status}；inner.txt={(subHasInner ? "是" : "否")}");

        var noFolder = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2Fnope"));
        report.Check(GRead, "不存在的目录 404", noFolder.Status == HttpStatusCode.NotFound, "404", ((int)noFolder.Status).ToString());

        var head = await SendAsync(client, Req(HttpMethod.Head, "/api/filesystem/download?path=%2Freadme.txt"));
        report.Check(GRead, "HEAD 探到 200", head.Status == HttpStatusCode.OK, "200", ((int)head.Status).ToString());
        report.Check(GRead, "HEAD 报出正确长度", head.ContentLength == ReadmeText.Length,
            ReadmeText.Length.ToString(), head.ContentLength?.ToString() ?? "(null)");
        report.Check(GRead, "HEAD 不带响应体", head.Body.Length == 0, "0 字节", head.Body.Length + " 字节");

        var download = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Freadme.txt"));
        // 期望列要和真正参与比较的值一致：以前这里写死 "hello-hfs"，而判的是带换行的
        // ReadmeText，报告上看着"期望 hello-hfs / 实际 hello-hfs\n"却标通过，白白让人怀疑断言
        report.Check(GRead, "下载内容一致", download.Status == HttpStatusCode.OK && download.Text == ReadmeText,
            ReadmeText.Replace("\n", "\\n"), download.Text.Replace("\n", "\\n"));
        report.Check(GRead, "下载带 ETag", !string.IsNullOrEmpty(download.ETag), "有 ETag", download.ETag ?? "(null)");
        report.Check(GRead, "下载带 Content-Disposition", download.Disposition?.Contains("readme.txt", StringComparison.Ordinal) == true,
            "含 readme.txt", download.Disposition ?? "(null)");

        var notModified = await SendAsync(client, WithHeader(
            Req(HttpMethod.Get, "/api/filesystem/download?path=%2Freadme.txt"), "If-None-Match", download.ETag));
        report.Check(GRead, "If-None-Match 命中 304", notModified.Status == HttpStatusCode.NotModified,
            "304", ((int)notModified.Status).ToString());

        var range = await SendAsync(client, WithHeader(
            Req(HttpMethod.Get, "/api/filesystem/download?path=%2Freadme.txt"), "Range", "bytes=0-4"));
        report.Check(GRead, "Range 返回 206 与 5 字节",
            range.Status == HttpStatusCode.PartialContent && range.Body.Length == 5 && range.Text == "hello",
            "206 + hello", $"{(int)range.Status} / {range.Body.Length} 字节 / {range.Text.Replace("\n", "\\n")}");

        var noFile = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fnope.txt"));
        report.Check(GRead, "不存在的文件 404", noFile.Status == HttpStatusCode.NotFound, "404", ((int)noFile.Status).ToString());

        var chinese = await SendAsync(client, Req(HttpMethod.Get,
            "/api/filesystem/download?path=" + Uri.EscapeDataString("/中文 文件.txt")));
        report.Check(GRead, "中文文件名下载", chinese.Status == HttpStatusCode.OK && chinese.Text == "中文内容\n",
            "200 + 中文内容", $"{(int)chinese.Status} / {chinese.Text.Replace("\n", "\\n")}");

        var emoji = await SendAsync(client, Req(HttpMethod.Get,
            "/api/filesystem/download?path=" + Uri.EscapeDataString("/😀 emoji.txt")));
        report.Check(GRead, "emoji 文件名下载", emoji.Status == HttpStatusCode.OK && emoji.Text == "emoji\n",
            "200 + emoji", $"{(int)emoji.Status}");

        // 路径穿越：任何 2xx 都是安全缺陷
        var traversal = await SendAsync(client, Req(HttpMethod.Get,
            "/api/filesystem/download?path=" + Uri.EscapeDataString("/../../../../etc/passwd")));
        report.Check(GRead, "路径穿越被拒",
            (int)traversal.Status is >= 400 and < 500 && !traversal.Text.Contains("root:x:", StringComparison.Ordinal),
            "4xx 且不含 /etc/passwd 内容", $"{(int)traversal.Status} / {traversal.Text.Length} 字节");

        // ---------------------------------------------------------------- 打包与搜索
        const string GPack = "打包搜索";

        var zip = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/zip?path=%2Fsub"));
        var zipEntries = ZipEntries(zip.Body);
        report.Check(GPack, "目录打包 200", zip.Status == HttpStatusCode.OK, "200", ((int)zip.Status).ToString());
        report.Check(GPack, "ZIP 内容包含子文件", zipEntries.Any(e => e.EndsWith("inner.txt", StringComparison.Ordinal)),
            "含 inner.txt", Join(zipEntries));

        var search = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/search?pattern=readme"));
        report.Check(GPack, "搜索命中", search.Status == HttpStatusCode.OK
            && Names(search.Text).Contains("readme.txt"), "含 readme.txt", ((int)search.Status).ToString());

        var badSearch = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/search?pattern="));
        report.Check(GPack, "空关键词 400", badSearch.Status == HttpStatusCode.BadRequest, "400", ((int)badSearch.Status).ToString());

        // ---------------------------------------------------------------- 鉴权
        const string GAuth = "鉴权";

        var anonymousSettings = await SendAsync(client, Req(HttpMethod.Get, "/api/settings"));
        report.Check(GAuth, "设置接口未登录 401",
            anonymousSettings.Status == HttpStatusCode.Unauthorized, "401", ((int)anonymousSettings.Status).ToString());

        var badLogin = await SendAsync(client, JsonReq(HttpMethod.Post, "/api/auth/login",
            new { username = server.AdminUser, password = "wrong-password" }));
        report.Check(GAuth, "错误口令 401", badLogin.Status == HttpStatusCode.Unauthorized,
            "401", ((int)badLogin.Status).ToString());

        var login = await SendAsync(client, JsonReq(HttpMethod.Post, "/api/auth/login",
            new { username = server.AdminUser, password = server.AdminPassword }));
        var token = Field(login.Text, "token");
        report.Check(GAuth, "正确口令拿到令牌", login.Status == HttpStatusCode.OK && !string.IsNullOrEmpty(token),
            "200 + token", ((int)login.Status).ToString());
        if (token == null) return;   // 拿不到令牌，后面的写操作全都没意义

        var me = await SendAsync(client, Req(HttpMethod.Get, "/api/auth/me", token));
        report.Check(GAuth, "me 报告管理员身份", Field(me.Text, "isAdmin") == "true",
            "isAdmin=true", Field(me.Text, "isAdmin") ?? "(null)");

        var settings = await SendAsync(client, Req(HttpMethod.Get, "/api/settings", token));
        var settingsRoot = NestedField(settings.Text, "runtime", "rootPath");
        report.Check(GAuth, "设置快照的根目录与配置一致",
            settingsRoot != null && SamePath(settingsRoot, share),
            share, settingsRoot ?? "(null)");

        // 挂载：网页端设置抽屉里「名称=磁盘目录」一行一条，提交后就是这个形状。
        // 这里验证"存了立刻能列、清掉立刻不可达"，因为界面靠的就是这两条语义。
        const string GMount = "共享路径挂载";

        var mountDir = Path.Combine(Path.GetTempPath(), "hfs-mount-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mountDir);
        await File.WriteAllTextAsync(Path.Combine(mountDir, "mount.txt"), "mounted");

        var putMount = await SendAsync(client, JsonReq(HttpMethod.Put, "/api/settings",
            new { virtualFolders = new[] { new { name = "docs", path = mountDir } } }, token));
        report.Check(GMount, "保存挂载 200", putMount.Status == HttpStatusCode.OK,
            "200", ((int)putMount.Status).ToString());

        var mounted = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=/docs", token));
        report.Check(GMount, "挂载名立即可列（无需重启）",
            mounted.Status == HttpStatusCode.OK && mounted.Text.Contains("mount.txt", StringComparison.Ordinal),
            "200 + mount.txt", ((int)mounted.Status).ToString());

        var clearMount = await SendAsync(client, JsonReq(HttpMethod.Put, "/api/settings",
            new { virtualFolders = Array.Empty<object>() }, token));
        var afterClear = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=/docs", token));
        report.Check(GMount, "清空挂载后不再可达",
            clearMount.Status == HttpStatusCode.OK && afterClear.Status == HttpStatusCode.NotFound,
            "200 + 404", ((int)clearMount.Status) + " + " + ((int)afterClear.Status));
        Directory.Delete(mountDir, true);

        var transfers = await SendAsync(client, Req(HttpMethod.Get, "/api/transfers", token));
        report.Check(GAuth, "传输快照可读", transfers.Status == HttpStatusCode.OK
            && transfers.Text.Contains("activeCount", StringComparison.Ordinal),
            "200 + activeCount", ((int)transfers.Status).ToString());

        var addresses = await SendAsync(client, Req(HttpMethod.Get, "/api/system/addresses", token));
        report.Check(GAuth, "网卡地址枚举可读", addresses.Status == HttpStatusCode.OK,
            "200", ((int)addresses.Status).ToString());

        // ---------------------------------------------------------------- 写操作
        const string GWrite = "写操作";

        var mkdirPath = "/新建 目录";
        var mkdir = await SendAsync(client, Req(HttpMethod.Post,
            "/api/filesystem/mkdir?path=" + Uri.EscapeDataString(mkdirPath), token));
        report.Check(GWrite, "创建中文目录", mkdir.Status == HttpStatusCode.NoContent
            && Directory.Exists(Path.Combine(share, "新建 目录")),
            "204 + 目录存在", ((int)mkdir.Status).ToString());

        var badMkdir = await SendAsync(client, Req(HttpMethod.Post,
            "/api/filesystem/mkdir?path=" + Uri.EscapeDataString("/.."), token));
        report.Check(GWrite, "拒绝 .. 作为目录名", badMkdir.Status == HttpStatusCode.BadRequest,
            "400", ((int)badMkdir.Status).ToString());

        var upload = await UploadAsync(client, token, "/", "plain.txt", Encoding.UTF8.GetBytes("plain-upload\n"));
        report.Check(GWrite, "multipart 上传成功", upload.Status == HttpStatusCode.OK
            && File.Exists(Path.Combine(share, "plain.txt")),
            "200 + 文件存在", $"{(int)upload.Status} / {Field(upload.Text, "name")}");

        var uploadTraversal = await UploadAsync(client, token, "/", "..\\..\\evil.txt", Encoding.UTF8.GetBytes("x"));
        report.Check(GWrite, "上传文件名里的路径被清洗",
            Field(uploadTraversal.Text, "name") == "evil.txt" && File.Exists(Path.Combine(share, "evil.txt")),
            "evil.txt", Field(uploadTraversal.Text, "name") ?? "(null)");

        // 断言名里的"三平台一致"才是重点：.NET 自己能把 CON.txt 落成普通文件（\\?\ 前缀），
        // 所以这不是"某个平台建不出来才改名"，而是**规则不依赖 OS**——不管跑在哪，
        // 进来的 CON.txt 都变成 _CON.txt，共享目录里不会出现只有 .NET 打得开的文件名。
        var uploadDevice = await UploadAsync(client, token, "/", "CON.txt", Encoding.UTF8.GetBytes("x"));
        // 只看响应里的 name 不够：服务端若真把内容写给了 CON 设备，HTTP 一样是 200。
        // 必须确认磁盘上多出来的就是 _CON.txt —— 名字被改掉，而不是"写成功"。
        var deviceLanded = File.Exists(Path.Combine(share, "_CON.txt"));
        report.Check(GWrite, "保留设备名统一加前缀（三平台一致）",
            Field(uploadDevice.Text, "name") == "_CON.txt" && deviceLanded,
            "_CON.txt 且磁盘上真的存在",
            $"{Field(uploadDevice.Text, "name") ?? "(null)"} / 落盘={(deviceLanded ? "是" : "否")}");

        // 冒号：Windows 的文件名非法字符集里有 ':'，POSIX 没有 → 清洗结果必然不同。
        // 期望值按本平台实测能力算，差异显式记录，不让它变成一条"看心情"的失败。
        var colonExpected = facts.ColonAllowed ? "a:b.txt" : "ab.txt";
        var uploadColon = await UploadAsync(client, token, "/", "a:b.txt", Encoding.UTF8.GetBytes("x"));
        var colonLanded = File.Exists(Path.Combine(share, colonExpected));
        report.Check(GWrite, "冒号文件名按本平台规则清洗",
            Field(uploadColon.Text, "name") == colonExpected && colonLanded,
            colonExpected + " 且磁盘上真的存在",
            $"{Field(uploadColon.Text, "name") ?? "(null)"} / 落盘={(colonLanded ? "是" : "否")}",
            platformDifference: true);

        var rename = await SendAsync(client, Req(HttpMethod.Post,
            "/api/filesystem/rename?path=%2Fplain.txt&newName=renamed.txt", token));
        report.Check(GWrite, "重命名生效",
            rename.Status == HttpStatusCode.NoContent
            && File.Exists(Path.Combine(share, "renamed.txt"))
            && !File.Exists(Path.Combine(share, "plain.txt")),
            "204 + 新旧名切换", ((int)rename.Status).ToString());

        var move = await SendAsync(client, Req(HttpMethod.Post,
            "/api/filesystem/move?from=%2Frenamed.txt&to=%2Fsub%2Fmoved.txt", token));
        report.Check(GWrite, "移动生效",
            move.Status == HttpStatusCode.NoContent && File.Exists(Path.Combine(share, "sub", "moved.txt")),
            "204 + 落到子目录", ((int)move.Status).ToString());

        var delete = await SendAsync(client, Req(HttpMethod.Delete,
            "/api/filesystem?path=%2Fsub%2Fmoved.txt", token));
        report.Check(GWrite, "删除生效",
            delete.Status == HttpStatusCode.NoContent && !File.Exists(Path.Combine(share, "sub", "moved.txt")),
            "204 + 文件消失", ((int)delete.Status).ToString());

        // 深目录：12 层 × 10 字符，约 130 字符，三平台都远低于任何上限
        var deep = "/" + string.Join("/", Enumerable.Range(0, 12).Select(i => "d" + i.ToString("00") + "abcdefgh"));
        var deepMkdir = await SendAsync(client, Req(HttpMethod.Post,
            "/api/filesystem/mkdir?path=" + Uri.EscapeDataString(deep), token));
        report.Check(GWrite, "12 层深目录可建", deepMkdir.Status == HttpStatusCode.NoContent,
            "204", ((int)deepMkdir.Status).ToString());

        var deepUpload = await UploadAsync(client, token, deep, "deep.txt", Encoding.UTF8.GetBytes("deep\n"));
        var deepDownload = await SendAsync(client, Req(HttpMethod.Get,
            "/api/filesystem/download?path=" + Uri.EscapeDataString(deep + "/deep.txt")));
        report.Check(GWrite, "深目录内上传后可下载",
            deepUpload.Status == HttpStatusCode.OK && deepDownload.Text == "deep\n",
            "上传 200 + 内容一致", $"{(int)deepUpload.Status} / {(int)deepDownload.Status}");

        // 超长路径：Windows 默认有 260 的历史上限，Linux/macOS 没有。
        // 期望值取自实测能力，测试的是"HTTP 层没有比操作系统更早地坏掉"
        var longPath = "/" + string.Join("/", Enumerable.Range(0, 16).Select(i => "0123456789abcdefghij")) + "/f.txt";
        var longMkdir = await SendAsync(client, Req(HttpMethod.Post,
            "/api/filesystem/mkdir?path=" + Uri.EscapeDataString(longPath[..^6]), token));
        var longOk = longMkdir.Status == HttpStatusCode.NoContent;
        report.Check(GWrite, "超长路径是否可用与本平台能力一致",
            longOk == facts.LongPathAllowed,
            facts.LongPathAllowed ? "可建 (204)" : "应失败 (4xx/5xx)",
            $"{(int)longMkdir.Status}", platformDifference: true);

        // ---------------------------------------------------------------- 分片与大文件
        const string GTransfer = "传输";

        var init = await SendJsonAsync(client, token, "/api/upload/init",
            new { path = "/", name = "big-upload.bin", size = big.Length });
        var sessionId = Field(init.Text, "id");
        report.Check(GTransfer, "分片上传 init 成功", init.Status == HttpStatusCode.OK && sessionId != null,
            "200 + id", ((int)init.Status).ToString());

        if (sessionId != null)
        {
            var offset = 0;
            var chunk = 4 * 1024 * 1024;
            var appendOk = true;
            while (offset < big.Length && appendOk)
            {
                var length = Math.Min(chunk, big.Length - offset);
                var slice = new byte[length];
                Array.Copy(big, offset, slice, 0, length);

                var append = await SendAsync(client, RawReq(HttpMethod.Put,
                    $"/api/upload/{sessionId}?offset={offset}", token, slice));
                appendOk = append.Status == HttpStatusCode.OK && Field(append.Text, "offset") == (offset + length).ToString();
                if (!appendOk)
                {
                    report.Check(GTransfer, "分片追加", false,
                        $"offset={(offset + length)}", $"{(int)append.Status} / {append.Text}");
                }

                offset += length;
            }

            report.Check(GTransfer, $"分片追加 {big.Length / (4 * 1024 * 1024)} 片全部成功", appendOk,
                "每片 200 且 offset 递增", appendOk ? "ok" : "见上一条");

            var complete = await SendAsync(client, Req(HttpMethod.Post, $"/api/upload/{sessionId}/complete", token));
            report.Check(GTransfer, "分片上传 complete 成功", complete.Status == HttpStatusCode.OK,
                "200", ((int)complete.Status).ToString());

            var fetched = await SendAsync(client, Req(HttpMethod.Get,
                "/api/filesystem/download?path=%2Fbig-upload.bin"));
            report.Check(GTransfer, "8MB 分片上传后哈希一致",
                fetched.Status == HttpStatusCode.OK && Sha256(fetched.Body) == bigHash,
                bigHash[..16], Sha256(fetched.Body)[..16]);
        }

        // 断点续传：传一部分后重新 init，服务端应报出已收字节
        var resumeSize = 4 * 1024 * 1024;
        var resumeInit = await SendJsonAsync(client, token, "/api/upload/init",
            new { path = "/", name = "resume.bin", size = resumeSize });
        var resumeId = Field(resumeInit.Text, "id");
        if (resumeId != null)
        {
            var firstPart = new byte[1024 * 1024];
            new Random(7).NextBytes(firstPart);
            await SendAsync(client, RawReq(HttpMethod.Put, $"/api/upload/{resumeId}?offset=0", token, firstPart));

            var reInit = await SendJsonAsync(client, token, "/api/upload/init",
                new { path = "/", name = "resume.bin", size = resumeSize });
            report.Check(GTransfer, "重新 init 报出已收偏移（断点续传）",
                Field(reInit.Text, "offset") == firstPart.Length.ToString(),
                firstPart.Length.ToString(), Field(reInit.Text, "offset") ?? "(null)");

            await SendAsync(client, Req(HttpMethod.Delete, $"/api/upload/{resumeId}", token));
        }

        // 并发下载：4 条同时拉 8MB。共享同一份文件句柄/租约逻辑，任何平台上的
        // 文件锁差异都会在这里暴露（Windows 的 FileShare 语义比 POSIX 严）
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fbig.bin"))));
        var concurrentOk = concurrent.All(r => r.Status == HttpStatusCode.OK && Sha256(r.Body) == bigHash);
        report.Check(GTransfer, "4 路并发下载全部一致", concurrentOk,
            "4 × 200 且哈希一致",
            Join(concurrent.Select(r => ((int)r.Status).ToString() + ":" + Sha256(r.Body)[..8]).ToList()));

        // HEAD 风暴：HEAD 不占并发额度，连续 20 次不应把池子占满
        var headOk = true;
        for (var i = 0; i < 20; i++)
        {
            var probe = await SendAsync(client, Req(HttpMethod.Head, "/api/filesystem/download?path=%2Fbig.bin"));
            if (probe.Status != HttpStatusCode.OK) { headOk = false; break; }
        }
        report.Check(GTransfer, "连续 20 次 HEAD 不被并发池挡住", headOk, "全部 200", headOk ? "全部 200" : "出现非 200");

        // ---------------------------------------------------------------- 大小写
        const string GCase = "平台差异";

        var caseProbe = await SendAsync(client, Req(HttpMethod.Get,
            "/api/filesystem/download?path=%2Fcasetest.txt"));
        var caseExpected = facts.CaseInsensitive ? "200" : "404";
        report.Check(GCase, "大小写变体访问与文件系统一致",
            ((int)caseProbe.Status).ToString() == caseExpected,
            caseExpected, ((int)caseProbe.Status).ToString(), platformDifference: true);

        // 非 ASCII 走 JSON 分片通道，绕开 multipart 头部的编码歧义，
        // 单独验证"文件名里带空格/中文/emoji 能不能原样落盘再原样取回"
        var unicodeName = "验证 文件 😀.txt";
        var unicodeBytes = Encoding.UTF8.GetBytes("unicode-round-trip\n");
        var unicodeInit = await SendJsonAsync(client, token, "/api/upload/init",
            new { path = "/", name = unicodeName, size = unicodeBytes.Length });
        var unicodeId = Field(unicodeInit.Text, "id");
        var unicodeOk = false;
        if (unicodeId != null)
        {
            await SendAsync(client, RawReq(HttpMethod.Put, $"/api/upload/{unicodeId}?offset=0", token, unicodeBytes));
            await SendAsync(client, Req(HttpMethod.Post, $"/api/upload/{unicodeId}/complete", token));
            var unicodeBack = await SendAsync(client, Req(HttpMethod.Get,
                "/api/filesystem/download?path=" + Uri.EscapeDataString("/" + unicodeName)));
            unicodeOk = unicodeBack.Status == HttpStatusCode.OK && unicodeBack.Text == "unicode-round-trip\n"
                        && File.Exists(Path.Combine(share, unicodeName));
        }
        report.Check(GCase, "中文+空格+emoji 文件名原样往返", unicodeOk,
            "200 + 内容一致 + 落盘同名", unicodeOk ? "ok" : "见上");

        foreach (var warning in server.Warnings) report.Observe("启动告警：" + warning);

        // 功能面断言之后跑压力/安全/资源审计组：它复用已有素材（big.bin 等），并自带临时文件清理
        await ChecksAudit.RunAsync(server, report);
    }

    /// <summary>HTTPS 模式只跑一条最小链路：TLS 握手、静态页、下载、证书落盘、鉴权仍然生效。</summary>
    public static async Task RunHttpsAsync(ServerHarness server, PlatformFacts facts, ProbeReport report)
    {
        const string GHttps = "HTTPS";

        report.Check(GHttps, "证书装配成功", server.HttpsActive, "HttpsActive=true", server.HttpsActive.ToString());

        var certPath = Path.Combine(server.DataDirectory, "hfs-cert.pfx");
        report.Check(GHttps, "自签名证书落盘", File.Exists(certPath),
            "hfs-cert.pfx 存在", File.Exists(certPath) ? "存在" : "缺失");

        var index = await SendAsync(server.Client, Req(HttpMethod.Get, "/"));
        report.Check(GHttps, "TLS 下首页 200", index.Status == HttpStatusCode.OK,
            "200", ((int)index.Status).ToString());

        File.WriteAllText(Path.Combine(server.ShareDirectory, "tls.txt"), "tls\n", Utf8);
        var download = await SendAsync(server.Client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Ftls.txt"));
        report.Check(GHttps, "TLS 下文件下载", download.Status == HttpStatusCode.OK && download.Text == "tls\n",
            "200 + tls", ((int)download.Status).ToString());

        var anonymous = await SendAsync(server.Client, Req(HttpMethod.Get, "/api/settings"));
        report.Check(GHttps, "TLS 下鉴权仍然生效", anonymous.Status == HttpStatusCode.Unauthorized,
            "401", ((int)anonymous.Status).ToString());

        foreach (var warning in server.Warnings) report.Observe("启动告警：" + warning);
    }

    // ---------------------------------------------------------------- HTTP 小工具

    private sealed record HttpResult(
        HttpStatusCode Status, byte[] Body, string? ContentType, long? ContentLength, string? ETag, string? Disposition)
    {
        public string Text => Encoding.UTF8.GetString(Body);
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static HttpRequestMessage Req(HttpMethod method, string url, string? token = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage JsonReq(HttpMethod method, string url, object payload, string? token = null)
    {
        var request = Req(method, url, token);
        request.Content = new StringContent(JsonSerializer.Serialize(payload, Json), Utf8, "application/json");
        return request;
    }

    private static HttpRequestMessage RawReq(HttpMethod method, string url, string token, byte[] body)
    {
        var request = Req(method, url, token);
        request.Content = new ByteArrayContent(body);
        // 服务端强制要求 octet-stream：漏了这个头，MVC 会按表单把请求体读空，
        // 于是"上传成功但文件是 0 字节"——这个坑在服务端注释里写着，探针必须照着做
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return request;
    }

    private static HttpRequestMessage WithHeader(HttpRequestMessage request, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private static async Task<HttpResult> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead))
        {
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return new HttpResult(
                response.StatusCode,
                bytes,
                response.Content.Headers.ContentType?.MediaType,
                response.Content.Headers.ContentLength ?? (bytes.Length > 0 ? bytes.Length : null),
                response.Headers.ETag?.Tag,
                response.Content.Headers.ContentDisposition?.ToString());
        }
    }

    private static async Task<HttpResult> SendJsonAsync(
        HttpClient client, string token, string url, object payload) =>
        await SendAsync(client, JsonReq(HttpMethod.Post, url, payload, token));

    private static async Task<HttpResult> UploadAsync(
        HttpClient client, string token, string targetPath, string fileName, byte[] content)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        form.Add(new StringContent(targetPath, Utf8), "path");

        var request = Req(HttpMethod.Post, "/api/filesystem/upload", token);
        request.Content = form;
        return await SendAsync(client, request);
    }

    // ---------------------------------------------------------------- JSON 小工具

    private static IReadOnlyList<string> Names(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
                return document.RootElement.EnumerateArray().Select(NameOf).ToList();

            if (document.RootElement.TryGetProperty("children", out var children))
                return children.EnumerateArray().Select(NameOf).ToList();
        }
        catch (JsonException)
        {
            // 不是 JSON 就返回空集合，让断言带着"实际为空"报出来，而不是抛异常中断整轮
        }

        return Array.Empty<string>();
    }

    private static string NameOf(JsonElement element) =>
        element.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "";

    private static string? Field(string json, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(property, out var value)) return null;
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => value.GetRawText(),
                _ => value.GetRawText(),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? NestedField(string json, string first, string second)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(first, out var inner)) return null;
            return inner.TryGetProperty(second, out var value) ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ZipEntries(byte[] bytes)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            return archive.Entries.Select(e => e.FullName).ToList();
        }
        catch (InvalidDataException)
        {
            return Array.Empty<string>();
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            // Windows 与 macOS 的文件系统大小写不敏感，Linux 敏感——路径比较必须跟着走
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Join(IReadOnlyList<string> values) =>
        values.Count == 0 ? "(空)" : string.Join(", ", values.Take(8)) + (values.Count > 8 ? " ..." : "");
}
