using System.IO;

namespace ClassroomCast.Teacher.Core;

/// <summary>
/// 启动 ffmpeg 采集编码，把输出的 fMP4 拆成「初始化段」和「媒体分片」并广播给订阅者。
/// 新加入的学生先收到初始化段，再接收实时分片。
/// </summary>
public class StreamBroadcaster : IDisposable
{
    private readonly FfmpegCapture _capture = new();
    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private int _generation;

    /// <summary>当前推流代次，每次 Start 递增。</summary>
    public int CurrentGeneration => _generation;

    /// <summary>初始化段（ftyp+moov），新订阅者连接时先发送。</summary>
    public byte[]? InitSegment { get; private set; }

    public bool IsLive { get; private set; }

    /// <summary>新的媒体分片（moof+mdat）产生时触发。</summary>
    public event Action<byte[]>? SegmentReady;

    /// <summary>初始化段更新（开播或切换画质）时触发。</summary>
    public event Action<byte[]>? InitReady;

    /// <summary>推流终止时触发：参数为错误摘要与所属代次（用于区分新旧推流）。</summary>
    public event Action<string, int>? Stopped;

    public void Start(QualityPreset quality, string micDevice, bool withAudio)
    {
        Stop();
        InitSegment = null;
        _cts = new CancellationTokenSource();
        var process = _capture.Start(quality, micDevice, withAudio);
        int gen = ++_generation;
        IsLive = true;

        _pumpTask = Task.Run(async () =>
        {
            string error = "";
            try
            {
                var initMs = new MemoryStream();
                var fragMs = new MemoryStream();
                bool inFragment = false;

                await Mp4BoxReader.ReadBoxesAsync(process.StandardOutput.BaseStream, async (type, bytes) =>
                {
                    switch (type)
                    {
                        case "ftyp":
                        case "moov":
                            if (InitSegment == null)
                            {
                                initMs.Write(bytes);
                                // moov 到达说明初始化段完整
                                if (type == "moov")
                                {
                                    InitSegment = initMs.ToArray();
                                    InitReady?.Invoke(InitSegment);
                                }
                            }
                            break;
                        case "styp":
                        case "moof":
                            fragMs.SetLength(0);
                            fragMs.Write(bytes);
                            inFragment = true;
                            break;
                        case "mdat":
                            if (inFragment)
                            {
                                fragMs.Write(bytes);
                                SegmentReady?.Invoke(fragMs.ToArray());
                                inFragment = false;
                            }
                            break;
                        default:
                            if (inFragment) fragMs.Write(bytes); // sidx 等附带 box
                            break;
                    }
                    await Task.CompletedTask;
                }, _cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                if (gen == _generation) IsLive = false;
                if (string.IsNullOrEmpty(error))
                    error = _capture.StderrTail.Trim();
                Stopped?.Invoke(error, gen);
            }
        });
    }

    public void Stop()
    {
        _cts?.Cancel();
        _capture.Stop();
        try { _pumpTask?.Wait(3000); } catch { }
        _cts = null;
        _pumpTask = null;
        IsLive = false;
        InitSegment = null;
    }

    public void Dispose() => Stop();
}
