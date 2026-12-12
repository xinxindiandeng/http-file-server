namespace HFS.Core.Transfers
{
    /// <summary>
    /// 上传并发调度器。
    /// <para>
    /// 复用下载调度的全局 + 每用户上限、公平队列与累计指标——两者的调度语义完全一致，
    /// 差别只在票的方向标签与"租约挂在哪"：下载挂在响应流的 Dispose 上，
    /// 上传挂在请求体包装流的 Dispose 上（见 <see cref="Streams.TrackedReadStream"/>）。
    /// </para>
    /// <para>
    /// 用独立实例而不是与下载共用：上传和下载是两类资源，一个人开满上传配额
    /// 不应该把别人的下载挤进队列。
    /// </para>
    /// </summary>
    public sealed class UploadScheduler : DownloadScheduler
    {
        internal override string TicketKind => "upload";
    }
}
