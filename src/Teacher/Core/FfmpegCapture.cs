using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ClassroomCast.Teacher.Core;

/// <summary>
/// 管理 ffmpeg 子进程：gdigrab 采集屏幕 + dshow 采集麦克风，输出 fragmented MP4 到标准输出。
/// </summary>
public class FfmpegCapture : IDisposable
{
    private Process? _process;
    private readonly StringBuilder _stderrTail = new();
    private readonly object _stderrLock = new();

    public static string FfmpegPath => EnsureFfmpeg();

    private static string? _resolvedPath;

    /// <summary>
    /// 定位 ffmpeg：程序目录 → data 目录（已释放）→ 开发环境 tools 目录 → 从嵌入资源释放。
    /// </summary>
    public static string EnsureFfmpeg()
    {
        if (_resolvedPath != null) return _resolvedPath;

        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return _resolvedPath = local;

        var extracted = Path.Combine(SettingsStore.DataDir, "ffmpeg.exe");
        if (File.Exists(extracted)) return _resolvedPath = extracted;

        var dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\tools\ffmpeg\bin\ffmpeg.exe"));
        if (File.Exists(dev)) return _resolvedPath = dev;

        // 从嵌入资源释放（单文件发布场景）
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        using var src = asm.GetManifestResourceStream("bundled_ffmpeg.exe")
            ?? throw new FileNotFoundException("找不到 ffmpeg：程序目录、data 目录与嵌入资源均不存在");
        Directory.CreateDirectory(SettingsStore.DataDir);
        using (var dst = File.Create(extracted))
            src.CopyTo(dst);
        return _resolvedPath = extracted;
    }

    public bool Running => _process is { HasExited: false };

    public string StderrTail
    {
        get { lock (_stderrLock) return _stderrTail.ToString(); }
    }

    /// <summary>列出 dshow 音频输入设备名。</summary>
    public static List<string> ListAudioDevices()
    {
        var devices = new List<string>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                Arguments = "-list_devices true -f dshow -i dummy",
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            // 格式: [dshow @ ...] "设备名" (audio)
            foreach (Match m in Regex.Matches(output, "\"([^\"]+)\"\\s*\\(audio\\)"))
                devices.Add(m.Groups[1].Value);
        }
        catch { }
        return devices;
    }

    public Process Start(QualityPreset quality, string micDevice, bool withAudio)
    {
        Stop();
        var (w, h, fps, vbr) = quality.Params();
        var gop = fps * 2;

        var args = new StringBuilder();
        args.Append("-hide_banner -loglevel warning ");
        // 音频输入必须放在视频之前：实测音频在后会卡住 muxer，首个分片延迟从 3s 涨到 16s+
        if (withAudio)
            args.Append($"-thread_queue_size 512 -f dshow -audio_buffer_size 100 -i audio=\"{micDevice}\" ");
        args.Append($"-thread_queue_size 512 -f gdigrab -framerate {fps} -i desktop ");
        if (withAudio)
            args.Append("-map 1:v -map 0:a ");
        args.Append($"-vf \"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1\" ");
        args.Append("-c:v libx264 -preset veryfast -tune zerolatency -profile:v high -level 4.0 ");
        args.Append($"-b:v {vbr} -maxrate {vbr} -bufsize {int.Parse(vbr.TrimEnd('k')) * 2}k -g {gop} -pix_fmt yuv420p ");
        if (withAudio)
            args.Append("-c:a aac -b:a 96k -ar 44100 -af aresample=async=1 ");
        args.Append("-max_muxing_queue_size 1024 -max_interleave_delta 200000 ");
        args.Append("-f mp4 -movflags empty_moov+frag_keyframe+default_base_moof pipe:1");

        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            Arguments = args.ToString(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        _process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffmpeg");
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (_stderrLock)
            {
                _stderrTail.AppendLine(e.Data);
                if (_stderrTail.Length > 4000)
                    _stderrTail.Remove(0, _stderrTail.Length - 3000);
            }
        };
        _process.BeginErrorReadLine();
        return _process;
    }

    public void Stop()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch { }
        _process = null;
    }

    public void Dispose() => Stop();
}
