using System.Net.WebSockets;

namespace ClassroomCast.Teacher.Core;

public enum QualityPreset
{
    Clear,    // 清晰：1080p 20fps 2.5M
    Balanced, // 均衡：900p 25fps 2M
    Smooth    // 流畅：720p 30fps 3.5M
}

public static class QualityPresetExtensions
{
    public static (int Width, int Height, int Fps, string VideoBitrate) Params(this QualityPreset q) => q switch
    {
        QualityPreset.Clear => (1920, 1080, 20, "2500k"),
        QualityPreset.Balanced => (1600, 900, 25, "2000k"),
        QualityPreset.Smooth => (1280, 720, 30, "3500k"),
        _ => (1600, 900, 25, "2000k")
    };

    public static string DisplayName(this QualityPreset q) => q switch
    {
        QualityPreset.Clear => "清晰 (1080p)",
        QualityPreset.Balanced => "均衡 (900p)",
        QualityPreset.Smooth => "流畅 (720p 高帧率)",
        _ => q.ToString()
    };
}

public class StudentSession
{
    public required string Token { get; init; }
    public required string Nickname { get; set; }
    public required string Ip { get; init; }
    public DateTime JoinedAt { get; init; } = DateTime.Now;
    public bool Muted { get; set; }
    public WebSocket? Socket { get; set; }

    public object ToDto() => new { token = Token, nickname = Nickname, ip = Ip, joinedAt = JoinedAt, muted = Muted };
}

public class SharedFile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public long Size { get; init; }
    public DateTime AddedAt { get; init; } = DateTime.Now;

    public object ToDto() => new { id = Id, name = Name, size = Size, addedAt = AddedAt };
}

public class AppSettings
{
    public int Port { get; set; } = 8080;
    public string Password { get; set; } = "";
    public QualityPreset Quality { get; set; } = QualityPreset.Balanced;
    public string MicDevice { get; set; } = "";
    public string RecordDir { get; set; } = "";
}

public class ChatMessage
{
    public required string Kind { get; init; } // chat | danmaku | system
    public required string Nick { get; init; }
    public required string Text { get; init; }
    public DateTime Time { get; init; } = DateTime.Now;
}
