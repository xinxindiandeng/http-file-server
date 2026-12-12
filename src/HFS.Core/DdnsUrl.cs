using System;

namespace HFS.Core
{
    /// <summary>
    /// 动态 DNS 更新地址规则。
    /// <para>
    /// 保存设置时校验一次，后台每轮更新前再校验一次——复用同一条规则，
    /// 避免"能存进去但跑不起来"。只允许 http/https：其他 scheme 会让后台服务
    /// 去访问本地文件或任意协议。
    /// </para>
    /// </summary>
    public static class DdnsUrl
    {
        public static bool TryNormalize(string? raw, out string normalized, out string? error)
        {
            normalized = (raw ?? string.Empty).Trim();
            error = null;

            if (normalized.Length == 0)
            {
                error = "DDNS 更新地址不能为空";
                return false;
            }

            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                error = "DDNS 更新地址必须是 http/https 绝对地址";
                normalized = string.Empty;
                return false;
            }

            normalized = uri.ToString();
            return true;
        }
    }
}
