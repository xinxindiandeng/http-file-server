using HFS.Bootstrapper.Security;

namespace HFS.Desktop.Services
{
    /// <summary>
    /// 当前"预览身份"。桌面端切换身份不是登录，只是换一个视角看权限。
    /// 放在服务层，浏览/审计/首页统计都读同一份，避免各页各记一个当前账号。
    /// </summary>
    public sealed class SessionIdentity
    {
        public Account? Account { get; private set; }

        public bool IsAdmin => Account?.IsAdmin ?? false;

        /// <summary>预览非管理员时只读：能看"他能看到什么"，不能拿管理员令牌替他操作</summary>
        public bool CanTransfer => IsAdmin;

        public void Set(Account account) => Account = account;
    }
}
