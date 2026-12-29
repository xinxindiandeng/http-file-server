using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper;
using HFS.Bootstrapper.Controllers;
using HFS.Bootstrapper.Plugins;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Settings;
using HFS.Bootstrapper.Web;
using HFS.Core;
using HFS.Core.Dtos;
using HFS.Core.Transfers;
using HFS.Core.Uploads;
using HFS.Plugins.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

// 零依赖自检：每条断言失败即退出码 1。运行：dotnet run --project tests/HFS.Checks
var failures = 0;

void Check(string name, bool condition, string? detail = null)
{
    if (condition)
    {
        Console.WriteLine("  ok   " + name);
        return;
    }

    failures++;
    Console.WriteLine("  FAIL " + name + (detail is null ? "" : "  → " + detail));
}

void Section(string title) => Console.WriteLine(Environment.NewLine + title);

// ---------------------------------------------------------------- 文件名
Section("FileNames");
Check("清洗 ../ 路径", FileNames.Sanitize("..\\..\\evil.txt") == "evil.txt");
Check("清洗盘符路径", FileNames.Sanitize("C:\\temp\\evil.txt") == "evil.txt");
Check("保留设备名加前缀", FileNames.Sanitize("CON.txt") == "_CON.txt");
Check("只有点号返回 null", FileNames.Sanitize(" .. ") is null);
Check("重命名拒绝 ..", FileNames.ValidateNewName("..") is not null);
Check("重命名拒绝分隔符", FileNames.ValidateNewName("a/b.txt") is not null);
Check("重命名拒绝保留名", FileNames.ValidateNewName("CON") is not null);
Check("正常名称通过", FileNames.ValidateNewName("report-2024.txt") is null);

// ---------------------------------------------------------------- 权限
Section("AccessParser / Account");
Check("read,write 解析", AccessParser.Parse("read,write") == (Access.Read | Access.Write));
Check("别名解析", AccessParser.Parse("r|upload") == (Access.Read | Access.Write));
Check("all 解析", AccessParser.Parse("ALL") == Access.All);
Check("none 解析", AccessParser.Parse("none") == Access.None);
Check("未知词忽略", AccessParser.Parse("read,bogus") == Access.Read);
Check("ToText 组合", AccessParser.ToText(Access.Read | Access.Delete) == "read,delete");

var account = new Account("demo", false, new[]
{
    new PathRule("/docs", Access.Read),
    new PathRule("/docs/private", Access.Read | Access.Write),
});
Check("最长前缀优先", account.AccessFor("/docs/private/a.txt") == (Access.Read | Access.Write));
Check("段边界不误匹配", account.AccessFor("/docs2/a.txt") == Access.None);
Check("可逐级浏览到子目录", account.CanBrowse("/docs"));
Check("不可浏览无关目录", !account.CanBrowse("/other"));
Check("不可见不可读文件", !account.CanSee("/docs2/a.txt", false));
Check("管理员全权限", new Account("admin", true, Array.Empty<PathRule>()).AccessFor("/x") == Access.All);

// ---------------------------------------------------------------- 账号目录
Section("AccountStore");
{
    var storeOptions = new HfsOptions
    {
        AdminUser = new AccountOptions { Username = "admin", Password = "secret-pw" },
        Users = new List<AccountOptions>
        {
            new()
            {
                Username = "alice", Password = "alice-pw",
                Permissions = new List<PathRuleOptions> { new() { Path = "/alice", Access = "read" } }
            },
            new()
            {
                Username = "ALICE", Password = "other-pw",
                Permissions = new List<PathRuleOptions> { new() { Path = "/", Access = "all" } }
            },
        }
    };
    var accountStore = new AccountStore(storeOptions);
    Check("管理员用户名忽略大小写", accountStore.Verify("ADMIN", "secret-pw")?.IsAdmin == true);
    Check("管理员用户名忽略首尾空格", accountStore.Verify("  admin ", "secret-pw")?.IsAdmin == true);
    Check("普通用户名忽略大小写", accountStore.Verify("Alice", "alice-pw")?.Username == "alice");
    Check("同名用户只保留第一条",
        accountStore.Accounts.Count(a => string.Equals(a.Username, "alice", StringComparison.OrdinalIgnoreCase)) == 1
        && accountStore.Accounts.Count == 2, accountStore.Accounts.Count.ToString());
    Check("重复用户后一条的口令不生效", accountStore.Verify("alice", "other-pw") is null);
}

// ---------------------------------------------------------------- 虚拟主机
Section("VirtualHostRule");
Check("精确匹配返回根目录",
    VirtualHostRule.Resolve(new[] { "files.example.com=D:\\share" }, "files.example.com") == "D:\\share");
Check("域名忽略大小写",
    VirtualHostRule.Resolve(new[] { "files.example.com=D:\\share" }, "FILES.Example.COM") == "D:\\share");
Check("未匹配返回 null",
    VirtualHostRule.Resolve(new[] { "files.example.com=D:\\share" }, "other.example.com") is null);
Check("拒绝缺少等号", VirtualHostRule.Validate(new[] { "bad-entry" }).Count > 0);
Check("拒绝重复域名", VirtualHostRule.Validate(new[] { "a.example.com=C:\\a", "A.example.com=C:\\b" }).Count > 0);
Check("拒绝相对根目录", VirtualHostRule.Validate(new[] { "a.example.com=relative" }).Count > 0);
Check("归一化去空白与重复",
    VirtualHostRule.Normalize(new[] { " a.example.com = C:\\a ", "A.example.com=C:\\b", "" }).Count == 1);

// ---------------------------------------------------------------- DDNS 地址
Section("DdnsUrl");
Check("接受 https 绝对地址",
    DdnsUrl.TryNormalize("https://dyn.example.com/nic/update?host=x", out var normalizedUrl, out _)
    && normalizedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
Check("拒绝空地址", !DdnsUrl.TryNormalize("  ", out _, out var emptyError) && emptyError is not null);
Check("拒绝 file:// 协议", !DdnsUrl.TryNormalize("file:///c:/windows/win.ini", out _, out _));
Check("拒绝相对地址", !DdnsUrl.TryNormalize("dyn.example.com/update", out _, out _));

// ---------------------------------------------------------------- 监听地址解析
Section("BindAddressParser");
Check("通配写法解析为所有接口",
    BindAddressParser.TryParse("*", out var bindAny, out _) && bindAny.Kind == BindKind.Any);
Check("0.0.0.0 解析为所有接口",
    BindAddressParser.TryParse("0.0.0.0", out var bindAny4, out _) && bindAny4.Kind == BindKind.Any);
Check("localhost 解析为回环",
    BindAddressParser.TryParse("localhost", out var bindLoop, out _) && bindLoop.Kind == BindKind.Loopback);
Check("IPv6 带方括号可解析",
    BindAddressParser.TryParse("[::1]", out var bind6, out _)
    && bind6.Kind == BindKind.Specific && bind6.Address!.Equals(System.Net.IPAddress.IPv6Loopback));
Check("拒绝域名（提示去填对外域名）",
    !BindAddressParser.TryParse("hfs.example.com", out _, out var domainError)
    && domainError is not null && domainError.Contains("域名", StringComparison.Ordinal));
Check("空白按通配处理",
    BindAddressParser.TryParse("  ", out var bindBlank, out _) && bindBlank.Kind == BindKind.Any);

// ---------------------------------------------------------------- 条件请求
Section("ConditionalRequest");
var modified = new DateTimeOffset(2024, 5, 1, 12, 0, 30, TimeSpan.Zero);
var etag = ConditionalRequest.BuildETag(1234, modified);
Check("ETag 命中返回未修改", ConditionalRequest.IsNotModified(etag, null, etag, modified));
Check("弱 ETag 前缀命中", ConditionalRequest.IsNotModified("W/" + etag, null, etag, modified));
Check("ETag 不匹配返回已修改", !ConditionalRequest.IsNotModified("\"other\"", null, etag, modified));
Check("* 视为命中", ConditionalRequest.IsNotModified("*", null, etag, modified));
Check("If-Modified-Since 命中", ConditionalRequest.IsNotModified(null, modified.ToString("R"), etag, modified));
Check("IMS 早于修改时间返回已修改",
    !ConditionalRequest.IsNotModified(null, modified.AddSeconds(-10).ToString("R"), etag, modified));
Check("ETag 优先于 IMS",
    !ConditionalRequest.IsNotModified("\"other\"", modified.ToString("R"), etag, modified));
// 首页（SPA 回退）也用这套验证器：文件一改，大小或时间必然变，旧 ETag 必须失效，
// 否则改版后浏览器会一直拿 304 跑旧界面
Check("大小变化使 ETag 失效",
    !string.Equals(ConditionalRequest.BuildETag(1235, modified), etag, StringComparison.Ordinal));
Check("修改时间变化使 ETag 失效",
    !string.Equals(ConditionalRequest.BuildETag(1234, modified.AddTicks(1)), etag, StringComparison.Ordinal));

// ---------------------------------------------------------------- 上传并发池
Section("UploadScheduler");
{
    using var scheduler = new UploadScheduler();
    scheduler.UpdateLimits(new TransferLimits
    {
        MaxConcurrent = 1, MaxPerUser = 1, MaxQueued = 2, QueueTimeoutSeconds = 2
    });

    var first = await scheduler.AcquireAsync("alice", "/a.bin", 10, "127.0.0.1", default);
    Check("首个上传立即放行", first.Status == AcquireStatus.Started && first.Ticket is not null);
    Check("票方向标记为 upload", first.Ticket?.Kind == "upload", first.Ticket?.Kind);

    var queued = scheduler.AcquireAsync("bob", "/b.bin", 10, "127.0.0.1", default);
    await Task.Delay(100);
    Check("超限时排队而不是拒绝", !queued.IsCompleted);

    first.Ticket!.Dispose();
    var second = await queued;
    Check("释放槽位后排队者被放行", second.Status == AcquireStatus.Started);
    second.Ticket!.Dispose();
}

// ---------------------------------------------------------------- 上传会话跨进程恢复
Section("UploadSessionStore");
var root = Path.Combine(Path.GetTempPath(), "hfs-checks-" + Guid.NewGuid().ToString("N"));
try
{
    const string target = @"C:\shared\video.bin";
    var store = new UploadSessionStore(root, 24);

    var session = store.Start(target, 100, "alice");
    await using (var first = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 40))))
    {
        var offset = await store.AppendAsync(session, 0, first, 0, default);
        Check("首次追加返回 40", offset == 40, offset.ToString());
    }

    // 模拟进程重启：换一个 Store 实例读同一目录
    var reopened = new UploadSessionStore(root, 24);
    var restored = reopened.Find(session.Id, "alice");
    Check("重启后能按 id 找回会话", restored is not null);
    Check("重启后进度来自 .part 文件长度", restored is not null && reopened.CurrentLength(restored) == 40);
    Check("他人无法接管会话", reopened.Find(session.Id, "bob") is null);

    var resumed = reopened.Start(target, 100, "alice");
    Check("同目标同大小同用户自动续传", resumed.Id == session.Id, resumed.Id);

    await using (var second = new MemoryStream(Encoding.UTF8.GetBytes(new string('b', 60))))
    {
        var offset = await reopened.AppendAsync(resumed, 40, second, 0, default);
        Check("从 40 续传到 100", offset == 100, offset.ToString());
    }

    var mismatch = false;
    try
    {
        await using var wrong = new MemoryStream(new byte[] { 0 });
        await reopened.AppendAsync(resumed, 0, wrong, 0, default);
    }
    catch (UploadOffsetMismatchException e)
    {
        mismatch = e.ExpectedOffset == 100;
    }
    Check("偏移不一致抛出并回报实际长度", mismatch);

    // 孤儿清理：新建实例重置 5 分钟清理节流，再验证"只删不在会话表里的旧 .part"
    var fresh = new UploadSessionStore(root, 24);
    File.SetLastWriteTimeUtc(resumed.TempFile, DateTime.UtcNow.AddHours(-48));
    var orphan = Path.Combine(root, "orphan.part");
    File.WriteAllBytes(orphan, new byte[1]);
    File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-48));
    fresh.SweepIfDue();
    Check("过期孤儿 .part 被清理", !File.Exists(orphan));
    Check("会话中的 .part 即使很旧也保留", File.Exists(resumed.TempFile));
    Check("清理不误删可恢复会话", fresh.Find(session.Id, "alice") is not null);

    reopened.Cancel(resumed);
    Check("取消后会话消失", reopened.Find(session.Id, "alice") is null);
    Check("取消后临时文件被删除", !File.Exists(Path.Combine(root, Path.GetFileName(resumed.TempFile))));

    // 提交失败（目标同名目录）时不能先把会话注销：否则 .part 变成无主临时文件，既不能重试也不能取消
    var commitShare = Path.Combine(root, "commit-share");
    Directory.CreateDirectory(commitShare);
    Directory.CreateDirectory(Path.Combine(commitShare, "blocked.bin"));
    var commitStore = new UploadSessionStore(root, 24);
    var commitSession = commitStore.Start("/blocked.bin", 4, "alice");
    await commitStore.AppendAsync(commitSession, 0, new MemoryStream(new byte[4]), 0, default);
    var commitFiles = new FileSystemService(commitShare);
    var commitFailed = false;
    try { await commitStore.FinishAsync(commitSession, commitFiles, default); }
    catch (InvalidOperationException) { commitFailed = true; }
    Check("提交失败抛出可读异常", commitFailed);
    Check("提交失败后会话仍可重试",
        commitStore.Find(commitSession.Id, "alice") is not null && File.Exists(commitSession.TempFile));
    Directory.Delete(Path.Combine(commitShare, "blocked.bin"));
    await commitStore.FinishAsync(commitSession, commitFiles, default);
    Check("排除障碍后提交成功并注销会话",
        File.Exists(Path.Combine(commitShare, "blocked.bin"))
        && commitStore.Find(commitSession.Id, "alice") is null);

    // 取消与进行中的 append 抢同一会话：不持锁删 .part 会被 OpenOrCreate 重建出孤儿
    var cancelStore = new UploadSessionStore(Path.Combine(root, "cancel-race"), 24);
    var slowSession = cancelStore.Start("/slow.bin", 4, "alice");
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var slowStream = new GateStream(new byte[] { 1, 2, 3, 4 }, entered, release);
    var slowAppend = cancelStore.AppendAsync(slowSession, 0, slowStream, 0, default);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var pendingCancel = Task.Run(() => cancelStore.Cancel(slowSession));
    await Task.Delay(100);
    Check("取消等待进行中的追加完成", !pendingCancel.IsCompleted && File.Exists(slowSession.TempFile));
    release.SetResult();
    await slowAppend.WaitAsync(TimeSpan.FromSeconds(5));
    await pendingCancel.WaitAsync(TimeSpan.FromSeconds(5));
    Check("追加结束后取消删除临时文件且会话消失",
        cancelStore.Find(slowSession.Id, "alice") is null && !File.Exists(slowSession.TempFile));

    // 已拿到句柄但还没进锁的 Append：取消后必须拒绝，而不是把删除的 .part 重新建出来
    var stale = cancelStore.Start("/stale.bin", 3, "alice");
    cancelStore.Cancel(stale);
    var closedRejected = false;
    try { await cancelStore.AppendAsync(stale, 0, new MemoryStream(new byte[] { 1, 2, 3 }), 0, default); }
    catch (UploadSessionClosedException) { closedRejected = true; }
    Check("取消后的会话拒绝追加且不重建 .part", closedRejected && !File.Exists(stale.TempFile));

    // 已完成提交的会话同理：旧句柄的迟到分片不能再写一份孤儿文件
    var finishedRejected = false;
    try { await commitStore.AppendAsync(commitSession, 0, new MemoryStream(new byte[4]), 0, default); }
    catch (UploadSessionClosedException) { finishedRejected = true; }
    Check("已提交的会话拒绝迟到分片", finishedRejected);
}
finally
{
    try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
}

// ---------------------------------------------------------------- 目录列举分页与排序
Section("FolderListing");
{
    var listingRoot = Path.Combine(Path.GetTempPath(), "hfs-list-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(listingRoot);
    try
    {
        File.WriteAllText(Path.Combine(listingRoot, "b.txt"), "bb");
        File.WriteAllText(Path.Combine(listingRoot, "a.txt"), "a");
        Directory.CreateDirectory(Path.Combine(listingRoot, "zzz"));
        var fs = new FileSystemService(listingRoot);

        var page1 = await fs.ListAsync("/", new ListOptions { Page = 1, PageSize = 2 }, default);
        Check("分页返回请求条数", page1?.Children.Count == 2, page1?.Children.Count.ToString());
        Check("分页总数是过滤后全量", page1?.Total == 3, page1?.Total.ToString());
        Check("文件夹排在最前", page1?.Children[0].Name == "zzz" && page1.Children[0].IsFolder == true, page1?.Children[0].Name);
        Check("同组内文件按名称升序", page1?.Children[1].Name == "a.txt", page1?.Children[1].Name);

        var page2 = await fs.ListAsync("/", new ListOptions { Page = 2, PageSize = 2 }, default);
        Check("第二页只剩一条", page2?.Children.Count == 1 && page2.Children[0].Name == "b.txt", page2?.Children.Count.ToString());
        var desc = await fs.ListAsync("/", new ListOptions { Descending = true }, default);
        Check("降序仍把文件夹放最前", desc?.Children[0].Name == "zzz", desc?.Children[0].Name);
        Check("文件降序排列", desc?.Children[1].Name == "b.txt", desc?.Children[1].Name);

        var far = await fs.ListAsync("/", new ListOptions { Page = int.MaxValue, PageSize = 1000 }, default);
        Check("超大页码返回空页而不是越界", far is not null && far.Children.Count == 0);

        var dotted = await fs.ListAsync("/./", new ListOptions(), default);
        Check("点号段被丢弃", dotted?.Total == 3, dotted?.Total.ToString());
        var doubled = await fs.ListAsync("//", new ListOptions(), default);
        Check("重复斜杠被折叠", doubled?.Total == 3, doubled?.Total.ToString());
        var rejected = await fs.ListAsync("/a/../", new ListOptions(), default);
        Check(".. 段被拒绝", rejected is null);

        var filtered = await fs.ListAsync("/", new ListOptions
        {
            Page = 1,
            PageSize = 2,
            Visible = (virtualPath, _) => virtualPath != "/a.txt"
        }, default);
        Check("可见性过滤在分页前执行",
            filtered?.Total == 2 && filtered.Children.Count == 2, filtered?.Total.ToString());
        Check("不可见项不出现在清单",
            filtered is not null && filtered.Children.All(child => child.Name != "a.txt"));
    }
    finally
    {
        try { Directory.Delete(listingRoot, recursive: true); } catch { }
    }
}

// ---------------------------------------------------------------- 插件发现
Section("PluginHost");
{
    var pluginHost = new PluginHost(new HfsOptions { PluginsEnabled = false }, _ => { });
    pluginHost.LoadFromAssembly(typeof(DemoPlugin).Assembly);

    var found = pluginHost.Plugins.FirstOrDefault(p => p.Name == DemoPlugin.PluginName);
    Check("发现程序集内的插件", found is not null);
    Check("记录插件版本", found?.Version == "1.0.0", found?.Version);
    Check("记录插件文件名", found?.FileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) == true, found?.FileName);

    pluginHost.LoadFromAssembly(typeof(DemoPlugin).Assembly);
    Check("同名插件只加载一次", pluginHost.Plugins.Count(p => p.Name == DemoPlugin.PluginName) == 1);

    var services = new ServiceCollection();
    pluginHost.ConfigureServices(services);
    Check("插件注册的服务进入容器", services.Any(d => d.ServiceType == typeof(DemoService)));

    var broken = new PluginHost(new HfsOptions { PluginsEnabled = false }, _ => { });
    broken.LoadFromAssembly(typeof(BrokenPlugin).Assembly);
    broken.ConfigureServices(new ServiceCollection());
    Check("坏插件记错误而不抛出", broken.Plugins.Any(p => p.Name == BrokenPlugin.PluginName && p.Error is not null));

    // 构造即失败的插件（无实例）与正常插件混在同一程序集：条目表不能错位，
    // 否则后边的正常插件注册不了服务，甚至遍历 plugin 表时越界
    Check("构造失败的插件记为实例化错误",
        broken.Plugins.Any(p => p.Name == typeof(BadCtorPlugin).FullName && p.Error is not null
            && p.Error.StartsWith("实例化失败", StringComparison.Ordinal)));
    var mixedServices = new ServiceCollection();
    broken.ConfigureServices(mixedServices);
    Check("有坏插件时正常插件仍注册服务",
        mixedServices.Any(d => d.ServiceType == typeof(DemoService)));
    Check("正常插件的记录未被串入错误",
        broken.Plugins.First(p => p.Name == DemoPlugin.PluginName).Error is null);
}

// ---------------------------------------------------------------- 地理防火墙
Section("GeoFirewall");
{
    var csv = Path.Combine(Path.GetTempPath(), "hfs-geoip-check.csv");
    File.WriteAllText(csv, "\"ip_from\",\"ip_to\",\"country_code\"\n" +
                           "\"16777216\",\"33554431\",\"AA\"\n" +      // 1.0.0.0 - 1.255.255.255
                           "\"33554432\",\"50331647\",\"bb\"\n" +      // 2.0.0.0 - 2.255.255.255
                           "\"bad\",\"line\",\"ZZ\"\n");
    try
    {
        var db = GeoIpFirewall.TryLoad(csv, out var loadError);
        Check("解析 CSV（表头/坏行被跳过）", db is { Count: 2 }, loadError ?? db?.Count.ToString());
        Check("命中 1.x 段", db?.FindCountry(System.Net.IPAddress.Parse("1.2.3.4")) == "AA");
        Check("国家代码转大写", db?.FindCountry(System.Net.IPAddress.Parse("2.1.1.1")) == "BB");
        Check("段外地址返回 null", db?.FindCountry(System.Net.IPAddress.Parse("3.3.3.3")) is null);
        Check("IPv6 返回 null", db?.FindCountry(System.Net.IPAddress.Parse("2001:db8::1")) is null);
        Check("数据文件缺失返回 null", GeoIpFirewall.TryLoad(csv + ".missing", out _) is null);

        Check("私网/回环判定",
            GeoIpFirewall.IsLocal(System.Net.IPAddress.Parse("127.0.0.1")) &&
            GeoIpFirewall.IsLocal(System.Net.IPAddress.Parse("192.168.1.5")) &&
            GeoIpFirewall.IsLocal(System.Net.IPAddress.Parse("10.1.2.3")) &&
            GeoIpFirewall.IsLocal(System.Net.IPAddress.Parse("172.20.0.1")) &&
            GeoIpFirewall.IsLocal(System.Net.IPAddress.Parse("::1")) &&
            !GeoIpFirewall.IsLocal(System.Net.IPAddress.Parse("8.8.8.8")));

        var blockedOnly = GeoIpFirewall.ParseCountries(new[] { "aa", " " });
        var allowedOnly = GeoIpFirewall.ParseCountries(new[] { "AA" });
        Check("国家代码规范化", blockedOnly.SetEquals(new[] { "AA" }) && allowedOnly.Count == 1);

        const string aa = "1.2.3.4";
        const string other = "2.1.1.1";
        Check("黑名单命中拒绝、未命中放行",
            db!.IsBlocked(System.Net.IPAddress.Parse(aa), blockedOnly, allowed: null) &&
            !db.IsBlocked(System.Net.IPAddress.Parse(other), blockedOnly, null) &&
            !db.IsBlocked(System.Net.IPAddress.Parse("8.8.8.8"), blockedOnly, null));
        Check("私网绕过黑名单",
            !db.IsBlocked(System.Net.IPAddress.Parse("192.168.1.5"), blockedOnly, null));
        Check("白名单只放行名单内 + 未知地址拒绝",
            !db.IsBlocked(System.Net.IPAddress.Parse(aa), null, allowedOnly) &&
            db.IsBlocked(System.Net.IPAddress.Parse(other), null, allowedOnly) &&
            db.IsBlocked(System.Net.IPAddress.Parse("8.8.8.8"), null, allowedOnly));
        Check("白名单下私网仍放行",
            !db.IsBlocked(System.Net.IPAddress.Parse("127.0.0.1"), null, allowedOnly));
    }
    finally
    {
        File.Delete(csv);
    }
}

// ---------------------------------------------------------------- 前端多语言
Section("WebI18n");
{
    var repoRoot = FindRepoRoot();
    var i18nPath = repoRoot is null ? null : Path.Combine(repoRoot, "src", "HFS.Bootstrapper", "wwwroot", "js", "i18n.js");
    var indexPath = repoRoot is null ? null : Path.Combine(repoRoot, "src", "HFS.Bootstrapper", "wwwroot", "index.html");
    var i18n = i18nPath is not null && File.Exists(i18nPath) ? File.ReadAllText(i18nPath) : "";
    var index = indexPath is not null && File.Exists(indexPath) ? File.ReadAllText(indexPath) : "";

    Check("i18n.js 存在", i18n.Length > 0);
    var i18nTag = index.IndexOf("js/i18n.js", StringComparison.Ordinal);
    var appTag = index.IndexOf("js/app.js", StringComparison.Ordinal);
    Check("index.html 先加载 i18n 再加载 app", i18nTag >= 0 && appTag > i18nTag);
    Check("提供 HFS_I18N 切换入口", i18n.Contains("window.HFS_I18N") && i18n.Contains("setLang"));

    // 字典 key 重复会静默覆盖前面的译文，是这类大字典最容易犯又最难发现的错
    var dictStart = i18n.IndexOf("var DICT = {", StringComparison.Ordinal);
    var dictEnd = dictStart < 0 ? -1 : i18n.IndexOf("\n    };", dictStart, StringComparison.Ordinal);
    var dictBlock = dictStart >= 0 && dictEnd > dictStart ? i18n.Substring(dictStart, dictEnd - dictStart) : "";
    var keys = System.Text.RegularExpressions.Regex
        .Matches(dictBlock, @"^\s*'((?:[^'\\]|\\.)*)'\s*:", System.Text.RegularExpressions.RegexOptions.Multiline)
        .Select(m => m.Groups[1].Value)
        .ToList();
    var duplicateKeys = keys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
    Check("字典条目已解析", keys.Count > 150, keys.Count.ToString());
    Check("字典没有重复 key", duplicateKeys.Count == 0, string.Join(" / ", duplicateKeys));
    Check("关键文案有译文",
        new[] { "名称", "大小", "上传", "登录", "设置已保存", "挂载（每行 " }.All(k => keys.Contains(k)));

    // 用户内容（文件名、路径、预览到的文件正文、审计详情）必须原样保留：
    // 少一个选择器，英文界面就会把文件内容当界面文案改写。
    var skipStart = i18n.IndexOf("var SKIP_SELECTOR =", StringComparison.Ordinal);
    var skipEnd = skipStart < 0 ? -1 : i18n.IndexOf(';', skipStart);
    var skipSelector = skipStart >= 0 && skipEnd > skipStart ? i18n[skipStart..skipEnd] : "";
    var userContentSelectors = new[]
    {
        ".hfs-name-text", ".hfs-name-desc", ".hfs-upload-name", ".hfs-transfer-path",
        ".hfs-text-code", "#auditList .audit-target", "#previewTitle", "#searchBannerText"
    };
    Check("SKIP_SELECTOR 圈住用户内容",
        userContentSelectors.All(s => skipSelector.Contains(s, StringComparison.Ordinal)),
        string.Join(" / ", userContentSelectors.Where(s => !skipSelector.Contains(s, StringComparison.Ordinal))));
    Check("面包屑只翻译根目录", i18n.Contains("#breadcrumb .breadcrumb-item:not(:first-child)"));
    Check("tr() 对纯 ASCII 文本提前返回", i18n.Contains(@"[^\x00-\x7f]"));
}

// ---------------------------------------------------------------- 秒传指纹 / 内容索引 / 收尾队列
Section("FileFingerprint / UploadIndex / UploadJobQueue");
var fpRoot = Path.Combine(Path.GetTempPath(), "hfs-fp-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fpRoot);
try
{
    static async Task<string> FingerprintAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await FileFingerprint.ComputeAsync(stream, stream.Length, default);
    }

    var fileA = Path.Combine(fpRoot, "a.bin");
    var fileB = Path.Combine(fpRoot, "b.bin");
    var payload = new byte[600 * 1024];
    new Random(7).NextBytes(payload);
    await File.WriteAllBytesAsync(fileA, payload);
    await File.WriteAllBytesAsync(fileB, payload);

    var printA = await FingerprintAsync(fileA);
    Check("相同内容指纹一致", printA == await FingerprintAsync(fileB) && printA.Length == FileFingerprint.HexLength);
    Check("指纹格式校验", FileFingerprint.IsValid(printA) && !FileFingerprint.IsValid("xyz"));

    payload[^1] ^= 0xFF;
    await File.WriteAllBytesAsync(fileB, payload);
    Check("尾字节变化换指纹", await FingerprintAsync(fileB) != printA);

    // 头尾采样是刻意的取舍：中间段不同不会换指纹，代价写进审计文档
    var fileC = Path.Combine(fpRoot, "c.bin");
    var middleChanged = (byte[])payload.Clone();
    middleChanged[middleChanged.Length / 2] ^= 0xFF;
    await File.WriteAllBytesAsync(fileC, middleChanged);
    Check("中间字节不影响指纹（已知取舍）", await FingerprintAsync(fileC) == await FingerprintAsync(fileB));

    // 边界：空文件、小于采样窗口的文件、同前缀但大小不同
    var emptyFile = Path.Combine(fpRoot, "empty.bin");
    await File.WriteAllBytesAsync(emptyFile, Array.Empty<byte>());
    var emptyPrint = await FingerprintAsync(emptyFile);
    Check("空文件指纹稳定", emptyPrint.Length == FileFingerprint.HexLength && emptyPrint == await FingerprintAsync(emptyFile));

    var tinyFile = Path.Combine(fpRoot, "tiny.bin");
    var tiny = new byte[1000];
    new Random(3).NextBytes(tiny);
    await File.WriteAllBytesAsync(tinyFile, tiny);
    var tinyPrint = await FingerprintAsync(tinyFile);
    tiny[^1] ^= 0xFF;
    await File.WriteAllBytesAsync(tinyFile, tiny);
    Check("小文件尾字节变化换指纹", await FingerprintAsync(tinyFile) != tinyPrint);

    var shorter = Path.Combine(fpRoot, "shorter.bin");
    await File.WriteAllBytesAsync(shorter, payload.AsMemory(0, payload.Length - 1).ToArray());
    Check("大小进入指纹", await FingerprintAsync(shorter) != await FingerprintAsync(fileB));

    var indexFile = Path.Combine(fpRoot, "upload-index.jsonl");
    var index = new UploadIndex(indexFile);
    index.Remember(printA, payload.Length, "/shared/a.bin");
    Check("索引命中同大小", index.TryFind(printA, payload.Length, out var source) && source == "/shared/a.bin");
    Check("大小不符不命中", !index.TryFind(printA, payload.Length + 1, out _));

    var reloaded = new UploadIndex(indexFile);
    Check("索引落盘可重载", reloaded.TryFind(printA, payload.Length, out var reloadedSource)
        && reloadedSource == "/shared/a.bin");

    // 重载后的条目必须算"已写盘"：否则下一次 Flush 会把整张表再追加一遍，索引文件随重启次数膨胀
    var indexLines = File.ReadAllLines(indexFile).Length;
    reloaded.Remember(tinyPrint, tiny.Length, "/shared/tiny.bin");
    Check("重载后不重复追加旧条目", File.ReadAllLines(indexFile).Length == indexLines + 1);

    // 崩溃可能留下半行：追加一条坏数据后仍要能读出之前的好数据
    File.AppendAllText(indexFile, "{\"Fingerprint\":\"broken");
    Check("索引忽略崩溃残留的半行", new UploadIndex(indexFile).TryFind(printA, payload.Length, out _));

    index.Remember(printA, payload.Length, "/shared/moved.bin");
    Check("同指纹再见会更新来源", index.TryFind(printA, payload.Length, out var moved) && moved == "/shared/moved.bin");
    index.Forget(printA);
    Check("Forget 之后不再命中", !index.TryFind(printA, payload.Length, out _));

    string HexOf(string seed) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

    // 压缩重写后条目必须标记为已写盘：否则下一次 Flush 会把整表再追加一遍，索引随重启/删除膨胀
    var compactFile = Path.Combine(fpRoot, "compact-index.jsonl");
    var compactIndex = new UploadIndex(compactFile);
    compactIndex.Remember(printA, payload.Length, "/shared/a.bin");
    compactIndex.Forget(printA);                       // 触发压缩重写
    compactIndex.Remember(tinyPrint, tiny.Length, "/shared/tiny.bin");
    var compactedLines = File.ReadAllLines(compactFile).Length;
    compactIndex.Remember(HexOf("third"), 3, "/shared/third.bin");
    Check("压缩重写后新条目只追加一行",
        compactedLines == 1 && File.ReadAllLines(compactFile).Length == compactedLines + 1,
        compactedLines + " -> " + File.ReadAllLines(compactFile).Length);

    // 并发 Remember 与压缩同时发生：写盘必须串行，不能丢条目或留下 .tmp
    var concurrentFile = Path.Combine(fpRoot, "concurrent-index.jsonl");
    var concurrentIndex = new UploadIndex(concurrentFile);
    var concurrentPrints = Enumerable.Range(0, 24).Select(i => HexOf("concurrent-" + i)).ToArray();
    await Task.WhenAll(concurrentPrints.Select((print, i) => Task.Run(() =>
    {
        concurrentIndex.Remember(print, i + 1, "/shared/c" + i + ".bin");
        if (i % 3 == 0) concurrentIndex.Forget(print);   // 故意让压缩重写与追加交错
    })));
    var concurrentReloaded = new UploadIndex(concurrentFile);
    var keptPrints = concurrentPrints.Where((_, i) => i % 3 != 0).ToArray();
    Check("并发写索引不丢条目",
        keptPrints.All(p => concurrentReloaded.TryFind(p, Array.IndexOf(concurrentPrints, p) + 1, out _)),
        keptPrints.Count(p => !concurrentReloaded.TryFind(p, Array.IndexOf(concurrentPrints, p) + 1, out _)).ToString());
    Check("并发写索引不留下临时文件",
        !Directory.EnumerateFiles(fpRoot, "concurrent-index.jsonl.*.tmp").Any());

    var jobIndex = new UploadIndex(Path.Combine(fpRoot, "jobs-index.jsonl"));
    using var queue = new UploadJobQueue(jobIndex);
    queue.Start();
    var jobId = queue.Enqueue("/shared/a.bin", fileA, new FileInfo(fileA).Length, "alice");
    Check("任务入队成功", jobId is not null);

    UploadJobQueue.UploadJob? job = null;
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (DateTime.UtcNow < deadline)
    {
        job = jobId is null ? null : queue.Find(jobId);
        if (job?.State is UploadJobQueue.UploadJobState.Completed or UploadJobQueue.UploadJobState.Failed) break;
        await Task.Delay(50);
    }

    Check("后台任务完成", job?.State == UploadJobQueue.UploadJobState.Completed, job?.Error);
    Check("任务把指纹写回索引", jobIndex.TryFind(printA, new FileInfo(fileA).Length, out var queuedPath)
        && queuedPath == "/shared/a.bin");

    // 来源已经被删：任务应失败而不是把错误内容写进索引
    var missingJobId = queue.Enqueue("/shared/missing.bin", Path.Combine(fpRoot, "missing.bin"), 10, "bob");
    UploadJobQueue.UploadJob? missingJob = null;
    deadline = DateTime.UtcNow.AddSeconds(10);
    while (DateTime.UtcNow < deadline)
    {
        missingJob = missingJobId is null ? null : queue.Find(missingJobId);
        if (missingJob?.State is UploadJobQueue.UploadJobState.Completed or UploadJobQueue.UploadJobState.Failed) break;
        await Task.Delay(50);
    }

    Check("来源缺失的任务标记失败", missingJob?.State == UploadJobQueue.UploadJobState.Failed,
        missingJob?.Error);
    Check("Recent 按用户过滤",
        queue.Recent("bob", 20).Any(j => j.Id == missingJobId)
        && queue.Recent("alice", 20).All(j => j.Id != missingJobId));

    var counts = queue.Counts;
    Check("队列计数正确", counts.Pending == 0 && counts.Running == 0
        && counts.Completed == 1 && counts.Failed == 1, counts.ToString());

    await queue.StopAsync(default);
    Check("停机后拒绝新任务", queue.Enqueue("/shared/a.bin", fileA, 1, "alice") is null);
    Check("拒绝计入 dropped", queue.Counts.Dropped == 1, queue.Counts.Dropped.ToString());
}
finally
{
    try { Directory.Delete(fpRoot, true); } catch (IOException) { }
}

// ---------------------------------------------------------------- 秒传入口（真实服务对象，不经过 HTTP）
Section("UploadController 秒传");
var instantRoot = Path.Combine(Path.GetTempPath(), "hfs-instant-" + Guid.NewGuid().ToString("N"));
var instantShare = Path.Combine(instantRoot, "share");
var instantTemp = Path.Combine(instantRoot, "tmp");
Directory.CreateDirectory(instantShare);
Directory.CreateDirectory(instantTemp);
try
{
    static async Task<string> PrintOf(string path)
    {
        await using var stream = File.OpenRead(path);
        return await FileFingerprint.ComputeAsync(stream, stream.Length, default);
    }

    static UploadController NewUploadController(
        string share, string temp, UploadIndex index, string access,
        UploadSessionStore? store = null, HfsOptions? options = null)
    {
        var effective = options ?? new HfsOptions
        {
            RootPath = share,
            Users = new List<AccountOptions>
            {
                new()
                {
                    Username = "anonymous",
                    Permissions = new List<PathRuleOptions>
                    {
                        new() { Path = "/", Access = access }
                    }
                }
            }
        };

        var controller = new UploadController(
            store ?? new UploadSessionStore(temp, 24),
            new UploadScheduler(),
            index,
            new UploadJobQueue(index),
            new FileSystemService(share),
            effective,
            new PermissionService(new AccountStore(effective)),
            new AuditLog(effective, temp));

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
        };

        return controller;
    }

    // 匿名返回体没有可引用的类型，按属性名取值即可
    static object? Field(object? value, string name) =>
        value?.GetType().GetProperty(name)?.GetValue(value);

    static UploadIndex NewIndex(string temp) =>
        new(Path.Combine(temp, Guid.NewGuid().ToString("N") + ".jsonl"));

    var content = new byte[1024 * 1024 + 37];
    new Random(21).NextBytes(content);
    var sourceFile = Path.Combine(instantShare, "a.bin");
    await File.WriteAllBytesAsync(sourceFile, content);
    var print = await PrintOf(sourceFile);

    // 命中：复制到目标名
    var hitIndex = NewIndex(instantTemp);
    hitIndex.Remember(print, content.Length, "/a.bin");
    var hit = await NewUploadController(instantShare, instantTemp, hitIndex, "read,write")
        .Init(new InitUploadRequest
        {
            Path = "/",
            Name = "copy.bin",
            Size = content.Length,
            Fingerprint = print
        }, default);
    var hitValue = (hit as OkObjectResult)?.Value;
    var copiedFile = Path.Combine(instantShare, "copy.bin");
    Check("命中返回 instant 且无会话",
        Field(hitValue, "instant") is true && Field(hitValue, "id") is null);
    Check("命中复制的内容一致", File.Exists(copiedFile) && await PrintOf(copiedFile) == print);

    // 无来源读权限：只有写权限也必须退回普通上传
    var deniedIndex = NewIndex(instantTemp);
    deniedIndex.Remember(print, content.Length, "/a.bin");
    var denied = await NewUploadController(instantShare, instantTemp, deniedIndex, "write")
        .Init(new InitUploadRequest
        {
            Path = "/",
            Name = "denied.bin",
            Size = content.Length,
            Fingerprint = print
        }, default);
    var deniedValue = (denied as OkObjectResult)?.Value;
    Check("无来源读权限时回退普通上传",
        Field(deniedValue, "instant") is false && Field(deniedValue, "id") is string);
    Check("无权限时不复制目标", !File.Exists(Path.Combine(instantShare, "denied.bin")));

    // 索引指向的文件已被删除：回退并摘掉坏条目
    var staleIndex = NewIndex(instantTemp);
    staleIndex.Remember(print, content.Length, "/missing.bin");
    var stale = await NewUploadController(instantShare, instantTemp, staleIndex, "read,write")
        .Init(new InitUploadRequest
        {
            Path = "/",
            Name = "stale.bin",
            Size = content.Length,
            Fingerprint = print
        }, default);
    Check("来源被删时回退普通上传", Field((stale as OkObjectResult)?.Value, "instant") is false);
    Check("失效来源被摘除", !staleIndex.TryFind(print, content.Length, out _));

    // 目标就是来源：不需要复制
    var sameIndex = NewIndex(instantTemp);
    sameIndex.Remember(print, content.Length, "/a.bin");
    var same = await NewUploadController(instantShare, instantTemp, sameIndex, "read,write")
        .Init(new InitUploadRequest
        {
            Path = "/",
            Name = "a.bin",
            Size = content.Length,
            Fingerprint = print
        }, default);
    Check("同路径命中不复制", Field((same as OkObjectResult)?.Value, "instant") is true
        && await PrintOf(sourceFile) == print);

    // 大小不符：直接不秒传
    var sizeIndex = NewIndex(instantTemp);
    sizeIndex.Remember(print, content.Length + 1, "/a.bin");
    var sizeMiss = await NewUploadController(instantShare, instantTemp, sizeIndex, "read,write")
        .Init(new InitUploadRequest
        {
            Path = "/",
            Name = "size-miss.bin",
            Size = content.Length,
            Fingerprint = print
        }, default);
    Check("大小不符不秒传", Field((sizeMiss as OkObjectResult)?.Value, "instant") is false);

    // 已达上限后再追加：offset >= MaxUploadBytes 时 remaining 会变负，
    // 旧逻辑把负数当成"不限"继续写；必须在读请求体之前就返回 413
    var capStore = new UploadSessionStore(instantTemp, 24);
    var capOptions = new HfsOptions
    {
        RootPath = instantShare,
        MaxUploadBytes = 4,
        Users = new List<AccountOptions>
        {
            new()
            {
                Username = "anonymous",
                Permissions = new List<PathRuleOptions> { new() { Path = "/", Access = "read,write" } }
            }
        }
    };
    var capped = NewUploadController(instantShare, instantTemp, NewIndex(instantTemp), "read,write", capStore, capOptions);
    var capSession = capStore.Start("/cap.bin", 4, "anonymous");
    await capStore.AppendAsync(capSession, 0, new MemoryStream(new byte[4]), 0, default);
    capped.HttpContext.Request.Method = "PUT";
    capped.HttpContext.Request.ContentType = "application/octet-stream";
    capped.HttpContext.Request.Body = new MemoryStream(new byte[] { 1, 2, 3 });
    var over = await capped.Append(capSession.Id, 4, default);
    Check("已达上限后追加返回 413 且不写入",
        (over as ObjectResult)?.StatusCode == StatusCodes.Status413PayloadTooLarge
        && capStore.CurrentLength(capSession) == 4,
        (over as ObjectResult)?.StatusCode.ToString());
}
finally
{
    try { Directory.Delete(instantRoot, true); } catch (IOException) { }
}

// ---------------------------------------------------------------- 对外配置接口的匿名裁剪
Section("ConfigController 权限裁剪");
{
    static object? FieldOf(object? value, string name) =>
        value?.GetType().GetProperty(name)?.GetValue(value);

    var configOptions = new HfsOptions
    {
        AdminUser = new AccountOptions { Username = "admin", Password = "admin" },
        AllowAnonymousRead = true
    };
    var configAccounts = new AccountStore(configOptions);
    var configController = new ConfigController(configOptions, configAccounts, new ServerRuntime());

    static object? ConfigOf(ConfigController controller, ClaimsPrincipal user)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };
        return (controller.Get() as OkObjectResult)?.Value;
    }

    var anonymousConfig = ConfigOf(configController, new ClaimsPrincipal(new ClaimsIdentity()));
    Check("匿名时不暴露默认口令事实",
        FieldOf(anonymousConfig, "defaultPassword") is false, FieldOf(anonymousConfig, "defaultPassword")?.ToString());
    Check("匿名时仍返回管理员是否已配置", FieldOf(anonymousConfig, "adminConfigured") is true);

    var adminConfig = ConfigOf(configController, new ClaimsPrincipal(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.Name, "admin"),
        new Claim(ClaimTypes.Role, "Admin")
    }, "test")));
    Check("管理员能看到默认口令警告", FieldOf(adminConfig, "defaultPassword") is true);
}

// ---------------------------------------------------------------- 传输取消不泄露存在性
Section("TransfersController 取消权限");
{
    using var downloadScheduler = new DownloadScheduler();
    using var uploadScheduler = new UploadScheduler();
    var transferOptions = new HfsOptions
    {
        Users = new List<AccountOptions>
        {
            new() { Username = "alice", Password = "alice-pw" },
            new() { Username = "bob", Password = "bob-pw" }
        }
    };
    var transferRoot = Path.Combine(Path.GetTempPath(), "hfs-transfer-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(transferRoot);
    try
    {
        var controller = new TransfersController(
            downloadScheduler, uploadScheduler,
            new PermissionService(new AccountStore(transferOptions)),
            new AuditLog(transferOptions, transferRoot));

        var acquired = await downloadScheduler.AcquireAsync("alice", "/a.bin", 10, "127.0.0.1", default);
        Check("下载槽位已分配", acquired.Status == AcquireStatus.Started && acquired.Ticket is not null);
        var ticket = acquired.Ticket!;

        ClaimsPrincipal PrincipalOf(string name) => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, name),
            new Claim(ClaimTypes.Role, "User")
        }, "test"));

        IActionResult CancelAs(string name)
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(name) }
            };
            return controller.Cancel(ticket.Id);
        }

        var byBob = CancelAs("bob");
        Check("他人取消返回 404 而不是 403",
            (byBob as ObjectResult)?.StatusCode == StatusCodes.Status404NotFound,
            (byBob as ObjectResult)?.StatusCode.ToString() ?? byBob.GetType().Name);
        Check("他人取消不生效", ticket.State == "active");

        var byAlice = CancelAs("alice");
        Check("本人可以取消自己的传输", byAlice is OkObjectResult && ticket.State == "canceled");

        ticket.Dispose();
        var missing = CancelAs("bob");
        Check("取消已结束的传输同样 404",
            (missing as ObjectResult)?.StatusCode == StatusCodes.Status404NotFound);
    }
    finally
    {
        try { Directory.Delete(transferRoot, true); } catch (IOException) { }
    }
}

// ---------------------------------------------------------------- 已记录限制的优化
Section("设置更新：根目录/挂载解析与 HTTPS 跳转");
{
    var baseDir = Path.Combine(Path.GetTempPath(), "hfs-settings-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(baseDir);

    SettingsService NewService(
        string root, Action<HfsOptions>? configure,
        out HfsOptions opts, out ServerRuntime runtime, out FileSystemService files)
    {
        var settingsFile = Path.Combine(baseDir, "settings-" + Guid.NewGuid().ToString("N") + ".json");
        opts = new HfsOptions { RootPath = root, SettingsFile = settingsFile, SaveDataSettings = true };
        configure?.Invoke(opts);
        var accounts = new AccountStore(opts);
        var store = new SettingsStore(opts);
        runtime = new ServerRuntime
        {
            RootPath = root,
            Urls = new[] { "http://localhost:8080" },
            PublicUrls = new[] { "http://localhost:8080" },
            SettingsFile = store.Path,
            AuditDirectory = Path.Combine(baseDir, "logs")
        };
        files = new FileSystemService(root, opts.FollowSymlinks);
        var audit = new AuditLog(opts, runtime.AuditDirectory);
        return new SettingsService(opts, accounts, store, runtime, audit, null, null, files);
    }

    try
    {
        // 只切换「保存用户设置」开关也必须落盘：否则重启后开关又回到默认值，用户以为关掉了
        var flagRoot = Path.Combine(baseDir, "flag-root");
        Directory.CreateDirectory(flagRoot);
        var flagSvc = NewService(flagRoot, o => { o.SaveDataSettings = true; o.SaveUserSettings = true; },
            out var flagOpts, out _, out _);
        var flagRes = flagSvc.Update(new UpdateSettingsRequest { SaveUserSettings = false }, "admin", null);
        var flagStored = false;
        if (File.Exists(flagOpts.SettingsFile))
        {
            using var flagDoc = JsonDocument.Parse(File.ReadAllText(flagOpts.SettingsFile));
            flagStored = flagDoc.RootElement.TryGetProperty("Hfs", out var flagHfs)
                && flagHfs.TryGetProperty("SaveUserSettings", out var flagValue)
                && flagValue.ValueKind == JsonValueKind.False;
        }
        Check("只改保存用户设置开关即落盘",
            flagRes.Ok && !flagOpts.SaveUserSettings && flagRes.Saved && flagStored,
            flagRes.Error ?? $"saved={flagRes.Saved}, stored={flagStored}");

        // 改根目录 + 既有相对挂载：按新根校验，并把相对路径固化到新根
        var oldRoot = Path.Combine(baseDir, "old-root");
        var newRoot = Path.Combine(baseDir, "new-root");
        Directory.CreateDirectory(Path.Combine(oldRoot, "docs"));
        Directory.CreateDirectory(Path.Combine(newRoot, "docs"));
        File.WriteAllText(Path.Combine(newRoot, "docs", "new.txt"), "new\n");

        var svc = NewService(oldRoot, o =>
        {
            o.VirtualFolders = new List<VirtualFolderOptions> { new() { Name = "docs", Path = "docs" } };
        }, out var opts, out _, out var files);
        files.SetMounts(opts.VirtualFolders.Select(v => new VirtualMount(v.Name, v.Path)));

        var moved = svc.Update(new UpdateSettingsRequest { RootPath = newRoot }, "admin", "127.0.0.1");
        var expectedMount = Path.GetFullPath(Path.Combine(newRoot, "docs"));
        Check("改根目录时既有相对挂载按新根校验通过", moved.Ok, moved.Error);
        Check("相对挂载固化为新根下的绝对路径",
            opts.RootPath == Path.GetFullPath(newRoot)
            && opts.VirtualFolders.Count == 1
            && string.Equals(opts.VirtualFolders[0].Path, expectedMount, StringComparison.OrdinalIgnoreCase),
            opts.VirtualFolders.FirstOrDefault()?.Path);
        var mountOk = files.ResolveTarget("/docs/new.txt", out _, out var mountTarget)
            && string.Equals(mountTarget, Path.GetFullPath(Path.Combine(newRoot, "docs", "new.txt")), StringComparison.OrdinalIgnoreCase);
        Check("保存后挂载立即指向新根下的物理目录", mountOk, mountTarget);
        Check("根目录列入待重启项", moved.RestartRequired.Contains("共享目录"), string.Join(",", moved.RestartRequired));

        // 新根下没有该相对目录：必须在落值前拒绝，不能留下“根已换、挂载重启后消失”
        var oldRoot2 = Path.Combine(baseDir, "old-root-2");
        var missingNew = Path.Combine(baseDir, "missing-root");
        Directory.CreateDirectory(Path.Combine(oldRoot2, "docs"));
        var svc2 = NewService(oldRoot2, null, out var opts2, out _, out _);
        var rejected = svc2.Update(new UpdateSettingsRequest
        {
            RootPath = missingNew,
            VirtualFolders = new List<VirtualFolderWriteDto> { new() { Name = "docs", Path = "docs" } }
        }, "admin", null);
        Check("新根下没有相对挂载目录时拒绝保存",
            !rejected.Ok && rejected.Error?.Contains("不存在", StringComparison.Ordinal) == true, rejected.Error);
        Check("拒绝后不留下半套配置",
            opts2.RootPath == Path.GetFullPath(oldRoot2) && opts2.VirtualFolders.Count == 0, opts2.RootPath);

        // 同一次请求改根 + 相对挂载：同样按新根校验并保存绝对路径
        var oldRoot3 = Path.Combine(baseDir, "old-root-3");
        var newRoot3 = Path.Combine(baseDir, "new-root-3");
        Directory.CreateDirectory(oldRoot3);
        Directory.CreateDirectory(Path.Combine(newRoot3, "docs"));
        var svc3 = NewService(oldRoot3, null, out var opts3, out _, out _);
        var combined = svc3.Update(new UpdateSettingsRequest
        {
            RootPath = newRoot3,
            VirtualFolders = new List<VirtualFolderWriteDto> { new() { Name = "extra", Path = "docs" } }
        }, "admin", null);
        Check("同一次请求改根+相对挂载按新根保存为绝对路径",
            combined.Ok && opts3.VirtualFolders.Count == 1
            && string.Equals(opts3.VirtualFolders[0].Path, Path.GetFullPath(Path.Combine(newRoot3, "docs")), StringComparison.OrdinalIgnoreCase),
            combined.Error ?? string.Join(",", combined.Changed));

        // 根目录已保存待重启（运行态仍是旧根），随后再保存相对挂载：仍按配置的新根校验与固化
        var pendingOld = Path.Combine(baseDir, "pending-old");
        var pendingNew = Path.Combine(baseDir, "pending-new");
        Directory.CreateDirectory(pendingOld);
        Directory.CreateDirectory(Path.Combine(pendingNew, "docs"));
        var pendingSvc = NewService(pendingOld, null, out var pendingOpts, out var pendingRuntime, out _);
        pendingOpts.RootPath = pendingNew;   // 模拟已保存新根、尚未重启
        var afterPending = pendingSvc.Update(new UpdateSettingsRequest
        {
            VirtualFolders = new List<VirtualFolderWriteDto> { new() { Name = "extra", Path = "docs" } }
        }, "admin", null);
        Check("根目录待重启时相对挂载仍按配置的新根保存",
            afterPending.Ok && pendingOpts.VirtualFolders.Count == 1
            && string.Equals(pendingOpts.VirtualFolders[0].Path, Path.GetFullPath(Path.Combine(pendingNew, "docs")), StringComparison.OrdinalIgnoreCase),
            afterPending.Error ?? pendingRuntime.RootPath);

        // HTTPS 模式与跳转：冲突组合显式拒绝，切走模式时自动关闭跳转
        var httpsRoot = Path.Combine(baseDir, "https-root");
        Directory.CreateDirectory(httpsRoot);
        var httpsSvc = NewService(httpsRoot, o =>
        {
            o.HttpsEnabled = true;
            o.HttpsOnly = false;
            o.UseHttpsRedirection = true;
        }, out var httpsOpts, out _, out _);

        var wrongOff = httpsSvc.Update(new UpdateSettingsRequest { HttpsMode = "off", UseHttpsRedirection = true }, "admin", null);
        Check("关闭 HTTPS 时显式开启跳转被拒绝",
            !wrongOff.Ok && wrongOff.Error?.Contains("HTTPS 跳转", StringComparison.Ordinal) == true, wrongOff.Error);
        var wrongOnly = httpsSvc.Update(new UpdateSettingsRequest { HttpsMode = "https-only", UseHttpsRedirection = true }, "admin", null);
        Check("仅 HTTPS 时显式开启跳转被拒绝",
            !wrongOnly.Ok && wrongOnly.Error?.Contains("HTTPS 跳转", StringComparison.Ordinal) == true, wrongOnly.Error);
        var switched = httpsSvc.Update(new UpdateSettingsRequest { HttpsMode = "https-only" }, "admin", null);
        Check("切到仅 HTTPS 自动关闭跳转",
            switched.Ok && httpsOpts.HttpsOnly && !httpsOpts.UseHttpsRedirection
            && switched.Changed.Contains("httpsMode") && switched.Changed.Contains("useHttpsRedirection"),
            string.Join(",", switched.Changed));
        var backBoth = httpsSvc.Update(new UpdateSettingsRequest { HttpsMode = "both", UseHttpsRedirection = true }, "admin", null);
        Check("Http+HTTPS 模式可开启跳转",
            backBoth.Ok && httpsOpts.HttpsEnabled && !httpsOpts.HttpsOnly && httpsOpts.UseHttpsRedirection,
            backBoth.Error ?? string.Join(",", backBoth.Changed));

        // 证书上传走 SettingsUpdater 统一通道
        var certRoot = Path.Combine(baseDir, "cert-root");
        Directory.CreateDirectory(certRoot);
        var certSvc = NewService(certRoot, o => { o.HttpsEnabled = false; o.SaveDataSettings = true; },
            out var certOpts, out var certRuntime, out _);
        var certPath = Path.Combine(baseDir, "hfs-cert-upload.pfx");
        var certSaved = certSvc.ApplyUploadedCertificate(certPath, "secret", "CN=demo | 2030-01-01", "admin", "127.0.0.1");
        Check("证书上传经统一通道生效并登记待重启",
            certSaved && certOpts.CertificatePath == certPath && certOpts.CertificatePassword == "secret"
            && certOpts.HttpsEnabled
            && certRuntime.PendingRestart.Contains("certificatePath") && certRuntime.PendingRestart.Contains("httpsMode"),
            string.Join(",", certRuntime.PendingRestart));
        Check("证书设置按保存开关写入设置文件",
            certSaved && File.Exists(certOpts.SettingsFile)
            && File.ReadAllText(certOpts.SettingsFile).Contains("hfs-cert-upload.pfx", StringComparison.Ordinal),
            certOpts.SettingsFile);

        var certSvc2 = NewService(certRoot, o => { o.HttpsEnabled = false; o.SaveDataSettings = false; },
            out var certOpts2, out var certRuntime2, out _);
        var otherPath = Path.Combine(baseDir, "other.pfx");
        var certSaved2 = certSvc2.ApplyUploadedCertificate(otherPath, "", "CN=demo2", "admin", null);
        Check("关闭保存时证书上传仅本次生效",
            !certSaved2 && certOpts2.CertificatePath == otherPath && certOpts2.CertificatePassword is null
            && certOpts2.HttpsEnabled && certRuntime2.PendingRestart.Contains("certificatePath")
            && !File.Exists(certOpts2.SettingsFile),
            certOpts2.SettingsFile);

        // 审计日志尾读：从文件末尾按块回读，大文件只解析尾部
        var auditDir = Path.Combine(baseDir, "audit");
        Directory.CreateDirectory(auditDir);
        var tailController = new SettingsController(certSvc, new ServerRuntime { AuditDirectory = auditDir });
        var auditFile = Path.Combine(auditDir, $"audit-{DateTime.Now:yyyyMMdd}.log");
        var many = Enumerable.Range(0, 4000)
            .Select(i => "{\"ts\":\"2026-12-16T12:00:00.000+08:00\",\"action\":\"line-" + i + "\",\"user\":\"u\",\"path\":\"/p\"}")
            .ToArray();

        List<JsonElement> Entries(IActionResult action)
        {
            var value = (action as OkObjectResult)?.Value;
            var items = value?.GetType().GetProperty("entries")?.GetValue(value) as System.Collections.IEnumerable;
            var list = new List<JsonElement>();
            if (items != null)
            {
                foreach (var item in items)
                {
                    if (item is JsonElement element) list.Add(element);
                }
            }
            return list;
        }

        File.WriteAllText(auditFile, string.Join("\r\n", many) + "\r\n", new UTF8Encoding(false));
        var tail5 = Entries(tailController.Tail(5));
        Check("审计尾读从大文件返回最后 5 条",
            tail5.Count == 5 && tail5[^1].GetProperty("action").GetString() == "line-3999",
            tail5.Count == 0 ? "0" : tail5[^1].GetProperty("action").GetString());
        Check("尾读首条是倒数第 5 条",
            tail5.Count == 5 && tail5[0].GetProperty("action").GetString() == "line-3995",
            tail5.Count == 0 ? "0" : tail5[0].GetProperty("action").GetString());

        File.WriteAllText(auditFile, string.Join("\n", many.Take(3)), new UTF8Encoding(false));
        var tail2 = Entries(tailController.Tail(2));
        Check("无末尾换行也能取到最后 2 条",
            tail2.Count == 2 && tail2[0].GetProperty("action").GetString() == "line-1"
            && tail2[1].GetProperty("action").GetString() == "line-2",
            string.Join(",", tail2.Select(e => e.GetProperty("action").GetString())));
        var tailAll = Entries(tailController.Tail(500));
        Check("请求条数多于文件行数时返回全部", tailAll.Count == 3, tailAll.Count.ToString());
    }
    finally
    {
        try { Directory.Delete(baseDir, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

// ---------------------------------------------------------------- 第三十二轮：密码哈希 / 登录锁定 / 上传提交
Section("PasswordHasher / LoginThrottle / UploadCommit");
{
    var goodHash = PasswordHasher.Hash("s3cret-pass");
    Check("正常哈希可校验", PasswordHasher.Verify("s3cret-pass", goodHash));
    Check("错误口令被拒绝", !PasswordHasher.Verify("wrong-pass", goodHash));
    Check("历史明文仍可校验", PasswordHasher.Verify("legacy-pw", "legacy-pw"));

    var salt16 = Convert.ToBase64String(new byte[16] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
    var digest32 = Convert.ToBase64String(new byte[32]);
    Check("空摘要不会被当成匹配任意口令",
        !PasswordHasher.Verify("anything", $"pbkdf2-sha256$210000${salt16}$"));
    Check("摘要长度不足被拒绝",
        !PasswordHasher.Verify("anything", $"pbkdf2-sha256$210000${salt16}${Convert.ToBase64String(new byte[16])}"));
    Check("空盐被拒绝",
        !PasswordHasher.Verify("anything", $"pbkdf2-sha256$210000$${digest32}"));
    Check("非正迭代次数被拒绝",
        !PasswordHasher.Verify("anything", $"pbkdf2-sha256$0${salt16}${digest32}"));
}
{
    var throttleOptions = new HfsOptions { LoginLockoutEnabled = true, LoginLockoutThreshold = 3, LoginLockoutMinutes = 5 };
    var throttle = new LoginThrottle(throttleOptions);
    for (var i = 0; i < 3; i++) throttle.RecordFailure("victim", "10.0.0.9");
    Check("达到阈值后账号+IP 被锁定且给出等待秒数",
        !throttle.TryAcquire("victim", "10.0.0.9", out var retryAfter) && retryAfter > 0);

    for (var i = 0; i < 6000; i++) throttle.RecordFailure("user" + i, "10.1." + (i / 200) + "." + (i % 200 + 1));
    Check("大量不同账号/IP 的失败记录不超过容量上限",
        throttle.TrackedEntries <= LoginThrottle.MaxTrackedEntries, throttle.TrackedEntries.ToString());
    Check("大量新 key 之后已锁定的账号仍被锁", !throttle.TryAcquire("victim", "10.0.0.9", out _));
    Check("未被锁定的新账号仍允许尝试", throttle.TryAcquire("fresh-user", "10.0.0.2", out _));
}
{
    var commitRoot = Path.Combine(Path.GetTempPath(), "hfs-commit-" + Guid.NewGuid().ToString("N"));
    var commitShareDir = Path.Combine(commitRoot, "share");
    Directory.CreateDirectory(commitShareDir);
    try
    {
        var commitFiles = new FileSystemService(commitShareDir);
        var keep = Path.Combine(commitShareDir, "keep.txt");
        File.WriteAllText(keep, "old-content");

        var missingFailed = false;
        try { await commitFiles.CommitUploadAsync("/keep.txt", Path.Combine(commitRoot, "missing.part")); }
        catch (FileNotFoundException) { missingFailed = true; }
        Check("临时文件缺失时提交抛 FileNotFoundException", missingFailed);
        Check("提交失败不删除已有目标文件",
            File.Exists(keep) && File.ReadAllText(keep) == "old-content",
            File.Exists(keep) ? File.ReadAllText(keep) : "missing");

        var uploadTemp = Path.Combine(commitRoot, "upload.part");
        File.WriteAllText(uploadTemp, "new-content");
        await commitFiles.CommitUploadAsync("/keep.txt", uploadTemp);
        Check("提交覆盖已有目标且消费临时文件",
            File.ReadAllText(keep) == "new-content" && !File.Exists(uploadTemp),
            File.Exists(uploadTemp) ? "temp-remains" : File.ReadAllText(keep));
    }
    finally
    {
        try { Directory.Delete(commitRoot, true); } catch (IOException) { }
    }
}

{
    var indexDirRoot = Path.Combine(Path.GetTempPath(), "hfs-index-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(indexDirRoot);
    var indexPath = Path.Combine(indexDirRoot, "upload-index.jsonl");
    Directory.CreateDirectory(indexPath);   // 占成目录，让首次追加写失败
    try
    {
        var index = new UploadIndex(indexPath);
        var fingerprint = new string('a', 64);
        index.Remember(fingerprint, 123, "/docs/a.bin");
        Directory.Delete(indexPath);        // 故障解除，等定时刷新补写

        var retried = false;
        for (var i = 0; i < 40 && !retried; i++)
        {
            Thread.Sleep(100);
            if (File.Exists(indexPath) && File.ReadAllText(indexPath).Contains(fingerprint)) retried = true;
        }
        Check("索引写盘失败后定时重试能补写", retried);
    }
    finally
    {
        try { if (Directory.Exists(indexPath)) Directory.Delete(indexPath, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(indexDirRoot, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

failures += Suites.RunAll();

Console.WriteLine();
Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;

static string? FindRepoRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "src", "HFS.Bootstrapper", "wwwroot")))
            return dir.FullName;
    }

    return null;
}

/// <summary>自检用插件：只验证发现与注册，不需要真实管道。</summary>
public sealed class DemoPlugin : IHfsPlugin
{
    public const string PluginName = "demo-plugin";

    public string Name => PluginName;
    public string? Version => "1.0.0";

    public void ConfigureServices(IServiceCollection services, HfsPluginContext context)
        => services.AddSingleton(new DemoService());

    public void Configure(IApplicationBuilder app, HfsPluginContext context) { }
}

public sealed class DemoService { }

/// <summary>在注册阶段抛异常，验证宿主只记录失败而不影响其它插件。</summary>
public sealed class BrokenPlugin : IHfsPlugin
{
    public const string PluginName = "broken-plugin";

    public string Name => PluginName;
    public string? Version => null;

    public void ConfigureServices(IServiceCollection services, HfsPluginContext context)
        => throw new InvalidOperationException("故意失败");

    public void Configure(IApplicationBuilder app, HfsPluginContext context) { }
}

/// <summary>构造函数就抛异常：没有插件实例可注册，用来验证宿主条目不会因此错位。</summary>
public sealed class BadCtorPlugin : IHfsPlugin
{
    public BadCtorPlugin() => throw new InvalidOperationException("构造失败");

    public string Name => "bad-ctor";
    public string? Version => "0.1.0";

    public void ConfigureServices(IServiceCollection services, HfsPluginContext context) { }
    public void Configure(IApplicationBuilder app, HfsPluginContext context) { }
}

/// <summary>第一次读取时发信号并等待放行：把「进行中的追加」卡在持有会话锁的时刻。</summary>
public sealed class GateStream : Stream
{
    private readonly MemoryStream _inner;
    private readonly TaskCompletionSource _entered;
    private readonly TaskCompletionSource _release;
    private bool _blocked;

    public GateStream(byte[] data, TaskCompletionSource entered, TaskCompletionSource release)
    {
        _inner = new MemoryStream(data);
        _entered = entered;
        _release = release;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_blocked)
        {
            _blocked = true;
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (!_blocked)
        {
            _blocked = true;
            _entered.TrySetResult();
            _release.Task.Wait();
        }
        return _inner.Read(buffer, offset, count);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
