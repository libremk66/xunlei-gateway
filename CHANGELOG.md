# 变更记录

## v0.4.0 — 2026-12-23

### 新增
- 零配置部署：只需一个 `docker-compose.yaml` 即可启动，不再需要 `.env` 与手工填写密钥。
- 首次启动自动生成 `CREDENTIAL_MASTER_KEY`、`WORKER_TOKEN`、`FEISHU_BRIDGE_TOKEN`、`GATEWAY_API_KEY`，
  保存到数据目录 `secrets/`（权限 600）；登录 worker 与飞书 sidecar 从同一数据目录只读读取。

### 变更
- `docker-compose.yaml` 精简为单文件：端口 `PORT`、数据目录 `DATA_DIR`、`PUID/PGID`、`TZ`、`IMAGE_TAG`
  都有默认值，按需改 compose 顶部几行即可；`.env` 变为可选的高级覆盖（`.env.example` 同步精简）。
- 飞书 sidecar 在 WebUI 尚未保存飞书 App 配置时等待而不是崩溃重启。
- 迅雷认证模式默认 `token`（未设置 `XUNLEI_AUTH_MODE` 时）。

### 升级说明
- 已有部署（`.env` 或环境变量中已有密钥）无需改动：显式设置的环境变量仍优先于自动生成。
- 新部署直接 `docker compose up -d` 即可；API Key 在 `<数据目录>/secrets/api_key`。
- 数据库无迁移。

## v0.3.0 — 2026-12-23

### 新增
- 迅雷账号页新增「网页登录」：网关页面内嵌浏览器画面（截图流 + 点击/拖拽/键盘输入转发），
  支持短信验证码、图片 / 滑块验证，不再依赖宿主机桌面、X11 或 Xauthority。
- 加任务支持 `.torrent` 种子文件：本地上传后解析 bencode `info` 字典计算 infohash 生成磁力，
  不修改迅雷接口；WebUI「加任务」表单与 `POST /api/v1/torrent/magnet` 均可使用。

### 变更
- 登录 worker 一律无头运行：移除 `XAUTHORITY_HOST`、`WORKER_DISPLAY`、`WORKER_XAUTHORITY`、
  `WORKER_HEADLESS`、`WORKER_MANUAL_LOGIN` 配置与 `scripts/refresh-xauth.sh`、X11 socket 挂载；
  短信登录若遇到图片 / 滑块验证会自动切到页面内浏览器，由用户完成后继续。
- 原「有头 / 人工验证」按钮更名为「网页登录」（`StartInteractiveLogin`，旧 `StartManualLogin` 仍兼容）。
- `Download` 页面表单改为 `multipart/form-data`，支持上传 `.torrent`。

### 升级说明
- 部署变量 `XAUTHORITY_HOST`、`WORKER_DISPLAY`、`WORKER_XAUTHORITY`、`WORKER_HEADLESS`、
  `WORKER_MANUAL_LOGIN` 已不再使用，可从 `.env` / Stack env 删除；不删也无影响。
- compose / Portainer stack 不再挂载 `/tmp/.X11-unix` 与 Xauthority，worker 无需宿主机桌面环境。
- 升级请重新拉取 `v0.3.0` 镜像并重建三个容器；数据库无迁移。

## v0.2.1 — 2026-10-29

### 新增
- 设置页新增「迅雷签名盐链」：可保存/清除 `XUNLEI_ALGORITHMS`，保存后下一次 API 请求立即生效。
- `/healthz` 与 `/api/v1` 的 `configured` 改为按当前有效配置动态计算；全新部署可在 WebUI 完成盐链和迅雷登录。

### 变更
- Portainer Stack / `.env.example` 默认 `XUNLEI_AUTH_MODE=token`；`XUNLEI_CLIENT_ID` 有默认值。
- 设置页各表单错误提示隔离，避免跨表单重复显示。

### 升级说明
- 无数据库迁移；已有 env algorithms/token/device 继续生效，WebUI 保存的盐链优先于 env。

## v0.2.0 — 2026-10-29

### 新增
- 加任务弹窗：仪表盘设备行直接打开，保留分析/文件勾选/提交完整流程。
- 设备页合并到仪表盘；导航精简为仪表盘 / 任务 / 迅雷账号 / 设置。
- 飞书设置页：App ID / App Secret / Allowed Open ID / API Base 保存到数据库；sidecar 自动拉取并重连。
- 全站 logo 与 favicon 统一。

### 变更
- 移除页脚；GitHub 图标与版本移到顶栏，用户名只在退出按钮悬浮显示。
- `/Devices` 302 到仪表盘；`/Download` 保留为完整页面回退。
- 飞书 `.env` 配置继续作为回退；Bridge Token 仍由部署环境管理。

### 修复
- 飞书配置以 DataProtection 加密后存为 TEXT，修复读取为空的问题。
- 设置页多表单改用可空绑定，避免密码表单与飞书表单交叉校验。

### 升级说明
- 新增 `feishu_settings` 表（additive，无迁移）。
- Portainer Stack `IMAGE_TAG` 改为 `v0.2.0`。

## v0.1.2 — 2026-10-29

### 修复
- 修复 worker 镜像缺少 Playwright Python 包、容器反复重启的问题；Dockerfile.worker 显式安装 `playwright==1.62.0`。

### 部署
- Portainer Stack 默认镜像 tag 更新为 v0.1.2。
- Portainer Stack 为 `XUNLEI_ACCOUNT_DOMAIN` 提供默认值，避免空值导致 token 续期 URI 无效。

## v0.1.1 — 2026-10-29

### 新增
- WebUI 页脚显示网关版本与 GitHub 图标链接；设置页增加网关版本和仓库链接。
- README 增加 GitHub 链接与版本徽章。

### 变更
- 版本号统一由项目文件生成并显示，WebUI 与发布 tag 保持一致。

### 部署
- 新增 `deploy/portainer-stack.yaml`：Portainer Stack 形式部署，绝对数据路径 + Environment 变量。

## v0.1.0 — 2026-10-29

首个生产版本：Docker 三容器（gateway / worker / feishu）长期部署，WebUI、
项目内迅雷登录、飞书短信码、文件分析与任务控制、通知中心、token 自动续期。

### 新增
- WebUI：管理员 Setup/登录、仪表盘、设备、任务、加任务、迅雷账号、设置。
- 项目内登录：Playwright worker 支持有头/人工与短信码；账号和 token 使用 AES-256-GCM 加密存储。
- 飞书长连接 sidecar：短信码转发、任务完成/失败通知、worker 与 sidecar 健康提醒。
- token 到期提醒与 refresh_token 自动续期。
- 文件分析、选文件下载、任务暂停/继续/删除。
- Docker 三镜像由 GitHub Actions 构建并推 GHCR；compose 使用 host 网络和 `restart: unless-stopped`。

### 变更
- 长期部署方式从宿主机进程切换为 Docker 三容器；宿主机脚本保留用于开发和回退。
- 生产镜像 tag 使用 `v0.1.0`；`latest` 指向同一构建，回滚用 `sha-<短 SHA>`。

### 修复
- 修复 SDK `JToken` 序列化为嵌套空数组的问题。
- 修复 worker 读取 chunked 请求体导致短信登录失败的问题。

### 升级说明
- 首个生产版本；沿用现有 `.env` 与 `./data`，无数据库迁移。

## 2026-10-28

### Token 到期提醒 / refresh_token 捕获

- 新增 `TokenExpiryMonitor`：每 30 分钟检查 token，7 天/24 小时/1 小时前通过飞书提醒；
  `token-alert.json` 去重，换 token 自动重置。
- 登录 worker 捕获 `refresh_token`；网关加密保存，WebUI 显示捕获状态。
- 自动刷新已实现并实测：到期前 2 小时调用 `/v1/auth/token` 刷新，保存新
  access_token/refresh_token；失败回退到 1 小时/过期提醒。

### UI 优化

- 重做 WebUI 视觉：吸顶导航与 active 状态、页面标题层级、指标卡、表格、表单、
  空状态、亮/暗色与移动端布局。
- 清理过期文案（P0/P1/P2/PoC、「短信码只在本页」等）；状态统一显示中文，
  设备 ID / InfoHash / 任务 ID 折叠或截断展示。
- Dashboard 与 Settings 的 Token 过期时间改为读取加密存储（而非只看 env），
  避免和实际 token 不一致。
- 验证：build 0/0；17 项 Python 测试；Playwright 冒烟覆盖登录、导航、通知保存、
  390px 无页面横向溢出；亮/暗色截图检查。

### P4：通知中心

- 新增 `TaskNotificationMonitor`：每 60 秒轮询所有在线 runner，任务进入完成/失败时
  发一条飞书汇总；状态存 `gateway.db`，首次运行只建基线，重启不重复。
- 新增 `ServiceHealthMonitor`：检查登录 worker `/healthz` 和飞书 sidecar
  `127.0.0.1:18084/healthz`，掉线/恢复各提醒一次。
- Settings 页面增加任务通知、健康通知开关。
- 飞书 sidecar 增加只绑回环的 `/healthz`；网关自身宕机仍需外部 watchdog 或 Docker
  自动重启兜底。

### Docker / CI 部署

- 新增 `Dockerfile.worker`、`Dockerfile.feishu`；compose 扩为 gateway / worker / feishu 三服务。
- GitHub Actions 构建 GHCR 三镜像（普通提交不触发；仅 `v*` tag 或手动触发；
  `latest` + `sha-<短 SHA>` + 版本 tag，含 provenance/SBOM）。
- 三个容器使用 host 网络；`restart: unless-stopped` + Docker 开机自启。
- worker 容器保留短信无头和有头/人工模式（X11 socket + Xauthority），新增
  `scripts/refresh-xauth.sh`。
- 数据目录继续使用 `./data:/data`；镜像内不包含 `.env`、数据或算法文件。

### P2：飞书短信码

- 新增飞书长连接 sidecar（`scripts/feishu-bridge.py`）：只处理白名单用户私聊，
  识别 `XL-<会话> <验证码>`，转发网关并回复结果；验证码不写日志/不落盘。
- 网关在短信码阶段私聊发送登录会话提示；新增内部端点 `POST /internal/feishu/sms`
  （仅回环 + `X-Bridge-Token`）。
- 新增 `start-feishu.sh`、`requirements-feishu.txt`、`--discover-open-id` 获取 open_id。
- 飞书未配置时不影响 WebUI 输码登录。
- 网关后台轮询登录会话：WebUI 页面不打开也会发飞书提示、成功后保存 token。
- 支持只回复数字验证码（仅一个等待中的会话）；校验 open_id 格式，避免带
  `open_id=` 前缀或跨应用 ID。
- 修复网关向 worker 发 JSON 时使用 chunked 编码、worker 读空 body 导致短信登录
  400/回落到人工模式的问题。
- WebUI 迅雷账号页显示最近一次登录成功/失败与 token 刷新时间，并在登录完成时自动刷新。

### P3：文件分析 / 任务控制

- 新增 `POST /api/v1/analyze`：返回文件列表/索引/信息哈希，不创建任务。
- `/downloads` 支持 `fileIndices` 选文件、`dryRun` 预检；相同 infohash 默认拒绝重复。
- `/tasks` 支持 `status=downloading|completed|all`。
- 新增任务暂停/继续/删除 API；`deleteFiles=true` 才删文件。
- 新增 `XUNLEI_EXPECTED_TARGET` 目标设备强校验。
- WebUI 加任务页支持分析/文件勾选；任务页支持状态筛选与暂停/继续/删除。
  默认只删任务；红色「删除任务+文件」点击后确认一次，会连文件一起删。

### P1：项目内登录 / 加密存储

- 新增 AES-256-GCM `XunleiSecretStore`：账号密码/token 分表加密，主密钥 `CREDENTIAL_MASTER_KEY` 只在 env。
- `TokenAccountService` 优先读加密 token，缺失回退 env；登录后无需重启。
- 新增 Playwright 登录 worker；WebUI 每次登录可自由选「有头/人工」或「短信码」，无需改 env/重启。
  有头/人工模式覆盖图片/滑块/短信；短信码模式在 WebUI 输入。
- WebUI 迅雷账号页：保存账号、开始登录、状态轮询、取消。
- 新增 `start-worker.sh`；`WORKER_MANUAL_LOGIN` 仅作为无 WebUI 直接调 API 时的默认。

### WebUI P0

- 新增 Razor Pages WebUI：管理员 Setup/登录/退出、仪表盘、设备、任务、加任务、迅雷账号、设置。
- 管理员密码 PBKDF2 哈希存 SQLite（`./data/gateway.db`）；Cookie + CSRF + 登录限流。
- DataProtection keys 持久化到 `<data-dir>/keys`；`./data` 700、DB 600。
- WebUI 仅对可信网络（LAN / VPN）开放。

- 新增 token 认证模式：`TokenAccountService`、`XUNLEI_AUTH_MODE=token|password`、
  `/api/v1/account`；token 失效返回 `502 xunlei_token_invalid`。
- 新增 token 获取/刷新工具：
  - `token-configure.sh`（交互 / `--from-json` / `--from-json-file`）
  - `scripts/nas-login-watch.py`（宿主机桌面浏览器登录后自动抓取）
  - `scripts/read-chrome-cdp.py`（从另一台电脑的调试 Chrome 读取）
  - `scripts/browser-token-copy.js` / `browser-token-copy-full.js`
- 新增 `GET /api/v1/tasks?target=...`，可查进行中/暂停/错误任务。
- 修复 SDK `JToken` 被 System.Text.Json 序列化成嵌套空数组的问题；
  `/downloads`、`/tasks`、`/client-path` 返回原始 JSON。
- `start.sh` 改为安全解析 `.env`，保留 JSON 双引号和值里的 `$`。
- 配置脚本支持 algorithms 的 JSON / JS 字面量规范化，并在缺失时回退
  `algorithms.local.json`。

## 2026-10-27

- 初始 PoC：`XunLei.Cloud 1.0.2` + ASP.NET Core 8 sidecar；
  `/clients`、`/client-path`、`/downloads`、`/healthz`。
- 本地验证构建与基础接口；未实机验证容器主机/Docker。
