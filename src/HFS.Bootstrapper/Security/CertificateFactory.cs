using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HFS.Core;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// HTTPS 证书装配。
    /// <para>
    /// 上游 HFS 的卖点之一是"点一下就开 HTTPS"。这里做同样的事：配置里不写证书就自动生成
    /// 一张自签名证书并落盘复用——避免每次启动都换证书（浏览器会因此每次都要重新点"继续访问"）。
    /// </para>
    /// <para>
    /// 自签名证书只解决"链路加密"，不解决"身份可信"：浏览器一定会警告。
    /// 想要绿锁请把 <c>Hfs:CertificatePath</c> 指向真正的证书（Let's Encrypt 等）。
    /// </para>
    /// </summary>
    public static class CertificateFactory
    {
        /// <summary>自签名证书的默认文件名</summary>
        public const string DefaultFileName = "hfs-cert.pfx";

        /// <summary>剩余有效期少于这个天数就重新生成（避免启动当天刚好过期）</summary>
        private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

        /// <summary>
        /// 加载或生成证书。
        /// </summary>
        /// <param name="configuredPath">配置里显式指定的 PFX 路径；为空则用数据目录下的默认文件</param>
        /// <param name="password">PFX 口令，可为空</param>
        /// <param name="warn">告警回调（告知"这是自签名证书"这类事实，而不是静默降级）</param>
        public static X509Certificate2 LoadOrCreate(string? configuredPath, string? password, Action<string>? warn = null)
        {
            var path = string.IsNullOrWhiteSpace(configuredPath)
                ? HfsPaths.Get(DefaultFileName)
                : Path.GetFullPath(configuredPath);

            var explicitCert = !string.IsNullOrWhiteSpace(configuredPath);

            if (File.Exists(path))
            {
                try
                {
                    var existing = X509CertificateLoader.LoadPkcs12FromFile(path, password);
                    if (!explicitCert && existing.NotAfter.ToUniversalTime() - DateTime.UtcNow < RenewBefore)
                    {
                        warn?.Invoke($"自签名证书将在 {existing.NotAfter:yyyy-MM-dd} 过期，正在重新生成。");
                        return Generate(path, password, warn);
                    }
                    return existing;
                }
                catch (CryptographicException e)
                {
                    if (explicitCert)
                        throw new InvalidOperationException($"证书 {path} 无法加载（口令错误或文件损坏）：{e.Message}", e);

                    warn?.Invoke($"已有自签名证书无法读取，重新生成：{e.Message}");
                    return Generate(path, password, warn);
                }
            }

            if (explicitCert)
                throw new FileNotFoundException($"配置的证书不存在：{path}");

            return Generate(path, password, warn);
        }

        private static X509Certificate2 Generate(string path, string? password, Action<string>? warn)
        {
            using var rsa = RSA.Create(2048);

            var request = new CertificateRequest(
                "CN=HFS Self-Signed", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));

            // SAN 必须覆盖用户实际输入的地址，否则浏览器连"忽略警告继续"之后都会报名称不匹配
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            san.AddIpAddress(IPAddress.IPv6Loopback);

            try { san.AddDnsName(Environment.MachineName); }
            catch (ArgumentException) { /* 机器名含非法字符（极少见）：跳过 */ }

            foreach (var address in LocalIPv4()) san.AddIpAddress(address);
            request.CertificateExtensions.Add(san.Build());

            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

            var pfx = certificate.Export(X509ContentType.Pfx, password);

            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                // 写唯一临时文件再原子替换：崩溃留下的半截 PFX 下次启动会被当成损坏证书反复告警
                var temp = path + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, pfx);
                    File.Move(temp, path, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                    throw;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 落盘失败不该阻断服务：内存里仍有可用证书
                warn?.Invoke($"自签名证书无法保存到 {path}（重启后会重新生成）：{e.Message}");
            }

            warn?.Invoke($"已生成自签名证书 {path}（有效期 10 年）。浏览器会提示证书不受信任，这是自签名的必然结果；" +
                         "想消除警告请配置 Hfs:CertificatePath 指向正式证书。");

            return X509CertificateLoader.LoadPkcs12(pfx, password);
        }

        /// <summary>本机所有可用的 IPv4 地址（局域网访问时 URL 里就是这些地址）</summary>
        private static List<IPAddress> LocalIPv4()
        {
            var result = new List<IPAddress>();

            NetworkInterface[] interfaces;
            try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (NetworkInformationException) { return result; }

            foreach (var nic in interfaces)
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                IPInterfaceProperties properties;
                try { properties = nic.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        result.Add(unicast.Address);
                }
            }

            return result;
        }
    }
}
