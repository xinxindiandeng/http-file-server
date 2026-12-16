/* =============================================================================
   HFS 设置面板
   -----------------------------------------------------------------------------
   设计取舍：
   1) 表单是"声明式"的：每个可编辑控件带 data-patch="字段名"，本文件只负责
      读快照 → 填值 / 读控件 → 出补丁。加一个字段不用改三处代码，也不会出现
      "页面上有、请求里漏了"这种漂移。
   2) 只提交改过的字段（PATCH 语义）：服务端字段都会回写，但语义上是"改动集合"，
      这样两个管理员同时开两个标签页也不会互相把对方的字段刷回旧值。
   3) 单位换算只在这一层做：服务端一律字节/字节每秒，界面上 MB、KB/s 更好懂。
   4) 账号列表是独立的保存动作：它的语义是"全量替换"，和标量设置混在一次提交里
      会让人分不清"我到底提交了什么"。
   ============================================================================= */
(function (global) {
    'use strict';

    var HFS = global.HFS;
    var boot = global.bootstrap;

    /* ================================================================ DOM 工具 */

    function $(selector, root) {
        return (root || document).querySelector(selector);
    }

    function $all(selector, root) {
        return Array.prototype.slice.call((root || document).querySelectorAll(selector));
    }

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
                    node.addEventListener(key.slice(2).toLowerCase(), value);
                } else if (value === true) node.setAttribute(key, '');
                else node.setAttribute(key, String(value));
            });
        }
        for (var i = 2; i < arguments.length; i++) append(node, arguments[i]);
        return node;
    }

    function append(node, child) {
        if (child === null || child === undefined || child === false) return;
        if (Array.isArray(child)) { child.forEach(function (c) { append(node, c); }); return; }
        node.appendChild(child.nodeType ? child : document.createTextNode(String(child)));
    }

    function notify(message, kind) {
        if (global.HFSUi && global.HFSUi.toast) {
            global.HFSUi.toast(message, kind || 'secondary');
            return;
        }
        // 兜底：主界面脚本没加载成功时也不能让"保存成功"这句话消失
        var box = el('div', { class: 'toast align-items-center text-bg-' + (kind || 'secondary') },
            el('div', { class: 'toast-body', text: message }));
        $('#toastContainer').appendChild(box);
        boot.Toast.getOrCreateInstance(box, { delay: 4200 }).show();
    }

    /* ================================================================ 单位换算 */

    var UNITS = {
        none: { toServer: function (v) { return v; }, fromServer: function (v) { return v; } },
        mb: {
            toServer: function (v) { return Math.round(v * 1024 * 1024); },
            fromServer: function (v) { return v / 1024 / 1024; }
        },
        kbps: {
            toServer: function (v) { return Math.round(v * 1024); },
            fromServer: function (v) { return v / 1024; }
        }
    };

    function unitOf(node) {
        return UNITS[node.dataset.unit] || UNITS.none;
    }

    /* ================================================================ 状态 */

    var snapshot = null;        // 服务端最近一次快照
    var values = null;          // 快照展平后的字段值（比对基准）
    var loading = false;
    var version = '';

    var PATCH_SOURCES = {
        rootPath: function (s) { return s.server.rootPath; },
        port: function (s) { return s.server.port; },
        bindAddress: function (s) { return s.server.bindAddress; },
        publicHost: function (s) { return s.server.publicHost; },
        virtualHosts: function (s) { return s.server.virtualHosts || []; },
        // 挂载在界面上用「名称=磁盘目录」一行一条表达，跟虚拟主机同一套写法；
        // 提交前再拆成服务端要的对象数组（见 collectPatch）
        virtualFolders: function (s) {
            return (s.server.virtualFolders || []).map(function (f) { return f.name + '=' + f.path; });
        },
        httpsMode: function (s) { return s.server.httpsMode; },
        httpsPort: function (s) { return s.server.httpsPort; },
        useHttpsRedirection: function (s) { return s.server.useHttpsRedirection; },
        certificatePath: function (s) { return s.server.certificatePath; },

        maxUploadBytes: function (s) { return s.transfer.maxUploadBytes; },
        searchLimit: function (s) { return s.transfer.searchLimit; },
        maxDownloadSpeed: function (s) { return s.transfer.maxDownloadSpeed; },
        maxUploadSpeed: function (s) { return s.transfer.maxUploadSpeed; },
        uploadChunkSize: function (s) { return s.transfer.uploadChunkSize; },
        resumableThreshold: function (s) { return s.transfer.resumableThreshold; },

        maxConcurrentDownloads: function (s) { return s.transfer.maxConcurrentDownloads; },
        maxDownloadsPerUser: function (s) { return s.transfer.maxDownloadsPerUser; },
        maxQueuedDownloads: function (s) { return s.transfer.maxQueuedDownloads; },
        downloadQueueTimeoutSeconds: function (s) { return s.transfer.downloadQueueTimeoutSeconds; },
        maxConcurrentUploads: function (s) { return s.transfer.maxConcurrentUploads; },
        maxUploadsPerUser: function (s) { return s.transfer.maxUploadsPerUser; },
        maxQueuedUploads: function (s) { return s.transfer.maxQueuedUploads; },
        uploadQueueTimeoutSeconds: function (s) { return s.transfer.uploadQueueTimeoutSeconds; },

        allowAnonymousRead: function (s) { return s.behavior.allowAnonymousRead; },
        serveHtmlInline: function (s) { return s.behavior.serveHtmlInline; },
        followSymlinks: function (s) { return s.behavior.followSymlinks; },
        auditEnabled: function (s) { return s.behavior.auditEnabled; },
        rateLimitPerMinute: function (s) { return s.behavior.rateLimitPerMinute; },

        loginLockoutEnabled: function (s) { return s.security.lockoutEnabled; },
        loginLockoutThreshold: function (s) { return s.security.lockoutThreshold; },
        loginLockoutMinutes: function (s) { return s.security.lockoutMinutes; },
        trustedProxies: function (s) { return s.security.trustedProxies || []; },

        ddnsEnabled: function (s) { return s.ddns.enabled; },
        ddnsUpdateUrl: function (s) { return s.ddns.updateUrl; },
        ddnsIntervalMinutes: function (s) { return s.ddns.intervalMinutes; }
    };

    function buildValues(s) {
        var map = {};
        Object.keys(PATCH_SOURCES).forEach(function (key) {
            var value = PATCH_SOURCES[key](s);
            map[key] = value === undefined || value === null ? '' : value;
        });
        map.certificatePassword = '';
        return map;
    }

    /* ================================================================ 表单填充 / 收集 */

    function fillForm() {
        $all('[data-patch]').forEach(function (node) {
            var key = node.dataset.patch;
            var kind = node.dataset.kind || 'text';

            if (key === 'certificatePassword') { node.value = ''; return; }

            var value = values[key];
            if (kind === 'lines') {
                node.value = (Array.isArray(value) ? value : []).join('\n');
                return;
            }

            if (kind === 'bool') {
                node.checked = value === true;
                return;
            }

            var shown = unitOf(node).fromServer(value);
            if (typeof shown === 'number') {
                // 8 MB 显示成 8，不要显示 8.000000001
                shown = Math.round(shown * 1000) / 1000;
            }
            node.value = shown === undefined || shown === null ? '' : String(shown);
        });

        syncHttpsMode();
        syncBindPick();

        // 挂载路径被移走（换盘、改目录名）时配置还在，提醒一句，别让用户以为挂载丢了
        var mounts = (snapshot && snapshot.server && snapshot.server.virtualFolders) || [];
        var missing = mounts.filter(function (f) { return !f.exists; });
        var mountWarn = $('#setMountsWarn');
        if (mountWarn) {
            mountWarn.hidden = missing.length === 0;
            mountWarn.textContent = missing.length === 0 ? '' :
                '这些名字对应的目录当前在磁盘上不存在：' + missing.map(function (f) { return f.name; }).join('、')
                + '。挂载本身仍然有效，把目录放回去就恢复。';
        }

        // DDNS 最近一次运行结果（只读，来自快照）
        var ddns = snapshot && snapshot.ddns;
        var ddnsNode = $('#ddnsStatus');
        if (ddnsNode && ddns) {
            var parts = [];
            if (ddns.lastStatus) parts.push('最近：' + ddns.lastStatus);
            if (ddns.lastRunAt) parts.push(ddns.lastRunAt);
            if (ddns.lastDetail) parts.push(ddns.lastDetail);
            ddnsNode.textContent = parts.join(' · ');
        }
    }

    /* ============================================================ 监听地址候选 */

    var addressesLoaded = false;

    /**
     * 让"候选下拉"的选中态跟输入框一致。
     * 输入框是唯一真值来源：用户手打的 IP、下拉里选的地址，最后都落在它身上。
     * 反过来（让下拉当真实来源）会让手打的地址被下拉的旧选中项悄悄覆盖，
     * 而那种覆盖在界面上完全看不出来。
     */
    /**
     * 跳转只在「HTTP + HTTPS」模式下有意义：其它模式下取消勾选并禁用，
     * 与服务端校验保持一致，不让用户提交一个会被忽略或拒绝的组合。
     */
    function syncHttpsMode() {
        var modeNode = $('[data-patch="httpsMode"]');
        var redirectNode = $('[data-patch="useHttpsRedirection"]');
        if (!modeNode || !redirectNode) return;

        var enabled = modeNode.value === 'both';
        if (!enabled) redirectNode.checked = false;
        redirectNode.disabled = !enabled;
    }

    function syncBindPick() {
        var select = $('#setBindPick');
        var input = $('#setBind');
        if (!select || !input) return;

        var matched = '';
        $all('option', select).forEach(function (option) {
            if (option.value && option.value === input.value) matched = option.value;
        });
        select.value = matched;
    }

    function fillBindCandidates(info) {
        var select = $('#setBindPick');
        if (!select) return;

        var list = (info && info.candidates) || [];
        select.textContent = '';

        // 第一项是"什么都不做"：下拉只要有内容，用户随手一选就会改写输入框，
        // 留一个空项才能表达"我这次不想改地址"
        select.appendChild(el('option', { value: '', text: '— 手动输入保持不变 —' }));

        list.forEach(function (item) {
            select.appendChild(el('option', {
                value: item.value,
                text: item.value + '　·　' + (item.label || '')
            }));
        });

        syncBindPick();

        var parts = [];
        if (info && info.bindSummary) parts.push('当前监听：' + info.bindSummary + '。');
        parts.push('绑定只认 IP 地址或 *，填域名会在启动时直接报错——域名请填到上面的对外访问域名。');
        if (info && info.publicUrls && info.publicUrls.length) {
            parts.push('对外地址：' + info.publicUrls.join('　·　'));
        }
        $('#setBindHint').textContent = parts.join(' ');
    }

    async function loadAddresses() {
        if (addressesLoaded) return;
        try {
            var info = await HFS.getAddresses();
            addressesLoaded = true;
            fillBindCandidates(info);
        } catch (err) {
            // 候选拉不到不能拖垮整个设置面板：手打 IP 一直是可用路径
            $('#setBindHint').textContent =
                '地址候选读取失败（' + (err.message || '未知错误') + '），可直接手填 IP 或 *。';
        }
    }

    function collectPatch() {
        var patch = {};

        $all('[data-patch]').forEach(function (node) {
            var key = node.dataset.patch;
            var kind = node.dataset.kind || 'text';

            if (key === 'certificatePassword') {
                // 口令是"写了才改"：空值表示保持原样，不能当成"清空口令"
                if (node.value) patch[key] = node.value;
                return;
            }

            if (kind === 'lines') {
                var lines = node.value.split(/\r?\n/)
                    .map(function (line) { return line.trim(); })
                    .filter(function (line) { return line.length > 0; });
                var previous = Array.isArray(values[key]) ? values[key] : [];
                if (JSON.stringify(lines) !== JSON.stringify(previous)) patch[key] = lines;
                return;
            }

            if (kind === 'bool') {
                if (node.checked !== (values[key] === true)) patch[key] = node.checked;
                return;
            }

            if (kind === 'select') {
                if (node.value !== String(values[key])) patch[key] = node.value;
                return;
            }

            var raw = node.value.trim();
            if (raw === '') {
                // 数字清空 = 0（"不限制"），文本清空 = 空串（服务端会拒绝空目录）
                patch[key] = kind === 'int' || kind === 'long' ? 0 : '';
                return;
            }

            if (kind === 'int' || kind === 'long') {
                var number = Number(raw);
                if (!isFinite(number) || number < 0) {
                    // 非法输入交给服务端也不会有好结果，直接在前端指出是哪个字段
                    throw new Error('数值不合法：' + raw);
                }
                var converted = unitOf(node).toServer(number);
                if (converted !== values[key]) patch[key] = converted;
                return;
            }

            if (raw !== String(values[key])) patch[key] = raw;
        });

        if (patch.virtualFolders) {
            // 服务端要的是 [{name, path}]，这里把「名称=磁盘目录」拆开。
            // 少了 = 就不猜，把整行当名字、路径留空，让服务端报"没有填写磁盘路径"——
            // 在界面上静默丢弃一条写错的挂载，比报错更糟。
            // ponytail: 只按第一个 = 切分，名字里带 = 的挂载在这套输入方式下表达不了（校验层允许）。
            patch.virtualFolders = patch.virtualFolders.map(function (line) {
                var at = line.indexOf('=');
                return at < 0
                    ? { name: line, path: '' }
                    : { name: line.slice(0, at).trim(), path: line.slice(at + 1).trim() };
            });
        }

        return patch;
    }

    /* ================================================================ 渲染：概览 */

    function renderOverview(s) {
        $('#ovUrls').textContent = (s.runtime.urls || []).join('  ·  ') || '—';
        $('#ovHttps').textContent = s.runtime.httpsActive ? '已启用 HTTPS' : '仅 HTTP';
        $('#ovRoot').textContent = s.runtime.rootPath || '—';
        $('#ovSettings').textContent = s.runtime.settingsFile || '—';
        $('#ovAudit').textContent = s.runtime.auditDirectory || '—';
        $('#ovVersion').textContent = s.version || 'dev';
        $('#settingsVersion').textContent = 'v' + String(s.version || 'dev').split('+')[0];

        var cert = s.certificate || {};
        $('#ovCertSubject').textContent = cert.present ? cert.subject : '未启用';
        $('#ovCertIssuer').textContent = cert.present ? cert.issuer : '—';
        $('#ovCertExpiry').textContent = cert.present ? cert.notAfter : '—';
        $('#ovCertThumb').textContent = cert.present ? cert.thumbprint : '—';
        $('#ovCertHint').hidden = !cert.selfSigned;

        renderPendingRestart(s.runtime.pendingRestart || []);
        renderWarnings(s.security && s.security.warnings);
    }

    function renderPendingRestart(list) {
        var box = $('#pendingRestartBox');
        if (!list || !list.length) {
            box.hidden = true;
            return;
        }
        box.hidden = false;
        $('#pendingRestartList').textContent = list.join('、') + '——重启服务后生效。';
    }

    function renderWarnings(warnings) {
        var list = $('#secWarnings');
        list.textContent = '';

        (warnings || []).forEach(function (text) {
            list.appendChild(el('li', { text: text }));
        });

        $('#secWarningsEmpty').hidden = !!(warnings && warnings.length);
        list.hidden = !(warnings && warnings.length);
    }

    /* ================================================================ 渲染：账号 */

    var ACCESS_OPTIONS = ['read', 'read,write', 'read,write,delete', 'read,delete', 'write', 'none'];

    function ruleRow(rule) {
        var access = rule && rule.access ? rule.access : 'read';
        var select = el('select', { class: 'form-select form-select-sm', 'aria-label': '权限' });
        var options = ACCESS_OPTIONS.slice();
        if (options.indexOf(access) < 0) options.push(access);      // 保留服务端已有的非常规组合

        options.forEach(function (value) {
            var option = el('option', { value: value, text: accessLabel(value) });
            if (value === access) option.selected = true;
            select.appendChild(option);
        });

        var path = el('input', {
            class: 'form-control form-control-sm hfs-mono', type: 'text',
            value: (rule && rule.path) || '/', placeholder: '/docs', 'aria-label': '路径'
        });

        var row = el('div', { class: 'hfs-rule-row' }, path, select,
            el('button', {
                class: 'btn btn-sm btn-outline-danger', type: 'button', title: '删除这条规则',
                onclick: function () { row.remove(); }
            }, el('i', { class: 'bi bi-x-lg' })));

        row._path = path;
        row._access = select;
        return row;
    }

    function accessLabel(value) {
        switch (value) {
            case 'read': return '只读';
            case 'read,write': return '读 + 写';
            case 'read,write,delete': return '读 + 写 + 删';
            case 'read,delete': return '读 + 删';
            case 'write': return '只写';
            case 'none': return '禁止';
            default: return value;
        }
    }

    function userCard(user) {
        var isAdmin = !!(user && user.isAdmin);
        var isAnonymous = !!(user && user.isAnonymous);

        var nameInput = el('input', {
            class: 'form-control form-control-sm', type: 'text',
            value: user ? user.username : '', placeholder: '账号名', 'aria-label': '账号名'
        });
        if (isAnonymous || isAdmin) nameInput.readOnly = true;

        // 管理员不受路径规则约束（AccessFor 直接返回 All），给它一列"禁止"规则只会误导；
        // 管理员口令要改也是走「安全」页，那里的入口才会同步作废旧令牌。
        // 访客不能登录，所以也没有"口令"这个概念。
        var passInput = (isAdmin || isAnonymous)
            ? null
            : el('input', {
                class: 'form-control form-control-sm', type: 'password', autocomplete: 'new-password',
                placeholder: user && user.hasPassword ? '留空表示不改口令' : '设置口令（可留空）',
                'aria-label': '口令'
            });

        var badge = isAnonymous
            ? el('span', { class: 'badge text-bg-info', text: '访客' })
            : (isAdmin ? el('span', { class: 'badge text-bg-primary', text: '管理员' }) : null);

        var rules = el('div', { class: 'hfs-rules' });
        var body;

        if (isAdmin) {
            body = el('div', { class: 'hfs-rule-empty hfs-admin-note' },
                el('i', { class: 'bi bi-shield-check me-1' }),
                '全部路径 · 全部权限（管理员不受路径规则限制）');
        } else {
            var existing = (user && user.rules && user.rules.length) ? user.rules : [{ path: '/', access: 'read' }];
            existing.forEach(function (rule) { rules.appendChild(ruleRow(rule)); });

            body = el('div', {}, rules,
                el('button', {
                    class: 'btn btn-sm btn-link p-0 text-decoration-none mt-1', type: 'button',
                    onclick: function () { rules.appendChild(ruleRow({ path: '/', access: 'read' })); }
                }, el('i', { class: 'bi bi-plus-circle me-1' }), '添加路径规则'));
        }

        var remove = el('button', {
            class: 'btn btn-sm btn-outline-danger ms-auto', type: 'button',
            onclick: function () { card.remove(); }
        }, el('i', { class: 'bi bi-trash' }));

        var head = el('div', { class: 'hfs-user-head' },
            el('div', { class: 'flex-grow-1' }, nameInput),
            passInput ? el('div', { class: 'flex-grow-1' }, passInput) : null,
            badge,
            isAdmin ? null : remove);

        var card = el('div', { class: 'hfs-user-card' }, head, body);
        card._name = nameInput;
        card._password = passInput;
        card._rules = rules;
        card._locked = isAdmin;
        return card;
    }

    function renderUsers(list) {
        var box = $('#userList');
        box.textContent = '';

        (list || []).forEach(function (user) { box.appendChild(userCard(user)); });

        if (!list || !list.length) {
            box.appendChild(el('div', { class: 'hfs-rule-empty', text: '还没有任何账号。' }));
        }
    }

    function collectUsers() {
        var users = [];

        $all('.hfs-user-card').forEach(function (card) {
            if (card._locked) return;             // 管理员不参与"全量替换"

            var name = card._name.value.trim();
            if (!name) return;                    // 空行视为"还没填"，不和用户较劲

            var rules = [];
            $all('.hfs-rule-row', card._rules).forEach(function (row) {
                var path = row._path.value.trim();
                if (!path) return;
                rules.push({ path: path, access: row._access.value });
            });

            users.push({
                username: name,
                password: card._password ? card._password.value : '',
                permissions: rules
            });
        });

        return users;
    }

    /* ================================================================ 渲染：审计 */

    async function loadAudit() {
        var list = $('#auditList');
        list.textContent = '';
        list.appendChild(el('li', {}, el('span', { class: 'audit-target', text: '读取中…' })));

        try {
            var result = await HFS.auditTail(60);
            var entries = (result && result.entries) || [];
            list.textContent = '';

            if (!entries.length) {
                list.appendChild(el('li', {}, el('span', { class: 'audit-target', text: '今天还没有记录。' })));
                return;
            }

            entries.slice().reverse().forEach(function (entry) {
                var time = String(entry.ts || '').slice(11, 19);
                var detail = entry.path || entry.detail || '';
                list.appendChild(el('li', {},
                    el('span', { class: 'audit-time', text: time }),
                    el('span', { class: 'audit-action', text: entry.action || '?' }),
                    el('span', { class: 'audit-user text-body-secondary', text: entry.user || '' }),
                    el('span', { class: 'audit-target', text: detail, title: detail })));
            });
        } catch (err) {
            list.textContent = '';
            list.appendChild(el('li', {}, el('span', { class: 'audit-target', text: err.message || '读取失败' })));
        }
    }

    /* ================================================================ 载入 / 保存 */

    function refreshHint() {
        if (!snapshot) return;
        $('#settingsHint').textContent = snapshot.persistence.saveDataSettings
            ? '改动保存后会写入 ' + (snapshot.persistence.settingsFile || 'hfs-settings.json') + '。'
            : '数据设置当前设为“不保存”：改动只在本次运行内生效。';
    }

    async function load() {
        if (loading) return;
        loading = true;
        setBusy(true, '读取设置…');

        try {
            snapshot = await HFS.getSettings();
            values = buildValues(snapshot);
            fillForm();
            renderOverview(snapshot);
            renderUsers(snapshot.users);
            refreshHint();
            await loadAddresses();
        } catch (err) {
            notify(err.message || '读取设置失败', 'danger');
        } finally {
            loading = false;
            setBusy(false);
        }
    }

    function setBusy(busy, text) {
        $('#settingsSave').disabled = busy;
        $('#settingsReload').disabled = busy;
        if (busy && text) $('#settingsHint').textContent = text;
        if (!busy) refreshHint();       // 否则底栏会一直停在"保存账号…"这种中间状态
    }

    async function save() {
        var patch;
        try {
            patch = collectPatch();
        } catch (err) {
            notify(err.message || '输入不合法', 'warning');
            return;
        }

        if (!Object.keys(patch).length) {
            notify('没有改动', 'secondary');
            return;
        }

        setBusy(true, '保存中…');
        try {
            var result = await HFS.updateSettings(patch);
            snapshot = result.settings || snapshot;
            values = buildValues(snapshot);
            fillForm();
            renderOverview(snapshot);

            if (result.restartRequired && result.restartRequired.length) {
                notify('已保存。需重启生效：' + result.restartRequired.join('、'), 'warning');
            } else if (result.saved) {
                notify('设置已保存', 'success');
            } else {
                notify('已生效（本次运行内），未写入配置文件', 'info');
            }

            // 让主界面重新拉一次 /api/config：上传上限、匿名只读这些会立刻影响界面
            global.dispatchEvent(new CustomEvent('hfs:settings-changed'));
        } catch (err) {
            notify(err.message || '保存失败', 'danger');
        } finally {
            setBusy(false);
        }
    }

    async function saveUsers() {
        if (!snapshot) return;

        setBusy(true, '保存账号…');
        try {
            var result = await HFS.updateUsers(collectUsers());
            snapshot.users = result.users || snapshot.users;
            renderUsers(snapshot.users);
            notify(result.saved ? '账号已保存' : '账号已生效（本次运行内）', result.saved ? 'success' : 'info');
            global.dispatchEvent(new CustomEvent('hfs:settings-changed'));
        } catch (err) {
            notify(err.message || '保存账号失败', 'danger');
        } finally {
            setBusy(false);
        }
    }

    async function changePassword() {
        var current = $('#pwCurrent').value;
        var next = $('#pwNew').value;
        var confirm = $('#pwConfirm').value;

        if (!current) { notify('请输入当前口令', 'warning'); return; }
        if (next.length < 8) { notify('新口令至少 8 位', 'warning'); return; }
        if (next !== confirm) { notify('两次输入的新口令不一致', 'warning'); return; }

        setBusy(true, '修改中…');
        try {
            await HFS.changePassword(current, next);
            $('#pwCurrent').value = '';
            $('#pwNew').value = '';
            $('#pwConfirm').value = '';

            // 旧令牌已作废：用新口令立刻换一张，用户不会莫名被踢回登录框
            try {
                var session = await HFS.login(HFS.getUsername(), next);
                HFS.setSession(session.token, session.username);
                notify('口令已修改，本设备已自动续期', 'success');
                global.dispatchEvent(new CustomEvent('hfs:settings-changed'));
            } catch (e) {
                HFS.clearSession();
                notify('口令已修改，请用新口令重新登录', 'warning');
                if (global.HFSUi && global.HFSUi.reload) global.HFSUi.reload();
            }
        } catch (err) {
            notify(err.message || '修改口令失败', 'danger');
        } finally {
            setBusy(false);
        }
    }

    async function uploadCertificate() {
        var input = $('#certFile');
        var file = input.files && input.files[0];
        if (!file) { notify('请先选择一个 PFX 文件', 'warning'); return; }

        setBusy(true, '上传证书…');
        try {
            var result = await HFS.uploadCertificate(file, $('#certFilePass').value);
            notify('证书已保存（重启后生效）：' + (result.subject || ''), 'success');
            input.value = '';
            $('#certFilePass').value = '';
            await load();
        } catch (err) {
            notify(err.message || '证书上传失败', 'danger');
        } finally {
            setBusy(false);
        }
    }

    /* ================================================================ 交互 */

    function switchTab(name) {
        $all('[data-settings-tab]').forEach(function (button) {
            var active = button.dataset.settingsTab === name;
            button.classList.toggle('active', active);
            button.setAttribute('aria-selected', active ? 'true' : 'false');
        });

        $all('[data-settings-pane]').forEach(function (pane) {
            pane.hidden = pane.dataset.settingsPane !== name;
        });

        // 审计面板只在切过去时拉一次：它是"最近发生了什么"，不需要随页面预加载
        if (name === 'security') loadAudit();
    }

    function bind() {
        $all('[data-settings-tab]').forEach(function (button) {
            button.addEventListener('click', function () { switchTab(button.dataset.settingsTab); });
        });

        $('#settingsSave').addEventListener('click', save);
        $('#settingsReload').addEventListener('click', load);

        // 下拉选完就把值写进输入框（而不是反过来绑定）：
        // 输入框始终是唯一真值，保存逻辑只认输入框，也就不存在两个来源打架
        $('#setBindPick').addEventListener('change', function () {
            if (!this.value) return;
            $('#setBind').value = this.value;
            syncBindPick();
        });
        $('#setBind').addEventListener('input', syncBindPick);

        var httpsModeNode = $('[data-patch="httpsMode"]');
        if (httpsModeNode) httpsModeNode.addEventListener('change', syncHttpsMode);

        $('#userAddBtn').addEventListener('click', function () {
            var box = $('#userList');
            var empty = $('.hfs-rule-empty', box);
            if (empty) empty.remove();
            box.appendChild(userCard(null));
        });
        $('#userSaveBtn').addEventListener('click', saveUsers);
        $('#pwSubmit').addEventListener('click', changePassword);
        $('#certUploadBtn').addEventListener('click', uploadCertificate);
        $('#auditRefresh').addEventListener('click', loadAudit);

        $('#settingsDrawer').addEventListener('show.bs.offcanvas', function () {
            // toast 固定在右下角，会正好压在抽屉底栏的"保存"上
            document.body.classList.add('hfs-settings-open');
            load().then(function () { switchTab('overview'); });
        });

        $('#settingsDrawer').addEventListener('hidden.bs.offcanvas', function () {
            document.body.classList.remove('hfs-settings-open');
        });
    }

    /* ================================================================ 对外 */

    var api = {
        /** 打开设置面板（只对管理员有意义，非管理员会被服务端 403 挡住） */
        open: function (tab) {
            boot.Offcanvas.getOrCreateInstance($('#settingsDrawer')).show();
            if (tab) switchTab(tab);
        },
        reload: load
    };

    function start() {
        bind();
        // 抽屉打开时才读服务端：设置属于"低频操作"，不必拖慢首屏
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }

    global.HFSSettings = api;
})(window);
