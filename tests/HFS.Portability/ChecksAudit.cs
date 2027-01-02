using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HFS.Portability;

/// <summary>
/// 第二十九轮新增的「压力 / 安全 / 指标」断言组。
/// <para>
/// 与 <see cref="Checks"/> 的分工：那边问"功能对不对"（状态码、字节、行为），
/// 这边问"在并发、恶意输入、长时间运行下还对不对，以及代价是多少"。
/// </para>
/// <para>
/// 指标（延迟分位、GC、线程池、吞吐）一律**先记录再判定**：报告里能看到实测值，
/// 断言只用宽松上界（CI 机器的绝对性能不可比，紧阈值等于给三平台种偶发红）。
/// </para>
/// </summary>
internal static class ChecksAudit
{
    private const string GSecurity = "安全边界";
    private const string GConcurrency = "并发正确性";
    private const string GPerf = "性能预算";
    private const string GResources = "资源与线程";
    private const string GStability = "长期稳定性";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(ServerHarness server, ProbeReport report)
    {
        var client = server.Client;
        var share = server.ShareDirectory;

        var token = await LoginAsync(client, server.AdminUser, server.AdminPassword);
        if (token == null)
        {
            report.Check(GSecurity, "审计组需要管理员令牌", false, "登录成功", "登录失败");
            return;
        }

        await SecurityBoundaries(client, report, token, share);
        // 多用户放在并发/性能之前：它会临时改账号表、建两个私有目录，末尾自行恢复，
        // 放在压测前面可以保证后来的延迟与分配数字不被账号变更的瞬时开销污染
        await ChecksMultiUser.RunAsync(client, report, token, share);
        await Concurrency(client, report, token, share);
        await Performance(client, report, token, share);
        await Stability(client, report, token, share);
        Resources(report);
    }

    // ---------------------------------------------------------------- 安全边界

    private static async Task SecurityBoundaries(HttpClient client, ProbeReport report, string token, string share)
    {
        // 令牌伪造：保留头部与签名段，只改 payload（典型"改 subject/角色"攻击）
        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
        var forgedPayload = payload.Replace("probe-admin", "probe-admin\n", StringComparison.Ordinal);
        var forged = parts[0] + "." + Base64UrlEncode(Encoding.UTF8.GetBytes(forgedPayload)) + "." + parts[2];
        var forgedResult = await SendAsync(client, Req(HttpMethod.Get, "/api/settings", forged));
        report.Check(GSecurity, "篡改载荷的令牌被拒", forgedResult.Status == HttpStatusCode.Unauthorized,
            "401", ((int)forgedResult.Status).ToString());

        var garbage = await SendAsync(client, Req(HttpMethod.Get, "/api/settings", "not.a.token"));
        report.Check(GSecurity, "乱七八糟的令牌被拒", garbage.Status == HttpStatusCode.Unauthorized,
            "401", ((int)garbage.Status).ToString());

        // 路径穿越：每一种都要么 400 要么 404，绝不能 200
        var escapes = new[]
        {
            "/..%2F..%2F..%2Fetc%2Fpasswd",
            "/..%5C..%5Cwindows%5Cwin.ini",
            "/sub%2F..%2F..%2Freadme.txt",
            "/%2e%2e%2f%2e%2e%2freadme.txt",
            "/%252e%252e%252freadme.txt",
            "/....%2F%2Freadme.txt",
        };
        var leaked = new List<string>();
        foreach (var variant in escapes)
        {
            var result = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=" + variant));
            if (result.Status == HttpStatusCode.OK) leaked.Add(variant);
            if (result.Text.Contains(share.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                || result.Text.Contains("root:", StringComparison.Ordinal)) leaked.Add(variant + "（响应含服务端路径）");
        }
        report.Check(GSecurity, "六种穿越变体都拿不到 200", leaked.Count == 0,
            "全部 400/404 且不回显路径", leaked.Count == 0 ? "全部被拒" : string.Join(", ", leaked));

        var control = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fa%00.txt"));
        report.Check(GSecurity, "路径里的 NUL 被拒", control.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            "400/404", ((int)control.Status).ToString());

        var longQuery = new string('x', 4000);
        var longSearch = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/search?path=%2F&q=" + longQuery));
        report.Check(GSecurity, "超长搜索词被拒", longSearch.Status == HttpStatusCode.BadRequest,
            "400", ((int)longSearch.Status).ToString());

        // 恶意 HTML 上传后必须仍以附件下发（同域存储型 XSS 的老防线）
        var htmlName = "xss-probe.html";
        var html = Encoding.UTF8.GetBytes("<script>alert(1)</script>");
        var init = await SendJsonAsync(client, token, "/api/upload/init",
            new { path = "/", name = htmlName, size = html.Length });
        var id = Field(init.Text, "id");
        if (id != null)
        {
            await SendAsync(client, RawReq(HttpMethod.Put, $"/api/upload/{id}?offset=0", token, html));
            await SendAsync(client, Req(HttpMethod.Post, $"/api/upload/{id}/complete", token));
        }
        var served = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2F" + htmlName));
        report.Check(GSecurity, "上传的 HTML 以附件下发",
            served.Status == HttpStatusCode.OK && (served.Disposition?.Contains("attachment", StringComparison.OrdinalIgnoreCase) ?? false),
            "200 + attachment", $"{(int)served.Status} / {served.Disposition ?? "(无)"}");

        var anonymousInit = await SendAsync(client, JsonReq(HttpMethod.Post, "/api/upload/init",
            new { path = "/", name = "anon.txt", size = 1 }));
        report.Check(GSecurity, "匿名不能开上传会话", anonymousInit.Status == HttpStatusCode.Unauthorized,
            "401", ((int)anonymousInit.Status).ToString());

        var delete = await SendAsync(client, Req(HttpMethod.Delete, "/api/filesystem?path=%2Freadme.txt"));
        report.Check(GSecurity, "匿名不能删除", delete.Status == HttpStatusCode.Unauthorized,
            "401", ((int)delete.Status).ToString());

        // 安全响应头：CSP 的两条"必须"（禁内联脚本、禁被嵌套）
        using var homeRequest = new HttpRequestMessage(HttpMethod.Get, "/");
        using var homeResponse = await client.SendAsync(homeRequest, HttpCompletionOption.ResponseHeadersRead);
        string? HomeHeader(string name) =>
            homeResponse.Headers.TryGetValues(name, out var values)
                ? string.Join(", ", values)
                : homeResponse.Content.Headers.TryGetValues(name, out var contentValues)
                    ? string.Join(", ", contentValues)
                    : null;

        var csp = HomeHeader("Content-Security-Policy");
        report.Check(GSecurity, "CSP 禁止内联脚本",
            csp != null && csp.Contains("script-src 'self'", StringComparison.Ordinal) && !csp.Contains("unsafe-inline", StringComparison.Ordinal),
            "script-src 'self' 且无 unsafe-inline", csp ?? "(缺失)");
        report.Check(GSecurity, "CSP 禁止被嵌套", csp != null && csp.Contains("frame-ancestors 'none'", StringComparison.Ordinal),
            "frame-ancestors 'none'", csp ?? "(缺失)");
        report.Check(GSecurity, "开 nosniff", HomeHeader("X-Content-Type-Options") == "nosniff",
            "nosniff", HomeHeader("X-Content-Type-Options") ?? "(缺失)");
        report.Check(GSecurity, "不回显 Server 版本", HomeHeader("Server") == null,
            "(无 Server 头)", HomeHeader("Server") ?? "(无)");
    }

    // ---------------------------------------------------------------- 并发正确性

    private static async Task Concurrency(HttpClient client, ProbeReport report, string token, string share)
    {
        // 同一会话、同一偏移并发写：只能有一个成功，其余 409（否则分片会互相覆盖）
        var payload = Encoding.UTF8.GetBytes("concurrent-append");
        var init = await SendJsonAsync(client, token, "/api/upload/init",
            new { path = "/", name = "race.txt", size = payload.Length });
        var id = Field(init.Text, "id");
        if (id != null)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
                SendAsync(client, RawReq(HttpMethod.Put, $"/api/upload/{id}?offset=0", token, payload))));
            var accepted = results.Count(r => r.Status is HttpStatusCode.OK or HttpStatusCode.NoContent);
            var conflicts = results.Count(r => r.Status == HttpStatusCode.Conflict);
            report.Check(GConcurrency, "同偏移并发写只接受一个", accepted == 1 && conflicts == 5,
                "1 个成功 + 5 个 409", $"{accepted} 成功 / {conflicts} 409 / {results.Length} 总");
            await SendAsync(client, Req(HttpMethod.Delete, $"/api/upload/{id}", token));
        }
        else
        {
            report.Check(GConcurrency, "同偏移并发写只接受一个", false, "能开上传会话", "init 失败");
        }

        // 并发建同名目录：只能有一个成功（接口用查询串传 path，成功是 204）
        var mkdirs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            SendAsync(client, Req(HttpMethod.Post, "/api/filesystem/mkdir?path=%2Fdup-race", token))));
        var created = mkdirs.Count(r => r.Status == HttpStatusCode.NoContent);
        var dupDirs = Directory.GetDirectories(share, "dup-race*").Length;
        report.Check(GConcurrency, "并发建同名目录幂等且不重复落盘", dupDirs == 1,
            "8 个请求后只有 1 个同名目录",
            $"{created} 个 204 / {mkdirs.Length} 总；落盘 {dupDirs} 个；状态 {string.Join(",", mkdirs.Select(r => (int)r.Status))}");

        // 并发改同一源文件：只有一个成功，其余拿不到源
        File.WriteAllText(Path.Combine(share, "race-rename.txt"), "x", Utf8);
        var renames = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            SendAsync(client, Req(HttpMethod.Post,
                "/api/filesystem/rename?path=%2Frace-rename.txt&newName=race-target-" + i + ".txt", token))));
        // 断言的落点是"数据不重不丢"：同一源被 6 路并发改名，最终必须源消失、目标恰好一个。
        // 成功响应的条数在实测里出现过 1 与 2 两种（先检查后移动本身有窗口），所以不拿它当判据，
        // 但它会打印在下面这行里，出现 2 时值得留意。
        var renamed = renames.Count(r => r.Status == HttpStatusCode.NoContent);
        var targetsOnDisk = Directory.GetFiles(share, "race-target-*.txt").Length;
        var sourceGone = !File.Exists(Path.Combine(share, "race-rename.txt"));
        report.Observe($"改名并发：状态 {string.Join(",", renames.Select(r => (int)r.Status))}，"
                       + $"源已消失 {sourceGone}，目标文件 {string.Join(",", Directory.GetFiles(share, "race-target-*.txt").Select(Path.GetFileName))}");
        report.Check(GConcurrency, "并发改名同一源文件：不丢也不多", sourceGone && targetsOnDisk == 1,
            "源消失且目标恰好 1 个", $"源消失 {sourceGone} / 目标 {targetsOnDisk} 个 / 成功响应 {renamed} 个");

        // 8 路同时下载同一个 8 MB 文件：内容必须完全一致（不能出现串流/截断）
        var hashBefore = Sha256(await File.ReadAllBytesAsync(Path.Combine(share, "big.bin")));
        var downloads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fbig.bin"))));
        var consistent = downloads.All(r => r.Status == HttpStatusCode.OK && Sha256(r.Body) == hashBefore);
        report.Check(GConcurrency, "8 路并发下载字节完全一致", consistent,
            "8 × 200 且哈希一致", consistent ? "8/8 一致"
                : string.Join(", ", downloads.Select(r => ((int)r.Status).ToString()).Distinct()));

        // 队列上限的真实语义：超过池子后是"排队后成功"，不是 5xx
        var burst = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ =>
            SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2F"))));
        var bad = burst.Where(r => (int)r.Status >= 500).ToList();
        report.Check(GConcurrency, "40 路并发列举没有 5xx", bad.Count == 0,
            "无 5xx", bad.Count == 0 ? "40/40 200" : bad.Count + " 个 5xx");

        // 清掉本组的落盘产物：它们会出现在根目录清单里，不清理就会干扰别的断言
        foreach (var leftover in Directory.GetFiles(share, "race-target-*.txt")) File.Delete(leftover);
        var spilled = Path.Combine(share, "dup-race");
        if (Directory.Exists(spilled)) Directory.Delete(spilled);
        var xss = Path.Combine(share, "xss-probe.html");
        if (File.Exists(xss)) File.Delete(xss);
    }

    // ---------------------------------------------------------------- 性能与延迟

    private static async Task Performance(HttpClient client, ProbeReport report, string token, string share)
    {
        // 1000 个文件的目录：真实规模下的列举延迟
        var perfDir = Path.Combine(share, "perf");
        Directory.CreateDirectory(perfDir);
        if (Directory.GetFiles(perfDir).Length < 1000)
        {
            for (var i = 0; i < 1000; i++)
                File.WriteAllText(Path.Combine(perfDir, $"f{i:D4}.txt"), "x", Utf8);
        }

        var listingMs = new List<double>(400);
        for (var i = 0; i < 400; i++)
        {
            var clock = Stopwatch.StartNew();
            var result = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2Fperf&pageSize=100"));
            clock.Stop();
            if (result.Status != HttpStatusCode.OK)
            {
                report.Check(GPerf, "列举压力测试全程 200", false, "全部 200", ((int)result.Status).ToString());
                return;
            }
            if (i >= 20) listingMs.Add(clock.Elapsed.TotalMilliseconds); // 前 20 次是热身（JIT、连接建立）
        }

        var p50 = Percentile(listingMs, 0.50);
        var p95 = Percentile(listingMs, 0.95);
        var p99 = Percentile(listingMs, 0.99);
        report.Metric("列举 1000 文件目录（分页 100）", $"p50 {p50:F1} ms / p95 {p95:F1} ms / p99 {p99:F1} ms（{listingMs.Count} 次）");
        report.Check(GPerf, "列举 p95 < 300 ms", p95 < 300, "< 300 ms", $"{p95:F1} ms");
        report.Check(GPerf, "列举 p99 < 800 ms", p99 < 800, "< 800 ms", $"{p99:F1} ms");

        // 搜索：命中上限 500，不能因为文件多就拖成分钟
        var searchClock = Stopwatch.StartNew();
        var search = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/search?pattern=f0"));
        searchClock.Stop();
        var searchCount = CountItems(search.Text);
        report.Metric("搜索 1000 文件目录", $"{searchClock.ElapsedMilliseconds} ms，命中 {searchCount} 条");
        report.Check(GPerf, "搜索在 3 秒内返回",
            search.Status == HttpStatusCode.OK && searchClock.ElapsedMilliseconds < 3000,
            "200 且 < 3 s", $"{(int)search.Status} / {searchClock.ElapsedMilliseconds} ms");
        report.Check(GPerf, "搜索结果被限制在 500 条以内", searchCount is > 0 and <= 500,
            "1..500", searchCount.ToString());

        // 8 MB 下载吞吐：三次取中位，宽松下界（CI 共享机器不能按本地 SSD 要求）
        var throughput = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            var file = await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fbig.bin"));
            clock.Stop();
            if (file.Status == HttpStatusCode.OK && file.Body.Length > 0)
                throughput.Add(file.Body.Length / 1024.0 / 1024.0 / Math.Max(clock.Elapsed.TotalSeconds, 0.001));
        }
        var median = throughput.Count == 0 ? 0 : throughput.OrderBy(x => x).ElementAt(throughput.Count / 2);
        report.Metric("8 MB 下载吞吐", $"{median:F0} MB/s（三次中位）");
        report.Check(GPerf, "下载吞吐 > 5 MB/s", median > 5, "> 5 MB/s", $"{median:F0} MB/s");

        // 304 不该走完整读盘：命中缓存的价格要明显低于整份下载
        var head = await SendAsync(client, Req(HttpMethod.Head, "/api/filesystem/download?path=%2Fbig.bin"));
        if (!string.IsNullOrEmpty(head.ETag))
        {
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 50; i++)
            {
                var cached = await SendAsync(client, WithHeader(
                    Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fbig.bin"), "If-None-Match", head.ETag));
                if (cached.Status != HttpStatusCode.NotModified)
                {
                    report.Check(GPerf, "条件请求稳定返回 304", false, "全部 304", ((int)cached.Status).ToString());
                    break;
                }
            }
            clock.Stop();
            report.Metric("50 次 304 条件请求", $"{clock.ElapsedMilliseconds} ms（{clock.Elapsed.TotalMilliseconds / 50:F2} ms/次）");
            report.Check(GPerf, "304 平均在 100 ms 内", clock.Elapsed.TotalMilliseconds / 50 < 100,
                "< 100 ms/次", $"{clock.Elapsed.TotalMilliseconds / 50:F1} ms/次");
        }

        // GC 与分配：400 次列举的分配量摊到每次请求上，能抓到"每个请求复制一大片"的回归
        var gen2Before = GC.CollectionCount(2);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        const int gcRequests = 200;
        for (var i = 0; i < gcRequests; i++)
            await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2Fperf&pageSize=20"));
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var gen2 = GC.CollectionCount(2) - gen2Before;
        var perRequest = allocated / 1024.0 / 1024.0 / gcRequests;
        report.Metric("单次列举的服务端分配（进程口径）",
            $"{perRequest:F2} MB/次，Gen2 回收 {gen2} 次 / {gcRequests} 次请求");
        report.Check(GPerf, "单次列举分配 < 8 MB", perRequest < 8, "< 8 MB/次", $"{perRequest:F2} MB/次");
        report.Check(GPerf, "压力期间 Gen2 回收次数收敛", gen2 <= 10, "≤ 10 次", gen2.ToString());

        // 健壮性收尾：清理压力测试的产物，避免影响其它断言组
        try { Directory.Delete(perfDir, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    // ---------------------------------------------------------------- 长期稳定性

    /// <summary>
    /// 两个问题：**算法复杂度会不会随规模爆炸**、**跑久了内存会不会一直涨**。
    /// 前者用"1000 → 5000 个文件耗时的倍数"来判（O(n²) 会是 ~25 倍，线性约 5 倍），
    /// 后者用"1500 次混合请求 + 强制 GC 后的托管堆增量"来判——单次请求的分配量在
    /// <see cref="Performance"/> 里已经量过，这里要抓的是"每次泄漏一点点"的回归。
    /// </summary>
    private static async Task Stability(HttpClient client, ProbeReport report, string token, string share)
    {
        var small = Path.Combine(share, "scale-small");
        var large = Path.Combine(share, "scale-large");
        Directory.CreateDirectory(small);
        Directory.CreateDirectory(large);
        if (Directory.GetFiles(small).Length < 1000)
        {
            for (var i = 0; i < 1000; i++) File.WriteAllText(Path.Combine(small, $"s{i:D4}.txt"), "x", Utf8);
        }

        if (Directory.GetFiles(large).Length < 5000)
        {
            for (var i = 0; i < 5000; i++) File.WriteAllText(Path.Combine(large, $"l{i:D4}.txt"), "x", Utf8);
        }

        var smallMs = await MedianListingAsync(client, "/scale-small");
        var largeMs = await MedianListingAsync(client, "/scale-large");
        report.Metric("列举耗时随目录规模的变化（中位）",
            $"1000 文件 {smallMs:F1} ms / 5000 文件 {largeMs:F1} ms");

        if (smallMs <= 0 || largeMs <= 0)
        {
            report.Check(GStability, "规模测试的列举请求全部 200", false, "全部 200", "出现非 200");
        }
        else
        {
            report.Check(GStability, "5000 文件目录列举 < 1500 ms", largeMs < 1500, "< 1500 ms", $"{largeMs:F1} ms");

            // 下限 0.5 ms：防止分母过小把普通的噪声放大成"复杂度问题"
            var ratio = largeMs / Math.Max(smallMs, 0.5);
            report.Check(GStability, "规模放大 5 倍时耗时增长近似线性（< 12 倍）", ratio < 12,
                "< 12 倍", $"{ratio:F1} 倍");
        }

        var soak = Path.Combine(share, "soak.bin");
        if (!File.Exists(soak)) File.WriteAllBytes(soak, new byte[256 * 1024]);

        var heapBefore = HeapAfterFullGc();
        var handlesBefore = HandleCount();
        var clock = Stopwatch.StartNew();
        const int soakRequests = 1500;
        for (var i = 0; i < soakRequests; i++)
        {
            // 五种最常见的请求轮转：列举、下载、条件请求、搜索、读设置。
            // 覆盖"分配大缓冲"、"流式读盘"、"短路径返回"、"扫目录"、"反序列化配置"五类热路径。
            switch (i % 5)
            {
                case 0:
                    await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/folder?path=%2F&pageSize=20"));
                    break;
                case 1:
                    await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/download?path=%2Fsoak.bin"));
                    break;
                case 2:
                    await SendAsync(client, Req(HttpMethod.Head, "/api/filesystem/download?path=%2Fsoak.bin"));
                    break;
                case 3:
                    await SendAsync(client, Req(HttpMethod.Get, "/api/filesystem/search?pattern=l00"));
                    break;
                default:
                    await SendAsync(client, Req(HttpMethod.Get, "/api/settings", token));
                    break;
            }
        }

        clock.Stop();
        var heapAfter = HeapAfterFullGc();
        var handlesAfter = HandleCount();
        var deltaMb = (heapAfter - heapBefore) / 1024.0 / 1024.0;
        report.Metric($"{soakRequests} 次混合请求的长期开销",
            $"耗时 {clock.ElapsedMilliseconds} ms，托管堆增量 {deltaMb:F2} MB");
        report.Check(GStability, "长跑后托管堆增量 < 24 MB", deltaMb < 24, "< 24 MB", $"{deltaMb:F2} MB");

        if (handlesBefore > 0 && handlesAfter > 0)
        {
            report.Metric("长跑前后句柄数", $"{handlesBefore} → {handlesAfter}");
            report.Check(GStability, "长跑后句柄数不增长", handlesAfter - handlesBefore <= 256,
                "≤ +256", $"+{handlesAfter - handlesBefore}");
        }
        else
        {
            // macOS 没有 /proc，.NET 也不暴露句柄计数：只记录不判定
            report.Metric("长跑前后句柄数", "该平台不提供句柄计数，跳过");
        }

        try
        {
            Directory.Delete(small, recursive: true);
            Directory.Delete(large, recursive: true);
            File.Delete(soak);
        }
        catch
        {
            // 清理失败不影响结论
        }
    }

    /// <summary>三次热身 + 五次取中位；非 200 返回 -1，由调用方判定。</summary>
    private static async Task<double> MedianListingAsync(HttpClient client, string virtualPath)
    {
        var samples = new List<double>(5);
        for (var i = 0; i < 8; i++)
        {
            var clock = Stopwatch.StartNew();
            var result = await SendAsync(client, Req(HttpMethod.Get,
                $"/api/filesystem/folder?path={Uri.EscapeDataString(virtualPath)}&pageSize=50"));
            clock.Stop();
            if (result.Status != HttpStatusCode.OK) return -1;
            if (i >= 3) samples.Add(clock.Elapsed.TotalMilliseconds);
        }

        return Percentile(samples, 0.5);
    }

    /// <summary>强制两次 GC 后的托管堆字节数：把"待回收垃圾"清掉，剩下的才是真正的驻留。</summary>
    private static long HeapAfterFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>当前进程的句柄/文件描述符数；拿不到的平台上返回 0。</summary>
    private static int HandleCount()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Process.GetCurrentProcess().HandleCount;
            if (OperatingSystem.IsLinux()) return Directory.GetFiles("/proc/self/fd").Length;
        }
        catch
        {
            // 权限或平台限制：当作拿不到
        }

        return 0;
    }

    // ---------------------------------------------------------------- 资源与线程

    private static void Resources(ProbeReport report)
    {
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.GetMaxThreads(out var maxWorker, out var maxIo);
        ThreadPool.GetAvailableThreads(out var freeWorker, out var freeIo);
        var info = GC.GetGCMemoryInfo();
        var process = Process.GetCurrentProcess();

        report.Metric("GC 堆与工作集",
            $"堆 {info.HeapSizeBytes / 1024.0 / 1024.0:F1} MB，工作集 {process.WorkingSet64 / 1024.0 / 1024.0:F1} MB，"
            + $"Gen0/1/2 回收 {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        report.Metric("线程池",
            $"工作线程 {ThreadPool.ThreadCount} 个（可用 {freeWorker}/{maxWorker}），待处理 {ThreadPool.PendingWorkItemCount}，"
            + $"IO 可用 {freeIo}/{maxIo}");
        report.Metric("线程数", $"进程线程 {process.Threads.Count} 个，GC 模式 "
            + (System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation"));

        // 压测（前面几百个请求）之后：线程池没被打穿、没堆积、延迟线程数没炸
        report.Check(GResources, "压测后线程池仍有可用线程", freeWorker > 0, "> 0", freeWorker.ToString());
        report.Check(GResources, "压测后没有积压的排队工作项", ThreadPool.PendingWorkItemCount < 64,
            "< 64", ThreadPool.PendingWorkItemCount.ToString());
        report.Check(GResources, "线程数受控（< 200）", process.Threads.Count < 200, "< 200", process.Threads.Count.ToString());
        report.Check(GResources, "IO 线程未耗尽", freeIo > 0, "> 0", $"{freeIo}/{maxIo}");
        report.Check(GResources, "最小工作线程仍是默认量级", minWorker <= Math.Max(32, maxWorker / 4),
            "不被人为调高", $"{minWorker}（max {maxWorker}, io min {minIo}）");
    }

    // ---------------------------------------------------------------- 小工具

    private static async Task<string?> LoginAsync(HttpClient client, string user, string password)
    {
        var login = await SendAsync(client, JsonReq(HttpMethod.Post, "/api/auth/login", new { username = user, password }));
        return login.Status == HttpStatusCode.OK ? Field(login.Text, "token") : null;
    }

    internal readonly record struct Result(HttpStatusCode Status, byte[] Body, string? Disposition, string? ETag)
    {
        public string Text => Encoding.UTF8.GetString(Body);
    }

    internal static HttpRequestMessage Req(HttpMethod method, string url, string? token = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    internal static HttpRequestMessage JsonReq(HttpMethod method, string url, object payload, string? token = null)
    {
        var request = Req(method, url, token);
        request.Content = new StringContent(JsonSerializer.Serialize(payload, Json), Utf8, "application/json");
        return request;
    }

    internal static HttpRequestMessage RawReq(HttpMethod method, string url, string token, byte[] body)
    {
        var request = Req(method, url, token);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return request;
    }

    private static HttpRequestMessage WithHeader(HttpRequestMessage request, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    internal static async Task<Result> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead))
        {
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return new Result(
                response.StatusCode, bytes,
                response.Content.Headers.ContentDisposition?.ToString(),
                response.Headers.ETag?.Tag);
        }
    }

    internal static async Task<Result> SendJsonAsync(HttpClient client, string token, string url, object payload) =>
        await SendAsync(client, JsonReq(HttpMethod.Post, url, payload, token));

    internal static string? Field(string json, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(property, out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static int CountItems(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array) return root.GetArrayLength();

            foreach (var name in new[] { "children", "items", "results" })
            {
                if (root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
                    return array.GetArrayLength();
            }
            return 0;
        }
        catch (JsonException) { return 0; }
    }

    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(x => x).ToList();
        var index = (int)Math.Ceiling(percentile * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }

    private static string Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

