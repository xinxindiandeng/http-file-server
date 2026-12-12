using System;
using HFS.Bootstrapper.Security;

namespace HFS.Desktop.ViewModels
{
    /// <summary>
    /// 可预览的身份。桌面端是"本机管理端"，切换身份不是登录，
    /// 而是回答"这个账号登录后能看到什么"——用于核对权限规则配得对不对。
    /// </summary>
    public sealed class IdentityOption
    {
        public IdentityOption(Account account, string label, string description)
        {
            Account = account;
            Label = label;
            Description = description;
        }

        public Account Account { get; }
        public string Label { get; }
        public string Description { get; }

        public string Username => Account.Username;
        public bool IsAdmin => Account.IsAdmin;
        public bool IsAnonymous => string.Equals(Account.Username, "anonymous", StringComparison.OrdinalIgnoreCase);

        /// <summary>权限规则摘要，直接显示在身份下拉旁边，省得再去设置页对照</summary>
        public string RuleText => Account.DescribeRules();
    }
}
