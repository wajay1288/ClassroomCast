# Handoff — 生科课堂直播助手（ClassroomCast）

> 项目收敛文档。目的：让下一次开发（新功能/修复）无需重新逆向架构即可上手。
> 最后更新：2026-12-03 · 版本 v1.0 · 状态：已发布可用

## 1. 项目是什么

对标 InletexEMC 的局域网课堂屏幕广播系统（湖北生物科技职业学院定制）：

- **教师端**：Windows 单文件 exe（`publish/ClassroomCast.exe`，~115MB），WPF 管理面板 + 内嵌 Kestrel HTTP/WebSocket 服务器 + FFmpeg 屏幕/麦克风采集推流。
- **学生端**：纯浏览器（PC Chrome/Edge 为主，已做移动端自适应），输入 `http://教师IP:端口` → 频道密码 + 昵称 → 观看。
- 功能：画面+声音直播（延迟 1~3s）、弹幕提问、群聊、在线名单/禁言/踢出、教师端录制 MP4、学生端录制 webm、文件下发、画质三档热切换、刷新/重启免登录。

## 2. 目录结构

```
ClassroomCast/
├── ClassroomCast.sln
├── publish/                      # 发布产物：ClassroomCast.exe（单文件）
│   └── data/                     # 运行时数据（首次运行自动创建）
│       ├── settings.json         # 端口/密码/画质/麦克风
│       ├── sessions.json         # 会话持久化（重启免登录）
│       ├── ffmpeg.exe            # 首次运行从嵌入资源释放
│       ├── shared/               # 教师下发的文件 + files.json
│       ├── recordings/           # 录制 MP4 输出
│       └── error.log             # 运行错误日志
├── src/Teacher/
│   ├── ClassroomCast.Teacher.csproj
│   ├── App.xaml(.cs)             # 全局异常→error.log
│   ├── MainWindow.xaml(.cs)      # WPF 管理面板（开播/画质/名单/消息/文件/录制）
│   ├── Core/
│   │   ├── ChannelServer.cs      # ★ 核心：Kestrel、API、WS、会话、文件、广播接线
│   │   ├── StreamBroadcaster.cs  # ffmpeg 泵：fMP4 拆 box → init 段/分片广播
│   │   ├── FfmpegCapture.cs      # ffmpeg 参数构建、进程管理、设备枚举、资源释放
│   │   ├── Mp4BoxReader.cs       # MP4 box 流式解析（ftyp/moov/moof/mdat）
│   │   ├── Recorder.cs           # 旁路写流 + 停止时 remux 为普通 MP4
│   │   ├── Models.cs             # QualityPreset/StudentSession/SharedFile/AppSettings
│   │   ├── SettingsStore.cs      # data/ 目录与 settings.json 读写
│   │   └── EmbeddedWwwrootProvider.cs  # 嵌入静态资源的 IFileProvider（自实现）
│   └── wwwroot/                  # 学生端（同时被嵌入程序集）
│       ├── index.html            # 结构：splash/join/main，所有元素 ID 被 app.js 依赖
│       ├── css/style.css         # B 站风格主题（CSS 变量 + 玻璃拟态 + 响应式）
│       └── js/{app,player,danmaku}.js
├── test/
│   ├── ws_probe.py               # 单客户端抓流+落盘+box 结构打印
│   └── stress.py                 # 12 客户端并发压测
└── tools/
    ├── ffmpeg/bin/ffmpeg.exe     # ★ FFmpeg 7.1.1（构建时嵌入 exe）
    ├── ffmpeg9/                  # FFmpeg 9.1（有 muxer 行为差异，仅留档勿用）
    └── gen_icon.py               # 从校徽 PNG 生成 3D 图标（PIL）
```

## 3. 架构与数据流

```
教师机屏幕+麦克风
   │  ffmpeg 子进程（gdigrab + dshow → H.264/AAC → fMP4 pipe:1）
   ▼
StreamBroadcaster（Mp4BoxReader 拆 box）
   │  init 段（ftyp+moov）缓存；分片（moof+mdat）事件广播
   ├──► Recorder（可选，tee 到 data/recordings/*.frag.mp4 → remux）
   └──► ChannelServer ──WebSocket 二进制帧──► 每个学生会话的有界 Channel(120, DropWrite)
                                                 │ 文本帧 = JSON 信令（聊天/弹幕/控制）
浏览器 app.js                                   ▼
   └── player.js：MSE SourceBuffer（sequence 模式）喂分片；追帧（落后>4s 跳直播沿）
   └── danmaku.js：rAF 匀速弹幕引擎（轨道防重叠）
```

教师端 GUI 与服务器同进程，直接调 `ChannelServer` 方法（无 HTTP 自调）。

## 4. 通信协议（前后端契约，改动需同步两端）

### HTTP
| 端点 | 说明 |
|---|---|
| `GET /` | 学生端首页（嵌入资源） |
| `GET /api/info` | `{name, live, viewers}`，无需鉴权 |
| `POST /api/join` | 请求 `{password, nickname}` → `{token}`；403 密码错 / 409 昵称占用 |
| `GET /api/files?token=` | 文件列表 `[{id,name,size,addedAt}]`；401 无效 token（客户端用它做免登录探测） |
| `GET /api/files/{id}/download?token=` | 文件下载 |
| `GET /ws?token=` | WebSocket 升级；无效 token 返回 401 |

### WebSocket（单连接双通道）
- **二进制帧**：fMP4 数据。连接后第一帧 = init 段（ftyp+moov），之后每个二进制帧 = 一个分片（moof+mdat，以关键帧开头，可独立解码，允许丢弃）。
- **文本帧（JSON）**：
  - 服务器→客户端：`{type:"reinit",hasAudio}`（开播/切画质/降级时，客户端须重置 MSE）、`{type:"chat",nick,text,ts}`、`{type:"danmaku",nick,text}`、`{type:"system",text}`、`{type:"kicked"}`、`{type:"muted",value}`、`{type:"file_notice",name}`
  - 客户端→服务器：`{type:"chat"|"danmaku", text}`（被禁言时服务器丢弃并回 system 提示）

## 5. 关键坑与技术决策（踩坑记录，改代码前必读）

1. **FFmpeg 输入顺序**：dshow 音频必须放在 gdigrab 视频**之前**（`-i audio=...` 在前，`-map 1:v -map 0:a`）。顺序反了 muxer 会阻塞，首分片延迟从 3s 涨到 16s+。已配 `-thread_queue_size 512`。
2. **必须用 FFmpeg 7.1.1**（`tools/ffmpeg`）。FFmpeg 9.x 移除了 movflags 里的 `default_base_mf` 且 muxer 同步队列行为不同。9.1 留在 `tools/ffmpeg9` 仅作对照。
3. **`-movflags empty_moov+frag_keyframe+default_base_moof` 缺一不可**：缺 `default_base_moof` 时分片内 `base_data_offset` 是绝对流偏移，中途加入的学生字节对不齐 → 解码失败黑屏。这是本项目最深的坑。
4. **MSE 的 mime 必须与实际音轨匹配**：纯画面流（无音频轨）用含 `mp4a.40.2` 的 mime 会被 Chrome 以 `err=4` 拒播。因此服务器在 init 前发 `{type:"reinit",hasAudio}`，`player.js` 据此选择 `avc1.640028,mp4a.40.2` 或仅 `avc1.640028`。
5. **麦克风可能"能打开但不出数据"**（驱动卡死时 ffmpeg 不退出、无报错）：有 20s 看门狗自动降级为无音频推流；ffmpeg 进程直接退出时也会降级重试一次。降级不可逆（教师可手动重开）。
6. **会话管理三层机制**：join 后 30s 未连 WS → 清理（防幽灵会话）；WS 断开 → 90s 宽限期（刷新免登录）；会话持久化 `sessions.json`（教师端重启免登录，恢复后 5 分钟不重连才清除）。`token` 存学生浏览器 localStorage（`cc_token`/`cc_nick`），点「离开」或被踢会清除。
7. **静态资源双通道**：Debug 用物理 wwwroot（改前端不用重嵌）；Release 单文件用自实现的 `EmbeddedWwwrootProvider`（按 `.wwwroot.` 后缀匹配资源名）。不要换成 `ManifestEmbeddedFileProvider`（需要额外 manifest 生成，已踩过）；`IFileInfo.LastModified` 不能用 `DateTimeOffset.MinValue`（StaticFiles 会抛 FileTime 异常），用 `UnixEpoch`。
8. **静态资源缓存**：Kestrel 对静态文件返回 `no-store`；改前端后记得 bump `index.html` 里的 `?v=N` 版本号（当前 v=4）。
9. **弹幕 rAF 在后台标签页被节流**属浏览器正常行为，dt 已钳制 0.05s 防跳帧。
10. **每路学生有界发送队列 120 帧，满则丢分片**——分片以关键帧开头所以丢帧可自恢复，不要改成阻塞发送（会拖垮所有学生）。

## 6. 构建与发布

```bash
# 环境：.NET SDK 8（C:\Program Files\dotnet），Python 3.13（测试脚本）
cd C:\Users\ThinkPad\ClassroomCast

# 调试运行（wwwroot 物理拷贝，改前端即时生效）
dotnet build
src/Teacher/bin/Debug/net8.0-windows/ClassroomCast.exe            # GUI 手动开播
src/Teacher/bin/Debug/net8.0-windows/ClassroomCast.exe --autostart # 自动按上次设置开播

# 发布单文件 exe（~115MB，输出到 publish/）
dotnet publish src/Teacher -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

注意：发布前必须先 `taskkill //F //IM ClassroomCast.exe`，否则 exe 被占用导致复制失败（MSB3027）。

## 7. 测试工具

```bash
python test/ws_probe.py    # 抓流验证：打印每帧 box 结构，落盘 probe_out.mp4
                           # 再用 tools/ffmpeg/bin/ffmpeg.exe -i probe_out.mp4 -frames:v 1 x.png 验证可解码
python test/stress.py      # 12 客户端并发 15s，报告每端流量/帧数/错误
# 改 IP/密码：直接改脚本顶部 BASE 与 join() 的密码
```

本机已验证基线：12 并发全成功零丢帧；均衡档 900p 每端约 2.3Mbps；中途加入立即可解码。

## 8. 已知限制（不是 bug）

- 学生端录制只能存 webm（浏览器 MediaRecorder 限制）；教师端录制是 MP4。
- 教师端录制期间切换画质会让录像混入两段不同 init（多数播放器可播，但不规范）——录像中勿切画质。
- 弹幕不持久化、聊天记录不落盘；课堂结束即消失。
- gdigrab 只采集主显示器；不支持音频设备热插拔自动恢复。
- 学生端全屏时弹幕层跟随全屏容器（已实现），移动端双击手势未做。

## 9. 下次开发的常见入口

| 需求 | 入口文件 |
|---|---|
| 新信令消息类型 | `ChannelServer.HandleClientMessageAsync` + `wwwroot/js/app.js handleJson` |
| 改画质档位参数 | `Models.cs QualityPresetExtensions.Params` |
| 学生端界面/皮肤 | `wwwroot/css/style.css`（CSS 变量集中在 `:root`） |
| 弹幕行为（速度/轨道/样式） | `wwwroot/js/danmaku.js`（`BASE_DURATION`/`LANE_H`/`GAP`） |
| 录制格式/命名 | `Core/Recorder.cs` |
| 教师端新面板功能 | `MainWindow.xaml(.cs)` + `ChannelServer` 加方法 |
| 作业回收（学生回传） | 新增 `POST /api/upload?token=` + 学生端文件页上传按钮；参照 `AddFile` 的存储方式 |
| 多频道 | 目前单频道硬编码（`ChannelServer` 单例）；需把密码/会话/广播按频道分组 |
| 替换/升级 FFmpeg | 替换 `tools/ffmpeg/bin/ffmpeg.exe` 后重新 publish；切勿换 9.x（见 §5.2） |

## 10. 环境备忘

- 教师机默认端口 8080（GUI 可改），本机 IP 变化不影响服务（绑定 0.0.0.0），但学生访问地址以 GUI 显示为准。
- Windows 防火墙首次运行会弹窗，需放行专用网络。
- 若学生端黑屏：先看教师端状态栏日志 → `data/error.log` → 用 `test/ws_probe.py` 定位是推流端还是播放端问题。
