/* =============================================================================
   HFS API 客户端
   -----------------------------------------------------------------------------
   职责：只负责「和服务器说话」——拼 URL、带令牌、把各种失败归一成 ApiError。
   不碰 DOM，方便单独排查是接口问题还是渲染问题。
   ============================================================================= */
(function (global) {
    'use strict';

    var TOKEN_KEY = 'hfs_token';
    var USER_KEY = 'hfs_user';

    /** 统一的接口异常：status 为 0 表示网络层失败（断网 / 服务未启动） */
    function ApiError(message, status, body) {
        var err = Error.call(this, message);
        this.name = 'ApiError';
        this.message = message;
        this.status = status || 0;
        this.body = body || null;
        this.stack = err.stack;
    }
    ApiError.prototype = Object.create(Error.prototype);
    ApiError.prototype.constructor = ApiError;

    function getToken() {
        try { return global.localStorage.getItem(TOKEN_KEY) || ''; } catch (e) { return ''; }
    }

    function setSession(token, username) {
        try {
            if (token) global.localStorage.setItem(TOKEN_KEY, token);
            if (username) global.localStorage.setItem(USER_KEY, username);
        } catch (e) { /* 隐私模式下 localStorage 不可写，退化为「仅本次会话」 */ }
    }

    function clearSession() {
        try {
            global.localStorage.removeItem(TOKEN_KEY);
            global.localStorage.removeItem(USER_KEY);
        } catch (e) { /* ignore */ }
    }

    function getUsername() {
        try { return global.localStorage.getItem(USER_KEY) || ''; } catch (e) { return ''; }
    }

    /** 从响应体里挖出人能看懂的错误文案 */
    function extractMessage(body, status) {
        if (body && typeof body === 'object') {
            if (body.errors && typeof body.errors === 'object') {
                var first = Object.keys(body.errors)[0];
                if (first && body.errors[first] && body.errors[first].length) {
                    return String(body.errors[first][0]);
                }
            }
            if (body.detail) return String(body.detail);
            if (body.title) return String(body.title);
        }
        if (status === 429) return '尝试过于频繁，请稍后再试';
        if (status === 413) return '文件超过服务器允许的大小上限';
        if (status === 401) return '需要登录后才能执行此操作';
        if (status === 403) return '没有权限访问该路径';
        if (status === 404) return '目标不存在';
        return '请求失败（HTTP ' + status + '）';
    }

    function buildQuery(params) {
        var parts = [];
        Object.keys(params).forEach(function (key) {
            var value = params[key];
            if (value === undefined || value === null || value === '') return;
            parts.push(encodeURIComponent(key) + '=' + encodeURIComponent(value));
        });
        return parts.length ? '?' + parts.join('&') : '';
    }

    /**
     * 统一请求入口。
     * @param {string} path  以 /api 开头的路径
     * @param {object} opts  method / body(FormData|object) / signal
     */
    async function request(path, opts) {
        opts = opts || {};
        var headers = {};
        var token = getToken();
        if (token) headers['Authorization'] = 'Bearer ' + token;

        var body = opts.body;
        if (body && !(body instanceof FormData) && typeof body !== 'string') {
            headers['Content-Type'] = 'application/json';
            body = JSON.stringify(body);
        }

        var response;
        try {
            response = await fetch(path, {
                method: opts.method || 'GET',
                headers: headers,
                body: body,
                signal: opts.signal,
                credentials: 'same-origin',
                cache: 'no-store'
            });
        } catch (e) {
            if (e && e.name === 'AbortError') throw e;
            throw new ApiError('无法连接服务器，请检查服务是否在运行', 0, null);
        }

        if (response.status === 401 && token) {
            // 令牌过期/被换密钥：清掉本地登录态，避免前端一直拿着废票重试
            clearSession();
        }

        if (response.status === 204) return null;

        var contentType = response.headers.get('content-type') || '';
        var payload = null;
        if (contentType.indexOf('json') >= 0) {
            try { payload = await response.json(); } catch (e) { payload = null; }
        } else if (!response.ok) {
            try { payload = { title: (await response.text()).slice(0, 200) }; } catch (e) { payload = null; }
        }

        if (!response.ok) {
            throw new ApiError(extractMessage(payload, response.status), response.status, payload);
        }

        return payload;
    }

    function abortError() {
        var err = new ApiError('已取消', 0, null);
        err.name = 'AbortError';
        return err;
    }

    /** 连续这么久没有任何字节增长，就认为连接已死 */
    var STALL_TIMEOUT_MS = 15000;

    /** 停滞错误带 stalled 标记：调用方据此决定"原地重试"还是"报错退出" */
    function stallError() {
        var err = new ApiError('上传停滞：' + Math.round(STALL_TIMEOUT_MS / 1000) + ' 秒没有任何进度', 0, null);
        err.stalled = true;
        return err;
    }

    /**
     * 给上传 XHR 挂一个看门狗：连续 STALL_TIMEOUT_MS 没有字节增长就通知调用方。
     * <para>
     * 为什么需要它：半开连接（服务端断电、链路黑洞、NAT 表项失效）不会触发 onerror，
     * 请求会一直挂着，界面也就永远停在"上传中"。
     * 为什么不用 xhr.timeout：那是整个请求的总时长，慢链路上的大分片会被误杀——
     * "慢"和"死"是两件事，只有"长时间没有新字节"才是死的证据。
     * </para>
     * @returns {{feed: Function, stop: Function}} feed 传当前已发字节数，stop 清掉计时器
     */
    function watchStall(onStall) {
        var last = 0;
        var lastAt = Date.now();
        var timer = window.setInterval(function () {
            if (Date.now() - lastAt < STALL_TIMEOUT_MS) return;
            window.clearInterval(timer);
            onStall();
        }, 1000);

        return {
            feed: function (loaded) {
                if (loaded > last) { last = loaded; lastAt = Date.now(); }
            },
            stop: function () { window.clearInterval(timer); }
        };
    }

    /**
     * 发送一片。用 XHR 而不是 fetch：只有 XHR 能报告上传进度。
     * ctl 里存着当前 xhr，供 abort() 打断。
     */
    function putChunk(id, offset, blob, onProgress, ctl) {
        return new Promise(function (resolve, reject) {
            var xhr = new XMLHttpRequest();
            ctl.xhr = xhr;

            xhr.open('PUT', '/api/upload/' + encodeURIComponent(id) + '?offset=' + offset, true);
            xhr.setRequestHeader('Content-Type', 'application/octet-stream');

            var token = getToken();
            if (token) xhr.setRequestHeader('Authorization', 'Bearer ' + token);

            // 标记必须早于 abort()：abort 会同步触发 onabort，
            // 那时要能分清"用户取消"和"停滞超时"，否则会误报成已取消
            var stalled = false;
            var watch = watchStall(function () {
                stalled = true;
                try { xhr.abort(); } catch (e) { /* 已结束 */ }
                reject(stallError());
            });

            function finish() {
                watch.stop();
                ctl.xhr = null;
            }

            xhr.upload.onprogress = function (e) {
                if (!e.lengthComputable) return;
                watch.feed(e.loaded);
                if (onProgress) onProgress(e.loaded);
            };

            xhr.onload = function () {
                finish();
                var body = null;
                try { body = JSON.parse(xhr.responseText); } catch (e) { body = null; }

                if (xhr.status >= 200 && xhr.status < 300) {
                    resolve(body || {});
                } else {
                    if (xhr.status === 401) clearSession();
                    reject(new ApiError(extractMessage(body, xhr.status), xhr.status, body));
                }
            };

            xhr.onerror = function () {
                finish();
                reject(new ApiError('网络中断，上传未完成', 0, null));
            };

            xhr.onabort = function () {
                finish();
                reject(stalled ? stallError() : abortError());
            };

            xhr.send(blob);
        });
    }

    // ============================ 秒传指纹 ============================

    // SHA-256 的常量表。用纯 JS 实现而不是 crypto.subtle：
    // HFS 主要跑在内网 http:// 上，而 SubtleCrypto 只在安全上下文（https / localhost）里存在，
    // 用它在局域网里会直接抛错——秒传等于对最需要它的场景失效。
    var SHA256_K = new Uint32Array([
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2
    ]);

    function rotr(x, n) { return (x >>> n) | (x << (32 - n)); }

    function sha256Hex(bytes) {
        var H = new Uint32Array([
            0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
            0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19
        ]);

        var length = bytes.length;
        var padded = new Uint8Array((((length + 9) + 63) >> 6) << 6);
        padded.set(bytes);
        padded[length] = 0x80;

        var view = new DataView(padded.buffer);
        view.setUint32(padded.length - 8, Math.floor(length / 536870912), false);
        view.setUint32(padded.length - 4, (length * 8) >>> 0, false);

        var w = new Uint32Array(64);

        for (var offset = 0; offset < padded.length; offset += 64) {
            for (var t = 0; t < 16; t++) w[t] = view.getUint32(offset + t * 4, false);
            for (t = 16; t < 64; t++) {
                var s0 = rotr(w[t - 15], 7) ^ rotr(w[t - 15], 18) ^ (w[t - 15] >>> 3);
                var s1 = rotr(w[t - 2], 17) ^ rotr(w[t - 2], 19) ^ (w[t - 2] >>> 10);
                w[t] = (w[t - 16] + s0 + w[t - 7] + s1) >>> 0;
            }

            var a = H[0], b = H[1], c = H[2], d = H[3];
            var e = H[4], f = H[5], g = H[6], h = H[7];

            for (t = 0; t < 64; t++) {
                var S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
                var ch = (e & f) ^ (~e & g);
                var temp1 = (h + S1 + ch + SHA256_K[t] + w[t]) >>> 0;
                var S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
                var maj = (a & b) ^ (a & c) ^ (b & c);
                var temp2 = (S0 + maj) >>> 0;

                h = g; g = f; f = e; e = (d + temp1) >>> 0;
                d = c; c = b; b = a; a = (temp1 + temp2) >>> 0;
            }

            H[0] = (H[0] + a) >>> 0; H[1] = (H[1] + b) >>> 0;
            H[2] = (H[2] + c) >>> 0; H[3] = (H[3] + d) >>> 0;
            H[4] = (H[4] + e) >>> 0; H[5] = (H[5] + f) >>> 0;
            H[6] = (H[6] + g) >>> 0; H[7] = (H[7] + h) >>> 0;
        }

        var hex = '';
        for (var i = 0; i < 8; i++) hex += H[i].toString(16).padStart(8, '0');
        return hex;
    }

    /**
     * 文件指纹：与服务端 FileFingerprint 完全同一算法。
     * size 的 8 字节小端 + 前 256KB + 后 256KB 的 SHA-256，只读 512KB，GB 级文件也很快。
     * @returns {Promise<string>} 64 位十六进制
     */
    async function fileFingerprint(file) {
        var SAMPLE = 256 * 1024;
        var headLength = Math.min(file.size, SAMPLE);
        var tailStart = Math.max(headLength, file.size - SAMPLE);
        var tailLength = file.size - tailStart;

        var buffer = new Uint8Array(8 + headLength + tailLength);
        var sizeView = new DataView(buffer.buffer);
        sizeView.setUint32(0, file.size >>> 0, true);
        sizeView.setUint32(4, Math.floor(file.size / 4294967296), true);

        if (headLength > 0) {
            buffer.set(new Uint8Array(await file.slice(0, headLength).arrayBuffer()), 8);
        }
        if (tailLength > 0) {
            buffer.set(
                new Uint8Array(await file.slice(tailStart, tailStart + tailLength).arrayBuffer()),
                8 + headLength);
        }

        return sha256Hex(buffer);
    }

    var api = {
        ApiError: ApiError,
        getToken: getToken,
        getUsername: getUsername,
        setSession: setSession,
        clearSession: clearSession,

        /** 运行时配置（大小上限、搜索条数等） */
        getConfig: function () {
            return request('/api/config');
        },

        /** 目录清单。path 为 "/" 或空时即根目录 */
        list: function (path, options) {
            options = options || {};
            // 统一走 /folder：/root 只是它的别名，前端两条路径会让"根目录筛选"
            // 这类差异变成只有部分场景才复现的怪 bug
            return request('/api/filesystem/folder' + buildQuery({
                path: path || '/',
                sort: options.sort,
                desc: options.desc ? 'true' : 'false',
                page: options.page,
                pageSize: options.pageSize,
                filter: options.filter
            }));
        },

        /** 递归搜索 */
        search: function (pattern, path, signal) {
            return request('/api/filesystem/search' + buildQuery({ pattern: pattern, path: path || '/' }),
                { signal: signal });
        },

        /** 下载/预览直链（浏览器自带 Range 与断点续传） */
        downloadUrl: function (path) {
            return '/api/filesystem/download' + buildQuery({ path: path });
        },

        login: function (username, password) {
            return request('/api/auth/login', { method: 'POST', body: { username: username, password: password } });
        },

        me: function () {
            return request('/api/auth/me');
        },

        mkdir: function (path) {
            return request('/api/filesystem/mkdir' + buildQuery({ path: path }), { method: 'POST' });
        },

        rename: function (path, newName) {
            return request('/api/filesystem/rename' + buildQuery({ path: path, newName: newName }), { method: 'POST' });
        },

        remove: function (path) {
            return request('/api/filesystem' + buildQuery({ path: path }), { method: 'DELETE' });
        },

        /**
         * 上传单个文件（整包 POST）。
         * 用 XHR 而不是 fetch：只有 XHR 能拿到上传进度（fetch 的上传流在浏览器里尚未普及）。
         * @returns {{promise: Promise, abort: Function}}
         */
        upload: function (file, targetPath, onProgress) {
            var xhr = new XMLHttpRequest();
            var promise = new Promise(function (resolve, reject) {
                var form = new FormData();
                form.append('file', file, file.name);
                form.append('path', targetPath || '/');

                xhr.open('POST', '/api/filesystem/upload', true);
                var token = getToken();
                if (token) xhr.setRequestHeader('Authorization', 'Bearer ' + token);

                // 整包上传同样会卡在半开连接上；它没有断点，所以只报错不重试
                var stalled = false;
                var watch = watchStall(function () {
                    stalled = true;
                    try { xhr.abort(); } catch (e) { /* 已结束 */ }
                    reject(stallError());
                });

                xhr.upload.onprogress = function (e) {
                    if (!e.lengthComputable) return;
                    watch.feed(e.loaded);
                    if (onProgress) onProgress(e.loaded, e.total);
                };

                xhr.onload = function () {
                    watch.stop();
                    var body = null;
                    try { body = JSON.parse(xhr.responseText); } catch (e) { body = null; }
                    if (xhr.status >= 200 && xhr.status < 300) {
                        if (onProgress) onProgress(file.size, file.size);
                        resolve(body);
                    } else {
                        if (xhr.status === 401) clearSession();
                        reject(new ApiError(extractMessage(body, xhr.status), xhr.status, body));
                    }
                };

                xhr.onerror = function () {
                    watch.stop();
                    reject(new ApiError('网络中断，上传未完成', 0, null));
                };

                xhr.onabort = function () {
                    watch.stop();
                    reject(stalled ? stallError() : abortError());
                };

                xhr.send(form);
            });

            return {
                promise: promise,
                abort: function () { try { xhr.abort(); } catch (e) { /* ignore */ } }
            };
        },

        /** 文件夹打包下载直链 */
        zipUrl: function (path) {
            return '/api/filesystem/zip' + buildQuery({ path: path });
        },

        /** 移动 / 剪切到另一个目录 */
        move: function (from, to) {
            return request('/api/filesystem/move' + buildQuery({ from: from, to: to }), { method: 'POST' });
        },

        // ------------------------------------------------------------ 设置（仅管理员）

        /** 读取完整设置快照（含运行期事实、安全提示、账号列表） */
        getSettings: function () {
            return request('/api/settings');
        },

        /** 局部更新：只传改过的字段，null/缺省表示"没改" */
        updateSettings: function (patch) {
            return request('/api/settings', { method: 'PUT', body: patch });
        },

        /** 全量替换普通账号（管理员不在其中，改管理员口令走 changePassword） */
        updateUsers: function (users) {
            return request('/api/settings/users', { method: 'PUT', body: { users: users } });
        },

        /** 修改自己的口令。成功后所有旧令牌失效，调用方必须重新登录。 */
        changePassword: function (currentPassword, newPassword) {
            return request('/api/settings/password', {
                method: 'POST',
                body: { currentPassword: currentPassword, newPassword: newPassword }
            });
        },

        /** 上传 PFX 证书（服务端会先试加载，口令不对当场 400） */
        uploadCertificate: function (file, password) {
            var form = new FormData();
            form.append('file', file, file.name);
            form.append('password', password || '');
            return request('/api/settings/certificate', { method: 'POST', body: form });
        },

        /** 审计日志尾部 */
        auditTail: function (lines) {
            return request('/api/settings/audit' + buildQuery({ lines: lines || 100 }));
        },

        /**
         * 本机可用监听地址（含 IPv6）。
         * 桌面端调的是同一段服务端枚举逻辑，避免"网页能选 IPv6、客户端选不到"
         * 这种同一件事两套答案的情况。
         */
        getAddresses: function () {
            return request('/api/system/addresses');
        },

        /** 传输池快照：在传 / 排队 / 限额 / 累计计数 */
        getTransfers: function () {
            return request('/api/transfers');
        },

        /** 上传传输池快照（结构与 getTransfers 一致；普通用户只看自己） */
        getUploads: function () {
            return request('/api/transfers/uploads');
        },

        /** 取消一条在传的传输（管理员可取消任何人，普通用户只能取消自己的） */
        cancelTransfer: function (id) {
            return request('/api/transfers/' + encodeURIComponent(id), { method: 'DELETE' });
        },

        /**
         * 断点续传上传。
         * 服务端按"同目标 + 同大小 + 同用户"复用已有会话，所以刷新页面后重传同一文件
         * 会自动从断点接着走，客户端不需要自己记 uploadId。
         * @returns {{promise: Promise, abort: Function}}
         */
        uploadResumable: function (file, targetPath, onProgress, onNotice) {
            var ctl = { aborted: false, xhr: null };

            var promise = (async function () {
                // 先报指纹换秒传机会：命中则服务端直接复制，下面整段分片逻辑都不会执行
                var fingerprint = null;
                try {
                    fingerprint = await fileFingerprint(file);
                } catch (e) {
                    // 读文件失败（权限/已被移走）就让服务端按普通上传处理
                    fingerprint = null;
                }

                if (ctl.aborted) throw abortError();

                var info = await request('/api/upload/init', {
                    method: 'POST',
                    body: {
                        path: targetPath,
                        name: file.name,
                        size: file.size,
                        fingerprint: fingerprint
                    }
                });

                if (info.instant) {
                    if (onProgress) onProgress(file.size, file.size);
                    return { name: info.name, path: info.path, size: info.size, instant: true };
                }

                var offset = Math.max(0, Math.min(info.offset || 0, file.size));
                var chunkSize = info.chunkSize > 0 ? info.chunkSize : 8 * 1024 * 1024;

                if (onProgress && offset > 0) onProgress(offset, file.size);

                var resyncs = 0;
                var stalls = 0;
                while (offset < file.size) {
                    if (ctl.aborted) throw abortError();

                    var end = Math.min(offset + chunkSize, file.size);
                    var blob = file.slice(offset, end);
                    var start = offset;

                    try {
                        var result = await putChunk(info.id, start, blob, function (loaded) {
                            if (onProgress) onProgress(Math.min(start + loaded, file.size), file.size);
                        }, ctl);

                        offset = typeof result.offset === 'number' ? result.offset : end;
                        resyncs = 0;
                        stalls = 0;
                    } catch (err) {
                        // 停滞是"连接死了"，不是"这一片有问题"：offset 没动，
                        // 重发同一片就是续传；服务端若其实已收到一部分，下一次会回 409
                        // 并带回真实长度。只重试一次——再不通就交给用户，断点还在。
                        if (err && err.stalled) {
                            if (++stalls > 1) {
                                var gaveUp = new ApiError(
                                    '上传停滞：网络似乎已中断。已传部分保留，重新上传同一个文件即可续传', 0, null);
                                gaveUp.stalled = true;
                                throw gaveUp;
                            }
                            if (onNotice) onNotice({ type: 'stalled' });
                            continue;
                        }

                        // 409 = 服务端进度与本地偏移对不上（比如上一次分片其实写成功了）。
                        // 按服务端回报的长度重同步，而不是整包重来。
                        if (err && err.status === 409 && err.body && typeof err.body.offset === 'number') {
                            if (++resyncs > 8) throw err;
                            offset = err.body.offset;
                            continue;
                        }
                        throw err;
                    }
                }

                var done = await request('/api/upload/' + encodeURIComponent(info.id) + '/complete', { method: 'POST' });
                if (onProgress) onProgress(file.size, file.size);
                return done;
            })();

            return {
                promise: promise,
                abort: function () {
                    ctl.aborted = true;
                    try { if (ctl.xhr) ctl.xhr.abort(); } catch (e) { /* ignore */ }
                }
            };
        }
    };

    global.HFS = api;
})(window);
