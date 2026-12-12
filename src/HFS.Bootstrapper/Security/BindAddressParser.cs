using System;
using System.Net;
using System.Net.Sockets;

namespace HFS.Bootstrapper.Security
{
    /// <summary>监听地址的类别。决定 Kestrel 用哪种 Listen 重载。</summary>
    public enum BindKind
    {
        /// <summary>所有接口（IPv4 + IPv6 双栈）。对应 ListenAnyIP</summary>
        Any,

        /// <summary>某个具体地址（IPv4 或 IPv6）。对应 Listen(address, port)</summary>
        Specific,

        /// <summary>回环（同时含 127.0.0.1 与 [::1]）。对应 ListenLocalhost</summary>
        Loopback,
    }

    public readonly struct BindAddressInfo
    {
        public BindAddressInfo(BindKind kind, IPAddress? address, string original)
        {
            Kind = kind;
            Address = address;
            Original = original;
        }

        public BindKind Kind { get; }

        /// <summary>Kind 为 Specific 时有效</summary>
        public IPAddress? Address { get; }

        /// <summary>规范化后的原始写法（用于展示）</summary>
        public string Original { get; }

        /// <summary>地址族文字，用于日志与设置页展示</summary>
        public string FamilyText => Kind switch
        {
            BindKind.Any => "全部接口",
            BindKind.Loopback => "仅本机",
            _ => Address?.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4",
        };
    }

    /// <summary>
    /// 监听地址解析。放在一处而不是散在 HfsWebHost 与设置校验里：
    /// 两边各写一份判断，迟早出现"能保存但不生效"或"能生效但保存报错"的漂移。
    /// <para>
    /// 明确**不接受域名**：绑定是 socket 层的事，只认地址。域名属于"对外怎么访问"，
    /// 由 PublicHost 承担。若这里默默回落"所有接口"，一个"只想绑内网卡"的配置
    /// 会悄悄变成全网卡开放——这是安全边界，宁可启动失败。
    /// </para>
    /// </summary>
    public static class BindAddressParser
    {
        /// <summary>把 "[::1]" 这类带方括号的 IPv6 拆成 "::1"</summary>
        public static string StripBrackets(string value)
        {
            var trimmed = value.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
                return trimmed[1..^1];
            return trimmed;
        }

        /// <summary>是否为"所有接口"的写法（含 IPv6 通配）</summary>
        public static bool IsAnyLiteral(string value)
        {
            var raw = StripBrackets(value);
            return raw is "*" or "+" or "0.0.0.0" or "::"
                || raw.Equals("0:0:0:0:0:0:0:0", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryParse(string? value, out BindAddressInfo info, out string? error)
        {
            info = new BindAddressInfo(BindKind.Any, null, "*");
            error = null;

            var raw = string.IsNullOrWhiteSpace(value) ? "*" : value.Trim();

            if (IsAnyLiteral(raw))
            {
                info = new BindAddressInfo(BindKind.Any, null, raw);
                return true;
            }

            if (raw.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                info = new BindAddressInfo(BindKind.Loopback, null, raw);
                return true;
            }

            var candidate = StripBrackets(raw);
            if (!IPAddress.TryParse(candidate, out var address))
            {
                error = IsDomainLike(candidate)
                    ? $"监听地址不能填域名（\"{raw}\"）：绑定只认 IP 地址或 * 。"
                      + "想让用户用域名访问，请把域名填到「对外访问域名」，并确保 DNS 已解析到本机。"
                    : $"监听地址 \"{raw}\" 不是合法写法。可用：*、0.0.0.0、::、具体 IPv4/IPv6、localhost。";
                return false;
            }

            // 解析成任何地址的写法（0.0.0.0 / ::）统一按"所有接口"处理，
            // 否则 Listen(IPAddress.IPv6Any) 在部分系统上只监听 IPv6，IPv4 直接连不上
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                info = new BindAddressInfo(BindKind.Any, null, raw);
                return true;
            }

            info = new BindAddressInfo(BindKind.Specific, address, raw);
            return true;
        }

        /// <summary>
        /// 粗判"像域名"：含字母且不是 IPv6 字面量。
        /// 只为把错误提示说清楚（用户填 hfs.example.com 时不该收到"不是合法 IP"这种提示）。
        /// </summary>
        private static bool IsDomainLike(string value)
        {
            if (value.Length == 0) return false;
            if (value.Contains(':')) return false;          // IPv6 一定带冒号
            foreach (var ch in value)
            {
                if (char.IsLetter(ch) && ch is not ('x' or 'X')) return true;   // 已排除 IPv6，字母即域名
            }
            return false;
        }
    }

    /// <summary>监听地址配置非法。宿主捕获后打印可操作提示并退出，而不是抛一屏堆栈。</summary>
    public sealed class InvalidBindAddressException : Exception
    {
        public InvalidBindAddressException(string message) : base(message) { }
    }
}
