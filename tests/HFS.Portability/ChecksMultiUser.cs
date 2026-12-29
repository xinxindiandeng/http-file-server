using System.Diagnostics;
using System.Net;
using System.Text;

namespace HFS.Portability;

/// <summary>
/// 多用户场景：这是"本地好几个人一起用"最容易出问题的地方——权限串号、配额互相踩、
/// 一个人改口令把别人踢下线。单账号用例永远发现不了这些，必须真的开两个账号交叉操作。
/// <para>
/// 全部走真实 HTTP：管理员建账号（alice 在 /alice 可读写但不可删，bob 在 /bob 可读写），
/// 两人各自登录拿独立令牌，然后互相读、互相写、并发传、并发下。
/// 结束时把账号表恢复成只剩管理员，并删掉临时目录，避免污染其它断言组。
/// </para>
/// </summary>
internal static class ChecksMultiUser
{
    private const string Group = "多用户";

    private const string AlicePassword = "alice-pass-1";
    private const string BobPassword = "bob-pass-1";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync(HttpClient client, ProbeReport report, string adminToken, string share)
    {
        // 1) 素材：两个用户的私有目录，各放一个只有自己该读到的文件
        Directory.CreateDirectory(Path.Combine(share, "alice"));
        Directory.CreateDirectory(Path.Combine(share, "bob"));
        File.WriteAllText(Path.Combine(share, "alice", "private.txt"), "alice-only", Utf8);
        File.WriteAllText(Path.Combine(share, "bob", "private.txt"), "bob-only", Utf8);

        // 2) 建账号：都限定在自己的目录里，且都不给 delete（验证"能写 != 能删"）
        var create = await ChecksAudit.SendAsync(client, ChecksAudit.JsonReq(HttpMethod.Put, "/api/settings/users", new
        {
            users = new object[]
            {
                new
                {
                    username = "alice",
                    password = AlicePassword,
                    permissions = new[] { new { path = "/alice", access = "read,write" } },
                },
                new
                {
                    username = "bob",
                    password = BobPassword,
                    permissions = new[] { new { path = "/bob", access = "read,write" } },
                },
            },
        }, adminToken));
        if (!report.Check(Group, "管理员能建两个受限账号", create.Status == HttpStatusCode.OK,
                "200", $"{(int)create.Status} {Trim(create.Text)}"))
        {
            Cleanup(share);
            return;
        }

        var alice = await LoginAsync(client, "alice", AlicePassword);
        var bob = await LoginAsync(client, "bob", BobPassword);
        if (!report.Check(Group, "两个账号都能登录且拿到不同令牌",
                alice != null && bob != null && alice != bob,
                "两个非空且不同的令牌", $"{Short(alice)} / {Short(bob)}"))
        {
            await RestoreAsync(client, adminToken);
            Cleanup(share);
            return;
        }

        var aliceToken = alice!;
        var bobToken = bob!;

        // 3) 权限隔离：各读各的 200，读对方的 403
        var aliceOwn = await Status(client, aliceToken, "/api/filesystem/download?path=%2Falice%2Fprivate.txt");
        var bobOwn = await Status(client, bobToken, "/api/filesystem/download?path=%2Fbob%2Fprivate.txt");
        report.Check(Group, "alice 能读自己的文件", aliceOwn == HttpStatusCode.OK, "200", ((int)aliceOwn).ToString());
        report.Check(Group, "bob 能读自己的文件", bobOwn == HttpStatusCode.OK, "200", ((int)bobOwn).ToString());

        var aliceToBob = await Status(client, aliceToken, "/api/filesystem/download?path=%2Fbob%2Fprivate.txt");
        var bobToAlice = await Status(client, bobToken, "/api/filesystem/download?path=%2Falice%2Fprivate.txt");
        report.Check(Group, "alice 读 bob 的文件被拒", aliceToBob == HttpStatusCode.Forbidden,
            "403", ((int)aliceToBob).ToString());
        report.Check(Group, "bob 读 alice 的文件被拒", bobToAlice == HttpStatusCode.Forbidden,
            "403", ((int)bobToAlice).ToString());

        var bobListAlice = await Status(client, bobToken, "/api/filesystem/folder?path=%2Falice");
        report.Check(Group, "bob 列 alice 的目录被拒", bobListAlice == HttpStatusCode.Forbidden,
            "403", ((int)bobListAlice).ToString());

        // 4) 写权限按路径生效，且 write 不含 delete
        var aliceMkdir = await Status(client, aliceToken, "/api/filesystem/mkdir?path=%2Falice%2Fsub", HttpMethod.Post);
        var crossMkdir = await Status(client, aliceToken, "/api/filesystem/mkdir?path=%2Fbob%2Fsub", HttpMethod.Post);
        var bobDelete = await Status(client, bobToken, "/api/filesystem?path=%2Fbob%2Fprivate.txt", HttpMethod.Delete);
        report.Check(Group, "alice 能在自己目录建子目录", aliceMkdir == HttpStatusCode.NoContent,
            "204", ((int)aliceMkdir).ToString());
        report.Check(Group, "alice 不能在 bob 的目录里建目录", crossMkdir == HttpStatusCode.Forbidden,
            "403", ((int)crossMkdir).ToString());
        report.Check(Group, "只有读写的账号删不掉自己的文件（write 不含 delete）", bobDelete == HttpStatusCode.Forbidden,
            "403", ((int)bobDelete).ToString());

        // 5) 角色不串：受限账号碰不到管理接口
        var aliceSettings = await Status(client, aliceToken, "/api/settings");
        var bobAudit = await Status(client, bobToken, "/api/settings/audit?lines=10");
        report.Check(Group, "受限账号读设置快照被拒", aliceSettings == HttpStatusCode.Forbidden,
            "403", ((int)aliceSettings).ToString());
        report.Check(Group, "受限账号读审计日志被拒", bobAudit == HttpStatusCode.Forbidden,
            "403", $"{(int)bobAudit}");

        // 6) 并发上传：两个人同时传各自的文件，会话、临时文件、落盘都不能串
        var uploaded = await Task.WhenAll(
            UploadAsync(client, aliceToken, "alice", "u1.txt", "alice-payload-1234"),
            UploadAsync(client, bobToken, "bob", "u2.txt", "bob-payload-5678"));
        report.Check(Group, "两用户并发上传各自成功", uploaded.All(x => x.Status == HttpStatusCode.OK),
            "两个 200", string.Join(",", uploaded.Select(x => (int)x.Status)));

        var aliceWritten = ReadShare(share, "alice", "u1.txt");
        var bobWritten = ReadShare(share, "bob", "u2.txt");
        report.Check(Group, "并发上传的内容各自落盘正确",
            aliceWritten == "alice-payload-1234" && bobWritten == "bob-payload-5678",
            "各自内容完整", $"{aliceWritten ?? "(缺失)"} / {bobWritten ?? "(缺失)"}");

        // 7) 并发下载：两个人的下载配额互不挤占（超限应排队成功，而不是把对方打成 5xx）
        var clock = Stopwatch.StartNew();
        var downloads = Enumerable.Range(0, 6).Select(_ => DownloadAsync(client, aliceToken, "/alice/private.txt"))
            .Concat(Enumerable.Range(0, 6).Select(_ => DownloadAsync(client, bobToken, "/bob/private.txt")));
        var results = await Task.WhenAll(downloads);
        clock.Stop();
        var okCount = results.Count(r => r.Status == HttpStatusCode.OK);
        var serverErrors = results.Count(r => (int)r.Status >= 500);
        report.Metric("12 路混合并发下载", $"{clock.ElapsedMilliseconds} ms（6 个 alice + 6 个 bob）");
        report.Check(Group, "12 路混合并发下载全部 200 且无 5xx",
            okCount == results.Length && serverErrors == 0,
            "12 个 200", $"{okCount} 个 200 / {serverErrors} 个 5xx");

        // 8) 多设备：同一账号再登录一次，两个令牌同时可用
        var alicePhone = await LoginAsync(client, "alice", AlicePassword);
        var deviceStatuses = alicePhone == null
            ? new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized }
            : new[]
            {
                await Status(client, alicePhone, "/api/filesystem/folder?path=%2Falice"),
                await Status(client, aliceToken, "/api/filesystem/folder?path=%2Falice"),
            };
        report.Check(Group, "同一账号多设备登录：两个令牌都能用",
            deviceStatuses.All(s => s == HttpStatusCode.OK),
            "两个 200", string.Join(",", deviceStatuses.Select(s => (int)s)));

        // 9) 改口令只踢自己：alice 换口令后她的旧令牌全废，bob 不受影响
        var changed = await ChecksAudit.SendJsonAsync(client, aliceToken, "/api/settings/password",
            new { currentPassword = AlicePassword, newPassword = "alice-pass-2" });
        report.Check(Group, "用户能改自己的口令", changed.Status == HttpStatusCode.OK,
            "200", $"{(int)changed.Status} {Trim(changed.Text)}");

        var revoked = await Status(client, aliceToken, "/api/auth/me");
        report.Check(Group, "改口令后旧令牌立即失效", revoked == HttpStatusCode.Unauthorized,
            "401", ((int)revoked).ToString());

        var bobAfter = await Status(client, bobToken, "/api/filesystem/folder?path=%2Fbob");
        report.Check(Group, "改口令不牵连别的账号", bobAfter == HttpStatusCode.OK,
            "200", ((int)bobAfter).ToString());

        var relogin = await LoginAsync(client, "alice", "alice-pass-2");
        report.Check(Group, "新口令能重新登录", relogin != null, "拿到令牌", Short(relogin));

        // 10) 审计要记到人：多用户场景里没有操作者名字，等于无法追责
        var audit = await ChecksAudit.SendAsync(client, ChecksAudit.Req(HttpMethod.Get, "/api/settings/audit?lines=500", adminToken));
        var hasAlice = audit.Text.Contains("alice", StringComparison.Ordinal);
        var hasBob = audit.Text.Contains("bob", StringComparison.Ordinal);
        report.Check(Group, "审计记录里能查到两个用户的操作",
            audit.Status == HttpStatusCode.OK && hasAlice && hasBob,
            "200 且含 alice 与 bob",
            $"{(int)audit.Status} / alice {hasAlice} / bob {hasBob}");

        // 11) 收尾：账号表恢复成只剩管理员，目录删掉；恢复后管理员不能反被带崩
        await RestoreAsync(client, adminToken);
        Cleanup(share);

        var stillAdmin = await Status(client, adminToken, "/api/settings");
        report.Check(Group, "账号表恢复后管理员仍然可用", stillAdmin == HttpStatusCode.OK,
            "200", ((int)stillAdmin).ToString());

        var orphan = await Status(client, bobToken, "/api/auth/me");
        report.Check(Group, "被删账号的令牌随之失效", orphan == HttpStatusCode.Unauthorized,
            "401", ((int)orphan).ToString());
    }

    private static async Task<ChecksAudit.Result> UploadAsync(
        HttpClient client, string token, string dir, string name, string content)
    {
        var bytes = Utf8.GetBytes(content);
        var init = await ChecksAudit.SendJsonAsync(client, token, "/api/upload/init",
            new { path = "/" + dir, name, size = bytes.Length });
        var id = ChecksAudit.Field(init.Text, "id");
        if (id == null) return init;

        var append = await ChecksAudit.SendAsync(client,
            ChecksAudit.RawReq(HttpMethod.Put, $"/api/upload/{id}?offset=0", token, bytes));
        if (append.Status is not (HttpStatusCode.OK or HttpStatusCode.NoContent)) return append;

        return await ChecksAudit.SendAsync(client, ChecksAudit.Req(HttpMethod.Post, $"/api/upload/{id}/complete", token));
    }

    private static async Task<ChecksAudit.Result> DownloadAsync(HttpClient client, string token, string path) =>
        await ChecksAudit.SendAsync(client, ChecksAudit.Req(HttpMethod.Get,
            "/api/filesystem/download?path=" + Uri.EscapeDataString(path), token));

    private static async Task<HttpStatusCode> Status(
        HttpClient client, string token, string url, HttpMethod? method = null) =>
        (await ChecksAudit.SendAsync(client, ChecksAudit.Req(method ?? HttpMethod.Get, url, token))).Status;

    private static async Task<string?> LoginAsync(HttpClient client, string user, string password)
    {
        var login = await ChecksAudit.SendAsync(client,
            ChecksAudit.JsonReq(HttpMethod.Post, "/api/auth/login", new { username = user, password }));
        return login.Status == HttpStatusCode.OK ? ChecksAudit.Field(login.Text, "token") : null;
    }

    /// <summary>把用户表恢复成"只剩管理员"（测试账号全部删掉）。</summary>
    private static async Task RestoreAsync(HttpClient client, string adminToken) =>
        await ChecksAudit.SendAsync(client, ChecksAudit.JsonReq(HttpMethod.Put, "/api/settings/users",
            new { users = Array.Empty<object>() }, adminToken));

    private static string? ReadShare(string share, params string[] parts)
    {
        var path = Path.Combine(new[] { share }.Concat(parts).ToArray());
        return File.Exists(path) ? File.ReadAllText(path, Utf8) : null;
    }

    private static void Cleanup(string share)
    {
        foreach (var dir in new[] { "alice", "bob" })
        {
            try
            {
                var path = Path.Combine(share, dir);
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { /* 清理失败不影响结论 */ }
        }
    }

    private static string Short(string? token) =>
        token == null ? "(无)" : token.Length <= 12 ? token : token[..12] + "…";

    private static string Trim(string text) => text.Length <= 80 ? text : text[..80] + "…";
}
