using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HFS.Bootstrapper.Network
{
    /// <summary>一个可选的监听地址。</summary>
    public sealed class LocalAddress
    {
        public LocalAddress(string value, string label, string family, bool loopback, bool wildcard = false)
        {
            Value = value;
            Label = label;
            Family = family;
            Loopback = loopback;
            Wildcard = wildcard;
        }

        /// <summary>可以直接填进 BindAddress 的写法</summary>
        public string Value { get; }

        /// <summary>给人看的说明（接口名 · 地址族 · 用途）</summary>
        public string Label { get; }

        /// <summary>any / loopback / IPv4 / IPv6</summary>
        public string Family { get; }

        public bool Loopback { get; }

        /// <summary>是否为"所有网卡"这类通配项</summary>
        public bool Wildcard { get; }

        public override string ToString() => Value + "  —  " + Label;
    }

    /// <summary>
    /// 本机可用监听地址的枚举。抽成一处而不是控制器和桌面端各写一份：
    /// 两份实现迟早漂移成"网页里能选到 IPv6、客户端里选不到"，
    /// 而这类不一致排查起来毫无线索。
    /// <para>
    /// 参考实现（demo 的 BindIpDialog）只枚举 <c>InterNetwork</c>，IPv6 完全选不到；
    /// 这里两个地址族都要，并且把链路本地地址带上 zone id —— 不带的话绑定会报"地址不可用"。
    /// </para>
    /// </summary>
    public static class LocalAddressProvider
    {
        public static IReadOnlyList<LocalAddress> Enumerate()
        {
            var list = new List<LocalAddress>
            {
                new("*", "所有网卡（IPv4 + IPv6）", "any", false, wildcard: true),
                new("0.0.0.0", "所有 IPv4 网卡", "any", false, wildcard: true),
                new("::", "所有 IPv6 网卡（双栈时也接 IPv4）", "any", false, wildcard: true),
                new("localhost", "仅本机（127.0.0.1 + ::1）", "loopback", true),
                new("127.0.0.1", "回环 · IPv4", "IPv4", true),
                new("::1", "回环 · IPv6", "IPv6", true),
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "*", "0.0.0.0", "::", "localhost", "127.0.0.1", "::1",
            };

            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    // Down 的接口绑上去也收不到包，列出来只会误导
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties properties;
                    try { properties = nic.GetIPProperties(); }
                    catch (NetworkInformationException) { continue; }

                    foreach (var unicast in properties.UnicastAddresses)
                    {
                        var address = unicast.Address;
                        if (address.IsIPv6Multicast) continue;

                        var value = address.ToString();

                        // 链路本地 IPv6 必须带 zone id 才能绑定（fe80::1%12）；
                        // ToString 有时已经带上了，避免重复追加
                        if (address.AddressFamily == AddressFamily.InterNetworkV6
                            && address.IsIPv6LinkLocal
                            && !value.Contains('%'))
                        {
                            value += "%" + address.ScopeId;
                        }

                        if (!seen.Add(value)) continue;

                        var family = address.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
                        list.Add(new LocalAddress(value, nic.Name + " · " + family + " · " + Describe(address),
                            family, IPAddress.IsLoopback(address)));
                    }
                }
            }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
            {
                // 枚举失败不影响已有候选：至少还能选"所有网卡"
            }

            return list;
        }

        private static string Describe(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return "回环";

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal) return "链路本地";
                if (address.IsIPv6SiteLocal) return "站点内网";

                // fc00::/7 是唯一本地地址段（.NET 没有现成属性，自己判前 7 位）
                var v6 = address.GetAddressBytes();
                if (v6.Length == 16 && (v6[0] & 0xFE) == 0xFC) return "唯一本地";
                return "公网";
            }

            var bytes = address.GetAddressBytes();
            if (bytes.Length == 4)
            {
                if (bytes[0] == 10) return "内网";
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return "内网";
                if (bytes[0] == 192 && bytes[1] == 168) return "内网";
                if (bytes[0] == 169 && bytes[1] == 254) return "链路本地";
            }

            return "公网";
        }
    }
}
