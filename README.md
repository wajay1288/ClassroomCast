# ClassroomCast 课堂屏幕广播系统

对标 InletexEMC 的局域网课堂演示系统。教师端为 Windows 桌面程序，学生端无需安装任何软件，浏览器输入地址即可观看教师机实时画面（含麦克风声音）、发弹幕提问、聊天、下载教师下发的文件。

## 快速开始

1. 把 `publish/ClassroomCast.exe` 复制到教师机任意目录（免安装，单文件，约 114MB，已内置 .NET 运行时和 FFmpeg）。
2. 双击运行，确认/修改：本机 IP、端口（默认 8080）、频道密码（可随机生成）、画质档位、麦克风。
3. 点击「开播」。窗口会显示学生访问地址，例如 `http://192.168.2.203:8080`。
4. 学生在自己电脑的 Chrome/Edge 浏览器输入该地址 → 输入频道密码 + 昵称 → 进入观看。

> 首次运行会自动释放 ffmpeg 到程序目录下的 `data/`，并在防火墙弹窗时请允许其通过专用网络。

## 功能

| 功能 | 说明 |
|---|---|
| 屏幕+声音广播 | H.264 画面 + AAC 麦克风音频，浏览器端延迟约 1~3 秒 |
| 画质三档 | 清晰 1080p / 均衡 900p / 流畅 720p 高帧率，直播中可热切换 |
| 频道密码 | 教师自定义或随机生成，随时可改（不影响已加入学生） |
| 弹幕提问 | 学生勾选「弹幕」发送，消息飘过所有学生端画面 |
| 在线聊天 | 群聊，教师端消息列表汇总聊天与弹幕 |
| 学生管理 | 在线名单（昵称/IP/时间），支持禁言、踢出 |
| 录制 | 教师端一键录制 MP4（存 `data/recordings/`）；学生端可自行录制 webm |
| 文件下发 | 教师添加文件 → 学生端「文件」页自行下载，可推送提醒 |
| 免登录恢复 | 学生刷新页面自动恢复观看；教师端重启后学生 token 依然有效 |
| 音频兜底 | 麦克风异常时自动降级为纯画面推流，不中断课堂 |

## 说明

- 规模：单教师端 50 人以内并发（千兆局域网）。
- 学生端仅支持 PC 端新版 Chrome / Edge。
- 命令行加 `--autostart` 可按上次设置自动开播。
- 数据目录：`data/`（配置、录像、共享文件、会话）。

## 技术栈

- 教师端：C# / .NET 8 WPF + 内嵌 Kestrel（HTTP/WebSocket）+ FFmpeg（gdigrab 屏幕采集、dshow 麦克风、libx264/AAC 编码、fMP4 输出）。
- 学生端：纯静态 HTML/JS，MSE 播放 fMP4 分片，WebSocket 承载码流与信令。

## 源码构建

```bash
dotnet publish src/Teacher -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```
