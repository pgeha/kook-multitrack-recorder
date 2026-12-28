# KOOK 多分轨语音录制客户端 (KookMultitrackRecorder)

一款轻量级 Windows 本地桌面客户端，基于 **.NET 10 (WPF)** 与 **Kook.Net.Experimental (WebRTC)**，通过 KOOK 机器人直连语音频道，实现**按成员独立分轨录音**、**高精度时间轴自动对齐**以及**无损压缩导出**。

---

## 核心特性

* **零浏览器开销**：纯原生 .NET 客户端（底层通过 `SIPSorcery` 建立 WebRTC 媒体通道、纯托管 `Concentus` 解码 Opus，无需额外原生 DLL），后台挂机开黑几乎零 CPU/内存负担。
* **无需准备小号**：使用你自己的 KOOK 机器人（Bot Token）加入语音频道即可录制频道内包括你在内的所有发言成员。
* **采样级时间轴对齐**：基于单调高精度时钟（`Stopwatch`）统一基准 `T0`，自动处理中途进房、闭麦静音补零、掉线重连（SSRC 变更自动合并至同一用户音轨），停录时全部音轨末尾补齐至完全一致的采样长度，可直接拖入 Premiere、剪映、Audacity、Reaper 等软件剪辑。
* **实时流式无损压缩（适配 32k–320k 频道与 1–2 核低配服务器）**：
  * 默认采用 **双声道无损 FLAC (Level 5) 实时管道压缩**（单线程 `-threads 1` + 每包刷盘 `-flush_packets 1`）：**边录边压、零临时 WAV 体积膨胀、停录毫秒级完成**；实测 4 人同时录仅占单核约 1%–3% CPU，体积较 WAV 缩小约 **94%**，且 100% 无损保留 320kbps 立体声。
  * 同时支持 **OGG / Opus 128k VBR**、**M4A / AAC 192k（流式分片防断电）** 以及 **原始 WAV** 录制（未安装 FFmpeg 时自动回退无损 WAV）。
* **实时分轨电平监视**：Bot 进房后立即显示每位成员的说话状态高亮与实时 dBFS 电平条，开录前即可确认全员声音正常。
* **自动分时间切片（防长录丢失）**：支持 **30 分钟 / 1 小时 / 2 小时** 自动分段切片（及不分片模式），到达时长后毫秒级无缝切入下一段、上一段在后台自动对齐并压缩落盘；同时每 15 秒自动刷新一次 WAV 文件头检查点，即便突发断电或进程崩溃也能最大程度保全音频。
* **安全与防丢保护**：
  * Bot Token 使用 Windows DPAPI (`CurrentUser`) 加密存储于 `%LocalAppData%\KookMultitrackRecorder\config.json`。
  * 录制期间若 Bot 意外断线或被移出频道，自动抢救并对齐保存已录制的全部音轨与 `session.log`。

---

## 快速开始（下载即用）

1. 前往本仓库右侧 [**Releases**](../../releases) 下载最新版本的压缩包（推荐 `win-x64-standalone.zip`，内置 .NET 运行时，解压即用无需安装运行环境）。
2. （推荐）确保系统已安装 [FFmpeg](https://ffmpeg.org/) 并加入 `PATH`，以启用默认的 **FLAC / Opus / M4A** 自动压缩导出（未安装也可直接使用无损 WAV 录制）。
3. **一次性配置 KOOK 机器人**：
   * 前往 [KOOK 开发者中心](https://developer.kookapp.cn/app/index) 创建应用并启用机器人，连接模式保持 **WebSocket**，复制 **Bot Token**。
   * 将机器人邀请至你的 KOOK 服务器。
   * **重要（避免 HTTP 403）**：在服务器设置中，**务必为该机器人分配至少一个具备连接语音频道权限的角色**。
4. 双击运行 `KookMultitrackRecorder.exe` → 填入 Bot Token 连接 → 选择服务器与语音频道 → 点击「加入语音频道 (WebRTC)」→ 确认实时电平跳动后点击「开始分轨录音」。

---

## 导出目录结构

每次停止录制会在输出目录下生成一个独立会话文件夹：

```text
recordings/
└── 2026-12-27_21-08-31_语音频道名/
    ├── session_meta.json        # 会话元数据（起止时间、采样率、各轨有效发言时长与文件体积）
    ├── session.log              # 本次录制的完整运行与信令日志
    ├── 成员A_123456.flac        # 与其余音轨长度完全对齐
    └── 成员B_234567.flac
```

---

## Docker 部署（推荐用于 NAS / 服务器 / 长期后台录制）

本项目提供独立的 Docker Web 版（`KookRecorder.Web`），镜像内置 `FFmpeg` 与精简暗黑 Web 控制台，去掉了本地路径与格式杂项设置，默认固定以 **双声道无损 FLAC** 录制并支持 **30 分钟 / 1 小时 / 2 小时自动分时长切片**、**启动自动连接 Bot** 以及 **网页一键打包下载 ZIP**。

### 使用 Docker Compose 一键启动

```bash
# 直接拉取 GHCR 预构建多架构镜像（支持 linux/amd64 与 linux/arm64）并后台启动
docker compose up -d
```

> 如需从源码本地构建镜像，取消 `docker-compose.yml` 中的 `build` 注释后执行 `docker compose up -d --build` 即可。

启动后浏览器访问 `http://<你的IP>:8080` 即可使用。

### 两个核心挂载目录

| 容器目录 | 说明 |
| :--- | :--- |
| `/appdata` | 持久化配置目录（存放 `config.json`：Bot Token、自动连接设置、切片时长与上次频道记录） |
| `/recordings` | 录音文件输出根目录（按时间与频道自动分目录，含分片目录、`session_meta.json`、`session.log`） |

### 常用环境变量

* `TZ`：时区，默认 `Asia/Shanghai`
* `PORT`：Web 控制台监听端口，默认 `8080`
* `KOOK_BOT_TOKEN`：（可选）通过环境变量直接注入 Token，启动即自动连接 Bot
* `WEB_PASSWORD`：（可选）Web 控制台登录密码，公网部署强烈建议设置
* `EXPORT_FORMAT`：（可选）默认 `Flac`，可改为 `OggOpus128` / `M4aAac192` / `Wav`

> **网络提示**：WebRTC 语音媒体使用 UDP 传输。在 Linux 服务器 / 群晖 / 飞牛等 NAS 上部署时，建议取消 `docker-compose.yml` 中 `network_mode: host` 的注释，以获得最稳定的 UDP 连通性。

---

## 从源码构建

需要安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（Windows x64）：

```powershell
# 运行单元测试
dotnet test KookRecorder.sln

# 启动调试运行
dotnet run --project src/KookRecorder.App/KookRecorder.App.csproj

# 发布独立版（无需目标机器安装 .NET Runtime）
dotnet publish src/KookRecorder.App/KookRecorder.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/win-x64-standalone
```

---

## 项目结构

```text
├── KookRecorder.sln
├── LICENSE
├── README.md
├── src/
│   ├── KookRecorder.Core/          # 核心录制引擎（WebRTC 接入、时间轴对齐、WAV/FLAC/Opus/M4A 导出、DPAPI 配置）
│   └── KookRecorder.App/           # Windows WPF 暗黑风桌面客户端
└── tests/
    └── KookRecorder.Core.Tests/    # xUnit 单元测试（多轨对齐、单声道混音、FLAC 导出、电平计算）
```

---

## 注意事项与免责声明

* 本项目底层语音接收依赖 `Kook.Net.Experimental` 提供的非官方实验性 WebRTC 语音通道，接口行为可能随 KOOK 平台更新而变化。
* 请仅在获得频道成员知情同意的前提下进行语音录制，遵守 KOOK 服务条款及相关法律法规。

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
