using System.Diagnostics;
using System.IO;

namespace ClassroomCast.Teacher.Core;

/// <summary>
/// 把广播中的 fMP4 流旁路写入文件；停止时用 ffmpeg remux 成普通 MP4。
/// </summary>
public class Recorder
{
    private FileStream? _file;
    private readonly object _lock = new();
    private string _fragPath = "";

    public bool IsRecording { get; private set; }
    public string? LastRecordingPath { get; private set; }

    public void Start(string recordDir)
    {
        lock (_lock)
        {
            if (IsRecording) return;
            Directory.CreateDirectory(recordDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _fragPath = Path.Combine(recordDir, $"课程_{stamp}.frag.mp4");
            _file = new FileStream(_fragPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
            IsRecording = true;
        }
    }

    public void Write(byte[] data)
    {
        lock (_lock)
        {
            if (!IsRecording || _file == null) return;
            try { _file.Write(data); } catch { }
        }
    }

    /// <summary>停止录制并 remux 为正常 MP4，返回最终文件路径。</summary>
    public string? Stop()
    {
        string frag;
        lock (_lock)
        {
            if (!IsRecording) return LastRecordingPath;
            IsRecording = false;
            try { _file?.Flush(); } catch { }
            _file?.Dispose();
            _file = null;
            frag = _fragPath;
        }

        var finalPath = frag.Replace(".frag.mp4", ".mp4");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegCapture.FfmpegPath,
                Arguments = $"-y -loglevel error -i \"{frag}\" -c copy -movflags +faststart \"{finalPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(30000);
            if (p.ExitCode == 0 && File.Exists(finalPath))
            {
                try { File.Delete(frag); } catch { }
                LastRecordingPath = finalPath;
                return finalPath;
            }
        }
        catch { }
        // remux 失败则保留 frag 文件（大多数播放器仍可播放）
        LastRecordingPath = frag;
        return frag;
    }
}
