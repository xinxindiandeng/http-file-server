# HFS · HTTP 文件服务器

一个用 .NET 10 写的文件服务器：**控制台服务 + 桌面客户端 + 浏览器界面**，把本地目录直接变成可浏览、可上传、可打包下载的网站。

> 独立实现。参考了 [rejetto/hfs](https://github.com/rejetto/hfs) 的功能面（26 项能力），但代码全部重写，
> 不包含上游任何源码。与本项目的设计取舍、已知差距见 [docs/审计与改造报告.md](docs/审计与改造报告.md)。

[![build](https://github.com/xinxindiandeng/http-file-server/actions/workflows/build.yml/badge.svg)](https://github.com/xinxindiandeng/http-file-server/actions/workflows/build.yml)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)
![Avalonia](https://img.shields.io/badge/Avalonia-11.3-8B44AC)
![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-0078D6)
![License](https://img.shields.io/badge/license-MIT-green)

---

## 功能

| 分区 | 能力 |
| --- | --- |
| **文件服务** | 目录浏览（服务端分页/排序/过滤）、递归搜索、断点续传下载（`Range` / `ETag` / `304`）、分片上传与跨进程续传、同内容秒传、文件夹流式打包 ZIP、改名 / 移动 / 删除、图片音视频 PDF 页内预览、`descript.ion` 注释 |
| **组织与权限** | 多账号；按路径的读写删权限（最长前缀匹配）；把任意磁盘目录挂到共享根下（虚拟目录）；按 Host 分流的虚拟主机；匿名只读开关 |
| **传输控制** | 下载并发池：全局上限 + 每用户上限 + 有界队列 + 排队超时（超限返回 `503` + `Retry-After`，**不断连**）；上传/下载双向限速；所有限额可在运行中热更新 |
| **安全** | PBKDF2 口令哈希、改口令即吊销全部令牌、登录失败锁定 + 接口限流、路径穿越防护、HTML/SVG/JS 默认强制下载、HTTPS（自签或自带 PFX）、地理防火墙、操作审计、可信反向代理 |
| **桌面客户端** | 侧栏五页（概览 / 文件 / 传输 / 日志 / 设置）、文件树与下载清单、拖拽上传、按身份预览可见范围、托盘常驻与"关闭到托盘"、后台运行 |
| **运维** | Web 设置抽屉与桌面设置页（网络、传输、安全、账号、持久化）、实时传输监控、运行日志、插件宿主（投放 dll 即加载）、DDNS 自动更新、Web 端多语言 |

## 界面

桌面客户端（Avalonia，截图是真跑起来截的，不是设计稿）：

| 概览 | 文件 |
| --- | --- |
| ![概览](docs/images/desktop-overview.png) | ![文件](docs/images/desktop-files.png) |

![设置](docs/images/desktop-settings.png)

浏览器端是 Bootstrap 5 的响应式界面：磨砂玻璃主题、明暗两套配色、移动端表格折成卡片，管理入口在顶栏的「设置」抽屉。以下截图同样来自真实运行的服务。

| 文件列表 | 图片预览 |
| --- | --- |
| ![文件列表](docs/images/web-files.png) | ![图片预览](docs/images/web-preview-image.png) |

| 文本预览 | 页内搜索（Ctrl+F） |
| --- | --- |
| ![文本预览](docs/images/web-preview-text.png) | ![页内搜索](docs/images/web-preview-search.png) |

| 上传队列 | 传输监控 |
| --- | --- |
| ![上传队列](docs/images/web-upload.png) | ![传输监控](docs/images/web-transfers.png) |

| 设置（管理员） | 暗色主题 |
| --- | --- |
| ![设置](docs/images/web-settings.png) | ![暗色主题](docs/images/web-dark.png) |

| 管理员登录 | 移动端（390 × 844） |
| --- | --- |
| ![登录](docs/images/web-login.png) | <img src="docs/images/web-mobile.png" width="240" alt="移动端"> |

## 项目结构

| 项目 | 职责 |
| --- | --- |
| `src/HFS.Core` | 虚拟路径 → 物理路径、文件系统操作、上传会话、下载调度器、限速流。零第三方依赖，不知道 HTTP 的存在 |
| `src/HFS.Bootstrapper` | ASP.NET Core 宿主：控制器、认证授权、设置持久化、审计、插件装配、`wwwroot` 前端 |
| `src/HFS.Server` | 控制台入口：解析配置、启动宿主、打印摘要、退出码 |
| `src/HFS.Desktop` | Avalonia 桌面客户端，进程内直接托管同一个宿主 |
| `src/HFS.Plugins.Abstractions` | 插件契约（只依赖 `IServiceCollection` / `IApplicationBuilder`） |
| `tests/HFS.Checks` | 零依赖断言程序，290 条断言：文件名/权限/账号目录/监听地址解析/条件请求/上传会话（含取消并发）/下载队列/目录可见性/秒传与内容索引/插件/虚拟主机/设置更新/证书/审计尾读/路径规范化/口令哈希/登录锁定，另加边界与恶意输入、调度器并发与超时、GC 分配预算、令牌与口令原语 |

```
HFS.slnx
src/  ── Core / Bootstrapper / Server / Desktop / Plugins.Abstractions
tests/HFS.Checks
docs/ ── 审计与改造报告、上游 HFS 3 架构参考
tools/ ── 条件请求自检脚本（PowerShell）
```

## 快速开始

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download)。仓库不含任何构建产物与运行数据。

```bash
git clone https://github.com/xinxindiandeng/http-file-server.git
cd http-file-server
dotnet build HFS.slnx
```

**方式一：控制台服务**

```bash
dotnet run --project src/HFS.Server
```

启动后会打印数据目录、共享目录、监听地址与账号摘要。浏览器打开 <http://127.0.0.1:8080>，
默认管理员 `admin` / `admin` —— **先改口令**（顶栏「设置 → 安全」或桌面端设置页）。

**方式二：桌面客户端**

```bash
dotnet run --project src/HFS.Desktop
```

桌面端自带服务，不需要另外起 `HFS.Server`；关闭窗口默认收进托盘，服务继续运行。

**发布**

```bash
# 服务端（框架依赖，实测 34 个文件 / 2.5 MB）
dotnet publish src/HFS.Server -c Release -o dist/server

# 桌面端（Windows x64 单目录，实测 63 个文件 / 28 MB）
dotnet publish src/HFS.Desktop -c Release -r win-x64 -o dist/desktop
```

产物是自包含的一次性目录：`wwwroot`（含 `lib/` 下的 Bootstrap 与图标字体）、`appsettings.json`
都在里面，**不需要再额外拷静态资源**。整个目录复制到目标机器后直接运行 `HFS.Server.exe`
（或 `HFS.Desktop.exe`）即可；运行期数据默认写到程序目录下的 `data/`，目标目录只读时用
`HFS_DATA_DIR` 指到可写位置——首次启动日志会打印实际生效的数据目录与共享目录，用它确认。

打 tag 即出正式包：`.github/workflows/release.yml` 在 `v*` 标签上发布 Windows / Linux / macOS 的
服务端与桌面端（6 个包），打成 zip / tar.gz 并发到 GitHub Release（附 `SHA256SUMS.txt`）。
三平台的功能一致性结果仍以 `build.yml` 的 `ci-reports` 报告为准，release 工作流只负责"能拿走的东西"。

```bash
git tag v1.0.0 && git push origin v1.0.0
```

## 配置

配置有三层，后者覆盖前者：**内置默认值 → `appsettings.json` → 环境变量**。
环境变量用 `HFS_Hfs__` 前缀，双下划线表示层级，例如：

```bash
HFS_Hfs__Port=9000
HFS_Hfs__BindAddress=127.0.0.1
HFS_Hfs__MaxConcurrentDownloads=16
```

常用项（完整清单见 `src/HFS.Bootstrapper/appsettings.json`）：

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `RootPath` | `./root_share` | 共享根目录 |
| `Port` / `BindAddress` | `8080` / `*` | 监听端口与地址。地址只认 IP 或 `*`，**填域名会启动失败** |
| `PublicHost` | 空 | 对外访问域名，只影响生成出的链接，不改变监听 |
| `AdminUser` | `admin` / `admin` | 首次启动的管理员，务必修改 |
| `VirtualFolders` | 空 | 虚拟目录：`[{"Name":"docs","Path":"D:/docs"}]` |
| `HttpsEnabled` / `HttpsPort` | `false` / `8443` | HTTPS 与端口 |
| `CertificatePath` | 空 | PFX 路径；留空则自动生成自签证书 |
| `MaxConcurrentDownloads` | `8` | 全局同时下载数 |
| `MaxDownloadsPerUser` | `3` | 每用户同时下载数 |
| `MaxQueuedDownloads` | `64` | 队列长度，满了直接 503 |
| `DownloadQueueTimeoutSeconds` | `30` | 排队超时，超时返回 503 + `Retry-After` |
| `MaxDownloadSpeed` / `MaxUploadSpeed` | `0` | 限速（字节/秒），`0` 为不限 |
| `RateLimitPerMinute` | `600` | 每 IP 每分钟请求上限，`0` 关闭 |
| `TrustedProxies` | 空 | 可信反代地址（IP/CIDR），只有列在这里才采信 `X-Forwarded-For` |

运行期数据（配置快照、JWT 密钥、证书、日志、上传临时文件）统一放在**数据目录**：
默认是程序目录下的 `data/`，用 `HFS_DATA_DIR` 可以指到别处。程序目录只读时会自动退到
`%LOCALAPPDATA%\HFS`。

`BindAddress` 支持 `*`（所有 IPv4 接口）、`::`（双栈）、`0.0.0.0`、`127.0.0.1`、`::1`、`localhost`，
也可以填具体网卡 IP。**不能填域名**：绑定发生在 socket 层，域名属于对外展示，请用 `PublicHost`。

## HTTP API

除登录外都需要 `Authorization: Bearer <token>`（`POST /api/auth/login` 获取）。

| 资源 | 端点 |
| --- | --- |
| 认证 | `POST /api/auth/login`、`GET /api/auth/me` |
| 文件 | `GET /api/filesystem/folder`、`GET /api/filesystem/download`、`GET /api/filesystem/search`、`GET /api/filesystem/zip` |
| 写操作 | `POST /api/filesystem/mkdir`、`POST /api/filesystem/rename`、`POST /api/filesystem/move`、`POST /api/filesystem/upload`、`DELETE /api/filesystem` |
| 分片上传 | `POST /api/upload/init`、`PUT /api/upload/{id}`、`POST /api/upload/{id}/complete`、`DELETE /api/upload/{id}`、`GET /api/upload/jobs` |
| 设置 | `GET /api/settings`、`PUT /api/settings`、`PUT /api/settings/users`、`POST /api/settings/password`、`POST /api/settings/certificate`、`GET /api/settings/audit` |
| 系统 | `GET /api/config`（匿名可读，安全事实字段仅管理员返回）；`GET /api/system/addresses`、`GET /api/system/plugins`（需管理员） |
| 传输 | `GET /api/transfers`、`GET /api/transfers/uploads`、`GET /api/transfers/stats`、`DELETE /api/transfers/{id}` |

下载限流时返回 `503`，带 `Retry-After`，响应体里有 `reason`：
`too-many-transfers`（配额或队列已满，立刻重试没意义）与 `queue-timeout`（排了太久，可以重试）。

## 测试

```bash
# 纯逻辑断言：文件名边界、权限、上传会话、调度器并发与超时、GC 分配预算、口令与令牌
dotnet run --project tests/HFS.Checks            # 290 条断言，失败即退出码 1

# 功能面断言：进程内起真实 Kestrel，真的走 HTTP；http 模式另含安全/多用户/并发/性能审计组
dotnet run --project tests/HFS.Portability -- http    # 119 条
dotnet run --project tests/HFS.Portability -- https   # 5 条

# 条件请求与 Range 的端到端自检（PowerShell）
pwsh -File tools/check-conditional-get.ps1
```

`tests/HFS.Portability` 覆盖两个方向：

- **平台无关**（三平台必须给出完全相同的状态码与字节）：静态页、目录清单、下载 /
  Range / 304 / HEAD、目录打包、搜索、鉴权与设置快照、multipart 与分片续传上传、
  重命名 / 移动 / 删除、8 MB 文件哈希、4 路并发下载。
- **平台相关**（按文件系统实测能力断言，并在报告里标成 `diff`）：大小写敏感、
  文件名非法字符集（`: ` 在 Windows 非法、POSIX 合法）、260 字符长路径上限。

`-- http` 模式在功能断言之后还跑一组**压力与安全审计**（`tests/HFS.Portability/ChecksAudit.cs`）：
令牌篡改与穿越变体、上传 HTML 的附件化、并发上传同偏移 / 并发建目录 / 并发改名 / 8 路同文件下载、
1000 文件目录的 p50/p95/p99、搜索上限、8 MB 吞吐、304 价格、单次请求的服务端分配量与 Gen2 回收、
线程池与线程数。指标写进报告但不作判定——不同平台的绝对性能不可比，紧阈值只会制造偶发红。

还有一组**长期稳定性**断言，专门回答"跑久了会不会涨"和"规模变大是不是按平方恶化"：
同一份代码在 1000 与 5000 个文件的目录上各取中位耗时，断言放大 5 倍时耗时增长小于 12 倍
（O(n²) 会到 ~25 倍）；然后连打 1500 次混合请求（列举 / 下载 / HEAD / 搜索 / 读设置），
强制 GC 后比较托管堆与句柄数。本机实测：1.4 ms → 9.6 ms（6.8 倍）、1500 次请求共 1.97 s、
托管堆增量 0.06 MB、句柄 +1。

同一模式里还有一组**多用户**断言（`tests/HFS.Portability/ChecksMultiUser.cs`）：管理员现建两个受限账号，
各自登录后交叉读、交叉写、并发上传、12 路混合并发下载，再验证"改口令只踢自己"、
"`write` 不含 `delete`"、"受限账号碰不到管理接口"、审计能追到人，最后把账号表恢复干净。
单账号用例永远发现不了这类串号问题。

`.github/workflows/build.yml` 在 `windows-latest` / `ubuntu-latest` / `macos-latest`
三平台上跑同一份矩阵：编译 → 纯逻辑自检 → HTTP 探针 → HTTPS 探针；Linux 上再加一步
桌面端无头启动冒烟（xvfb 里跑桌面端，靠 `HFS_DESKTOP_SHOT` 自检钩子把窗口渲成 png，
没有 png 或报错文件非空即失败——它证明的是"窗口真的画出来了"，而不是"进程没崩"）。
每个平台的探针报告（markdown 进 job summary，json 作 artifact）都会列出该平台
实测的文件系统能力与逐条断言结果，所以"是否一致"是可以逐条对照的，而不是一句"应该没问题"。

macOS 那一格按**尽力而为**处理：托管跑手经常排队十几分钟仍分不到机器就被取消（`steps=0`、
`runner` 为空），这是容量问题不是代码问题，所以它失败不会把整条流水线染红；跑成了照样进报告。
Windows / Linux 是硬性门槛，两个都绿才算过。

### 查看最新的三平台报告（无需登录）

Actions 的 job 日志与 artifact 下载都要求认证，公开仓库也一样——结果是"CI 绿了"看得到、
"每条断言的具体数值"却取不回。所以汇总 job 会把合并报告强制推送到 `ci-reports` 分支，
它只是一份普通文件，直接看就行：

<https://raw.githubusercontent.com/xinxindiandeng/http-file-server/ci-reports/summary.md>

```bash
curl -sL https://raw.githubusercontent.com/xinxindiandeng/http-file-server/ci-reports/summary.md
# 走 API 也可以（局域网里 raw 被拦时更稳）：
curl -s "https://api.github.com/repos/xinxindiandeng/http-file-server/contents/summary.md?ref=ci-reports" \
  -H 'Accept: application/vnd.github+json' \
  | python -c "import sys,json,base64;print(base64.b64decode(json.load(sys.stdin)['content']).decode())"
```

报告里每个平台一张「平台事实」表 + 一张逐条断言表，三节对照即可判断差异是平台能力还是实现缺陷。
注意「平台事实」是用 .NET 的文件 API 实测的（即服务端视角）：例如 Windows 上 `CON.txt`
在 .NET 里能落成普通文件（`\\?\` 前缀绕过设备解析），但资源管理器仍视作设备名——
这也是保留设备名统一加 `_` 前缀的原因：规则与平台无关，共享目录里不会出现只有 .NET 打得开的文件名。

桌面客户端（Avalonia）在三平台都能编译，但托盘、最小化到后台、窗口尺寸这些
只在 Windows 上做过人工验收；其余平台目前只保证服务端与浏览器界面一致。

开发期还维护了一套 Python 端到端探针（并发池、绑定矩阵、浏览器交互、大文件、多开压测），
它们依赖固定端口与本机 Chrome，属于本地验收工具，未纳入本仓库；结论与命令记录在
[docs/审计与改造报告.md](docs/审计与改造报告.md)。

## 许可

[MIT](LICENSE)。`demo/` 下若存在上游 rejetto/hfs 源码，仅为本地对照阅读，不参与构建，
也不在本仓库的许可范围内。
