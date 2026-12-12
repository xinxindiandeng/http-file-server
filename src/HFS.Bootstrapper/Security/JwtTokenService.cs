using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// JWT 令牌签发。签名密钥只在这里和验证管道之间共享。
    /// </summary>
    public sealed class JwtTokenService
    {
        public const string Issuer = "HFS.Server";
        public const string Audience = "HFS.Client";

        /// <summary>
        /// 口令版本声明。令牌里带签发时的口令版本，校验时与账号当前版本比对：
        /// 不一致即说明"签发之后口令被改过"，令牌立即失效，不需要服务端存会话表。
        /// </summary>
        public const string PasswordVersionClaim = "pv";

        private readonly byte[] _key;
        private readonly int _lifetimeDays;
        private readonly JwtSecurityTokenHandler _handler = new();

        public JwtTokenService(byte[] key, int lifetimeDays)
        {
            _key = key ?? throw new ArgumentNullException(nameof(key));
            _lifetimeDays = lifetimeDays < 1 ? 7 : lifetimeDays;
        }

        /// <summary>签发令牌。返回 (token, 过期时间)；用户名由调用方自己就有，不必回传。</summary>
        public (string Token, DateTimeOffset ExpiresAt) CreateToken(
            string username, IReadOnlyCollection<string> roles, int passwordVersion = 0)
        {
            var now = DateTimeOffset.UtcNow;
            var expires = now.AddDays(_lifetimeDays);

            var claims = new List<Claim>
            {
                new(JwtRegisteredClaimNames.Sub, username),
                new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
                new(ClaimTypes.Name, username),
                new(PasswordVersionClaim, passwordVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))
            };
            foreach (var role in roles) claims.Add(new Claim(ClaimTypes.Role, role));

            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Issuer = Issuer,
                Audience = Audience,
                IssuedAt = now.UtcDateTime,
                NotBefore = now.UtcDateTime,
                Expires = expires.UtcDateTime,
                SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(_key), SecurityAlgorithms.HmacSha256)
            };

            var token = _handler.CreateToken(descriptor);
            return (_handler.WriteToken(token), expires);
        }

        /// <summary>供 JwtBearer 校验使用的参数（与签发方共用同一份密钥）</summary>
        public static TokenValidationParameters BuildValidationParameters(byte[] key) => new()
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(key),
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role
        };
    }
}
