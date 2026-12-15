/* =============================================================================
   HFS 界面语言（zh-CN / en-US）
   -----------------------------------------------------------------------------
   设计取舍：
   1) 字典以"中文原文"为 key，缺省原样返回中文 —— 没翻译的条目不会变成空白或
      乱码，后端下发的消息（错误、审计、安全提示）也就自然保持中文。
   2) 静态文案与动态文案走同一条路：翻译的是 DOM 文本节点与 title/placeholder/
      aria-label，动态渲染出来的节点由 MutationObserver 兜住。因此 app.js /
      settings.js 里现有的拼接代码不用逐句改成 t('...')。
   3) 原文存 WeakMap（切回中文时还原），不放 DOM 属性：不污染页面、不随节点回收泄漏。
   4) 文件名 / 路径 / 预览到的文件内容 / 用户输入必须原样保留，靠 SKIP_SELECTOR
      圈出来，而不是靠"字典里碰巧没有这个词"。
   ============================================================================= */
(function () {
    'use strict';

    var LANG_KEY = 'hfs.lang';
    var ATTRS = ['title', 'placeholder', 'aria-label', 'alt'];

    /* ================================================================ 中文 → English */

    var DICT = {
        /* ---- 顶栏 / 工具栏 ---- */
        'HFS · 文件共享': 'HFS · File sharing',
        '主导航': 'Main navigation',
        '服务器设置': 'Server settings',
        '切换深浅色': 'Toggle theme',
        '搜索': 'Search',
        '登录': 'Sign in',
        '只读浏览': 'Read-only browsing',
        '登录以获得写权限': 'Sign in to get write access',
        '退出登录': 'Sign out',
        '路径': 'Path',
        '操作': 'Actions',
        '刷新 (F5)': 'Refresh (F5)',
        '刷新': 'Refresh',
        '传输监控': 'Transfer monitor',
        '传输': 'Transfers',
        '把当前目录打包成 ZIP 下载': 'Download the current folder as a ZIP',
        '打包': 'ZIP',
        '新建文件夹': 'New folder',
        '新建': 'New',
        '上传文件': 'Upload files',
        '上传': 'Upload',
        '更多上传方式': 'More upload options',
        '选择文件…': 'Choose files…',
        '选择文件夹…': 'Choose folder…',
        '挂载': 'Mounted',
        '下载': 'Download',
        '预览': 'Preview',
        '重命名': 'Rename',
        '移动到…': 'Move to…',
        '移动': 'Move',
        '删除': 'Delete',
        '打包下载 (ZIP)': 'Download ZIP',

        /* ---- 提示条 / 搜索 ---- */
        '当前为只读浏览模式。登录后可上传、新建、重命名与删除。': 'Read-only browsing. Sign in to upload, create, rename or delete.',
        '立即登录': 'Sign in now',
        '安全风险': 'Security risks',
        '去处理': 'Fix',
        '本次不再提示': "Don't show again this session",
        '选择文件上传': 'Choose files to upload',
        '拖放文件到当前目录，或点击选择文件上传': 'Drop files into this folder, or click to choose files',
        '支持多选 / 文件夹': 'Multiple files / folders supported',
        '在当前目录中筛选…': 'Filter in this folder…',
        '清除筛选': 'Clear filter',
        '全盘递归搜索…': 'Search all folders…',
        '搜索结果：': 'Search results: ',
        '返回目录': 'Back to folder',
        '文件列表': 'File list',
        '名称': 'Name',
        '大小': 'Size',
        '修改时间': 'Modified',
        '浏览与下载匿名开放，写入操作需登录': 'Browsing and downloads are open; writing requires sign-in',
        '每页条数': 'Items per page',
        '50 / 页': '50 / page',
        '100 / 页': '100 / page',
        '200 / 页': '200 / page',
        '500 / 页': '500 / page',
        '分页': 'Pagination',
        '上一页': 'Previous page',
        '下一页': 'Next page',

        /* ---- 列表空态 / 加载 ---- */
        '正在加载…': 'Loading…',
        '加载失败': 'Failed to load',
        '没有匹配的文件': 'No matching files',
        '换个关键词再试试': 'Try another keyword',
        '当前目录没有匹配项': 'No matches in this folder',
        '清空筛选可查看全部内容': 'Clear the filter to see everything',
        '这个目录是空的': 'This folder is empty',
        '拖拽文件到这里即可上传': 'Drop files here to upload',
        '无权访问此目录': 'Access denied',
        '未知错误': 'Unknown error',
        '根目录': 'Root',
        '读取失败': 'Load failed',
        '读取中…': 'Loading…',
        '今天还没有记录。': 'No entries today.',

        /* ---- 上传 / 传输 ---- */
        '松开即可上传': 'Drop to upload',
        '上传队列': 'Upload queue',
        '等待文件…': 'Waiting for files…',
        '清空已完成': 'Clear finished',
        '取消进行中': 'Cancel active',
        '暂无进行中的传输': 'No active transfers',
        '没有排队中的请求': 'Nothing queued',
        '已取消下载': 'Download canceled',
        '取消失败': 'Cancel failed',
        '取消该下载': 'Cancel this download',
        '已取消': 'Canceled',
        '登录已过期': 'Session expired',
        '上传失败': 'Upload failed',
        '分片': 'chunked',
        '整包': 'single',
        '网络停滞，正在重试…': 'Network stalled, retrying…',
        '没有可上传的文件（全部超过大小上限）': 'Nothing to upload (all files exceed the size limit)',
        '拖拽不支持文件夹，请用「选择文件夹…」上传': 'Drag-and-drop does not support folders; use "Choose folder…" instead',
        '进行中': 'Active',
        '排队中': 'Queued',
        '类型': 'Type',
        '用户': 'User',
        '文件': 'File',
        '进度': 'Progress',
        '速度': 'Speed',
        '已等待': 'Waiting',

        /* ---- 通用模态 ---- */
        '关闭': 'Close',
        '取消': 'Cancel',
        '确定': 'OK',
        '确认': 'Confirm',
        '确认操作': 'Confirm',
        '输入名称': 'Enter a name',
        '管理员登录': 'Administrator sign-in',
        '用户名': 'Username',
        '口令': 'Password',
        '下载原文件': 'Download original',
        '立即刷新': 'Refresh now',

        /* ---- 预览（文本 / 媒体） ---- */
        '上一个': 'Previous',
        '下一个': 'Next',
        '搜索（Enter 下一个 / Shift+Enter 上一个）': 'Search (Enter = next, Shift+Enter = previous)',

        /* ---- 设置：外壳 / 概览 ---- */
        '概览': 'Overview',
        '服务': 'Server',
        '安全': 'Security',
        '账号': 'Accounts',
        '有改动需要重启才生效': 'Some changes need a restart',
        '运行状态': 'Status',
        '监听地址': 'Listening address',
        '共享目录': 'Shared folder',
        '设置文件': 'Settings file',
        '审计目录': 'Audit folder',
        '版本': 'Version',
        '证书': 'Certificate',
        '主题': 'Subject',
        '颁发者': 'Issuer',
        '有效期至': 'Valid until',
        '指纹': 'Thumbprint',
        '未启用': 'Not enabled',
        '当前是自签名证书：链路已加密，但浏览器仍会提示"不受信任"。要消除提示，请上传正式证书。':
            'This is a self-signed certificate: the connection is encrypted, but browsers still warn that it is untrusted. Upload a proper certificate to remove the warning.',
        '改动保存后立即生效；标有“需重启”的项要重启服务。':
            'Changes apply immediately; items marked "restart required" need a service restart.',
        '重新读取': 'Reload',
        '保存设置': 'Save settings',

        /* ---- 设置：服务 ---- */
        '网络': 'Network',
        '* 或 127.0.0.1': '* or 127.0.0.1',
        '* 表示所有网卡（局域网可访问）；只想本机用请填 127.0.0.1。':
            '* means all interfaces (reachable on the LAN); use 127.0.0.1 for local-only access.',
        'HTTP 端口': 'HTTP port',
        '从本机地址选择（IPv4 / IPv6 / 所有接口）': 'Pick a local address (IPv4 / IPv6 / all interfaces)',
        '— 手动输入保持不变 —': '— keep manual input —',
        '绑定只认 IP 地址或 *，填域名会在启动时直接报错——域名请填到下面的对外访问域名。':
            'Binding accepts only an IP address or *; a hostname fails at startup — put hostnames in the public hostname field below.',
        'HTTPS 模式': 'HTTPS mode',
        '仅 HTTP（默认，内网最省事）': 'HTTP only (default, simplest on a LAN)',
        'HTTP + HTTPS 同时监听': 'Listen on both HTTP and HTTPS',
        '仅 HTTPS（最安全）': 'HTTPS only (most secure)',
        'HTTPS 端口': 'HTTPS port',
        'HTTP 自动跳转 HTTPS': 'Redirect HTTP to HTTPS',
        '对外访问域名（留空按监听地址）': 'Public hostname (empty = listening address)',
        '只影响对外地址的展示与分享链接，不改变监听；填了它，界面上显示的就不是内网 IP 了。填域名后仍需自己在 DNS / 反代上把它指过来。':
            'Only affects displayed public URLs and share links; it does not change what the server listens on. You still need to point DNS / a reverse proxy at it.',
        '虚拟主机（每行 ': 'Virtual hosts (one per line: ',
        '域名=根目录': 'domain=root',
        '）': ')',
        '按请求 Host 精确匹配切换共享根；未匹配或留空时使用上面的共享目录。只影响文件接口，Web UI 仍从程序目录加载，保存即生效。':
            'Switches the shared root by exact request Host match; unmatched or empty uses the shared folder above. Applies to file APIs only — the web UI still loads from the program folder. Takes effect on save.',
        '目录不存在会自动创建。改完需重启。': 'The folder is created if missing. Restart required after changing.',
        '挂载（每行 ': 'Mounts (one per line: ',
        '名称=磁盘目录': 'name=folder',
        '名称就是 URL 里的第一段（docs 对应 /docs/）；保存即生效，不需要重启。':
            'The name becomes the first URL segment (docs maps to /docs/); takes effect on save, no restart needed.',
        '动态 DNS': 'Dynamic DNS',
        '启用定时更新': 'Enable scheduled updates',
        '服务商更新地址': 'Provider update URL',
        '由服务商提供；公网 IP 随请求来源带出，无需本机探测。地址里若含账号或令牌，请注意保管。':
            'Provided by your DNS provider; the public IP is sent with the request, no local probing needed. Keep the URL secret if it contains credentials.',
        '更新间隔': 'Update interval',
        '分钟': 'minutes',
        'PFX 文件路径': 'PFX file path',
        '留空使用数据目录下的 hfs-cert.pfx': 'Empty = hfs-cert.pfx in the data folder',
        'PFX 口令': 'PFX password',
        '留空表示不修改': 'Empty = keep unchanged',
        '或直接上传 PFX': 'Or upload a PFX file',
        '口令（可空）': 'Password (optional)',
        '证书口令': 'Certificate password',
        '上传后会在内存里先试加载一次，口令不对当场报错，不会等到重启才发现。':
            'The file is test-loaded in memory first, so a wrong password fails immediately instead of at the next restart.',
        '单文件上传上限': 'Max upload size per file',
        '0 = 不限制。': '0 = unlimited.',
        '搜索条数上限': 'Search result limit',
        '下载限速（每连接）': 'Download limit (per connection)',
        '上传限速（每连接）': 'Upload limit (per connection)',
        '分片大小': 'Chunk size',
        '大文件续传阈值': 'Resumable threshold',
        '0 表示不限速 / 全部走分片续传的极值由前后端共同遵守，超限会在上传前就被拒。':
            '0 means no speed limit; large files use chunked resumable uploads, and oversized files are rejected before upload starts.',
        '并发与队列': 'Concurrency and queueing',
        '同时下载上限': 'Max concurrent downloads',
        '每用户上限': 'Max per user',
        '排队上限': 'Max queued',
        '排队超时': 'Queue timeout',
        '秒': 'sec',
        '超出的下载会': 'Excess downloads are',
        '排队': 'queued',
        '而不是被断开（断在浏览器里就是"下载失败"）。排队超时返回 503 并带 Retry-After，客户端可据此重试；0 表示不限。':
            'instead of being dropped (which shows up as a failed download in the browser). A queue timeout returns 503 with Retry-After so clients can retry; 0 means unlimited.',
        '上传并发': 'Upload concurrency',
        '同时上传上限': 'Max concurrent uploads',
        '上传与下载分开计额：一个人开满上传配额不会影响别人的下载。超限同样排队，0 表示不限。':
            'Uploads and downloads are counted separately, so filling the upload quota does not affect other users\' downloads. Excess uploads queue too; 0 means unlimited.',

        /* ---- 设置：安全 ---- */
        '风险清单': 'Risk list',
        '当前没有发现明显风险。': 'No obvious risks detected.',
        '访问控制': 'Access control',
        '允许未登录访客浏览与下载': 'Allow anonymous browsing and downloads',
        '关掉后所有人都必须登录；被拒时回 401，前端会直接弹登录框。':
            'When off, everyone must sign in; rejected requests return 401 and the UI opens the sign-in dialog.',
        '允许 HTML / SVG 直接在浏览器里打开': 'Allow HTML / SVG to open in the browser',
        '打开等于给存储型 XSS 开门：别人上传的页面会在本域下执行，能读走你的令牌。':
            'Enabling this opens the door to stored XSS: uploaded pages run in this origin and can read your token.',
        '跟随符号链接（需重启）': 'Follow symbolic links (restart required)',
        '默认关闭，防止有人用软链接把共享目录外的文件带进来。':
            'Off by default, so symlinks cannot pull files from outside the shared folder.',
        '反向代理': 'Reverse proxy',
        '可信代理地址（每行一个 IP 或 CIDR）': 'Trusted proxies (one IP or CIDR per line)',
        '只有来自这些地址的': 'Only forwarded headers from',
        '会被采信；': 'are trusted;',
        '留空表示完全不信任转发头。修改后需重启。': 'Empty means no forwarded headers are trusted. Restart required.',
        '防护': 'Protection',
        '写审计日志（登录 / 上传 / 删除 / 改配置）': 'Write audit log (sign-in / upload / delete / config changes)',
        '登录失败锁定': 'Lock out after failed sign-ins',
        '连续失败次数': 'Failures before lockout',
        '锁定时长（分钟）': 'Lockout duration (minutes)',
        '每 IP 每分钟 API 请求上限': 'API requests per IP per minute',
        '0 = 不限制。上传分片与下载不计入，改完需重启。':
            '0 = unlimited. Upload chunks and downloads are not counted. Restart required.',
        '修改我的口令': 'Change my password',
        '当前口令': 'Current password',
        '新口令（至少 8 位）': 'New password (at least 8 characters)',
        '再输一次': 'Repeat new password',
        '修改口令': 'Change password',
        '改完所有已签发的令牌立即失效（包括当前这台设备），需要用新口令重新登录。':
            'All issued tokens are revoked (including this device), so you must sign in again with the new password.',
        '最近操作': 'Recent activity',
        '管理员口令仍是出厂默认的 admin，任何能访问本机的人都能登录。':
            'The administrator password is still the factory default "admin"; anyone who can reach this server can sign in.',
        '管理员口令以明文保存在配置文件里，建议重新设置一次口令（会自动改为哈希）。':
            'The administrator password is stored in plain text; set it again to store a hash instead.',
        '当前是 HTTP 明文传输：同一局域网内，口令与文件内容可被嗅探。':
            'Traffic is plain HTTP: passwords and file contents can be sniffed on the same LAN.',
        '审计日志已关闭：文件被删改后将无法追溯是谁做的。':
            'The audit log is off: after files are changed or deleted, there is no record of who did it.',
        '匿名访客拥有写权限：任何能访问本机的人都能上传或删除文件。':
            'Anonymous visitors have write access: anyone who can reach this server can upload or delete files.',

        /* ---- 设置：账号 ---- */
        '每个账号按路径授权，最长前缀优先。': 'Each account is authorized per path; the longest prefix wins.',
        '是访客条目：不可登录，只决定未登录时能做什么。 口令留空表示沿用原口令。':
            'is the guest entry: it cannot sign in and only defines what anonymous visitors may do. An empty password keeps the current one.',
        '添加账号': 'Add account',
        '保存账号': 'Save accounts',
        '权限': 'Access',
        '删除这条规则': 'Remove this rule',
        '只读': 'Read only',
        '读 + 写': 'Read + write',
        '读 + 写 + 删': 'Read + write + delete',
        '读 + 删': 'Read + delete',
        '只写': 'Write only',
        '禁止': 'Denied',
        '账号名': 'Account name',
        '留空表示不改口令': 'Empty = keep current password',
        '设置口令（可留空）': 'Set a password (optional)',
        '访客': 'Guest',
        '管理员': 'Administrator',
        '全部路径 · 全部权限（管理员不受路径规则限制）':
            'All paths · full access (administrators bypass path rules)',
        '添加路径规则': 'Add path rule',
        '还没有任何账号。': 'No accounts yet.',

        /* ---- 运行时提示 ---- */
        '服务器尚未配置管理员口令，写入功能当前不可用。':
            'No administrator password is configured, so writing is disabled.',
        '服务器未配置管理员口令，写操作不可用':
            'No administrator password is configured; writing is disabled',
        '当前账号对该路径没有写权限': 'This account cannot write here',
        '请先登录': 'Please sign in',
        '登录成功，已获得写权限': 'Signed in with write access',
        '登录成功（该账号为只读权限）': 'Signed in (read-only account)',
        '登录失败': 'Sign-in failed',
        '已退出登录': 'Signed out',
        '按账号规则': 'per account rules',
        '关键词过长（最多 100 个字符）': 'Keyword too long (max 100 characters)',
        '（已达上限，请缩小范围）': ' (limit reached, narrow your search)',
        '搜索失败': 'Search failed',
        '不能为空': 'Required',
        '名称不能为空': 'Name is required',
        '名称不能是 . 或 ..': 'Name cannot be "." or ".."',
        '名称不能包含 \\ / : * ? " < > |': 'Name cannot contain \\ / : * ? " < > |',
        '名称不能以点或空格结尾': 'Name cannot end with a dot or space',
        '名称过长（最多 200 个字符）': 'Name too long (max 200 characters)',
        '文件夹名称': 'Folder name',
        '新名称': 'New name',
        '名称未改变': 'Name unchanged',
        '移动到': 'Move to',
        '目标目录（以 / 开头）': 'Target folder (start with /)',
        '目标目录不能为空': 'Target folder is required',
        '请以 / 开头': 'Must start with /',
        '不能包含 ..': 'Cannot contain ..',
        '目标位置没有变化': 'Target unchanged',
        '删除确认': 'Confirm deletion',
        '文件夹会被递归删除，此操作不可恢复。': 'The folder and everything inside it will be deleted. This cannot be undone.',
        '此操作不可恢复。': 'This cannot be undone.',
        '已启用 HTTPS': 'HTTPS enabled',
        '仅 HTTP': 'HTTP only',
        '读取设置…': 'Loading settings…',
        '读取设置失败': 'Failed to load settings',
        '输入不合法': 'Invalid input',
        '没有改动': 'No changes',
        '保存中…': 'Saving…',
        '设置已保存': 'Settings saved',
        '已生效（本次运行内），未写入配置文件': 'Applied for this run; config file not written',
        '保存失败': 'Save failed',
        '保存账号…': 'Saving accounts…',
        '账号已保存': 'Accounts saved',
        '账号已生效（本次运行内）': 'Accounts applied for this run',
        '保存账号失败': 'Failed to save accounts',
        '请输入当前口令': 'Enter your current password',
        '新口令至少 8 位': 'New password must be at least 8 characters',
        '两次输入的新口令不一致': 'New passwords do not match',
        '修改中…': 'Changing…',
        '口令已修改，本设备已自动续期': 'Password changed; this device was re-authenticated',
        '口令已修改，请用新口令重新登录': 'Password changed; sign in again with the new password',
        '修改口令失败': 'Failed to change password',
        '请先选择一个 PFX 文件': 'Choose a PFX file first',
        '上传证书…': 'Uploading certificate…',
        '证书上传失败': 'Certificate upload failed'
    };

    /* ================================================================ 动态拼接文案
       这些句子由数字 / 文件名拼出来，字典匹配不到整句，按固定片段替换；
       用户内容（文件名、路径）只经过捕获组原样带回，不做翻译。 */

    var PATTERNS = [
        [/共 (\d+) 项 · 第 (\d+) \/ (\d+) 页/g, '$1 items · page $2 / $3'],
        [/(\d+) 个文件夹/g, '$1 folders'],
        [/(\d+) 个文件/g, '$1 files'],
        [/下载 (\d+) · 上传 (\d+) · 排队 (\d+) · 合计 /g, 'Downloads $1 · uploads $2 · queued $3 · total '],
        [/ · 命中 (\d+) 条/g, ' · $1 matches'],
        [/已登录：/g, 'Signed in: '],
        [/（只读）/g, ' (read-only)'],
        [/当前账号对该路径只有读权限。可见路径：(.*)。/g,
            'This account has read-only access here. Visible paths: $1.'],
        [/当前账号没有「(.*)」的读取权限。能访问哪些目录由管理员在账号规则里配置。/g,
            'This account cannot read "$1". The administrator configures access in account rules.'],
        [/已创建文件夹「(.*)」/g, 'Created folder "$1"'],
        [/已重命名为「(.*)」/g, 'Renamed to "$1"'],
        [/已移动到「(.*)」/g, 'Moved to "$1"'],
        [/已删除「(.*)」/g, 'Deleted "$1"'],
        [/确定要删除「(.*)」吗？/g, 'Delete "$1"?'],
        [/新建失败：/g, 'Create failed: '],
        [/重命名失败：/g, 'Rename failed: '],
        [/移动失败：/g, 'Move failed: '],
        [/删除失败：/g, 'Delete failed: '],
        [/超过单文件上限 (.*)/g, 'Exceeds the per-file limit of $1'],
        [/共 (\d+) 个/g, '$1 total'],
        [/完成 (\d+)/g, 'done $1'],
        [/失败 (\d+)/g, 'failed $1'],
        [/取消 (\d+)/g, 'canceled $1'],
        [/进行中 (\d+)/g, 'active $1'],
        [/ · 已完成/g, ' · done'],
        [/ · 已取消（重传可续传）/g, ' · canceled (resume on re-upload)'],
        [/ · 等待中/g, ' · waiting'],
        [/ · 分片 · /g, ' · chunked · '],
        [/ · 整包 · /g, ' · single · '],
        [/ · 剩余 ([\d:]+)/g, ' · $1 left'],
        [/目标目录：/g, 'Target folder: '],
        [/根目录/g, 'root'],
        [/最近：/g, 'Last: '],
        [/对外地址：/g, 'Public URLs: '],
        [/当前监听：/g, 'Listening on: '],
        [/——重启服务后生效。/g, ' — takes effect after a restart.'],
        [/已保存。需重启生效：/g, 'Saved. Restart required: '],
        [/改动保存后会写入 (.*)。/g, 'Changes are saved to $1.'],
        [/地址候选读取失败（(.*)），可直接手填 IP 或 \*。/g,
            'Could not load address candidates ($1); enter an IP or * manually.'],
        [/数值不合法：/g, 'Invalid number: '],
        [/读取失败：/g, 'Load failed: '],
        [/证书已保存（重启后生效）：/g, 'Certificate saved (takes effect after a restart): '],
        [/(\d+) 行/g, '$1 lines'],
        [/编码 ([A-Z0-9-]+)/g, 'encoding $1'],
        // 预览状态栏是若干片段拼起来的，整句字典匹配不到，只能按片段换
        [/加载中…/g, 'loading…'],
        [/搜索中…/g, 'searching…'],
        [/已全部加载/g, 'loaded in full'],
        [/滚动到底部继续加载/g, 'scroll to the bottom to load more'],
        [/超过 (.*)，仅预览前段；完整内容请下载/g,
            'Over $1 — previewing the first part only; download the file for the full content'],
        [/响应提前结束（HTTP (.*)，收到 (\d+) \/ (\d+) 字节）；完整内容请下载/g,
            'Response ended early (HTTP $1, received $2 / $3 bytes); download the file for the full content'],
        [/前 (.*) 内无匹配/g, 'No matches in the first $1']
    ];

    /* ================================================================ 状态 */

    function detectLang() {
        try {
            var saved = localStorage.getItem(LANG_KEY);
            if (saved === 'zh-CN' || saved === 'en-US') return saved;
        } catch (e) { /* 隐私模式下 localStorage 会抛错 */ }
        var nav = (navigator.language || '').toLowerCase();
        return nav.indexOf('zh') === 0 ? 'zh-CN' : 'en-US';
    }

    var lang = detectLang();
    var ORIG = new WeakMap();       // 文本节点 -> 原文
    var ATTR_ORIG = new WeakMap();  // 元素 -> { 属性名: 原文 }

    /* ================================================================ 翻译 */

    function tr(text) {
        if (!text) return text;
        if (Object.prototype.hasOwnProperty.call(DICT, text)) return DICT[text];
        // 片段规则全是中文锚点，纯 ASCII 不可能命中：列表里绝大多数节点是大小 / 日期 /
        // 文件名，跳过这 40 多条正则是渲染 500 行时最划算的一刀
        if (!/[^\x00-\x7f]/.test(text)) return text;
        var out = text;
        for (var i = 0; i < PATTERNS.length; i++) out = out.replace(PATTERNS[i][0], PATTERNS[i][1]);
        return out;
    }

    // 文件名、路径、搜索词、预览到的文件内容、审计详情等用户内容一律不碰。
    // 面包屑首项是"根目录"（界面文案），其余项是磁盘上的文件夹名 —— 用选择器一次说完，
    // 省掉每个节点第二次 closest()。
    var SKIP_SELECTOR = '[data-i18n-ignore], .hfs-name-text, .hfs-name-desc,' +
        ' .hfs-upload-name, .hfs-transfer-path, .hfs-text-code, .hfs-preview-media,' +
        ' .hfs-preview-frame, #auditList .audit-target, #searchBannerText, #previewTitle,' +
        ' #breadcrumb .breadcrumb-item:not(:first-child)';

    function skipped(node) {
        var elNode = node.nodeType === 1 ? node : node.parentElement;
        return !elNode || !elNode.closest || !!elNode.closest(SKIP_SELECTOR);
    }

    function applyText(node) {
        var current = node.nodeValue;
        if (!current || !/\S/.test(current)) return;

        var orig = ORIG.get(node);
        if (orig === undefined) {
            orig = current;
            ORIG.set(node, orig);
        } else if (orig !== current && coreOf(tr(coreOf(orig))) !== coreOf(current)) {
            // 同一个节点被脚本改写过（例如 nodeValue 直接赋值）：以新值为原文。
            // 比较时两边都折叠空白：译文保留了原文首尾缩进，直接比会把自己写出的
            // 英文误判成"新原文"，切回中文时就再也还原不回来了。
            orig = current;
            ORIG.set(node, orig);
        }

        if (lang === 'zh-CN') {
            if (node.nodeValue !== orig) node.nodeValue = orig;
            return;
        }

        var parts = /^(\s*)([\s\S]*?)(\s*)$/.exec(orig);
        if (!parts) return;
        var core = coreOf(parts[2]);
        var out = tr(core);
        if (!core || out === core) return;      // 没有译文就保持原样（含后端消息）
        var target = parts[1] + out + parts[3];
        if (node.nodeValue !== target) node.nodeValue = target;
    }

    // 连续的空白（含换行缩进）折叠成一个空格再做字典匹配
    function coreOf(text) {
        return text.replace(/\s+/g, ' ').trim();
    }

    function applyAttrs(element) {
        var store = ATTR_ORIG.get(element);
        for (var i = 0; i < ATTRS.length; i++) {
            var name = ATTRS[i];
            var value = element.getAttribute(name);
            if (!value || !/\S/.test(value)) continue;

            if (!store) { store = Object.create(null); ATTR_ORIG.set(element, store); }
            var orig = store[name];
            if (orig === undefined) {
                orig = value;
                store[name] = orig;
            } else if (orig !== value && tr(orig) !== value) {
                orig = value;
                store[name] = orig;
            }

            var target = lang === 'zh-CN' ? orig : tr(orig);
            if (value !== target) element.setAttribute(name, target);
        }
    }

    function apply(root) {
        if (!root) return;
        if (root.nodeType === 3) {
            if (!skipped(root)) applyText(root);
            return;
        }
        if (root.nodeType === 1 && skipped(root)) return;

        var walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
            acceptNode: function (node) {
                if (node.nodeType === 1) {
                    var tag = node.tagName;
                    if (tag === 'SCRIPT' || tag === 'STYLE' || tag === 'TEXTAREA') return NodeFilter.FILTER_REJECT;
                    if (skipped(node)) return NodeFilter.FILTER_REJECT;
                    applyAttrs(node);
                }
                return NodeFilter.FILTER_ACCEPT;
            }
        });
        while (walker.nextNode()) {
            if (walker.currentNode.nodeType === 3) applyText(walker.currentNode);
        }
    }

    /* ================================================================ 动态节点 */

    function observe() {
        if (!window.MutationObserver) return;
        // ponytail: 每批变更只遍历新增子树；文件列表上限 500 行，整页重渲染的代价是毫秒级
        new MutationObserver(function (records) {
            if (lang === 'zh-CN') return;       // 中文默认：不需要翻译，也不做无用遍历
            for (var i = 0; i < records.length; i++) {
                var record = records[i];
                if (record.type === 'childList') {
                    for (var j = 0; j < record.addedNodes.length; j++) apply(record.addedNodes[j]);
                } else if (record.type === 'characterData') {
                    if (!skipped(record.target)) applyText(record.target);
                } else if (!skipped(record.target)) {
                    applyAttrs(record.target);
                }
            }
        }).observe(document.documentElement, {
            subtree: true, childList: true, characterData: true,
            attributes: true, attributeFilter: ATTRS
        });
    }

    /* ================================================================ 切换语言 */

    function updateButton() {
        var button = document.getElementById('langBtn');
        if (!button) return;
        button.textContent = lang === 'en-US' ? 'EN' : '中';
        button.title = lang === 'en-US' ? 'Switch to 中文' : 'Switch to English';
        button.setAttribute('aria-label', button.title);
    }

    function setLang(next) {
        lang = next === 'en-US' ? 'en-US' : 'zh-CN';
        try { localStorage.setItem(LANG_KEY, lang); } catch (e) { /* ignore */ }
        document.documentElement.lang = lang;
        if (window.HFS_I18N) window.HFS_I18N.lang = lang;
        updateButton();
        apply(document.documentElement);
    }

    function bindButton() {
        var button = document.getElementById('langBtn');
        if (!button) return;
        button.addEventListener('click', function () {
            setLang(lang === 'en-US' ? 'zh-CN' : 'en-US');
        });
    }

    function boot() {
        document.documentElement.lang = lang;
        updateButton();
        bindButton();
        if (lang !== 'zh-CN') apply(document.documentElement);
        observe();
    }

    window.HFS_I18N = {
        lang: lang,
        dict: DICT,
        t: tr,
        setLang: setLang,
        apply: apply
    };

    if (document.body) boot();
    else document.addEventListener('DOMContentLoaded', boot);
})();
