# Translate

Windows 便携翻译客户端和可部署在海外服务器上的 HTTP 服务。客户端通过服务器 IP 提交文字，服务器访问 Google 翻译的非官方端点。无需 Google Cloud API 密钥。 [上游调用示例](https://github.com/revesis/translate#why-this-works-without-a-browser)

## 在海外服务器一键部署

服务器需要安装 Git、Docker 和 Compose，并能访问 GitHub、Docker Hub 及 `translate.googleapis.com`。首次部署时下载并运行脚本。

```bash
curl -fsSL https://raw.githubusercontent.com/Yangdongle668/Translate/v1.1.0/deploy.sh -o deploy.sh && bash deploy.sh
```

在云防火墙或安全组中允许客户端访问服务器的 TCP 3000 端口。仅供自己使用时，可以把来源限制为自己的公网 IP。

脚本会获取源码到当前目录下的 `Translate/`，启动 Docker 服务并等待健康检查。再次运行时会复用该目录。已下载源码时，可在项目根目录运行 `./deploy.sh`。端口或令牌可以在源码目录的 `.env` 中配置。

要把通过脚本安装的服务升级到此版本，在 `Translate/` 的上级目录执行以下命令。

```bash
git -C Translate fetch --depth 1 origin tag v1.1.0 &&
  git -C Translate switch --detach v1.1.0 &&
  bash Translate/deploy.sh
```

用以下命令在服务器上验证翻译。成功时会返回包含 `translatedText` 的 JSON。Google 可能对非官方端点限流。

```bash
curl -fsS http://127.0.0.1:3000/v1/translate \
  -H 'Content-Type: application/json' \
  --data '{"text":"Hello, world!","target":"zh-CN"}'
```

## Windows 客户端

1. 下载并运行 [Translate.exe](https://github.com/Yangdongle668/Translate/releases/latest/download/Translate.exe)。
2. 首次使用时，在「服务器地址」手动填写海外服务器的公网 IP。灰色的 `203.0.113.10` 是输入提示。客户端默认使用 HTTP 和 3000 端口，连接成功后将地址保存到当前 Windows 用户的 `%LOCALAPPDATA%\Translate\server.txt`。
3. 粘贴原文会自动翻译。手动输入时可点「翻译」或按 Ctrl + Enter。默认自动检测源语言，翻译为简体中文。

勾选窗口顶部的「复制即翻译」后，只要程序在运行，在其他应用里新复制的文字就会发送到当前翻译服务器。新的原文会接替正在翻译的内容。应用会记住开关和目标语言，切换语言后会重译当前原文。

左栏的「清空」会取消正在进行的翻译并清空两栏。右栏的「复制译文」将结果写入剪贴板，同时跳过这次自动翻译。

可直接粘贴长文，客户端没有固定总字数上限。它会自动分批发送，逐段显示译文，收到限流响应时等待后继续。翻译中可点「取消」，已显示的译文仍可复制。新版客户端可以连接已部署的服务器。

如需指定端口，填 `IP:端口`，例如 `203.0.113.10:8080`。已配置 HTTPS 反向代理时，填完整地址，例如 `https://translate.example.com`。

## 端口、HTTPS 与令牌

- Docker 默认在所有 IPv4 接口发布端口 3000。运行 Compose 时可设置 `PORT` 修改主机端口。
- 配置 HTTPS 反向代理时，可以设置 `TRANSLATE_BIND_ADDRESS=127.0.0.1`，再将代理的上游地址设为 `127.0.0.1:3000`。 [Caddy 反向代理文档](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy)
- 默认允许 IP 直连，每个直连 IP 每分钟最多 30 个翻译请求，每个实例合计最多 60 个请求。只有能访问端口的客户端可以调用服务。
- 如需让第三方 API 客户端使用令牌，可在 `.env` 或环境变量中设置 `TRANSLATE_API_TOKEN`。令牌须包含至少 32 个字母、数字、下划线或连字符。启用该设置后，翻译请求必须携带 `Authorization: Bearer <令牌>`。Windows 客户端使用默认的免令牌模式。

## HTTP API

`GET /health` 检查服务进程，成功返回 `{"status":"ok"}`。

`POST /v1/translate` 接收 `Content-Type: application/json` 的 UTF-8 请求。

```json
{
  "text": "Hello, world!",
  "source": "auto",
  "target": "zh-CN"
}
```

`text` 为非空原文。`source` 可省略，默认为 `auto`。`target` 为目标语言代码，例如 `zh-CN`、`zh-TW`、`en` 或 `ja`。

```json
{
  "translatedText": "你好，世界！",
  "source": "en",
  "target": "zh-CN"
}
```

服务按段翻译并保留原文的换行。响应中的 `source` 为指定语言或首个检测到的源语言，检测结果缺失时为 `null`。每个 JSON 请求体最多 64 KiB，更长的输入可连续提交多次。Windows 客户端会自动处理分批和合并。错误响应包含 `error.code` 和 `error.message`。

| HTTP | 错误代码 | 含义 |
| --- | --- | --- |
| 400 | `INVALID_JSON`、`INVALID_REQUEST`、`UPSTREAM_REJECTED_REQUEST` | 检查 JSON、文本或语言代码 |
| 401 | `UNAUTHORIZED` | 检查访问令牌 |
| 413 | `BODY_TOO_LARGE`、`TEXT_TOO_LONG` | JSON 请求体或单个上游请求过大 |
| 415 | `UNSUPPORTED_MEDIA_TYPE` | 使用 `application/json` |
| 429 | `SERVICE_RATE_LIMITED`、`UPSTREAM_RATE_LIMITED` | 服务或 Google 限流。收到 `Retry-After` 时按该值等待 |
| 502 | `UPSTREAM_ERROR` | Google 连接失败或响应不可用 |
| 504 | `UPSTREAM_TIMEOUT` | Google 在 8 秒内未完成响应 |

## 从源代码构建

Windows 10/11 客户端使用 Windows 自带的 .NET Framework 4.8 或更高版本。运行以下 PowerShell 命令生成 `client/dist/Translate.exe`。 [Microsoft 的 Windows 系统要求](https://learn.microsoft.com/dotnet/framework/get-started/system-requirements)

```powershell
.\client\build.ps1
```

本地开发服务需要 Node.js 24 或更高版本。以下命令在 `127.0.0.1:3000` 启动服务。

```powershell
$env:TRANSLATE_ALLOW_ANONYMOUS = 'true'
npm.cmd start
```
