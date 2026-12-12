using System;
using System.Security.Claims;

namespace HFS.Bootstrapper.Security
{
    /// <summary>
    /// 未登录且当前操作需要身份时抛出。宿主把它映射成 401（而不是 403），
    /// 前端据此弹登录框——403 只会让用户看到"没权限"却不知道该做什么。
    /// </summary>
    public sealed class AuthenticationRequiredException : Exception
    {
        public AuthenticationRequiredException(string message = "需要登录后才能执行此操作") : base(message)
        {
        }
    }

    /// <summary>
    /// 路径级鉴权。
    /// <para>
    /// 没有做成 ASP.NET 的 policy/requirement：权限的对象是"请求里的 path 参数"，
    /// 而 policy 只能看到路由与声明，还得在 handler 里再解析一次 query——
    /// 绕一圈的结果是把判断分散到两处。这里直接给控制器一个可读的断言。
    /// </para>
    /// </summary>
    public sealed class PermissionService
    {
        private readonly AccountStore _accounts;

        public PermissionService(AccountStore accounts) => _accounts = accounts;

        /// <summary>解析当前请求的身份。令牌里的账号若已被删除，退化为访客。</summary>
        public Account Resolve(ClaimsPrincipal? user)
        {
            if (user?.Identity?.IsAuthenticated != true) return _accounts.Anonymous;
            return _accounts.Find(user.Identity.Name) ?? _accounts.Anonymous;
        }

        public Access GetAccess(ClaimsPrincipal? user, string? virtualPath)
            => Resolve(user).AccessFor(virtualPath ?? "/");

        /// <summary>断言当前身份对 path 拥有 required 中的全部权限位。</summary>
        public void Demand(ClaimsPrincipal? user, string? virtualPath, Access required)
        {
            if (required == Access.None) return;

            var account = Resolve(user);
            var access = account.AccessFor(virtualPath ?? "/");
            if ((access & required) == required) return;

            if (ReferenceEquals(account, _accounts.Anonymous))
                throw new AuthenticationRequiredException();

            throw new UnauthorizedAccessException("当前账号没有该路径的操作权限");
        }

        public void DemandAdmin(ClaimsPrincipal? user)
        {
            if (user?.Identity?.IsAuthenticated != true) throw new AuthenticationRequiredException();

            var account = Resolve(user);
            if (!account.IsAdmin) throw new UnauthorizedAccessException("需要管理员权限");
        }

        public bool IsAdmin(ClaimsPrincipal? user)
            => user?.Identity?.IsAuthenticated == true && Resolve(user).IsAdmin;
    }
}
