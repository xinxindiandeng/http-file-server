using System;
using System.Collections.Generic;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 登录失败锁定。
    /// <para>
    /// 和接口级限流的区别（两者都需要，不是重复）：
    /// 限流按 <b>来源 IP</b> 计，挡的是"一台机器试很多账号"；
    /// 锁定按 <b>账号 + IP</b> 计，挡的是"很多机器试同一个账号"——后者每个 IP 都没超限，
    /// 限流完全看不见，但它才是真正的定向爆破。
    /// </para>
    /// <para>
    /// 只记内存：锁定是"当下这个进程的防线"，重启即清零。持久化反而有害——
    /// 攻击者可以靠反复触发锁定把管理员永久关在门外（拒绝服务）。
    /// </para>
    /// </summary>
    public sealed class LoginThrottle
    {
        private sealed class Entry
        {
            public int Failures;
            public DateTimeOffset LockedUntil;
            public DateTimeOffset LastFailure;
        }

        private readonly Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        /// <summary>最多跟踪的 (账号, IP) 条目数：防止换用户名/IP 的爆破把内存撑爆。</summary>
        public const int MaxTrackedEntries = 4096;

        /// <summary>当前跟踪的条目数（监控与自检用）</summary>
        public int TrackedEntries
        {
            get { lock (_gate) return _map.Count; }
        }

        private readonly HfsOptions _options;

        public LoginThrottle(HfsOptions options) => _options = options;

        private static string KeyOf(string? username, string? ip)
            => (username ?? string.Empty).Trim().ToLowerInvariant() + "|" + (ip ?? "unknown");

        /// <summary>
        /// 是否允许本次尝试。被锁时返回 false 并给出剩余秒数。
        /// </summary>
        public bool TryAcquire(string username, string? ip, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (!_options.LoginLockoutEnabled) return true;

            var now = DateTimeOffset.UtcNow;
            var key = KeyOf(username, ip);

            lock (_gate)
            {
                if (_map.TryGetValue(key, out var entry) && entry.LockedUntil > now)
                {
                    retryAfterSeconds = (int)Math.Ceiling((entry.LockedUntil - now).TotalSeconds);
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// 记一次失败。返回 (累计失败次数, 是否因此被锁定, 锁定时长)。
        /// </summary>
        public (int Failures, bool Locked, TimeSpan LockedFor) RecordFailure(string username, string? ip)
        {
            if (!_options.LoginLockoutEnabled) return (0, false, TimeSpan.Zero);

            var now = DateTimeOffset.UtcNow;
            var threshold = Math.Max(1, _options.LoginLockoutThreshold);
            var minutes = Math.Max(1, _options.LoginLockoutMinutes);
            var key = KeyOf(username, ip);

            lock (_gate)
            {
                if (!_map.TryGetValue(key, out var entry))
                {
                    MakeRoom(now);
                    entry = new Entry();
                    _map[key] = entry;
                }

                // 距上次失败已超过锁定时长：把这一轮当作新的开始，
                // 否则"上周错 4 次 + 今天错 1 次"会被累加成锁定，用户完全无法理解
                if (entry.LastFailure != default && now - entry.LastFailure > TimeSpan.FromMinutes(minutes))
                    entry.Failures = 0;

                entry.Failures++;
                entry.LastFailure = now;

                if (entry.Failures >= threshold)
                {
                    entry.LockedUntil = now.AddMinutes(minutes);
                    entry.Failures = 0;          // 锁定期满后重新计数
                    return (threshold, true, TimeSpan.FromMinutes(minutes));
                }

                return (entry.Failures, false, TimeSpan.Zero);
            }
        }

        /// <summary>登录成功：清掉该账号的所有失败记录（含其它 IP 的）</summary>
        public void RecordSuccess(string username, string? ip)
        {
            var prefix = (username ?? string.Empty).Trim().ToLowerInvariant() + "|";
            lock (_gate)
            {
                _map.Remove(KeyOf(username, ip));

                // 同一账号在别的 IP 上也失败过：一并清掉，否则换台机器就被锁
                var stale = new List<string>();
                foreach (var key in _map.Keys)
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) stale.Add(key);
                foreach (var key in stale) _map.Remove(key);
            }
        }

        /// <summary>
        /// 为新条目腾位置：条目数有硬上限。先清过期项，仍满则按批淘汰最久未失败的未锁定项；
        /// 全被锁定时淘汰最快解锁的一项——保证内存有界，同时尽量不放过正在锁定期的账号。
        /// </summary>
        private void MakeRoom(DateTimeOffset now)
        {
            if (_map.Count < MaxTrackedEntries) return;

            Prune(now);
            if (_map.Count < MaxTrackedEntries) return;

            // 一次淘汰到上限的 7/8，把排序开销摊到后续多次写入上
            var target = MaxTrackedEntries - MaxTrackedEntries / 8;
            var unlocked = new List<KeyValuePair<string, Entry>>();
            foreach (var pair in _map)
            {
                if (pair.Value.LockedUntil <= now) unlocked.Add(pair);
            }
            unlocked.Sort((a, b) => a.Value.LastFailure.CompareTo(b.Value.LastFailure));
            foreach (var pair in unlocked)
            {
                if (_map.Count <= target) break;
                _map.Remove(pair.Key);
            }

            if (_map.Count < MaxTrackedEntries) return;
            var locked = new List<KeyValuePair<string, Entry>>(_map);
            locked.Sort((a, b) => a.Value.LockedUntil.CompareTo(b.Value.LockedUntil));
            foreach (var pair in locked)
            {
                if (_map.Count < MaxTrackedEntries) break;
                _map.Remove(pair.Key);
            }
        }

        private void Prune(DateTimeOffset now)
        {
            var stale = new List<string>();
            foreach (var pair in _map)
            {
                if (pair.Value.LockedUntil <= now
                    && now - pair.Value.LastFailure > TimeSpan.FromMinutes(30))
                {
                    stale.Add(pair.Key);
                }
            }
            foreach (var key in stale) _map.Remove(key);
        }
    }
}
