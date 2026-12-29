using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Core;
using HFS.Core.Streams;
using HFS.Core.Transfers;
using HFS.Core.Uploads;
using Microsoft.IdentityModel.Tokens;

/// <summary>
/// 第二十九轮补的断言组：不再只问"能不能成功/该不该失败"，而是问
/// 边界与恶意输入、并发与线程调度、限速节流、GC 分配预算、安全原语。
/// <para>
/// 独立成文件是刻意的：Program.cs 已经一千多行，往里面继续塞会让"某条断言挂了"
/// 的定位成本变高。这里按主题分方法，失败信息带实测值。
/// </para>
/// </summary>
internal static class Suites
{
    private static int _failures;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok)
        {
            Console.WriteLine("  ok   " + name);
            return;
        }

        _failures++;
        Console.WriteLine("  FAIL " + name + (detail is null ? "" : "  → " + detail));
    }

    private static void Section(string title) => Console.WriteLine(Environment.NewLine + title);

    /// <summary>跑完全部新增断言，返回失败条数（由 Program.cs 累加进总失败数）。</summary>
    public static int RunAll()
    {
        try
        {
            FileNameEdges();
            SchedulerConcurrency().GetAwaiter().GetResult();
            ThrottleAndStreams().GetAwaiter().GetResult();
            UploadQueues();
            IndexAndFingerprint();
            SecurityPrimitives();
            AllocationBudgets();
        }
        catch (Exception e)
        {
            // 断言组自身炸了也要算失败，否则"异常吞掉 = 全绿"
            _failures++;
            Console.WriteLine("  FAIL 断言组自身异常 → " + e.GetType().Name + ": " + e.Message);
        }

        return _failures;
    }

    // ---------------------------------------------------------------- 文件名边界

    private static void FileNameEdges()
    {
        Section("FileNames · 边界与恶意输入");

        Check("清洗 null 返回 null", FileNames.Sanitize(null) is null);
        Check("清洗纯空白返回 null", FileNames.Sanitize("   ") is null);
        Check("清洗单点返回 null", FileNames.Sanitize(".") is null);
        Check("清洗双点返回 null", FileNames.Sanitize("..") is null);
        Check("尾部空格与点被去掉", FileNames.Sanitize("a.txt . .") == "a.txt", FileNames.Sanitize("a.txt . ."));
        Check("201 字符被拒", FileNames.Sanitize(new string('x', 201)) is null);
        Check("恰好 200 字符通过", FileNames.Sanitize(new string('x', 200))?.Length == 200);

        // 保留设备名：Windows 上会打开设备而非文件，是真实的挂马路径
        Check("CON.txt 加前缀", FileNames.Sanitize("CON.txt") == "_CON.txt", FileNames.Sanitize("CON.txt"));
        Check("保留名大小写不敏感", FileNames.Sanitize("con.txt") == "_con.txt", FileNames.Sanitize("con.txt"));
        Check("COM1.log 加前缀", FileNames.Sanitize("COM1.log") == "_COM1.log", FileNames.Sanitize("COM1.log"));
        Check("多段扩展名不误判为保留名", FileNames.Sanitize("NUL.tar.gz") == "NUL.tar.gz", FileNames.Sanitize("NUL.tar.gz"));
        Check("前缀相似名不误判", FileNames.Sanitize("CONSOLE.txt") == "CONSOLE.txt", FileNames.Sanitize("CONSOLE.txt"));

        // 穿越：清洗后必须是"单独一个文件名"，不能再带路径语义
        Check("Windows 盘符路径只留文件名", FileNames.Sanitize("C:\\temp\\evil.txt") == "evil.txt", FileNames.Sanitize("C:\\temp\\evil.txt"));
        Check("Unix 绝对路径只留文件名", FileNames.Sanitize("/etc/passwd") == "passwd", FileNames.Sanitize("/etc/passwd"));
        Check("相对穿越只留文件名", FileNames.Sanitize("..\\..\\evil.txt") == "evil.txt", FileNames.Sanitize("..\\..\\evil.txt"));
        Check("混合分隔符只留文件名", FileNames.Sanitize("....//evil.txt") == "evil.txt", FileNames.Sanitize("....//evil.txt"));

        var samples = new[] { "a.txt", "中文 文件.txt", "😀 emoji.txt", "a b  c.txt", "x.tar.gz", "CON.txt" };
        var notIdempotent = samples
            .Where(s => FileNames.Sanitize(FileNames.Sanitize(s)) != FileNames.Sanitize(s))
            .ToList();
        Check("清洗幂等（再洗一次不变）", notIdempotent.Count == 0, string.Join(", ", notIdempotent));

        // 重命名校验：返回 null 表示合法
        Check("重命名拒绝 null", FileNames.ValidateNewName(null) is not null);
        Check("重命名拒绝修掉空白后为空", FileNames.ValidateNewName("   ") is not null);
        Check("重命名拒绝 . 与 ..", FileNames.ValidateNewName(".") is not null && FileNames.ValidateNewName("..") is not null);
        Check("重命名拒绝三种分隔符", new[] { "a/b.txt", "a\\b.txt", "a:b.txt" }.All(n => FileNames.ValidateNewName(n) is not null));
        Check("重命名拒绝 201 字符", FileNames.ValidateNewName(new string('y', 201)) is not null);
        Check("重命名接受 200 字符", FileNames.ValidateNewName(new string('y', 200)) is null);
        Check("重命名拒绝结尾点", FileNames.ValidateNewName("a.") is not null);
        Check("重命名把首尾空白修掉（\"a \" 视为合法 a）", FileNames.ValidateNewName("a ") is null);
        Check("重命名拒绝保留名", FileNames.ValidateNewName("CON") is not null);
        Check("重命名接受前缀相似名", FileNames.ValidateNewName("CONSOLE.txt") is null);
        Check("重命名接受 NFD 组合字符", FileNames.ValidateNewName("e\u0301.txt") is null);
        Check("重命名接受中文与空格", FileNames.ValidateNewName("报表 2026.12.29.xlsx") is null);

        var cleanedButInvalid = samples
            .Select(FileNames.Sanitize)
            .Where(s => s is not null && FileNames.ValidateNewName(s) is not null)
            .ToList();
        Check("清洗产物一定通过重命名校验（两套规则不漂移）", cleanedButInvalid.Count == 0,
            string.Join(", ", cleanedButInvalid));
    }

    // ---------------------------------------------------------------- 并发与线程调度

    private static async Task SchedulerConcurrency()
    {
        Section("DownloadScheduler · 并发上限 / 排队 / 超时");

        // 每用户 1 路 + 全局 2 路：同一用户第二路必须排队，别的用户仍能拿到名额
        using (var scheduler = new DownloadScheduler())
        {
            scheduler.UpdateLimits(new TransferLimits
            {
                MaxConcurrent = 2, MaxPerUser = 1, MaxQueued = 8, QueueTimeoutSeconds = 5,
            });

            var alice1 = await scheduler.AcquireAsync("alice", "/a1", 1, "10.0.0.1", CancellationToken.None);
            Check("首个名额直接放行", alice1.Status == AcquireStatus.Started && alice1.Ticket is not null, alice1.Status.ToString());

            // 第二路会一直等：不能 await，否则把断言本身挂死
            var aliceQueued = scheduler.AcquireAsync("alice", "/a2", 1, "10.0.0.1", CancellationToken.None);
            await Task.Delay(80);
            Check("同用户第二路进入排队", scheduler.QueuedCount == 1, "排队 " + scheduler.QueuedCount);
            Check("排队请求没有立刻放行", !aliceQueued.IsCompleted);

            var bob = await scheduler.AcquireAsync("bob", "/b1", 1, "10.0.0.2", CancellationToken.None);
            Check("别的用户不受同一用户配额影响（work-conserving）", bob.Status == AcquireStatus.Started, bob.Status.ToString());

            alice1.Ticket!.Dispose();
            var promoted = await aliceQueued.WaitAsync(TimeSpan.FromSeconds(5));
            Check("释放后被放行的正是排队者", promoted.Status == AcquireStatus.Started && promoted.Ticket is not null, promoted.Status.ToString());
            Check("活跃计数为 2（bob + 被放行的 alice）", scheduler.ActiveCount == 2, scheduler.ActiveCount.ToString());

            promoted.Ticket!.Dispose();
            bob.Ticket!.Dispose();
            Check("全部释放后活跃与排队都归零", scheduler.ActiveCount == 0 && scheduler.QueuedCount == 0,
                $"活跃 {scheduler.ActiveCount} / 排队 {scheduler.QueuedCount}");
        }

        // 队列满：直接拒绝并给 Retry-After，不把请求挂住
        using (var full = new DownloadScheduler())
        {
            full.UpdateLimits(new TransferLimits { MaxConcurrent = 1, MaxPerUser = 1, MaxQueued = 1, QueueTimeoutSeconds = 30 });
            var first = await full.AcquireAsync("u1", "/f1", 1, "10.0.0.1", CancellationToken.None);
            var waiter = full.AcquireAsync("u2", "/f2", 1, "10.0.0.2", CancellationToken.None);
            await Task.Delay(50);
            var rejected = await full.AcquireAsync("u3", "/f3", 1, "10.0.0.3", CancellationToken.None);
            Check("队列满时立即拒绝", rejected.Status == AcquireStatus.Rejected, rejected.Status.ToString());
            Check("拒绝时给出 Retry-After", rejected.RetryAfterSeconds > 0, rejected.RetryAfterSeconds.ToString());

            first.Ticket!.Dispose();
            await waiter.WaitAsync(TimeSpan.FromSeconds(5));
            Check("队列满不影响已排队的请求被放行", true);
        }

        // 排队超时：不能无限等，否则客户端只能干等到自己超时
        using (var timing = new DownloadScheduler())
        {
            timing.UpdateLimits(new TransferLimits { MaxConcurrent = 1, MaxPerUser = 1, MaxQueued = 0, QueueTimeoutSeconds = 1 });
            var holder = await timing.AcquireAsync("u1", "/t1", 1, "10.0.0.1", CancellationToken.None);
            var clock = Stopwatch.StartNew();
            var timedOut = await timing.AcquireAsync("u2", "/t2", 1, "10.0.0.2", CancellationToken.None);
            clock.Stop();
            Check("排队超时返回 TimedOut", timedOut.Status == AcquireStatus.TimedOut, timedOut.Status.ToString());
            Check("超时时间接近配置的 1 秒", clock.ElapsedMilliseconds is >= 700 and <= 4000, clock.ElapsedMilliseconds + " ms");
            holder.Ticket!.Dispose();
            Check("超时后队列已摘除（不会残留）", timing.QueuedCount == 0, timing.QueuedCount.ToString());
        }

        // 取消：客户端断开时排队项必须立刻消失，而不是等到超时
        using (var cancel = new DownloadScheduler())
        {
            cancel.UpdateLimits(new TransferLimits { MaxConcurrent = 1, MaxPerUser = 1, MaxQueued = 8, QueueTimeoutSeconds = 30 });
            var holder = await cancel.AcquireAsync("u1", "/c1", 1, "10.0.0.1", CancellationToken.None);
            using var cts = new CancellationTokenSource();
            var pending = cancel.AcquireAsync("u2", "/c2", 1, "10.0.0.2", cts.Token);
            await Task.Delay(60);
            cts.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { /* 预期 */ }
            Check("取消后排队项被摘除", cancel.QueuedCount == 0, cancel.QueuedCount.ToString());
            holder.Ticket!.Dispose();
        }

        // 抢名额的开销：ticket 是每下载一次都要走的路径，锁竞争不能失控
        using (var hot = new DownloadScheduler())
        {
            hot.UpdateLimits(new TransferLimits { MaxConcurrent = 8, MaxPerUser = 0, MaxQueued = 256, QueueTimeoutSeconds = 5 });
            var clock = Stopwatch.StartNew();
            var tasks = Enumerable.Range(0, 200).Select(async i =>
            {
                var got = await hot.AcquireAsync("user" + (i % 4), "/hot" + i, 1, "10.0.0.1", CancellationToken.None);
                got.Ticket?.Dispose();
            }).ToArray();
            await Task.WhenAll(tasks);
            clock.Stop();
            Check("200 次抢名额在 5 秒内完成", clock.ElapsedMilliseconds < 5000, clock.ElapsedMilliseconds + " ms");
            Check("抢完活跃计数归零", hot.ActiveCount == 0, hot.ActiveCount.ToString());
        }
    }

    // ---------------------------------------------------------------- 限速与流包装

    private static async Task ThrottleAndStreams()
    {
        Section("ThrottledStream · 限速与定位");

        await using var payload = new MemoryStream(new byte[20_000]);
        Check("限速为 0 时不包装（同一实例）", ReferenceEquals(ThrottledStream.Wrap(payload, 0), payload));

        await using var plain = new MemoryStream(new byte[20_000]);
        await using var throttled = new ThrottledStream(plain, 200_000); // 200 KB/s → 20 KB 至少 100ms
        var buffer = new byte[20_000];
        var clock = Stopwatch.StartNew();
        // 用 ReadAtLeastAsync：单次 ReadAsync 允许少读，断言"读了 20000 字节"会变成偶发失败
        var read = await throttled.ReadAtLeastAsync(buffer, buffer.Length);
        clock.Stop();
        Check("20 KB 全部读出", read == 20_000, read.ToString());
        Check("限速真的生效（≥70ms）", clock.ElapsedMilliseconds >= 70, clock.ElapsedMilliseconds + " ms");
        Check("限速不会拖成几十秒（≤3s）", clock.ElapsedMilliseconds <= 3000, clock.ElapsedMilliseconds + " ms");

        // 拖动进度条会 Seek 到区间起点：定位必须成功，且不能抛
        throttled.Seek(0, SeekOrigin.Begin);
        Check("支持 Seek 且位置归零", throttled.Position == 0, throttled.Position.ToString());

        // 包装不该改变底层流的可写性（下载路径不写，但"包装后突然不能写"会咬到别处）
        await using var writable = new MemoryStream();
        await using var writableThrottled = new ThrottledStream(writable, 1_000_000);
        Check("可写性跟随底层流", writableThrottled.CanWrite);
        await writableThrottled.WriteAsync(new byte[] { 1, 2, 3, 4 });
        Check("写入透传到底层流", writable.ToArray() is [1, 2, 3, 4], BitConverter.ToString(writable.ToArray()));

        await using var zero = new MemoryStream(new byte[4]);
        await using var unlimited = new ThrottledStream(zero, 0);
        var zeroClock = Stopwatch.StartNew();
        await unlimited.ReadAtLeastAsync(new byte[4], 4);
        zeroClock.Stop();
        Check("限额 0 的包装不引入延迟", zeroClock.ElapsedMilliseconds < 200, zeroClock.ElapsedMilliseconds + " ms");
    }

    // ---------------------------------------------------------------- 上传队列与索引

    private static void UploadQueues()
    {
        Section("UploadJobQueue / UploadIndex · 并发计数");

        var index = new UploadIndex(null);
        using var queue = new UploadJobQueue(index);

        // 不启动消费者：容量 1024，塞 1500 条必然有一部分被丢。
        // 关键不变量：pending + dropped 必须精确等于提交数（这是上一轮修过的竞态）。
        const int total = 1500;
        Parallel.For(0, total, i => queue.Enqueue("/f" + i, "/tmp/f" + i, 1, "owner"));
        var counts = queue.Counts;
        Check("pending + dropped 等于提交数", counts.Pending + counts.Dropped == total,
            $"pending {counts.Pending} / dropped {counts.Dropped} / 合计 {counts.Pending + counts.Dropped}");
        Check("队列满时确实丢弃而不是阻塞", counts.Dropped > 0, counts.Dropped.ToString());
        Check("未启动消费者时没有 running", counts.Running == 0, counts.Running.ToString());

        // 索引：并发登记不能丢条目
        Parallel.For(0, 1000, i => index.Remember(new string('a', 60) + i.ToString("D4"), 10, "/x" + i));
        Check("并发登记 1000 条后计数正确", index.Count == 1000, index.Count.ToString());

        var fingerprint = new string('a', 60) + "0001";
        Check("按指纹查到登记过的路径", index.TryFind(fingerprint, 10, out var found) && found == "/x1", found);
        Check("大小不匹配不算命中", !index.TryFind(fingerprint, 11, out _));
        Check("未登记的指纹不命中", !index.TryFind(new string('b', 64), 10, out _));

        index.Forget(fingerprint);
        Check("Forget 后计数减一且不再命中", index.Count == 999 && !index.TryFind(fingerprint, 10, out _), index.Count.ToString());
    }

    private static void IndexAndFingerprint()
    {
        Section("FileFingerprint · 指纹格式");

        var valid = new string('a', 64);
        Check("64 位十六进制合法", FileFingerprint.IsValid(valid));
        Check("null 不合法", !FileFingerprint.IsValid(null));
        Check("空串不合法", !FileFingerprint.IsValid(""));
        Check("63 位不合法", !FileFingerprint.IsValid(valid[..63]));
        Check("65 位不合法", !FileFingerprint.IsValid(valid + "a"));
        Check("非十六进制字符不合法", !FileFingerprint.IsValid(new string('z', 64)));
        Check("含连字符（带空格格式）不合法", !FileFingerprint.IsValid(string.Join('-', Enumerable.Repeat(valid[..8], 8))));
    }

    // ---------------------------------------------------------------- 安全原语

    private static void SecurityPrimitives()
    {
        Section("安全 · 口令 / 令牌 / 登录锁定");

        var hash = PasswordHasher.Hash("S3cret! pass");
        Check("哈希不是明文", !hash.Contains("S3cret", StringComparison.Ordinal), hash[..Math.Min(16, hash.Length)] + "…");
        Check("正确口令校验通过", PasswordHasher.Verify("S3cret! pass", hash));
        Check("错误口令校验失败", !PasswordHasher.Verify("s3cret! pass", hash));
        Check("空口令校验失败", !PasswordHasher.Verify("", hash));
        Check("识别为哈希格式", PasswordHasher.IsHashed(hash));
        Check("明文不被当作哈希", !PasswordHasher.IsHashed("S3cret! pass"));
        Check("同一口令两次哈希不同（有盐）", PasswordHasher.Hash("same") != PasswordHasher.Hash("same"));
        Check("固定时间比较：相同为真", PasswordHasher.FixedTimeEquals("abc", "abc"));
        Check("固定时间比较：不同为假", !PasswordHasher.FixedTimeEquals("abc", "abd"));
        Check("固定时间比较：长度不同为假", !PasswordHasher.FixedTimeEquals("abc", "abcd"));

        var key = new byte[32];
        new Random(20261229).NextBytes(key);
        var tokens = new JwtTokenService(key, 1);
        var (token, expires) = tokens.CreateToken("probe", new[] { "admin" }, passwordVersion: 7);
        Check("令牌是三段式", token.Count(c => c == '.') == 2, token.Length.ToString());
        Check("过期时间在将来", expires > DateTimeOffset.UtcNow);

        var handler = new JwtSecurityTokenHandler();
        try
        {
            var principal = handler.ValidateToken(token, JwtTokenService.BuildValidationParameters(key), out _);
            Check("自签令牌验签通过", principal.Identity?.IsAuthenticated == true);
            Check("口令版本声明随令牌下发", principal.FindFirst(JwtTokenService.PasswordVersionClaim)?.Value == "7",
                principal.FindFirst(JwtTokenService.PasswordVersionClaim)?.Value ?? "(缺失)");
            Check("角色声明随令牌下发", principal.IsInRole("admin"));
        }
        catch (Exception e)
        {
            Check("自签令牌验签通过", false, e.GetType().Name + ": " + e.Message);
        }

        // 篡改 payload：把最后一个字符换掉，签名必然对不上
        var parts = token.Split('.');
        var tampered = parts[0] + "." + parts[1] + "." + (parts[2][^1] == 'A' ? 'B' : 'A');
        var rejected = false;
        try { handler.ValidateToken(tampered, JwtTokenService.BuildValidationParameters(key), out _); }
        catch (SecurityTokenException) { rejected = true; }
        catch (ArgumentException) { rejected = true; }
        Check("篡改签名被拒", rejected);

        var otherKey = new byte[32];
        new Random(7).NextBytes(otherKey);
        var wrongKeyRejected = false;
        try { handler.ValidateToken(token, JwtTokenService.BuildValidationParameters(otherKey), out _); }
        catch (SecurityTokenException) { wrongKeyRejected = true; }
        Check("换密钥验签失败", wrongKeyRejected);

        // 登录锁定：阈值 3 次
        var options = new HfsOptions
        {
            LoginLockoutEnabled = true,
            LoginLockoutThreshold = 3,
            LoginLockoutMinutes = 1,
            LoginAttemptsPerFiveMinutes = 1000,
        };
        var throttle = new LoginThrottle(options);
        Check("初始允许尝试", throttle.TryAcquire("alice", "10.0.0.1", out _));
        throttle.RecordFailure("alice", "10.0.0.1");
        throttle.RecordFailure("alice", "10.0.0.1");
        var third = throttle.RecordFailure("alice", "10.0.0.1");
        Check("第三次失败触发锁定", third.Locked, third.Failures.ToString());
        Check("锁定后拒绝尝试", !throttle.TryAcquire("alice", "10.0.0.1", out var retryAfter) && retryAfter > 0, retryAfter.ToString());
        Check("锁定只针对该账号+IP，别人仍可尝试", throttle.TryAcquire("bob", "10.0.0.2", out _));
        throttle.RecordSuccess("alice", "10.0.0.1");
        Check("成功登录后解锁", throttle.TryAcquire("alice", "10.0.0.1", out _));
        Check("跟踪表有上限（不会无限膨胀）", throttle.TrackedEntries <= LoginThrottle.MaxTrackedEntries,
            throttle.TrackedEntries.ToString());
    }

    // ---------------------------------------------------------------- GC 与分配预算

    private static void AllocationBudgets()
    {
        Section("GC · 分配预算（热路径不能被大量分配拖垮）");

        long Measure(Action action)
        {
            action(); // 预热：JIT、静态初始化不该算进预算
            var before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var sanitizeBytes = Measure(() =>
        {
            for (var i = 0; i < 100_000; i++) FileNames.Sanitize("报表 2026 12 29.xlsx");
        });
        Check("10 万次文件名清洗分配 < 64 MB", sanitizeBytes < 64L * 1024 * 1024,
            $"{sanitizeBytes / 1024.0 / 1024.0:F1} MB");
        Console.WriteLine($"  ----  文件名清洗：10 万次分配 {sanitizeBytes / 1024.0 / 1024.0:F1} MB"
                          + $"（约 {sanitizeBytes / 100_000.0:F0} B/次）");

        var accessBytes = Measure(() =>
        {
            for (var i = 0; i < 100_000; i++) AccessParser.Parse("read,write,delete");
        });
        Check("10 万次权限解析分配 < 40 MB", accessBytes < 40L * 1024 * 1024,
            $"{accessBytes / 1024.0 / 1024.0:F1} MB");
        Console.WriteLine($"  ----  权限解析：10 万次分配 {accessBytes / 1024.0 / 1024.0:F1} MB");

        var gen2Before = GC.CollectionCount(2);
        for (var i = 0; i < 100_000; i++) FileNames.Sanitize("a.txt");
        var gen2 = GC.CollectionCount(2) - gen2Before;
        Check("热路径不触发第 2 代回收", gen2 == 0, gen2 + " 次");
        Console.WriteLine($"  ----  GC：10 万次清洗期间 Gen2 回收 {gen2} 次，Gen0 {GC.CollectionCount(0)} 次，Gen1 {GC.CollectionCount(1)} 次");

        // 调度器热路径的时间上界：5000 次 acquire/release 不该是"秒级"
        using var scheduler = new DownloadScheduler();
        scheduler.UpdateLimits(new TransferLimits { MaxConcurrent = 0, MaxPerUser = 0, MaxQueued = 0, QueueTimeoutSeconds = 0 });
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 5000; i++)
        {
            var got = scheduler.AcquireAsync("bench", "/b", 1, "10.0.0.1", CancellationToken.None)
                .GetAwaiter().GetResult();
            got.Ticket?.Dispose();
        }
        clock.Stop();
        Check("5000 次不限流 acquire/release 在 2 秒内", clock.ElapsedMilliseconds < 2000, clock.ElapsedMilliseconds + " ms");
        Console.WriteLine($"  ----  调度器：5000 次 acquire/release 用时 {clock.ElapsedMilliseconds} ms"
                          + $"（约 {clock.Elapsed.TotalMilliseconds * 1000 / 5000:F1} µs/次）");
    }
}
