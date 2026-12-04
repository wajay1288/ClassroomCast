/* 基于 MSE 的 fMP4 直播播放器 */
const LivePlayer = (() => {
  const MAX_LATENCY = 4;      // 超过该延迟则追帧到直播边缘
  const LIVE_EDGE = 0.8;      // 追帧后距直播边缘的距离（秒）
  const PRUNE_BEHIND = 15;    // 丢弃已播放多少秒之前的缓冲

  let video = null;
  let mediaSource = null;
  let sourceBuffer = null;
  let queue = [];
  let mime = '';
  let onError = null;
  let pruneTimer = null;

  function init(videoEl, opts) {
    video = videoEl;
    onError = (opts && opts.onError) || null;
  }

  function pickMime(hasAudio) {
    const AV = 'video/mp4; codecs="avc1.640028,mp4a.40.2"';
    const V = 'video/mp4; codecs="avc1.640028"';
    const candidates = [];
    // 服务器会告知真实音轨情况：纯画面流用含音频的 mime 会被 Chrome 直接拒绝
    if (hasAudio === true) candidates.push(AV, V);
    else if (hasAudio === false) candidates.push(V, AV);
    else candidates.push(AV, V);
    candidates.push('video/mp4; codecs="avc1.42E028,mp4a.40.2"');
    candidates.push('video/mp4; codecs="avc1.42E028"');
    candidates.push('video/mp4');
    for (const m of candidates) {
      try {
        if (MediaSource.isTypeSupported(m)) return m;
      } catch (e) { /* 尝试下一个 */ }
    }
    return null;
  }

  function reset(hasAudio) {
    queue = [];
    if (pruneTimer) { clearInterval(pruneTimer); pruneTimer = null; }
    if (video) {
      video.pause();
      video.removeAttribute('src');
      video.load();
    }
    sourceBuffer = null;

    mime = pickMime(hasAudio);
    if (!mime) {
      if (onError) onError('当前浏览器不支持 MSE 播放，请使用最新版 Chrome/Edge');
      return false;
    }

    mediaSource = new MediaSource();
    video.src = URL.createObjectURL(mediaSource);
    mediaSource.addEventListener('sourceopen', () => {
      try {
        sourceBuffer = mediaSource.addSourceBuffer(mime);
        sourceBuffer.mode = 'sequence';
        sourceBuffer.addEventListener('updateend', flush);
        flush();
      } catch (e) {
        if (onError) onError('播放器初始化失败：' + e.message);
      }
    });

    pruneTimer = setInterval(() => {
      if (!sourceBuffer || sourceBuffer.updating || !video.buffered.length) return;
      const end = video.buffered.end(video.buffered.length - 1);
      // 追帧：落后太多时跳到直播边缘
      if (end - video.currentTime > MAX_LATENCY) {
        video.currentTime = Math.max(0, end - LIVE_EDGE);
      }
      // 清理旧缓冲
      if (video.currentTime > PRUNE_BEHIND) {
        try { sourceBuffer.remove(0, video.currentTime - PRUNE_BEHIND); } catch (e) {}
      }
    }, 2000);
    return true;
  }

  function flush() {
    if (!sourceBuffer || sourceBuffer.updating || queue.length === 0) return;
    const data = queue.shift();
    try {
      sourceBuffer.appendBuffer(data);
      if (video.paused) video.play().catch(() => {});
    } catch (e) {
      if (e.name === 'QuotaExceededError') {
        // 缓冲满了：清掉前面的数据后重试
        try {
          if (video.buffered.length)
            sourceBuffer.remove(0, Math.max(0, video.currentTime - 1));
        } catch (e2) {}
        queue.unshift(data);
      } else if (onError) {
        onError('解码错误：' + e.message);
      }
    }
  }

  function push(arrayBuffer) {
    queue.push(arrayBuffer);
    if (queue.length > 200) queue.splice(0, queue.length - 100); // 极端积压时丢弃旧分片（每个分片含关键帧，可恢复）
    flush();
  }

  return { init, reset, push };
})();
