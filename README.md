# xunlei-gateway

[![GitHub](https://img.shields.io/badge/GitHub-libremk66%2Fxunlei--gateway-181717?logo=github&logoColor=white)](https://github.com/libremk66/xunlei-gateway)
![GitHub License](https://img.shields.io/github/license/libremk66/xunlei-gateway)
![.NET](https://img.shields.io/badge/.NET-8-512BD4?logo=.net)

迅雷 NAS 下载的远程控制网关：给已登录迅雷账号的 NAS 下载器（如 [`cnk3x/xunlei`](https://github.com/cnk3x/xunlei)）添加下载任务，并提供 Web 管理界面与 REST API。

## 它解决什么问题？

迅雷给 NAS 客户端（群晖 / 威联通套件，以及容器化的 [`cnk3x/xunlei`](https://github.com/cnk3x/xunlei)）设了免费额度：**非会员通过 NAS 迅雷新建下载任务，每天只有 3 次**。这个额度是迅雷云端按「NAS 客户端」身份计的，重装容器、改配置都不会重置。

迅雷的网页远程控制端 `https://pan.xunlei.com/yc/home/` 走的是另一条入口（客户端身份为 `pcxllite`，即 PC 迅雷 Lite / 远程控制）。用它添加的任务会由迅雷云下发给同一个账号下在线的 NAS 下载器执行，**不经过 NAS 客户端那条「每日 3 次」的新建入口**。

`xunlei-gateway` 就是把这条网页远程控制链路做成一个自托管的服务：

- 用 `pcxllite` 身份向迅雷云添加 / 查询 / 控制任务，云端把任务下发给同账号的 NAS 迅雷 runner；
- 自带 WebUI：仪表盘、任务管理、迅雷账号登录、设置；
- 提供 REST API，供脚本或其它项目调用；
- 支持磁力、HTTP(S)、ed2k 以及 `.torrent` 种子文件上传（本地解析为磁力）；
- 可选飞书集成：短信验证码转发、任务 / 健康通知。

> 这是对迅雷非官方接口和第三方 SDK 的封装，不是迅雷官方产品。是否触及迅雷服务条款请自行判断；仍受账号风控约束，建议仅个人、单账号、小流量使用。

## 和 cnk3x/xunlei 的关系

两者**各自独立部署，不需要互相修改配置**，只要登录**同一个迅雷账号**即可联动：

| 角色 | 谁来做 | 做什么 |
|---|---|---|
| 远程控制端 | **xunlei-gateway**（本项目） | 用 `pcxllite` 身份向迅雷云创建 / 查询 / 控制任务，提供 WebUI 和 API |
| 下载执行端（runner） | **NAS 上的迅雷客户端**，例如 [`cnk3x/xunlei`](https://github.com/cnk3x/xunlei) | 接收迅雷云下发的任务，实际下载并写入 NAS 磁盘 |

```text
浏览器 / 脚本
     │  HTTP（WebUI / REST API）
     ▼
xunlei-gateway :18080     以 pcxllite 身份添加 / 查询任务
     │  HTTPS
     ▼
迅雷云（同一迅雷账号）
     │  MQTT 下发任务
     ▼
NAS 上的迅雷客户端（runner，例如 cnk3x/xunlei 容器）  ──▶  下载文件到 NAS
```

- `xunlei-gateway` 自己**不下载**，只负责「下发任务」；真正的下载、文件落盘由 NAS 上的迅雷客户端完成。
- 在 gateway 里能看到的「设备」就是该账号下在线的 NAS runner；加任务时选一个设备（`target`），文件保存位置由 NAS 迅雷的默认下载目录决定。
- 通过 gateway 添加的任务使用网页远程控制入口，不占用 NAS 迅雷「每日 3 次」的新建额度（实测观察，非官方保证；云端策略可能变化，也不是「无限」）。
- 不需要改 `cnk3x/xunlei` 的任何配置；它继续正常跑着、登录同一迅雷账号即可。

## 架构

```text
gateway  (ASP.NET Core 8)       :18080  WebUI + REST API + 定时监控
worker   (Python + Playwright)  :18082  无头浏览器登录迅雷网页
feishu   (Python + lark-oapi)   :18084  飞书长连接 / 通知（可选）
```

三个容器使用 `host` 网络，通过 `127.0.0.1` 通信；数据保存在挂载的 `/data`（`gateway.db`、DataProtection keys）。

## 部署（Docker Compose）

只需要两个文件：仓库里的 [`docker-compose.yaml`](docker-compose.yaml) 和 [`.env.example`](.env.example)。

### 前置条件

- 一台 NAS / Linux 主机，已安装 Docker 与 Docker Compose；
- NAS 上已运行迅雷客户端（如 [`cnk3x/xunlei`](https://github.com/cnk3x/xunlei)）并登录迅雷账号（它会作为下载 runner）；
- 主机能访问 `ghcr.io` 和 `docker.io`。

### 1. 下载文件

```bash
mkdir -p /opt/xunlei-gateway && cd /opt/xunlei-gateway
curl -fsSLO https://raw.githubusercontent.com/libremk66/xunlei-gateway/main/docker-compose.yaml
curl -fsSLO https://raw.githubusercontent.com/libremk66/xunlei-gateway/main/.env.example
cp .env.example .env
chmod 600 .env
```

> 镜像包在 GHCR。如拉取提示 401 / 未授权，先 `docker login ghcr.io`。

### 2. 修改 `.env`（初次部署只改这些）

打开 `.env`，只需要改下面带 ★ 的几项（其他都可以保持默认）：

| 变量 | 改成什么 |
|---|---|
| `GATEWAY_API_KEY` | 随机 API Key，例如 `openssl rand -hex 24` |
| `CREDENTIAL_MASTER_KEY` | 32 字节主密钥，例如 `openssl rand -base64 32`；**固定不变**，丢失后已保存的凭据无法解密 |
| `WORKER_TOKEN` | 网关 ↔ 登录 worker 的内部 token，例如 `openssl rand -hex 32` |
| `FEISHU_BRIDGE_TOKEN` | 网关 ↔ 飞书 sidecar 的内部 token，例如 `openssl rand -hex 32`（暂不用飞书也要填，compose 会校验） |
| `PUID` / `PGID` | 运行容器的 UID/GID，需与 `./data` 目录所有者一致（多数 NAS 为 `1000`） |

其余如 `XUNLEI_AUTH_MODE=token`、`XUNLEI_CLIENT_ID`、`XUNLEI_CLIENT_VERSION` 已有默认值，**不用改**；
`XUNLEI_ACCESS_TOKEN` / `XUNLEI_DEVICE_ID` / `XUNLEI_ALGORITHMS` 留空即可，首次启动后在 WebUI 完成登录和配置（见下一步）。

### 3. 启动

```bash
docker compose up -d
docker compose ps        # 三个服务应为 running / healthy
```

### 4. 初始化 WebUI 并登录迅雷

1. 浏览器打开 `http://<NAS-IP>:18080/`，首次会进入 **Setup** 页，创建 WebUI 管理员账号。
2. 登录后进入 **迅雷账号** 页 → **网页登录**：页面内嵌浏览器画面，直接在里面完成迅雷登录（短信验证码、图片 / 滑块验证都可以）。登录成功后 token 会加密保存到数据库。
   - 也可以先把手机号 / 密码保存到账号页，再用 **短信码** 模式（验证码可在此页或飞书提交）。
3. **保存迅雷签名盐链**（一次性）：登录完成后打开 `https://pan.xunlei.com/yc/home/`，F12 → Console 运行 [`scripts/browser-token-copy-full.js`](scripts/browser-token-copy-full.js)，把输出的 `algorithms` 数组粘贴到 **设置 → 迅雷签名盐链** 保存即可。盐链随迅雷前端更新失效时需要重新取一次。
4. 回到 **仪表盘**，应能看到 NAS 上的迅雷设备；点 **加任务** 粘贴磁力 / HTTP(S) / ed2k 链接或上传 `.torrent` 种子文件，解析后勾选文件提交。任务会出现在 NAS 迅雷客户端的任务列表里并开始下载。

### 升级

```bash
# 修改 .env 里的 IMAGE_TAG 为目标版本（或 latest），然后：
docker compose pull
docker compose up -d
```

数据在 `./data`，升级不需要迁移。回滚把 `IMAGE_TAG` 改回旧版本（或 `sha-xxxx`）重新 `up -d`。

## 配置速查

完整变量与注释见 [`.env.example`](.env.example)。配置分两层：

| 层 | 位置 | 生效方式 | 管理内容 |
|---|---|---|---|
| 部署环境 | `.env` | 重建容器（`docker compose up -d`） | 数据目录、PUID/PGID、主密钥、内部 token、API Key、镜像 tag、时区 |
| WebUI | `./data/gateway.db` | 保存后立即生效 | 管理员密码、飞书 App 配置、迅雷签名盐链、迅雷账号与 token、通知开关 |

常用环境变量：

| 变量 | 默认值 | 说明 |
|---|---|---|
| `IMAGE_TAG` | `.env.example` 里为当前版本 | 镜像版本；建议固定为发布 tag |
| `GATEWAY_API_KEY` | 空 | REST API 的 `X-API-Key`；留空则不校验 |
| `CREDENTIAL_MASTER_KEY` | 空 | 加密密钥，丢失后已存凭据无法解密 |
| `WORKER_TOKEN` | 空 | 网关 ↔ 登录 worker |
| `FEISHU_BRIDGE_TOKEN` | 空 | 网关 ↔ 飞书 sidecar |
| `XUNLEI_AUTH_MODE` | `token` | `token` 或 `password` |
| `XUNLEI_ALGORITHMS` | 空 | 签名盐链 JSON（也可在 WebUI 保存） |
| `XUNLEI_EXPECTED_TARGET` | 空 | 可选，强校验目标设备 `target` |
| `TZ` | `Asia/Shanghai` | 容器时区 |

## WebUI 页面

| 页面 | 说明 |
|---|---|
| 仪表盘 | 设备列表、在线状态、token 有效期、加任务弹窗 |
| 任务 | 任务状态筛选、暂停 / 继续 / 删除任务 |
| 迅雷账号 | 保存账号、网页登录 / 短信登录、查看 token 状态 |
| 设置 | 运行状态、管理员密码、通知开关、迅雷签名盐链、飞书配置 |

> WebUI 只应在可信网络（LAN / VPN）内使用，不要直接暴露到公网。

## REST API

除 `/healthz` 外，`/api/v1/*` 需要请求头 `X-API-Key: <GATEWAY_API_KEY>`。完整的 OpenAPI 文档在 `/swagger`。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/healthz` | 健康检查 |
| GET | `/api/v1/info` | 服务信息与端点列表 |
| GET | `/api/v1/account` | 当前迅雷账号 |
| GET | `/api/v1/clients` | 已绑定的 NAS 客户端列表 |
| GET | `/api/v1/tasks?target=...&status=downloading\|completed\|all` | 任务列表 |
| POST | `/api/v1/analyze` | 解析下载地址，返回文件清单 |
| POST | `/api/v1/downloads` | 添加下载任务，可用 `fileIndices` 选文件、`dryRun` 预检 |
| POST | `/api/v1/torrent/magnet` | 上传 `.torrent`（multipart），返回 infohash 与 magnet 链接 |
| POST | `/api/v1/client-path` | 查询客户端下载目录 |
| POST | `/api/v1/tasks/{id}/pause` | 暂停任务 |
| POST | `/api/v1/tasks/{id}/resume` | 继续任务 |
| DELETE | `/api/v1/tasks/{id}?target=...&deleteFiles=false` | 删除任务（可选删文件） |

```bash
curl -s -H "X-API-Key: $GATEWAY_API_KEY" http://127.0.0.1:18080/api/v1/clients
curl -s -X POST http://127.0.0.1:18080/api/v1/downloads \
  -H "X-API-Key: $GATEWAY_API_KEY" -H 'Content-Type: application/json' \
  -d '{"target":"device_id#...","url":"magnet:?xt=urn:btih:..."}'
```

## 本地开发

```bash
# 构建（需要 .NET 8 SDK）
dotnet build src/XunLei.Gateway/XunLei.Gateway.csproj -c Release

# 运行
./start.sh           # gateway
./start-worker.sh    # 登录 worker（需要 Python + Playwright）
./start-feishu.sh    # 飞书 sidecar（可选）

# 测试
python3 -m unittest discover -s tests
```

本地进程与 Docker 版共用 `./data` 和端口，不要同时运行。

## 目录结构

```text
├── src/XunLei.Gateway/        # ASP.NET Core 8 服务（WebUI + REST API）
├── scripts/                   # 登录 worker、飞书 sidecar、浏览器 token 脚本
├── tests/                     # Python 单元测试
├── docker-compose.yaml
├── .env.example
└── Dockerfile / Dockerfile.worker / Dockerfile.feishu
```

更多：

- [变更记录](CHANGELOG.md)

## 已知限制与风险

- 依赖第三方 SDK `XunLei.Cloud` 与非官方迅雷接口，随时可能因迅雷前端或云端策略变化失效。
- 单账号、单实例，无多租户。
- 使用 `pcxllite` 身份入口；是否触及迅雷服务条款需自行判断，存在账号风控风险，建议小流量使用。
- 签名盐链 `XUNLEI_ALGORITHMS` 可能随迅雷前端更新失效，需按上文重新提取。
- WebUI 不含 TLS 终止，请仅在可信网络使用或自行配置反向代理。

## License

MIT，见 [LICENSE](LICENSE)。

## 致谢与参考

- [`XunLei.Cloud`](https://github.com/shaoqilan/XunLei.Cloud)（MIT，Copyright (c) 2025 shaoqilan）：迅雷云管理 .NET SDK，本项目通过它访问迅雷接口。
- [`cnk3x/xunlei`](https://github.com/cnk3x/xunlei)：迅雷 NAS 客户端的容器化运行方式，本项目推荐与之配合使用；其仓库也包含每日额度机制的公开讨论。
- [lark-oapi](https://github.com/larksuite/oapi-sdk-python)（MIT）：飞书开放平台 Python SDK。

迅雷相关服务、接口与商标归迅雷公司所有。
