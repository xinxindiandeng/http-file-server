/* =============================================================================
   HFS 主界面逻辑
   -----------------------------------------------------------------------------
   两条硬约束：
   1) 绝不使用 innerHTML 拼数据。文件名来自磁盘，可以包含单引号、尖括号等字符，
      拼接后会变成可执行的 HTML/JS（存储型 XSS）。所有文本一律 textContent。
   2) 绝不写 style="..." 属性（CSP style-src 'self' 会拦掉）。动态尺寸走 CSSOM。
   ============================================================================= */
(function () {
    'use strict';

    var HFS = window.HFS;
    var boot = window.bootstrap;

    /* ================================================================ DOM 工具 */

    function $(selector, root) {
        return (root || document).querySelector(selector);
    }

    function $all(selector, root) {
        return Array.prototype.slice.call((root || document).querySelectorAll(selector));
    }

    /**
     * 创建元素。attrs 支持 class / text / dataset / on* 事件 / 普通属性。
     * 刻意不支持 innerHTML —— 让它没有"顺手"可用的入口。
     */
    function el(tag, attrs) {
        var node = document.createElement(tag);
        if (attrs) {
            Object.keys(attrs).forEach(function (key) {
                var value = attrs[key];
                if (value === null || value === undefined || value === false) return;
                if (key === 'class') node.className = value;
                else if (key === 'text') node.textContent = String(value);
                else if (key === 'dataset') {
                    Object.keys(value).forEach(function (k) { node.dataset[k] = value[k]; });
                } else if (key.length > 2 && key.slice(0, 2) === 'on' && typeof value === 'function') {
                    // 必须是 addEventListener：写成 setAttribute('onclick', fn) 会把函数
                    // 序列化成源码字符串，再被 CSP 的 script-src 'self' 拦掉 ——
                    // 按钮看起来正常、点了完全没反应，且控制台只报一条含混的 CSP 警告。
                    node.addEventListener(key.slice(2).toLowerCase(), value);
                } else if (value === true) node.setAttribute(key, '');
                else node.setAttribute(key, String(value));
            });
        }
        for (var i = 2; i < arguments.length; i++) appendChild(node, arguments[i]);
        return node;
    }

    function appendChild(node, child) {
        if (child === null || child === undefined || child === false) return;
        if (Array.isArray(child)) {
            child.forEach(function (c) { appendChild(node, c); });
            return;
        }
        node.appendChild(child.nodeType ? child : document.createTextNode(String(child)));
    }

    function icon(cls) {
        return el('i', { class: cls, 'aria-hidden': 'true' });
    }

    /* ================================================================ 格式化 */

    var FILE_KINDS = [
        { kind: 'image', cls: 'ft-image', ic: 'bi-file-earmark-image', ext: ['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'ico', 'avif', 'svg'] },
        { kind: 'video', cls: 'ft-video', ic: 'bi-file-earmark-play', ext: ['mp4', 'webm', 'mkv', 'mov', 'avi', 'm4v'] },
        { kind: 'audio', cls: 'ft-audio', ic: 'bi-file-earmark-music', ext: ['mp3', 'wav', 'flac', 'ogg', 'm4a', 'aac', 'opus'] },
        { kind: 'archive', cls: 'ft-archive', ic: 'bi-file-earmark-zip', ext: ['zip', 'rar', '7z', 'tar', 'gz', 'bz2', 'xz', 'iso'] },
        { kind: 'code', cls: 'ft-code', ic: 'bi-file-earmark-code', ext: ['js', 'ts', 'json', 'xml', 'yml', 'yaml', 'htm', 'html', 'css', 'cs', 'java', 'py', 'go', 'rs', 'c', 'cpp', 'h', 'sh', 'ps1', 'sql', 'toml'] },
        { kind: 'pdf', cls: 'ft-pdf', ic: 'bi-file-earmark-pdf', ext: ['pdf'] },
        { kind: 'doc', cls: 'ft-doc', ic: 'bi-file-earmark-text', ext: ['txt', 'md', 'doc', 'docx', 'xls', 'xlsx', 'ppt', 'pptx', 'rtf', 'csv', 'log', 'ini'] }
    ];

    // 这些类型后端会以 inline 方式返回，浏览器能直接渲染 → 可以"预览"
    var PREVIEWABLE = { image: 1, video: 1, audio: 1, pdf: 1, doc: 1, code: 1 };

    // SVG / HTML 默认会被后端强制成附件下载（防同域存储型 XSS），
    // 因此不给它们"新标签页打开"的入口，否则点了只会触发一次下载
    var NEVER_PREVIEW_EXT = { svg: 1, html: 1, htm: 1, xhtml: 1, js: 1, mjs: 1 };

    function extOf(name) {
        var idx = name.lastIndexOf('.');
        return idx > 0 ? name.slice(idx + 1).toLowerCase() : '';
    }

    function kindOf(name) {
        var ext = extOf(name);
        for (var i = 0; i < FILE_KINDS.length; i++) {
            if (FILE_KINDS[i].ext.indexOf(ext) >= 0) return FILE_KINDS[i];
        }
        return { kind: 'other', cls: 'ft-other', ic: 'bi-file-earmark' };
    }

    function formatSize(bytes) {
        if (bytes === null || bytes === undefined || bytes < 0) return '—';
        if (bytes === 0) return '0 B';
        var units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
        var i = 0;
        var v = bytes;
        while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
        var text = i === 0 ? String(v) : v.toFixed(v < 10 ? 1 : 0);
        return text + ' ' + units[i];
    }

    /** 剩余时间：超过一小时才显示小时位 */
    function formatDuration(seconds) {
        var total = Math.max(0, Math.round(seconds));
        var h = Math.floor(total / 3600);
        var m = Math.floor((total % 3600) / 60);
        var s = total % 60;
        var pad = function (n) { return n < 10 ? '0' + n : String(n); };
        return h > 0 ? h + ':' + pad(m) + ':' + pad(s) : m + ':' + pad(s);
    }

    /** 速度窗口：算最近 2 秒的增量，而不是"总量/总耗时" */
    var SPEED_WINDOW_MS = 2000;

    /**
     * 用滑动窗口测速。
     * "总量 / 总耗时"在链路变慢后只肯慢慢降，显示出来的数字一直比实际快，
     * 据此算出的剩余时间没有意义；窗口法 2 秒就能跟上真实速率。
     */
    function trackSpeed(item, loaded) {
        var now = Date.now();
        if (item._winAt === undefined) {
            item._winAt = now;
            item._winBytes = loaded;
            return;
        }
        // 没有新字节就保持上次的显示值：否则速度会在每个事件里被抖成 0
        if (loaded <= item._winBytes) return;

        var elapsed = now - item._winAt;
        if (elapsed < SPEED_WINDOW_MS) return;

        var instant = (loaded - item._winBytes) * 1000 / elapsed;
        item.speed = item.speed > 0 ? item.speed * 0.6 + instant * 0.4 : instant;
        item.eta = item.speed > 0 ? (item.size - loaded) / item.speed : 0;

        item._winAt = now;
        item._winBytes = loaded;
    }

    function formatDate(value) {
        if (!value) return '—';
        var d = new Date(value);
        if (isNaN(d.getTime())) return '—';
        var pad = function (n) { return n < 10 ? '0' + n : String(n); };
        return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) +
            ' ' + pad(d.getHours()) + ':' + pad(d.getMinutes());
    }

    function joinPath(base, rel) {
        var left = (!base || base === '/') ? '' : base.replace(/\/+$/, '');
        if (!rel) return left || '/';
        return left + '/' + String(rel).replace(/^\/+/, '');
    }

    function dirOfPath(path) {
        var idx = path.lastIndexOf('/');
        return idx <= 0 ? '' : path.slice(0, idx);
    }

    /* ================================================================ Toast */

    var TOAST_ICON = {
        success: 'bi-check-circle-fill',
        danger: 'bi-x-circle-fill',
        warning: 'bi-exclamation-triangle-fill',
        info: 'bi-info-circle-fill',
        secondary: 'bi-info-circle-fill'
    };

    function toast(message, kind) {
        kind = TOAST_ICON[kind] ? kind : 'secondary';
        var box = el('div', {
            class: 'toast align-items-center border-0 text-bg-' + kind,
            role: 'status', 'aria-live': 'polite', 'aria-atomic': 'true'
        }, el('div', { class: 'd-flex' },
            el('div', { class: 'toast-body d-flex align-items-start gap-2' },
                icon('bi ' + TOAST_ICON[kind]),
                el('span', { text: message })),
            el('button', {
                type: 'button', class: 'btn-close btn-close-white me-2 m-auto',
                'data-bs-dismiss': 'toast', 'aria-label': '关闭'
            })));

        $('#toastContainer').appendChild(box);

        // 同时堆太多提示会盖住上传抽屉和列表，只保留最近 3 条
        var container = $('#toastContainer');
        while (container.children.length > 3) container.firstElementChild.remove();

        var instance = boot.Toast.getOrCreateInstance(box, { delay: 4200 });
        box.addEventListener('hidden.bs.toast', function () { box.remove(); });
        instance.show();
    }

    /* ================================================================ 状态 */

    var state = {
        path: '/',
        sort: 'name',
        desc: false,
        page: 1,
        pageSize: 200,
        filter: '',
        total: 0,
        nodes: [],
        loading: false,
        error: null,
        errorTitle: null,
        search: null,          // { pattern, nodes }
        user: '',
        isAdmin: false,
        // 账号的路径规则原文，只用于界面展示"这个账号能看到哪些路径"
        rules: '',
        // 服务端下发的权限位（根目录）。精确到路径的判断由服务端逐请求负责，
        // 这里只用来决定"要不要显示入口"——不显示只是少条路，显示错了也越不过去。
        access: { read: true, write: false, del: false },
        config: {
            maxUploadBytes: 0,
            searchLimit: 100,
            adminConfigured: true,
            version: '',
            resumableThreshold: 8 * 1024 * 1024,
            uploadChunkSize: 8 * 1024 * 1024,
            // 安全事实由服务端下发：前端自己推断只会"以为安全了"
            httpsActive: false,
            defaultPassword: false,
            plaintextPassword: false,
            auditEnabled: true,
            anonymousWritable: false
        }
    };

    function parseAccess(text) {
        var parts = String(text || '').split(',');
        var access = { read: false, write: false, del: false };
        parts.forEach(function (part) {
            var key = part.trim().toLowerCase();
            if (key === 'read') access.read = true;
            if (key === 'write') access.write = true;
            if (key === 'delete') access.del = true;
            if (key === 'all' || key === 'full' || key === '*') {
                access.read = access.write = access.del = true;
            }
        });
        return access;
    }

    var uploadQueue = [];
    var uploadRunning = false;

    /* ================================================================ 主题 */

    var THEME_KEY = 'hfs_theme';

    function applyTheme(mode) {
        document.documentElement.setAttribute('data-bs-theme', mode);
        var iconNode = $('#themeIcon');
        if (iconNode) iconNode.className = mode === 'dark' ? 'bi bi-sun' : 'bi bi-moon-stars';
        try { localStorage.setItem(THEME_KEY, mode); } catch (e) { /* ignore */ }
    }

    function initTheme() {
        var stored = null;
        try { stored = localStorage.getItem(THEME_KEY); } catch (e) { stored = null; }
        if (stored === 'dark' || stored === 'light') {
            applyTheme(stored);
            return;
        }
        var prefersDark = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches;
        applyTheme(prefersDark ? 'dark' : 'light');
    }

    function toggleTheme() {
        var current = document.documentElement.getAttribute('data-bs-theme');
        applyTheme(current === 'dark' ? 'light' : 'dark');
    }

    /* ================================================================ 登录态 */

    function refreshAuthUi() {
        var authed = !!state.user;
        var writable = !!state.access.write;

        $all('.auth-only').forEach(function (node) { node.hidden = !writable; });
        // 传输监控依赖 /api/transfers（需要登录），匿名可写场景也不该出现入口
        $all('.session-only').forEach(function (node) { node.hidden = !authed; });
        // 设置面板是管理员专属：普通账号即使登录也看不到入口（服务端另有 403 兜底）
        var settingsButton = $('#settingsBtn');
        if (settingsButton) settingsButton.hidden = !state.isAdmin;

        $('#accountLabel').textContent = authed ? state.user : '登录';
        $('#accountHint').textContent = authed
            ? ('已登录：' + state.user + (writable ? '' : '（只读）'))
            : '只读浏览';
        // 不同账号的可见范围不同：把规则放在悬浮提示里，界面不额外占一行
        $('#accountHint').title = authed ? (state.rules || '') : '';
        $('#loginMenuItem').hidden = authed;
        $('#logoutMenuItem').hidden = !authed;

        var bar = $('#readonlyBar');
        if (writable) {
            bar.hidden = true;
        } else if (!state.config.adminConfigured) {
            bar.hidden = false;
            $('#readonlyText').textContent = '服务器尚未配置管理员口令，写入功能当前不可用。';
            $('#readonlyLogin').hidden = true;
        } else if (authed) {
            bar.hidden = false;
            $('#readonlyText').textContent = '当前账号对该路径只有读权限。可见路径：' +
                (state.rules || '按账号规则') + '。';
            $('#readonlyLogin').hidden = true;
        } else {
            bar.hidden = false;
            $('#readonlyText').textContent = '当前为只读浏览模式。登录后可上传、新建、重命名与删除。';
            $('#readonlyLogin').hidden = false;
        }

        renderSecurityBar();
    }

    /* ================================================================ 安全提示 */

    var SECURITY_DISMISS_KEY = 'hfs_security_dismiss';

    /**
     * 只有管理员看得到风险清单，且只在"确实有风险"时出现。
     * 判断全部来自服务端下发的事实（config），不在前端猜：
     * 猜"启用了 HTTPS"而实际没启用，比不提示更糟。
     */
    function securityWarnings() {
        var config = state.config;
        var list = [];

        if (config.defaultPassword) list.push('管理员口令仍是出厂默认的 admin，任何能访问本机的人都能登录。');
        if (config.plaintextPassword) list.push('管理员口令以明文保存在配置文件里，建议重新设置一次口令（会自动改为哈希）。');
        if (!config.httpsActive) list.push('当前是 HTTP 明文传输：同一局域网内，口令与文件内容可被嗅探。');
        if (!config.auditEnabled) list.push('审计日志已关闭：文件被删改后将无法追溯是谁做的。');
        if (config.anonymousWritable) list.push('匿名访客拥有写权限：任何能访问本机的人都能上传或删除文件。');

        return list;
    }

    function renderSecurityBar() {
        var bar = $('#securityBar');
        if (!bar) return;

        var list = state.isAdmin ? securityWarnings() : [];
        if (!list.length || dismissed()) {
            bar.hidden = true;
            return;
        }

        var box = $('#securityList');
        box.textContent = '';
        list.forEach(function (text) { box.appendChild(el('li', { text: text })); });
        bar.hidden = false;
    }

    function dismissed() {
        try { return sessionStorage.getItem(SECURITY_DISMISS_KEY) === '1'; } catch (e) { return false; }
    }

    function openLogin() {
        $('#loginError').hidden = true;
        $('#loginForm').reset();
        boot.Modal.getOrCreateInstance($('#loginModal')).show();
        window.setTimeout(function () { $('#loginUser').focus(); }, 220);
    }

    function requireAuth() {
        if (state.access.write) return true;
        if (state.user) {
            toast('当前账号对该路径没有写权限', 'warning');
        } else {
            toast('请先登录', 'warning');
            openLogin();
        }
        return false;
    }

    async function submitLogin(event) {
        event.preventDefault();
        var username = $('#loginUser').value.trim();
        var password = $('#loginPass').value;
        if (!username || !password) return;

        var button = $('#loginSubmit');
        button.disabled = true;
        $('#loginError').hidden = true;
        try {
            var result = await HFS.login(username, password);
            HFS.setSession(result.token, result.username);
            state.user = result.username || username;
            state.isAdmin = !!result.isAdmin;
            state.rules = result.rules || '';
            state.access = parseAccess(result.access);
            // 安全事实（默认口令 / 匿名可写 / 明文口令）只随管理员令牌下发：
            // 匿名时读到的是 false，登录后必须重新拉一次配置，警告条才会出现
            await loadConfig();
            refreshAuthUi();
            boot.Modal.getOrCreateInstance($('#loginModal')).hide();
            toast(state.access.write ? '登录成功，已获得写权限' : '登录成功（该账号为只读权限）', 'success');
            load();
        } catch (err) {
            var box = $('#loginError');
            box.textContent = err.message || '登录失败';
            box.hidden = false;
        } finally {
            button.disabled = false;
        }
    }

    async function tryRestoreSession() {
        if (!HFS.getToken()) {
            state.user = '';
            state.access = parseAccess('read');
            refreshAuthUi();
            return;
        }
        try {
            var me = await HFS.me();
            state.user = (me && me.username) || HFS.getUsername() || 'admin';
            state.isAdmin = !!(me && me.isAdmin);
            state.rules = (me && me.rules) || '';
            state.access = parseAccess(me && me.access);
            // 恢复管理员会话后同样要刷新配置，否则刷新页面后安全警告条会消失
            await loadConfig();
        } catch (err) {
            if (err && err.status === 0) {
                // 服务不可达 ≠ 令牌失效，贸然清掉会让用户重连后被迫重登
                state.user = '';
            } else {
                HFS.clearSession();
                state.user = '';
            }
            state.access = parseAccess('read');
        }
        refreshAuthUi();
    }

    function logout() {
        HFS.clearSession();
        state.user = '';
        state.isAdmin = false;
        state.rules = '';
        state.access = parseAccess('read');
        refreshAuthUi();
        toast('已退出登录', 'secondary');
        loadConfig();
        load();
    }

    /* ================================================================ 渲染：面包屑 */

    function renderBreadcrumb() {
        var list = $('#breadcrumb');
        list.textContent = '';

        list.appendChild(el('li', { class: 'breadcrumb-item' + (state.path === '/' ? ' active' : '') },
            el('a', { href: buildUrl('/'), title: '根目录' },
                icon('bi bi-house-door-fill'),
                el('span', { class: 'd-none d-sm-inline ms-1', text: '根目录' }))));

        if (state.path === '/' || !state.path) return;

        var segments = state.path.split('/').filter(Boolean);
        var accumulated = '';
        segments.forEach(function (segment, index) {
            accumulated += '/' + segment;
            var isLast = index === segments.length - 1;
            var item = el('li', { class: 'breadcrumb-item' + (isLast ? ' active' : '') });

            if (isLast) {
                item.setAttribute('aria-current', 'page');
                item.appendChild(document.createTextNode(segment));
            } else {
                item.appendChild(el('a', { href: buildUrl(accumulated), text: segment, title: segment }));
            }
            list.appendChild(item);
        });
    }

    /* ================================================================ 渲染：列表 */

    function placeholder(iconClass, title, detail, spinning) {
        return el('tr', { class: 'hfs-row' },
            el('td', { colspan: '4' },
                el('div', { class: 'hfs-placeholder' },
                    spinning
                        ? el('div', { class: 'spinner-border text-primary', role: 'status', 'aria-label': title })
                        : icon('bi ' + iconClass),
                    el('div', { class: 'fw-semibold', text: title }),
                    detail ? el('div', { class: 'small', text: detail }) : null)));
    }

    var previewWired = false;
    var textPreview = null;
    var previewKeyHandler = null;

    // 可以在页内按纯文本预览的扩展名（doc 类里剔除 docx/xlsx 等二进制格式）
    var TEXT_PREVIEW_EXT = [
        'txt', 'md', 'markdown', 'log', 'ini', 'conf', 'config', 'properties', 'env', 'csv',
        'json', 'jsonc', 'js', 'mjs', 'cjs', 'ts', 'jsx', 'tsx', 'xml', 'yml', 'yaml',
        'html', 'htm', 'css', 'scss', 'less', 'cs', 'java', 'py', 'go', 'rs',
        'c', 'h', 'cpp', 'hpp', 'sh', 'bash', 'ps1', 'bat', 'cmd', 'sql', 'toml'
    ];

    function isTextFile(name) {
        var dot = name.lastIndexOf('.');
        return dot > 0 && TEXT_PREVIEW_EXT.indexOf(name.slice(dot + 1).toLowerCase()) >= 0;
    }

    /**
     * 猜文本编码。先看 BOM（Windows 上的 UTF-16 文本很常见），
     * 没有 BOM 就用严格 UTF-8 解码试一遍：成功即 UTF-8，失败按 GB18030 处理。
     * ponytail: 无 BOM 的猜测有极限——UTF-8 文本里混入单个坏字节也会被判成 GB18030；
     * 猜错只是显示乱码，下载不受影响。要彻底解决得让服务端返回 charset。
     */
    function detectEncoding(buffer) {
        var bytes = new Uint8Array(buffer);
        if (bytes.length >= 3 && bytes[0] === 0xEF && bytes[1] === 0xBB && bytes[2] === 0xBF) return 'utf-8';
        if (bytes.length >= 2 && bytes[0] === 0xFF && bytes[1] === 0xFE) return 'utf-16le';
        if (bytes.length >= 2 && bytes[0] === 0xFE && bytes[1] === 0xFF) return 'utf-16be';

        try {
            // stream 模式会把块尾不完整的序列先缓起来，因此不会被"半个汉字"误判成非 UTF-8
            new TextDecoder('utf-8', { fatal: true }).decode(buffer, { stream: true });
            return 'utf-8';
        } catch (e) {
            return 'gb18030';
        }
    }

    function ensurePreviewWired() {
        if (previewWired) return;

        // 关闭时清空节点：视频/音频停止播放，文本预览的进行中请求也一并取消
        $('#previewModal').addEventListener('hidden.bs.modal', function () {
            if (textPreview && textPreview.controller) textPreview.controller.abort();
            if (previewKeyHandler) {
                document.removeEventListener('keydown', previewKeyHandler);
                previewKeyHandler = null;
            }
            textPreview = null;
            $('#previewBody').textContent = '';
        });

        previewWired = true;
    }

    /**
     * 文本/代码预览：按 Range 分块拉取 + 只渲染视口内的行。
     * 大日志/压缩 JSON 不能整文件塞进 DOM——那会让弹窗直接卡死，
     * 所以首屏只读 256KB，滚动到底再续读，总量封顶 24MB，其余提示下载。
     */
    function openTextPreview(node) {
        ensurePreviewWired();

        if (textPreview && textPreview.controller) textPreview.controller.abort();

        // 旧的 Ctrl+F 监听指向已丢弃的搜索框，先摘掉再挂新的
        if (previewKeyHandler) {
            document.removeEventListener('keydown', previewKeyHandler);
            previewKeyHandler = null;
        }

        var body = $('#previewBody');
        body.textContent = '';

        var scroll = el('div', { class: 'hfs-text-scroll', tabindex: '0' });
        var spacer = el('div', { class: 'hfs-text-spacer' });
        var windowEl = el('div', { class: 'hfs-text-window' });
        spacer.appendChild(windowEl);
        scroll.appendChild(spacer);

        // 虚拟滚动只渲染视口附近的行，浏览器自带 Ctrl+F 找不到未渲染的内容，
        // 所以自己提供一条搜索框：在已加载的行里找，并滚到命中行。
        var searchInput = el('input', {
            class: 'hfs-text-search-input',
            type: 'search',
            placeholder: '搜索（Enter 下一个 / Shift+Enter 上一个）',
            spellcheck: 'false'
        });
        var searchInfo = el('span', { class: 'hfs-text-search-info' });
        var searchPrev = el('button', { class: 'hfs-text-search-btn', type: 'button', title: '上一个', text: '↑' });
        var searchNext = el('button', { class: 'hfs-text-search-btn', type: 'button', title: '下一个', text: '↓' });
        var searchBar = el('div', { class: 'hfs-text-search', hidden: 'hidden' },
            searchInput, searchInfo, searchPrev, searchNext);

        var status = el('div', { class: 'hfs-text-status' });
        var view = el('div', { class: 'hfs-text-preview' }, searchBar, scroll, status);
        body.appendChild(view);

        var url = HFS.downloadUrl(node.virtualPath);
        $('#previewTitle').textContent = node.name;
        $('#previewDownload').href = url;

        var CHUNK = 256 * 1024;
        // 24MB 覆盖绝大多数日志；再大就只预览前段，避免浏览器内存被一个弹窗吃掉
        var LIMIT = 24 * 1024 * 1024;
        var LINE_HEIGHT = 20;
        var MAX_LINE_CHARS = 4000;
        var MAX_MATCHES = 5000;

        var controller = new AbortController();

        var state = textPreview = {
            controller: controller,
            lines: [],
            carry: '',
            loaded: 0,
            total: node.size > 0 ? node.size : 0,
            loading: false,
            eof: false,
            truncated: false,
            start: -1,
            end: -1,
            decoder: null,
            encoding: '',
            lnDigits: 0,
            query: '',
            matches: [],
            matchIndex: -1,
            scanned: 0,
            truncatedBody: false
        };

        function updateStatus(message) {
            if (message) {
                status.textContent = message;
                return;
            }

            var parts = [];
            if (state.total > 0) parts.push(formatSize(state.loaded) + ' / ' + formatSize(state.total));
            else parts.push(formatSize(state.loaded));
            parts.push(state.lines.length + ' 行');
            if (state.encoding && state.encoding !== 'utf-8') parts.push('编码 ' + state.encoding.toUpperCase());

            if (state.loading) parts.push('加载中…');
            else if (state.truncatedBody) parts.push('响应提前结束（HTTP ' + state.lastStatus
                + (state.lastRange ? ' ' + state.lastRange : '') + '，收到 '
                + state.loaded + ' / ' + state.total + ' 字节）；完整内容请下载');
            else if (state.truncated) parts.push('超过 ' + formatSize(LIMIT) + '，仅预览前段；完整内容请下载');
            else if (state.eof) parts.push('已全部加载');
            else parts.push('滚动到底部继续加载');

            status.textContent = parts.join(' · ');
        }

        /** 可预览内容的上限：小于 24MB 的文件就是文件本身，超出则只看前 24MB */
        function searchLimit() {
            return Math.min(LIMIT, state.total > 0 ? state.total : LIMIT);
        }

        function updateSearchInfo() {
            if (!state.query) {
                searchInfo.textContent = '';
                return;
            }

            if (state.matches.length) {
                searchInfo.textContent = (state.matchIndex + 1) + ' / ' + state.matches.length;
                return;
            }

            searchInfo.textContent = state.eof || state.loaded >= searchLimit()
                ? '前 ' + formatSize(searchLimit()) + ' 内无匹配'
                : '搜索中…';
        }

        /** 把一行文本按命中词拼成多段，命中部分用 <mark> */
        function appendHighlighted(parent, text, line) {
            var needle = state.query;
            if (!needle) {
                parent.textContent = text;
                return;
            }

            var lower = text.toLowerCase();
            var query = needle.toLowerCase();
            var from = 0;
            var at;

            while ((at = lower.indexOf(query, from)) >= 0) {
                if (at > from) parent.appendChild(document.createTextNode(text.slice(from, at)));
                parent.appendChild(el('mark', {
                    class: state.matches[state.matchIndex] === line
                        ? 'hfs-text-hit hfs-text-hit-current'
                        : 'hfs-text-hit',
                    text: text.slice(at, at + query.length)
                }));
                from = at + query.length;
            }

            if (from < text.length) parent.appendChild(document.createTextNode(text.slice(from)));
        }

        function render(force) {
            var total = state.lines.length;
            spacer.style.height = (total * LINE_HEIGHT) + 'px';

            // 行号列按已加载行数的位数撑开，避免超过 5 位后数字被截断
            var digits = Math.max(3, String(total).length);
            if (digits !== state.lnDigits) {
                state.lnDigits = digits;
                view.style.setProperty('--ln', digits + 'ch');
            }

            var viewport = scroll.clientHeight || 400;
            var first = Math.max(0, Math.floor(scroll.scrollTop / LINE_HEIGHT) - 20);
            var last = Math.min(total, first + Math.ceil(viewport / LINE_HEIGHT) + 40);
            if (!force && first === state.start && last === state.end) return;

            state.start = first;
            state.end = last;
            windowEl.style.top = (first * LINE_HEIGHT) + 'px';
            windowEl.textContent = '';

            var frag = document.createDocumentFragment();
            for (var i = first; i < last; i++) {
                var text = state.lines[i];
                if (text.length > MAX_LINE_CHARS) text = text.slice(0, MAX_LINE_CHARS) + ' …';

                var code = el('span', { class: 'hfs-text-code' });
                appendHighlighted(code, text, i);

                frag.appendChild(el('div', { class: 'hfs-text-line' },
                    el('span', { class: 'hfs-text-ln', text: String(i + 1) }),
                    code));
            }

            windowEl.appendChild(frag);
        }

        function appendText(text) {
            if (!text) return;
            if (state.lines.length === 0 && state.carry === '') text = text.replace(/^\uFEFF/, '');

            var parts = (state.carry + text).split('\n');
            state.carry = parts.pop();

            for (var i = 0; i < parts.length; i++) {
                var line = parts[i];
                if (line.charCodeAt(line.length - 1) === 13) line = line.slice(0, -1);
                state.lines.push(line);
            }
        }

        async function loadMore() {
            if (state.loading || state.eof) return;

            var limit = Math.min(LIMIT, state.total > 0 ? state.total : LIMIT);
            if (state.loaded >= limit) {
                state.eof = true;
                state.truncated = state.total > LIMIT || state.total === 0;
                updateStatus();
                return;
            }

            var start = state.loaded;
            var end = Math.min(start + CHUNK, limit) - 1;

            state.loading = true;
            updateStatus();

            var needMore = false;

            try {
                var res = await fetch(url, {
                    headers: { Range: 'bytes=' + start + '-' + end },
                    signal: controller.signal
                });

                // 416 = 已经读过文件尾（服务端大小与列表不一致时会出现）
                if (res.status === 416) {
                    state.eof = true;
                    state.loading = false;
                    updateStatus();
                    return;
                }

                if (!res.ok && res.status !== 206) throw new Error('HTTP ' + res.status);

                state.lastStatus = res.status;
                state.lastRange = res.headers.get('content-range') || '';

                var buffer = await res.arrayBuffer();
                var requested = end - start + 1;

                // 编码在拿到第一块之后才定得下来（BOM 和 UTF-8 合法性都要看字节）
                if (!state.decoder) {
                    state.encoding = detectEncoding(buffer);
                    state.decoder = new TextDecoder(state.encoding);
                }

                appendText(state.decoder.decode(buffer, { stream: true }));
                state.loaded += buffer.byteLength;

                // 服务端忽略 Range 直接返回了 200：这一份就是全量，别再续读
                if (res.status === 200) {
                    state.eof = true;
                    state.truncated = state.total > LIMIT;
                } else if (state.total > 0 && state.loaded >= state.total) {
                    state.eof = true;
                    state.truncated = state.total > LIMIT;
                } else if (buffer.byteLength < requested) {
                    // 提前收尾但还没到声明大小：先按断点续读；再要不到新字节才判定截断
                    if (buffer.byteLength === 0) {
                        state.eof = true;
                        state.truncatedBody = state.total > 0 && state.loaded < state.total;
                    } else {
                        needMore = true;
                    }
                }
            } catch (e) {
                if (e.name === 'AbortError') return;
                state.loading = false;

                // 已经有内容就先留在屏幕上：断在续读上比"整页变错误"体验好得多
                if (state.lines.length) {
                    state.eof = true;
                    state.truncatedBody = true;
                    render();
                    updateStatus();
                    return;
                }

                updateStatus('加载失败：' + e.message + '，可点右上角下载查看');
                return;
            }

            state.loading = false;

            if (state.eof) {
                if (state.decoder) appendText(state.decoder.decode());
                if (state.carry) {
                    state.lines.push(state.carry);
                    state.carry = '';
                }
            }

            render();
            updateStatus();

            // 搜索时把新到的行补扫一遍；没命中就继续往后读，直到命中或没有更多可预览内容
            if (state.query) {
                scanMore();
                updateSearchInfo();
                if (state.matches.length) {
                    if (state.matchIndex < 0) gotoMatch(0);
                } else if (!state.eof && state.loaded < searchLimit()) {
                    loadMore();
                    return;
                }
            }

            // 首屏没填满、或上一块被提前收尾就继续拉，避免用户面对半屏空白还要主动滚动
            if (!state.eof && (needMore || scroll.scrollHeight <= scroll.clientHeight + LINE_HEIGHT)) loadMore();
        }

        /** 只扫新到的行：问答式的全量重扫在 40 万行上会明显卡顿 */
        function scanMore() {
            if (!state.query) return;

            var needle = state.query.toLowerCase();
            for (var i = state.scanned; i < state.lines.length && state.matches.length < MAX_MATCHES; i++) {
                if (state.lines[i].toLowerCase().indexOf(needle) >= 0) state.matches.push(i);
            }

            state.scanned = state.lines.length;
        }

        /** 开始/更新搜索：查询词变了才清空旧结果，接着往后扫，必要时自动续读文件 */
        function search() {
            var query = searchInput.value.trim();
            if (query !== state.query) {
                state.query = query;
                state.matches = [];
                state.matchIndex = -1;
                state.scanned = 0;
            }

            scanMore();
            render(true);
            updateSearchInfo();

            if (!state.query) return;

            if (state.matches.length) {
                if (state.matchIndex < 0) gotoMatch(0);
            } else if (!state.eof && state.loaded < searchLimit()) {
                loadMore();
            }
        }

        function gotoMatch(index) {
            if (!state.matches.length) return;

            state.matchIndex = (index % state.matches.length + state.matches.length) % state.matches.length;
            var line = state.matches[state.matchIndex];

            scroll.scrollTop = Math.max(0, line * LINE_HEIGHT - scroll.clientHeight / 2);
            render(true);

            // 一行几千像素的日志横向也能滚出视口：只跳纵向的话，计数变了、
            // 命中词却还在右边看不见，看起来就像"搜到了但没高亮"。
            var lineEl = line >= state.start && line < state.end
                ? windowEl.children[line - state.start] : null;
            var mark = lineEl ? lineEl.querySelector('mark') : null;
            if (mark) {
                var mr = mark.getBoundingClientRect();
                var sr = scroll.getBoundingClientRect();
                // 只有命中真的在可视宽度之外才横向挪：短行搜索不该每次都莫名右移一截
                if (mr.left < sr.left || mr.right > sr.right) {
                    scroll.scrollLeft += mr.left - sr.left - (scroll.clientWidth - mr.width) / 2;
                }
            }

            updateSearchInfo();
        }

        var queued = false;
        scroll.addEventListener('scroll', function () {
            if (!queued) {
                queued = true;
                requestAnimationFrame(function () {
                    queued = false;
                    render();
                });
            }

            if (!state.eof && scroll.scrollTop + scroll.clientHeight > scroll.scrollHeight - 300) loadMore();
        }, { passive: true });

        // 搜索框：输入防抖，Enter/Shift+Enter 跳命中，Esc 关掉搜索恢复全亮
        var searchTimer = null;
        searchInput.addEventListener('input', function () {
            clearTimeout(searchTimer);
            searchTimer = setTimeout(search, 180);
        });

        searchInput.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                e.preventDefault();
                if (state.matches.length) gotoMatch(state.matchIndex + (e.shiftKey ? -1 : 1));
                else search();
            } else if (e.key === 'Escape') {
                e.preventDefault();
                searchBar.hidden = true;
                searchInput.value = '';
                search();
            }
        });

        searchPrev.addEventListener('click', function () { gotoMatch(state.matchIndex - 1); });
        searchNext.addEventListener('click', function () { gotoMatch(state.matchIndex + 1); });

        previewKeyHandler = function (e) {
            if ((e.ctrlKey || e.metaKey) && (e.key === 'f' || e.key === 'F')) {
                e.preventDefault();
                searchBar.hidden = false;
                searchInput.focus();
                searchInput.select();
            }
        };
        document.addEventListener('keydown', previewKeyHandler);

        loadMore();
        boot.Modal.getOrCreateInstance($('#previewModal')).show();

        // 弹窗动画结束后再量一次可视高度：show 之前 clientHeight 是 0
        setTimeout(render, 180);
    }

    /**
     * 页内预览：图片/音视频/PDF 直接渲染，文本类走分块懒加载，其余回退到新标签页。
     * 仍然用下载地址（服务端已按类型决定 inline/attachment），不在前端重复判断 MIME。
     */
    function openPreview(node) {
        // 换目标时先停掉上一份文本预览的在途请求，避免白耗连接
        if (textPreview && textPreview.controller) textPreview.controller.abort();

        if (isTextFile(node.name)) {
            openTextPreview(node);
            return;
        }

        var kind = kindOf(node.name).kind;
        if (kind !== 'image' && kind !== 'video' && kind !== 'audio' && kind !== 'pdf') {
            window.open(HFS.downloadUrl(node.virtualPath), '_blank', 'noopener');
            return;
        }

        ensurePreviewWired();

        var url = HFS.downloadUrl(node.virtualPath);
        var body = $('#previewBody');
        body.textContent = '';

        var media;
        if (kind === 'image') {
            media = el('img', { src: url, alt: node.name, class: 'hfs-preview-media' });
        } else if (kind === 'video') {
            media = el('video', {
                src: url, controls: '', autoplay: '', playsinline: '', class: 'hfs-preview-media'
            });
        } else if (kind === 'audio') {
            media = el('audio', { src: url, controls: '', autoplay: '', class: 'w-100' });
        } else {
            media = el('iframe', { src: url, class: 'hfs-preview-frame', title: node.name });
        }

        body.appendChild(media);
        $('#previewTitle').textContent = node.name;
        $('#previewDownload').href = url;
        boot.Modal.getOrCreateInstance($('#previewModal')).show();
    }

    /* ================================================================ 传输监控 */

    var TRANSFER_POLL_MS = 2000;
    var transferTimer = null;

    function transferKindBadge(kind) {
        var upload = kind === 'upload';
        return el('span', {
            class: 'badge text-bg-' + (upload ? 'primary' : 'secondary'),
            text: upload ? '上传' : '下载'
        });
    }

    /** 进度条 + 已传/总量。大小未知（0）时只显示已传字节，不画条。 */
    function transferProgress(entry) {
        var sent = Math.max(0, entry.sent || 0);
        var size = Math.max(0, entry.size || 0);
        var wrap = el('div', { class: 'small text-body-secondary', text: size > 0
            ? formatSize(sent) + ' / ' + formatSize(size)
            : formatSize(sent) });

        if (size > 0) {
            var pct = Math.max(0, Math.min(100, sent * 100 / size));
            var fill = el('div', { class: 'progress-bar' });
            var bar = el('div', {
                class: 'progress mb-1',
                role: 'progressbar',
                'aria-valuenow': Math.round(pct),
                'aria-valuemin': '0',
                'aria-valuemax': '100',
                'aria-label': Math.round(pct) + '%'
            }, fill);
            // CSP 拦的是内联 style 属性，CSSOM 赋值不受影响
            fill.style.width = pct.toFixed(1) + '%';
            wrap.insertBefore(bar, wrap.firstChild);
        }
        return wrap;
    }

    function transferCancel(entry) {
        HFS.cancelTransfer(entry.id).then(function () {
            toast('已取消下载', 'info');
            loadTransfers();
        }).catch(function (err) {
            toast(err && err.message ? err.message : '取消失败', 'danger');
        });
    }

    function transferPathCell(entry) {
        var path = el('span', { class: 'd-inline-block text-truncate hfs-transfer-path', text: entry.path || '—' });
        path.title = entry.path || '';
        return el('td', { class: 'small' }, path);
    }

    function transferActiveRow(entry) {
        // 上传没有取消接口：分片请求一断，服务端会话仍保留，下一次会原地续传，
        // 在这里给个假的"取消"只会让用户以为文件被放弃了。
        var action = entry.kind === 'upload'
            ? el('span', { class: 'small text-body-secondary', text: '—' })
            : el('button', {
                type: 'button', class: 'btn btn-sm btn-outline-danger py-0 px-1',
                title: '取消该下载', 'aria-label': '取消下载 ' + (entry.path || ''),
                onclick: function () { transferCancel(entry); }
            }, icon('bi bi-x-lg'));

        return el('tr', null,
            el('td', null, transferKindBadge(entry.kind)),
            el('td', { class: 'small', text: entry.user || '—' }),
            transferPathCell(entry),
            el('td', null, transferProgress(entry)),
            el('td', { class: 'small text-end text-nowrap', text: formatSize(entry.bytesPerSecond || 0) + '/s' }),
            el('td', { class: 'text-end' }, action));
    }

    function transferQueuedRow(item, kind) {
        return el('tr', null,
            el('td', null, transferKindBadge(kind)),
            el('td', { class: 'small', text: item.user || '—' }),
            transferPathCell(item),
            el('td', { class: 'small text-end text-nowrap', text: formatSize(item.size || 0) }),
            el('td', { class: 'small text-end text-nowrap', text: formatDuration((item.waitedMs || 0) / 1000) }));
    }

    function transferEmptyRow(tbody, columns, text) {
        tbody.appendChild(el('tr', null,
            el('td', {
                colspan: String(columns),
                class: 'text-center small text-body-secondary py-3',
                text: text
            })));
    }

    function renderTransfers(downloads, uploads) {
        downloads = downloads || {};
        uploads = uploads || {};

        var active = (downloads.active || []).concat(uploads.active || []);
        var queued = (downloads.waiting || []).map(function (q) { return { item: q, kind: 'download' }; })
            .concat((uploads.waiting || []).map(function (q) { return { item: q, kind: 'upload' }; }));

        var activeBody = $('#transferActive');
        activeBody.textContent = '';
        if (active.length === 0) transferEmptyRow(activeBody, 6, '暂无进行中的传输');
        active.forEach(function (entry) { activeBody.appendChild(transferActiveRow(entry)); });

        var queuedBody = $('#transferQueued');
        queuedBody.textContent = '';
        if (queued.length === 0) transferEmptyRow(queuedBody, 5, '没有排队中的请求');
        queued.forEach(function (q) { queuedBody.appendChild(transferQueuedRow(q.item, q.kind)); });

        var speed = (downloads.totalBytesPerSecond || 0) + (uploads.totalBytesPerSecond || 0);
        $('#transferSummary').textContent =
            '下载 ' + (downloads.activeCount || 0) + ' · 上传 ' + (uploads.activeCount || 0) +
            ' · 排队 ' + ((downloads.queuedCount || 0) + (uploads.queuedCount || 0)) +
            ' · 合计 ' + formatSize(speed) + '/s';
    }

    function loadTransfers() {
        return Promise.all([HFS.getTransfers(), HFS.getUploads()]).then(function (result) {
            renderTransfers(result[0], result[1]);
        }).catch(function (err) {
            // 登录态失效时轮询没有意义，停掉即可；其余错误写进标题栏，不刷 toast
            if (err && err.status === 401) { stopTransfers(); return; }
            $('#transferSummary').textContent = '读取失败：' + (err && err.message ? err.message : '未知错误');
        });
    }

    function startTransfers() {
        stopTransfers();
        loadTransfers();
        transferTimer = window.setInterval(loadTransfers, TRANSFER_POLL_MS);
    }

    function stopTransfers() {
        if (transferTimer) { window.clearInterval(transferTimer); transferTimer = null; }
    }

    function buildRow(node) {
        var isFolder = !!node.isFolder;
        var meta = node.isMount
            ? { cls: 'ft-mount', ic: 'bi-hdd-network-fill' }
            : isFolder
                ? { cls: 'ft-folder', ic: 'bi-folder-fill' }
                : kindOf(node.name);

        var nameLink = el('a', {
            href: isFolder ? buildUrl(node.virtualPath) : HFS.downloadUrl(node.virtualPath),
            text: node.name,
            title: node.description ? node.name + '\n' + node.description : node.name
        });

        if (isFolder) {
            // 保留 href 让中键/新标签页仍然可用，同时拦截左键走 SPA 导航
            nameLink.addEventListener('click', function (event) {
                if (event.ctrlKey || event.metaKey || event.shiftKey || event.button !== 0) return;
                event.preventDefault();
                navigateTo(node.virtualPath);
            });
        }

        var nameCell = el('div', { class: 'hfs-name' },
            icon('bi ' + meta.ic + ' hfs-name-icon ' + meta.cls),
            el('span', { class: 'hfs-name-text' }, nameLink),
            // 挂载点与本地文件夹图标不同，但图标在小屏上不显眼，补一个文字标记
            node.isMount
                ? el('span', { class: 'badge rounded-pill text-bg-secondary hfs-mount-tag', text: '挂载' })
                : null,
            // descript.ion 的注释：作为次要信息跟在名字后面，不占一列
            node.description
                ? el('span', { class: 'hfs-name-desc', text: node.description, title: node.description })
                : null);

        var actions = el('div', { class: 'hfs-actions' });

        if (!isFolder) {
            actions.appendChild(el('a', {
                class: 'btn btn-sm', href: HFS.downloadUrl(node.virtualPath),
                title: '下载', 'aria-label': '下载 ' + node.name
            }, icon('bi bi-download')));

            // 文本类预览走 fetch + textContent 渲染，不依赖后端 inline，
            // 因此 js/html 这类被强制附件的类型也可以安全地页内查看
            if (isTextFile(node.name)
                || (PREVIEWABLE[meta.kind] && !NEVER_PREVIEW_EXT[extOf(node.name)])) {
                actions.appendChild(el('button', {
                    class: 'btn btn-sm', type: 'button', title: '预览',
                    'aria-label': '预览 ' + node.name,
                    onclick: function (event) { event.stopPropagation(); openPreview(node); }
                }, icon('bi bi-eye')));
            }
        } else {
            actions.appendChild(el('a', {
                class: 'btn btn-sm', href: HFS.zipUrl(node.virtualPath),
                title: '打包下载 (ZIP)', 'aria-label': '打包下载 ' + node.name
            }, icon('bi bi-file-earmark-zip')));
        }

        if (state.access.write) {
            actions.appendChild(el('button', {
                class: 'btn btn-sm', type: 'button', title: '重命名', 'aria-label': '重命名 ' + node.name,
                onclick: function (event) { event.stopPropagation(); promptRename(node); }
            }, icon('bi bi-pencil')));

            actions.appendChild(el('button', {
                class: 'btn btn-sm', type: 'button', title: '移动到…', 'aria-label': '移动 ' + node.name,
                onclick: function (event) { event.stopPropagation(); promptMove(node); }
            }, icon('bi bi-arrows-move')));
        }

        if (state.access.del) {
            actions.appendChild(el('button', {
                class: 'btn btn-sm hfs-danger', type: 'button', title: '删除', 'aria-label': '删除 ' + node.name,
                onclick: function (event) { event.stopPropagation(); confirmDelete(node); }
            }, icon('bi bi-trash3')));
        }

        var row = el('tr', { class: 'hfs-row' + (isFolder ? ' is-folder' : '') },
            el('td', { class: 'hfs-col-name' }, nameCell),
            el('td', { class: 'hfs-col-size text-end' },
                el('span', { class: 'hfs-size', text: isFolder ? '—' : formatSize(node.size) })),
            el('td', { class: 'hfs-col-date' },
                el('span', { class: 'hfs-date', text: formatDate(node.modified) })),
            el('td', { class: 'hfs-col-actions' }, actions));

        if (isFolder) {
            row.addEventListener('click', function (event) {
                if (event.target.closest('button, a')) return;
                navigateTo(node.virtualPath);
            });
        }

        return row;
    }

    function currentNodes() {
        if (!state.search) return state.nodes;

        // 搜索结果在后端是扁平列表，排序与筛选在本地做（条数被上限约束，代价可忽略）
        var nodes = state.search.nodes;
        if (state.filter) {
            var needle = state.filter.toLowerCase();
            nodes = nodes.filter(function (n) { return n.name.toLowerCase().indexOf(needle) >= 0; });
        } else {
            nodes = nodes.slice();
        }
        var direction = state.desc ? -1 : 1;
        nodes.sort(function (a, b) {
            if (a.isFolder !== b.isFolder) return a.isFolder ? -1 : 1;
            if (state.sort === 'size') return (a.size - b.size) * direction;
            if (state.sort === 'modified') {
                return ((new Date(a.modified || 0)) - (new Date(b.modified || 0))) * direction;
            }
            return a.name.localeCompare(b.name, 'zh-CN') * direction;
        });
        return nodes;
    }

    function renderList() {
        var tbody = $('#fileListBody');
        tbody.textContent = '';

        if (state.loading) {
            tbody.appendChild(placeholder('', '正在加载…', '', true));
            $('#listFooter').hidden = true;
            renderFolderStats(null);
            return;
        }

        if (state.error) {
            tbody.appendChild(placeholder('bi-exclamation-triangle-fill',
                state.errorTitle || '加载失败', state.error, false));
            $('#listFooter').hidden = true;
            renderFolderStats(null);
            return;
        }

        var nodes = currentNodes();
        renderFolderStats(nodes);

        if (!nodes.length) {
            if (state.search) {
                tbody.appendChild(placeholder('bi-search', '没有匹配的文件', '换个关键词再试试', false));
            } else if (state.filter) {
                tbody.appendChild(placeholder('bi-funnel', '当前目录没有匹配项', '清空筛选可查看全部内容', false));
            } else {
                tbody.appendChild(placeholder('bi-inbox', '这个目录是空的', state.user ? '拖拽文件到这里即可上传' : '', false));
            }
            renderPager();
            return;
        }

        var fragment = document.createDocumentFragment();
        nodes.forEach(function (node) { fragment.appendChild(buildRow(node)); });
        tbody.appendChild(fragment);

        renderPager();
    }

    /** 目录统计：HFS 顶部那句 "N 个文件夹 · M 个文件 · 合计大小" */
    function renderFolderStats(nodes) {
        var target = $('#folderStats');
        if (!target) return;
        if (!nodes) { target.textContent = ''; return; }

        var files = 0, folders = 0, size = 0;
        nodes.forEach(function (node) {
            if (node.isFolder) folders++;
            else { files++; size += node.size || 0; }
        });

        var parts = [];
        if (folders) parts.push(folders + ' 个文件夹');
        if (files) parts.push(files + ' 个文件');
        if (size) parts.push(formatSize(size));
        target.textContent = parts.join(' · ');
    }

    function renderPager() {
        var footer = $('#listFooter');
        var pager = $('#pager');
        var info = $('#pageInfo');
        pager.textContent = '';

        if (state.search) {
            // 搜索结果不分页：条数上限由服务端限制
            footer.hidden = true;
            return;
        }

        footer.hidden = false;
        var totalPages = Math.max(1, Math.ceil(state.total / state.pageSize));
        info.textContent = '共 ' + state.total + ' 项 · 第 ' + state.page + ' / ' + totalPages + ' 页';

        function pageItem(label, disabled, active, onClick, ariaLabel) {
            var li = el('li', { class: 'page-item' + (disabled ? ' disabled' : '') + (active ? ' active' : '') });
            if (disabled || active) {
                li.appendChild(el('span', { class: 'page-link', text: label, 'aria-label': ariaLabel || label }));
            } else {
                li.appendChild(el('button', {
                    class: 'page-link', type: 'button', text: label,
                    'aria-label': ariaLabel || label, onclick: onClick
                }));
            }
            if (active) li.firstChild.setAttribute('aria-current', 'page');
            return li;
        }

        pager.appendChild(pageItem('«', state.page <= 1, false, function () { goToPage(state.page - 1); }, '上一页'));

        var windowSize = 5;
        var start = Math.max(1, state.page - Math.floor(windowSize / 2));
        var end = Math.min(totalPages, start + windowSize - 1);
        start = Math.max(1, end - windowSize + 1);

        if (start > 1) {
            pager.appendChild(pageItem('1', false, state.page === 1, function () { goToPage(1); }, '第 1 页'));
            if (start > 2) pager.appendChild(el('li', { class: 'page-item disabled' },
                el('span', { class: 'page-link', text: '…' })));
        }

        for (var page = start; page <= end; page++) {
            (function (target) {
                pager.appendChild(pageItem(String(target), false, target === state.page,
                    function () { goToPage(target); }, '第 ' + target + ' 页'));
            })(page);
        }

        if (end < totalPages) {
            if (end < totalPages - 1) pager.appendChild(el('li', { class: 'page-item disabled' },
                el('span', { class: 'page-link', text: '…' })));
            pager.appendChild(pageItem(String(totalPages), false, state.page === totalPages,
                function () { goToPage(totalPages); }, '第 ' + totalPages + ' 页'));
        }

        pager.appendChild(pageItem('»', state.page >= totalPages, false,
            function () { goToPage(state.page + 1); }, '下一页'));
    }

    function updateSortIndicators() {
        $all('.hfs-th-sort').forEach(function (th) {
            var active = th.dataset.sort === state.sort;
            th.setAttribute('aria-sort', active ? (state.desc ? 'descending' : 'ascending') : 'none');
            var iconNode = th.querySelector('.hfs-sort-icon');
            if (!iconNode) return;
            iconNode.className = 'hfs-sort-icon ' + (active
                ? (state.desc ? 'bi bi-caret-down-fill' : 'bi bi-caret-up-fill')
                : 'bi bi-arrow-down-up');
        });
    }

    /* ================================================================ 数据加载 */

    function buildUrl(path) {
        var base = window.location.pathname;
        return (!path || path === '/') ? base : base + '?path=' + encodeURIComponent(path);
    }

    function goToPage(page) {
        state.page = page;
        load();
        var card = $('.hfs-card');
        if (card) card.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }

    function navigateTo(path, options) {
        options = options || {};
        state.path = path || '/';
        state.page = 1;
        state.filter = '';
        state.search = null;
        state.error = null;
        $('#filterInput').value = '';
        $('#searchBanner').hidden = true;

        if (!options.fromHistory) {
            var url = buildUrl(state.path);
            if (options.replace) window.history.replaceState({ path: state.path }, '', url);
            else window.history.pushState({ path: state.path }, '', url);
        }

        renderBreadcrumb();
        load();
    }

    // 列表/搜索共用一个世代号：快速点目录时先发的请求可能后到，
    // 没有它就会把新目录的列表覆盖成旧内容（面包屑却已经显示新路径）。
    var viewSeq = 0;

    async function load() {
        var seq = ++viewSeq;
        state.loading = true;
        state.error = null;
        state.errorTitle = null;
        renderList();

        try {
            var result = await HFS.list(state.path, {
                sort: state.sort,
                desc: state.desc,
                page: state.page,
                pageSize: state.pageSize,
                filter: state.filter
            });
            if (seq !== viewSeq) return;   // 期间已经切走/开始搜索，这份响应作废
            state.nodes = (result && result.children) || [];
            state.total = (result && result.total) || 0;
            if (result && result.virtualPath) state.path = result.virtualPath;
        } catch (err) {
            if (seq !== viewSeq) return;
            state.nodes = [];
            state.total = 0;
            // 403 不是"出错"，是"这个账号看不到这里"——用加载失败的口吻说会让用户以为服务坏了
            state.errorTitle = err.status === 403 ? '无权访问此目录' : '加载失败';
            state.error = err.status === 403
                ? '当前账号没有「' + state.path + '」的读取权限。能访问哪些目录由管理员在账号规则里配置。'
                : (err.message || '未知错误');
        } finally {
            if (seq === viewSeq) {
                state.loading = false;
                renderList();
                updateSortIndicators();
            }
        }
    }

    /* ================================================================ 搜索与筛选 */

    var filterTimer = null;

    function onFilterInput() {
        window.clearTimeout(filterTimer);
        filterTimer = window.setTimeout(function () {
            state.filter = $('#filterInput').value.trim();
            state.page = 1;
            if (state.search) {
                // 搜索态下的筛选在本地做，避免反复打服务端递归搜索
                renderList();
            } else {
                load();
            }
        }, 260);
    }

    async function runSearch(event) {
        if (event) event.preventDefault();
        var pattern = $('#searchInput').value.trim();
        if (!pattern) {
            exitSearch();
            return;
        }
        if (pattern.length > 100) {
            toast('关键词过长（最多 100 个字符）', 'warning');
            return;
        }

        var seq = ++viewSeq;
        state.loading = true;
        state.error = null;
        $('#searchBanner').hidden = false;
        $('#searchBannerText').textContent = '"' + pattern + '"';
        $('#searchBannerCount').textContent = '';
        renderList();

        try {
            var nodes = await HFS.search(pattern, state.path || '/');
            if (seq !== viewSeq) return;   // 期间已切目录或重新搜索
            state.search = { pattern: pattern, nodes: nodes || [] };
            $('#searchBannerCount').textContent = ' · 命中 ' + (nodes ? nodes.length : 0) + ' 条' +
                (nodes && nodes.length >= state.config.searchLimit ? '（已达上限，请缩小范围）' : '');
        } catch (err) {
            if (seq !== viewSeq) return;
            state.search = { pattern: pattern, nodes: [] };
            state.error = err.message || '搜索失败';
        } finally {
            if (seq === viewSeq) {
                state.loading = false;
                renderList();
                updateSortIndicators();
            }
        }
    }

    function exitSearch() {
        state.search = null;
        state.error = null;
        $('#searchInput').value = '';
        $('#searchBanner').hidden = true;
        load();
    }

    /* ================================================================ 通用模态 */

    function promptValue(options) {
        return new Promise(function (resolve) {
            var modal = boot.Modal.getOrCreateInstance($('#promptModal'));
            var form = $('#promptForm');
            var input = $('#promptInput');
            var error = $('#promptError');

            $('#promptModalTitle').textContent = options.title;
            $('#promptLabel').textContent = options.label;
            $('#promptSubmit').textContent = options.submitText || '确定';
            input.value = options.value || '';
            input.classList.remove('is-invalid');
            error.textContent = '';

            function cleanup() {
                form.removeEventListener('submit', onSubmit);
            }

            function onSubmit(event) {
                event.preventDefault();
                var value = input.value.trim();
                var problem = options.validate ? options.validate(value) : (value ? null : '不能为空');
                if (problem) {
                    input.classList.add('is-invalid');
                    error.textContent = problem;
                    return;
                }
                cleanup();
                modal.hide();
                resolve(value);
            }

            form.addEventListener('submit', onSubmit);
            $('#promptModal').addEventListener('hidden.bs.modal', function onHidden() {
                $('#promptModal').removeEventListener('hidden.bs.modal', onHidden);
                cleanup();
                resolve(null);       // 关闭 = 取消
            });

            modal.show();
            window.setTimeout(function () {
                input.focus();
                input.select();
            }, 220);
        });
    }

    function confirmAction(options) {
        return new Promise(function (resolve) {
            var modal = boot.Modal.getOrCreateInstance($('#confirmModal'));
            $('#confirmModalTitle').textContent = options.title || '确认操作';
            $('#confirmText').textContent = options.text;
            var warn = $('#confirmWarn');
            if (options.warn) {
                warn.textContent = options.warn;
                warn.hidden = false;
            } else {
                warn.hidden = true;
            }
            var ok = $('#confirmOk');
            ok.textContent = options.okText || '确认';

            function onClick() {
                cleanup();
                modal.hide();
                resolve(true);
            }

            function cleanup() {
                ok.removeEventListener('click', onClick);
            }

            ok.addEventListener('click', onClick);
            $('#confirmModal').addEventListener('hidden.bs.modal', function onHidden() {
                $('#confirmModal').removeEventListener('hidden.bs.modal', onHidden);
                cleanup();
                resolve(false);
            });

            modal.show();
        });
    }

    /* ================================================================ 写操作 */

    function invalidName(value) {
        if (!value) return '名称不能为空';
        if (value === '.' || value === '..') return '名称不能是 . 或 ..';
        if (/[\\/:*?"<>|]/.test(value)) return '名称不能包含 \\ / : * ? " < > |';
        if (/[. ]$/.test(value)) return '名称不能以点或空格结尾';
        if (value.length > 200) return '名称过长（最多 200 个字符）';
        return null;
    }

    async function createFolder() {
        if (!requireAuth()) return;
        var name = await promptValue({
            title: '新建文件夹',
            label: '文件夹名称',
            // 输入框里的默认目录名不是 DOM 文本，翻译要自己走 t()
            value: window.HFS_I18N ? window.HFS_I18N.t('新建文件夹') : '新建文件夹',
            validate: invalidName
        });
        if (!name) return;

        try {
            await HFS.mkdir(joinPath(state.path, name));
            toast('已创建文件夹「' + name + '」', 'success');
            load();
        } catch (err) {
            toast('新建失败：' + err.message, 'danger');
        }
    }

    async function promptRename(node) {
        if (!requireAuth()) return;
        var name = await promptValue({
            title: '重命名',
            label: '新名称',
            value: node.name,
            submitText: '重命名',
            validate: function (value) {
                if (value === node.name) return '名称未改变';
                return invalidName(value);
            }
        });
        if (!name) return;

        try {
            await HFS.rename(node.virtualPath, name);
            toast('已重命名为「' + name + '」', 'success');
            load();
        } catch (err) {
            toast('重命名失败：' + err.message, 'danger');
        }
    }

    async function promptMove(node) {
        if (!requireAuth()) return;

        var currentDir = dirOfPath(node.virtualPath) || '/';
        var target = await promptValue({
            title: '移动到',
            label: '目标目录（以 / 开头）',
            value: currentDir,
            submitText: '移动',
            validate: function (value) {
                if (!value) return '目标目录不能为空';
                if (value.charAt(0) !== '/') return '请以 / 开头';
                if (value.indexOf('..') >= 0) return '不能包含 ..';
                return null;
            }
        });
        if (!target) return;

        var destination = joinPath(target, node.name);
        if (destination === node.virtualPath) {
            toast('目标位置没有变化', 'warning');
            return;
        }

        try {
            await HFS.move(node.virtualPath, destination);
            toast('已移动到「' + target + '」', 'success');
            load();
        } catch (err) {
            toast('移动失败：' + err.message, 'danger');
        }
    }

    async function confirmDelete(node) {
        if (!requireAuth()) return;
        var ok = await confirmAction({
            title: '删除确认',
            text: '确定要删除「' + node.name + '」吗？',
            warn: node.isFolder ? '文件夹会被递归删除，此操作不可恢复。' : '此操作不可恢复。',
            okText: '删除'
        });
        if (!ok) return;

        try {
            await HFS.remove(node.virtualPath);
            toast('已删除「' + node.name + '」', 'success');
            // 删掉当前页最后一项时回退一页，避免停在空页
            if (state.nodes.length === 1 && state.page > 1) state.page--;
            load();
        } catch (err) {
            toast('删除失败：' + err.message, 'danger');
        }
    }

    /* ================================================================ 上传 */

    function enqueueFiles(fileList, basePath) {
        if (!fileList || !fileList.length) return;
        if (!requireAuth()) return;

        var limit = state.config.maxUploadBytes;
        var threshold = state.config.resumableThreshold || 8 * 1024 * 1024;
        var accepted = 0;

        Array.prototype.forEach.call(fileList, function (file) {
            var relative = file.webkitRelativePath || '';
            var targetDir = joinPath(basePath, dirOfPath(relative));

            var item = {
                id: 'u' + (Date.now() + Math.random()).toString(36),
                file: file,
                name: file.name,
                size: file.size,
                target: targetDir,
                status: 'pending',
                pct: 0,
                message: '',
                note: '',
                speed: 0,
                eta: 0,
                resumable: file.size >= threshold
            };

            if (limit > 0 && file.size > limit) {
                item.status = 'error';
                item.message = '超过单文件上限 ' + formatSize(limit);
            } else {
                accepted++;
            }
            uploadQueue.push(item);
        });

        renderQueue();
        showDrawer();

        if (accepted > 0) pumpQueue();
        else toast('没有可上传的文件（全部超过大小上限）', 'warning');
    }

    async function pumpQueue() {
        if (uploadRunning) return;
        uploadRunning = true;
        var needReload = false;

        try {
            while (true) {
                var item = uploadQueue.filter(function (i) { return i.status === 'pending'; })[0];
                if (!item) break;

                item.status = 'uploading';
                item.pct = 0;
                item.note = '';
                item.speed = 0;
                item.eta = 0;
                item._winAt = undefined;
                item._winBytes = 0;
                renderQueue();

                var onProgress = function (loaded, total) {
                    item.pct = total > 0 ? Math.min(100, Math.round(loaded / total * 100)) : 0;
                    if (item.note) item.note = '';   // 有字节在涨，停滞提示就该消失
                    trackSpeed(item, loaded);
                    updateProgress(item);
                };

                // 停滞时 UI 必须说话：否则用户面对的是一个不动的进度条，
                // 只能猜"是不是卡了"，然后自己按取消
                var onNotice = function (notice) {
                    if (notice && notice.type === 'stalled') {
                        item.note = '网络停滞，正在重试…';
                        item.speed = 0;
                        item.eta = 0;
                        updateProgress(item, true);
                    }
                };

                // 大文件走分片：断网/刷新后重传同一文件会从断点继续，而不是从 0 重来
                var task = item.resumable
                    ? HFS.uploadResumable(item.file, item.target, onProgress, onNotice)
                    : HFS.upload(item.file, item.target, onProgress);
                item.abort = task.abort;

                try {
                    await task.promise;
                    item.status = 'done';
                    item.pct = 100;
                    needReload = true;
                } catch (err) {
                    if (err && err.name === 'AbortError') {
                        item.status = 'canceled';
                        item.message = '已取消';
                    } else if (err && err.status === 401) {
                        item.status = 'error';
                        item.message = '登录已过期';
                        state.user = '';
                        HFS.clearSession();
                        refreshAuthUi();
                    } else {
                        item.status = 'error';
                        item.message = (err && err.message) || '上传失败';
                    }
                } finally {
                    item.abort = null;
                    renderQueue();
                }
            }
        } finally {
            uploadRunning = false;
            renderQueue();
            if (needReload) load();

            // 全部成功就把抽屉收起来，让用户直接看到新文件；
            // 有失败则保持展开，否则用户根本不知道自己少了哪些文件
            var allDone = uploadQueue.length > 0 && uploadQueue.every(function (item) {
                return item.status === 'done';
            });
            if (allDone) {
                window.setTimeout(function () {
                    boot.Offcanvas.getOrCreateInstance($('#uploadDrawer')).hide();
                }, 1200);
            }
        }
    }

    function queueIcon(item) {
        if (item.status === 'done') return icon('bi bi-check-circle-fill hfs-upload-state');
        if (item.status === 'error') return icon('bi bi-x-circle-fill hfs-upload-state');
        if (item.status === 'canceled') return icon('bi bi-slash-circle hfs-upload-state');
        if (item.status === 'uploading') return el('div', { class: 'spinner-border spinner-border-sm text-primary' });
        return icon('bi bi-clock hfs-upload-state');
    }

    function queueMetaText(item) {
        var size = formatSize(item.size);
        var mode = item.resumable ? '分片' : '整包';
        if (item.status === 'uploading') {
            if (item.note) return size + ' · ' + item.note;
            var line = size + ' · ' + mode + ' · ' + item.pct + '%';
            if (item.speed > 0) line += ' · ' + formatSize(Math.round(item.speed)) + '/s';
            // 太长的剩余时间（>1 天）没有参考价值，还会把这一行撑爆
            if (item.eta > 0 && item.eta < 86400) line += ' · 剩余 ' + formatDuration(item.eta);
            return line;
        }
        if (item.status === 'done') return size + ' · 已完成';
        if (item.status === 'error') return size + ' · ' + item.message;
        if (item.status === 'canceled') return size + ' · 已取消（重传可续传）';
        return size + ' · ' + mode + ' · 等待中';
    }

    function buildQueueItem(item) {
        var row = el('li', {
            class: 'list-group-item hfs-upload-item is-' + item.status,
            dataset: { id: item.id }
        });

        var info = el('div', { class: 'hfs-upload-info' },
            el('div', { class: 'hfs-upload-name', text: item.name, title: item.name }),
            el('div', { class: 'hfs-upload-meta' },
                el('span', { text: queueMetaText(item) }),
                item.target && item.target !== '/' ? el('span', { class: 'ms-1', text: '→ ' + item.target }) : null),
            el('div', { class: 'hfs-upload-progress' },
                el('span', { class: 'hfs-upload-bar' })));

        row.appendChild(info);
        row.appendChild(queueIcon(item));

        // 进度宽度只能走 CSSOM（CSP 禁止 style 属性）
        var bar = row.querySelector('.hfs-upload-bar');
        if (bar) bar.style.width = item.pct + '%';
        return row;
    }

    /**
     * 只刷新进度，不重建整行。
     * 上传进度事件一秒能来几十次，整行替换会造成大量 DOM 抖动与焦点丢失。
     * 再叠一层 250ms 节流：速度与剩余时间本来就 2 秒才算一次，没有更细的必要。
     */
    function updateProgress(item, force) {
        var row = document.querySelector('#uploadList [data-id="' + item.id + '"]');
        if (!row) return;

        var now = Date.now();
        if (!force && item._paintedAt && now - item._paintedAt < 250) return;
        item._paintedAt = now;

        var bar = row.querySelector('.hfs-upload-bar');
        if (bar) bar.style.width = item.pct + '%';

        var meta = row.querySelector('.hfs-upload-meta > span');
        if (meta) meta.textContent = queueMetaText(item);
    }

    function renderQueue() {
        var list = $('#uploadList');
        list.textContent = '';
        var fragment = document.createDocumentFragment();
        uploadQueue.forEach(function (item) { fragment.appendChild(buildQueueItem(item)); });
        list.appendChild(fragment);
        updateSummary();
    }

    function updateSummary() {
        var total = uploadQueue.length;
        var done = uploadQueue.filter(function (i) { return i.status === 'done'; }).length;
        var failed = uploadQueue.filter(function (i) { return i.status === 'error'; }).length;
        var canceled = uploadQueue.filter(function (i) { return i.status === 'canceled'; }).length;
        var pending = uploadQueue.filter(function (i) { return i.status === 'pending' || i.status === 'uploading'; }).length;

        var summary = $('#uploadSummary');
        if (!total) {
            summary.textContent = '等待文件…';
            return;
        }
        var parts = ['共 ' + total + ' 个', '完成 ' + done];
        if (failed) parts.push('失败 ' + failed);
        if (canceled) parts.push('取消 ' + canceled);
        if (pending) parts.push('进行中 ' + pending);
        summary.textContent = parts.join(' · ');
    }

    function showDrawer() {
        boot.Offcanvas.getOrCreateInstance($('#uploadDrawer')).show();
    }

    function clearFinishedUploads() {
        uploadQueue = uploadQueue.filter(function (item) {
            return item.status === 'pending' || item.status === 'uploading';
        });
        renderQueue();
    }

    function cancelUploads() {
        uploadQueue.forEach(function (item) {
            if (item.status === 'uploading' && item.abort) item.abort();
            else if (item.status === 'pending') {
                item.status = 'canceled';
                item.message = '已取消';
            }
        });
        renderQueue();
    }

    /* ================================================================ 拖拽上传 */

    var dragDepth = 0;

    function hasFiles(event) {
        if (!event.dataTransfer) return false;
        var types = event.dataTransfer.types;
        return !!types && Array.prototype.indexOf.call(types, 'Files') >= 0;
    }

    function showDropzone() {
        var zone = $('#dropzone');
        $('#dropzoneTarget').textContent = '目标目录：' + (state.path === '/' ? '根目录' : state.path);
        zone.hidden = false;
    }

    function hideDropzone() {
        dragDepth = 0;
        $('#dropzone').hidden = true;
    }

    function bindDragAndDrop() {
        window.addEventListener('dragenter', function (event) {
            if (!state.user) return;                 // 只读用户拖进来也没用，不显示诱导性遮罩
            if (!hasFiles(event)) return;
            event.preventDefault();
            dragDepth++;
            showDropzone();
        });

        window.addEventListener('dragover', function (event) {
            if (!state.user || !hasFiles(event)) return;
            event.preventDefault();
            event.dataTransfer.dropEffect = 'copy';
        });

        window.addEventListener('dragleave', function () {
            // 不看 dataTransfer：部分浏览器在 dragleave 时已清空 types，
            // 一旦据此提前 return，计数器就再也降不到 0，遮罩会永久挂在屏幕上
            if ($('#dropzone').hidden) return;
            dragDepth--;
            if (dragDepth <= 0) hideDropzone();
        });

        window.addEventListener('drop', function (event) {
            if (!state.user || !hasFiles(event)) return;
            event.preventDefault();
            hideDropzone();

            var items = event.dataTransfer.items;
            if (items && items.length && items[0].webkitGetAsEntry) {
                var hasDirectory = Array.prototype.some.call(items, function (entry) {
                    var asEntry = entry.webkitGetAsEntry ? entry.webkitGetAsEntry() : null;
                    return asEntry && asEntry.isDirectory;
                });
                if (hasDirectory) {
                    toast('拖拽不支持文件夹，请用「选择文件夹…」上传', 'warning');
                    return;
                }
            }

            enqueueFiles(event.dataTransfer.files, state.path);
        });
    }

    /* ================================================================ 事件绑定 */

    function bindEvents() {
        $('#themeBtn').addEventListener('click', toggleTheme);

        $('#settingsBtn').addEventListener('click', function () {
            if (window.HFSSettings) window.HFSSettings.open();
        });
        $('#securityOpen').addEventListener('click', function () {
            if (window.HFSSettings) window.HFSSettings.open('security');
        });
        $('#securityDismiss').addEventListener('click', function () {
            try { sessionStorage.setItem(SECURITY_DISMISS_KEY, '1'); } catch (e) { /* ignore */ }
            renderSecurityBar();
        });

        // 设置里改了上传上限、匿名只读这些，主界面要立刻跟上——
        // 否则用户会一边看着"上限 100 MB"一边被 413 拦住
        window.addEventListener('hfs:settings-changed', function () {
            loadConfig().then(function () {
                refreshAuthUi();
                load();
            });
        });
        $('#refreshBtn').addEventListener('click', function () {
            if (state.search) runSearch();
            else load();
        });

        $('#transferBtn').addEventListener('click', function () {
            boot.Modal.getOrCreateInstance($('#transferModal')).show();
        });
        $('#transferRefresh').addEventListener('click', loadTransfers);
        // 打开时轮询、关闭时停表：面板不开的时候不该每 2 秒白跑两个请求
        $('#transferModal').addEventListener('shown.bs.modal', startTransfers);
        $('#transferModal').addEventListener('hidden.bs.modal', stopTransfers);

        $('#brandLink').addEventListener('click', function (event) {
            event.preventDefault();
            navigateTo('/');
        });

        $('#mkdirBtn').addEventListener('click', createFolder);

        $('#zipBtn').addEventListener('click', function () {
            // 直接触发导航，让浏览器自己处理下载与进度，不在页面里缓冲整包
            window.location.href = HFS.zipUrl(state.path || '/');
        });

        $('#uploadBtn').addEventListener('click', function () { $('#fileInput').click(); });
        $('#uploadStrip').addEventListener('click', function () { $('#fileInput').click(); });
        $('#uploadStrip').addEventListener('keydown', function (event) {
            if (event.key !== 'Enter' && event.key !== ' ') return;
            event.preventDefault();
            $('#fileInput').click();
        });
        $('#pickFilesItem').addEventListener('click', function () { $('#fileInput').click(); });
        $('#pickFolderItem').addEventListener('click', function () { $('#dirInput').click(); });

        $('#fileInput').addEventListener('change', function (event) {
            enqueueFiles(event.target.files, state.path);
            event.target.value = '';          // 允许重复选择同一批文件
        });
        $('#dirInput').addEventListener('change', function (event) {
            enqueueFiles(event.target.files, state.path);
            event.target.value = '';
        });

        $('#filterInput').addEventListener('input', onFilterInput);
        $('#filterClear').addEventListener('click', function () {
            $('#filterInput').value = '';
            state.filter = '';
            state.page = 1;
            if (state.search) renderList();
            else load();
            $('#filterInput').focus();
        });

        $('#searchForm').addEventListener('submit', runSearch);
        $('#searchExit').addEventListener('click', exitSearch);
        $('#mobileSearchBtn').addEventListener('click', function () {
            var row = $('#searchRow');
            row.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
            $('#searchInput').focus();
        });

        $all('.hfs-th-sort').forEach(function (th) {
            th.setAttribute('role', 'button');
            th.setAttribute('tabindex', '0');
            th.addEventListener('click', function () {
                var field = th.dataset.sort;
                if (state.sort === field) state.desc = !state.desc;
                else { state.sort = field; state.desc = field !== 'name'; }
                state.page = 1;
                updateSortIndicators();
                if (state.search) renderList();
                else load();
            });
            th.addEventListener('keydown', function (event) {
                if (event.key === 'Enter' || event.key === ' ') {
                    event.preventDefault();
                    th.click();
                }
            });
        });

        $('#pageSizeSelect').addEventListener('change', function (event) {
            var value = parseInt(event.target.value, 10);
            state.pageSize = value > 0 ? value : 200;
            state.page = 1;
            load();
        });

        $('#loginMenuItem').addEventListener('click', openLogin);
        $('#readonlyLogin').addEventListener('click', openLogin);
        $('#logoutMenuItem').addEventListener('click', logout);
        $('#loginForm').addEventListener('submit', submitLogin);

        $('#uploadClearBtn').addEventListener('click', clearFinishedUploads);
        $('#uploadCancelBtn').addEventListener('click', cancelUploads);

        window.addEventListener('popstate', function (event) {
            var path = (event.state && event.state.path) || readPathFromUrl();
            navigateTo(path, { fromHistory: true });
        });

        // F5 / Ctrl+R 交给浏览器；F2 之类的自定义键不做，避免抢习惯
        document.addEventListener('keydown', function (event) {
            if (event.key === 'Escape' && !$('#dropzone').hidden) hideDropzone();
            if (event.key === 'F5') return;
            if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
                event.preventDefault();
                $('#searchInput').focus();
            }
        });

        bindDragAndDrop();
    }

    function readPathFromUrl() {
        try {
            var params = new URLSearchParams(window.location.search);
            return params.get('path') || '/';
        } catch (e) {
            return '/';
        }
    }

    /* ================================================================ 启动 */

    async function loadConfig() {
        try {
            var config = await HFS.getConfig();
            if (config) {
                state.config.maxUploadBytes = config.maxUploadBytes || 0;
                state.config.searchLimit = config.searchLimit || 100;
                state.config.adminConfigured = config.adminConfigured !== false;
                state.config.version = config.version || '';
                state.config.resumableThreshold = config.resumableThreshold || (8 * 1024 * 1024);
                state.config.uploadChunkSize = config.uploadChunkSize || (8 * 1024 * 1024);
                state.config.httpsActive = config.httpsActive === true;
                state.config.defaultPassword = config.defaultPassword === true;
                state.config.plaintextPassword = config.plaintextPassword === true;
                state.config.auditEnabled = config.auditEnabled !== false;
                state.config.anonymousWritable = config.anonymousWritable === true;
            }
        } catch (err) {
            // 配置读不到就按默认值跑，不影响浏览
        }

        if (state.config.version) {
            var badge = $('#versionBadge');
            badge.textContent = 'v' + String(state.config.version).split('+')[0];
            badge.hidden = false;
        }
    }

    async function start() {
        initTheme();
        bindEvents();

        // 初始 URL 决定落地目录：分享出去的 "?path=/照片" 能直接打开
        state.path = readPathFromUrl();
        renderBreadcrumb();
        updateSortIndicators();

        await loadConfig();
        await tryRestoreSession();

        if (window.location.hash === '#login' && !state.user) {
            openLogin();
            window.history.replaceState(null, '', window.location.pathname + window.location.search);
        }

        await load();

        if (!state.config.adminConfigured) {
            toast('服务器未配置管理员口令，写操作不可用', 'info');
        }
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }

    // 给设置面板复用同一套 UI 原语（toast / 重新加载），避免两份实现迟早分叉
    window.HFSUi = {
        toast: toast,
        reload: function () { window.location.reload(); },
        openLogin: openLogin
    };
})();
