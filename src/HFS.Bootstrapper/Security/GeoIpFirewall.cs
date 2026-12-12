using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 地理防火墙：启动时把 IPv4 段表读进内存，用二分查找判断来源国家。
    /// <para>
    /// 数据文件用 IP2Location LITE / DB-IP 免费国家库的 CSV（前三列：起始地址、结束地址、国家代码），
    /// 本项目不分发数据——数据有版权与更新周期，应由部署方自行下载。
    /// 只支持 IPv4 段：两份免费库的 IPv6 表结构不同，先把能验证的做好。
    /// </para>
    /// </summary>
    public sealed class GeoIpFirewall
    {
        private readonly long[] _starts;
        private readonly long[] _ends;
        private readonly string[] _countries;

        private GeoIpFirewall(long[] starts, long[] ends, string[] countries)
        {
            _starts = starts;
            _ends = ends;
            _countries = countries;
        }

        /// <summary>已加载的网段数（自检与启动日志用）。</summary>
        public int Count => _starts.Length;

        /// <summary>
        /// 读取 CSV。文件不存在 / 没有一行可用时返回 null，<paramref name="error"/> 说明原因。
        /// 解析失败的行跳过而不是整体失败：免费库偶尔带表头、空行与 IPv6 行，为此拒绝启动不值得。
        /// </summary>
        public static GeoIpFirewall? TryLoad(string path, out string? error)
        {
            error = null;
            try
            {
                if (!File.Exists(path))
                {
                    error = $"GeoIP 数据文件不存在：{path}";
                    return null;
                }

                var rows = new List<(long Start, long End, string Country)>();
                foreach (var line in File.ReadLines(path))
                {
                    var parts = line.Split(',');
                    if (parts.Length < 3) continue;
                    if (!long.TryParse(parts[0].Trim().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var start)) continue;
                    if (!long.TryParse(parts[1].Trim().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var end)) continue;
                    if (end < start) continue;

                    var country = parts[2].Trim().Trim('"').ToUpperInvariant();
                    if (country.Length != 2) continue;
                    rows.Add((start, end, country));
                }

                if (rows.Count == 0)
                {
                    error = $"GeoIP 数据文件没有可用的 IPv4 段：{path}";
                    return null;
                }

                rows.Sort((a, b) => a.Start.CompareTo(b.Start));
                return new GeoIpFirewall(
                    rows.Select(r => r.Start).ToArray(),
                    rows.Select(r => r.End).ToArray(),
                    rows.Select(r => r.Country).ToArray());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"读取 GeoIP 数据失败：{ex.Message}";
                return null;
            }
        }

        /// <summary>查询地址所属国家；未知、私网、IPv6 一律返回 null。</summary>
        public string? FindCountry(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.AddressFamily != AddressFamily.InterNetwork) return null;

            var bytes = address.GetAddressBytes();
            long value = ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];

            // 找最后一个 start <= value 的段，再看它是否覆盖 value
            var low = 0;
            var high = _starts.Length - 1;
            var found = -1;
            while (low <= high)
            {
                var mid = low + ((high - low) >> 1);
                if (_starts[mid] <= value) { found = mid; low = mid + 1; }
                else high = mid - 1;
            }

            return found >= 0 && value <= _ends[found] ? _countries[found] : null;
        }

        /// <summary>
        /// 是否拒绝该来源。规则：
        /// 本机 / 私网始终放行（否则一次误配就把管理员锁在门外）；
        /// 配了白名单时只放行名单内国家，查不到国家的地址也拒绝；
        /// 只配黑名单时只拒绝命中的国家，未知地址放行。
        /// </summary>
        public bool IsBlocked(IPAddress address, IReadOnlySet<string>? blocked, IReadOnlySet<string>? allowed)
        {
            if (IsLocal(address)) return false;

            var country = FindCountry(address);
            if (allowed is { Count: > 0 }) return country is null || !allowed.Contains(country);
            return country is not null && blocked is { Count: > 0 } && blocked.Contains(country);
        }

        /// <summary>本机、IPv4 私网 / 链路本地 / CGNAT，IPv6 回环 / 链路本地 / 唯一本地。</summary>
        public static bool IsLocal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal) return true;
                var bytes6 = address.GetAddressBytes();
                return (bytes6[0] & 0xFE) == 0xFC;      // fc00::/7
            }

            if (address.AddressFamily != AddressFamily.InterNetwork) return false;

            var b = address.GetAddressBytes();
            return b[0] switch
            {
                10 => true,                             // 10/8
                172 => b[1] >= 16 && b[1] <= 31,        // 172.16/12
                192 => b[1] == 168,                     // 192.168/16
                169 => b[1] == 254,                     // 169.254/16
                100 => b[1] >= 64 && b[1] <= 127,       // 100.64/10（CGNAT）
                _ => false
            };
        }

        /// <summary>把配置里的国家代码规范成大写两字母集合；非法项忽略。</summary>
        public static HashSet<string> ParseCountries(IEnumerable<string>? values)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in values ?? Array.Empty<string>())
            {
                var code = (value ?? string.Empty).Trim().ToUpperInvariant();
                if (code.Length == 2) set.Add(code);
            }

            return set;
        }
    }
}
