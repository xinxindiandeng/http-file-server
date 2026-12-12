/* login.html 的跳转脚本。
   放在独立文件里而不是内联 <script>：CSP 是 script-src 'self'，内联脚本会被直接拦掉。 */
(function () {
    'use strict';
    var target = 'index.html#login';
    if (window.location.replace) window.location.replace(target);
    else window.location.href = target;
})();
