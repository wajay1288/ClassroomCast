/* 学生端主逻辑 */
(() => {
  const $ = id => document.getElementById(id);
  const joinView = $('joinView'), mainView = $('mainView');
  const inputPassword = $('inputPassword'), inputNickname = $('inputNickname');
  const btnJoin = $('btnJoin'), joinError = $('joinError');
  const video = $('video'), videoOverlay = $('videoOverlay'), overlayText = $('overlayText');
  const chatList = $('chatList'), chatInput = $('chatInput'), btnSend = $('btnSend'), chkDanmaku = $('chkDanmaku');
  const fileList = $('fileList'), fileBadge = $('fileBadge');
  const toast = $('toast');

  let token = null, nickname = null, ws = null;
  let reconnectTimer = null, manualClose = false, kicked = false;
  let mediaRecorder = null, recordedChunks = [];
  let newFileCount = 0;

  $('joinServer').textContent = '服务器：' + location.host;
  Danmaku.init($('danmakuLayer'));
  LivePlayer.init(video, { onError: msg => showOverlay(msg) });

  // 播放状态自检（显示在控制条右侧）
  setInterval(() => {
    const end = video.buffered.length ? video.buffered.end(video.buffered.length - 1) : 0;
    $('qualityLabel').textContent =
      `${video.videoWidth}x${video.videoHeight} rs=${video.readyState} buf=${end.toFixed(1)}s` +
      (video.error ? ` err=${video.error.code}` : '');
  }, 1000);

  // ---------- 会话保持（刷新免登录） ----------

  function saveSession() {
    localStorage.setItem('cc_token', token);
    localStorage.setItem('cc_nick', nickname);
  }

  function clearSavedSession() {
    localStorage.removeItem('cc_token');
    localStorage.removeItem('cc_nick');
  }

  // 页面加载时尝试用保存的 token 直接恢复会话
  async function tryResume() {
    const savedToken = localStorage.getItem('cc_token');
    const savedNick = localStorage.getItem('cc_nick');
    if (!savedToken || !savedNick) return;
    try {
      // 用文件接口探测 token 是否仍然有效（服务端会话有离线宽限期）
      const resp = await fetch('/api/files?token=' + encodeURIComponent(savedToken));
      if (!resp.ok) { clearSavedSession(); return; }
      token = savedToken;
      nickname = savedNick;
      enterMainView();
      connectWs();
    } catch (e) { /* 服务器不可达则停留在登录页 */ }
  }

  // ---------- 加入频道 ----------

  async function join() {
    const password = inputPassword.value.trim();
    const nick = inputNickname.value.trim();
    joinError.textContent = '';
    if (!password) { joinError.textContent = '请输入频道密码'; return; }
    if (!nick) { joinError.textContent = '请输入昵称'; return; }

    btnJoin.disabled = true;
    btnJoin.textContent = '加入中…';
    try {
      const resp = await fetch('/api/join', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ password, nickname: nick })
      });
      const data = await resp.json();
      if (!resp.ok) { joinError.textContent = data.error || '加入失败'; return; }
      token = data.token;
      nickname = nick;
      saveSession();
      enterMainView();
      connectWs();
    } catch (e) {
      joinError.textContent = '无法连接服务器：' + e.message;
    } finally {
      btnJoin.disabled = false;
      btnJoin.textContent = '进入频道';
    }
  }

  btnJoin.addEventListener('click', join);
  [inputPassword, inputNickname].forEach(el =>
    el.addEventListener('keydown', e => { if (e.key === 'Enter') join(); }));

  function enterMainView() {
    joinView.classList.add('hidden');
    mainView.classList.remove('hidden');
    $('myNick').textContent = '昵称：' + nickname;
    showOverlay('连接中…');
  }

  // ---------- WebSocket ----------

  function connectWs() {
    manualClose = false;
    const proto = location.protocol === 'https:' ? 'wss' : 'ws';
    ws = new WebSocket(`${proto}://${location.host}/ws?token=${encodeURIComponent(token)}`);
    ws.binaryType = 'arraybuffer';

    ws.onopen = () => {
      LivePlayer.reset();
      showOverlay('等待画面…（若教师尚未开始演示请稍候）');
    };
    ws.onmessage = ev => {
      if (typeof ev.data === 'string') handleJson(JSON.parse(ev.data));
      else { LivePlayer.push(ev.data); hideOverlay(); }
    };
    ws.onclose = () => {
      if (manualClose || kicked) return;
      showOverlay('连接断开，正在重连…');
      reconnectTimer = setTimeout(connectWs, 2000);
    };
    ws.onerror = () => {};
  }

  function handleJson(msg) {
    switch (msg.type) {
      case 'chat':
        appendChat(msg.nick, msg.text, msg.ts, msg.nick === nickname, false);
        break;
      case 'danmaku':
        Danmaku.shoot(msg.nick + '：' + msg.text,
          msg.nick === nickname ? null : '#fff', msg.nick === nickname);
        appendChat(msg.nick, msg.text, '', msg.nick === nickname, true);
        break;
      case 'system':
        appendSystem(msg.text);
        break;
      case 'kicked':
        kicked = true;
        clearSavedSession();
        try { ws.close(); } catch (e) {}
        alert('你已被教师移出频道');
        location.reload();
        break;
      case 'muted':
        appendSystem(msg.value ? '你已被教师禁言' : '你的禁言已解除');
        break;
      case 'reinit':
        LivePlayer.reset(msg.hasAudio);
        showOverlay('连接画面中…');
        break;
      case 'file_notice':
        showToast('教师分享了文件：' + msg.name);
        newFileCount++;
        updateFileBadge();
        loadFiles();
        break;
    }
  }

  // ---------- 画面覆盖层 / 提示 ----------

  function showOverlay(text) { overlayText.textContent = text; videoOverlay.classList.remove('hidden'); }
  function hideOverlay() { videoOverlay.classList.add('hidden'); }

  let toastTimer = null;
  function showToast(text) {
    toast.textContent = text;
    toast.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toast.classList.remove('show'), 4000);
  }

  // ---------- 聊天 ----------

  function appendChat(nick, text, ts, mine, isDanmaku) {
    const div = document.createElement('div');
    div.className = 'chat-msg' + (mine ? ' mine' : '');
    const time = ts || new Date().toTimeString().slice(0, 8);
    div.innerHTML = `<span class="time">${time}</span>` +
      (isDanmaku ? '<span class="dm-tag">弹幕</span>' : '') +
      `<span class="nick"></span>：<span class="body"></span>`;
    div.querySelector('.nick').textContent = nick;
    div.querySelector('.body').textContent = text;
    chatList.appendChild(div);
    while (chatList.children.length > 300) chatList.firstChild.remove();
    chatList.scrollTop = chatList.scrollHeight;
  }

  function appendSystem(text) {
    const div = document.createElement('div');
    div.className = 'chat-msg system';
    div.textContent = text;
    chatList.appendChild(div);
    while (chatList.children.length > 300) chatList.firstChild.remove();
    chatList.scrollTop = chatList.scrollHeight;
  }

  function sendChat() {
    const text = chatInput.value.trim();
    if (!text || !ws || ws.readyState !== WebSocket.OPEN) return;
    const isDm = chkDanmaku.checked;
    ws.send(JSON.stringify({ type: isDm ? 'danmaku' : 'chat', text }));
    chatInput.value = '';
    // 发送反馈：按钮脉冲 + 输入框微光
    btnSend.classList.remove('sent'); void btnSend.offsetWidth;
    btnSend.classList.add('sent');
    chatInput.classList.remove('flash'); void chatInput.offsetWidth;
    chatInput.classList.add('flash');
    if (isDm) showToast('弹幕已发送');
  }

  btnSend.addEventListener('click', sendChat);
  chatInput.addEventListener('keydown', e => { if (e.key === 'Enter') sendChat(); });

  // ---------- 侧栏页签 ----------

  document.querySelectorAll('.tab').forEach(tab => {
    tab.addEventListener('click', () => {
      document.querySelectorAll('.tab').forEach(t => t.classList.remove('active'));
      tab.classList.add('active');
      $('page-chat').classList.toggle('hidden', tab.dataset.tab !== 'chat');
      $('page-files').classList.toggle('hidden', tab.dataset.tab !== 'files');
      if (tab.dataset.tab === 'files') {
        newFileCount = 0;
        updateFileBadge();
        loadFiles();
      }
    });
  });

  function updateFileBadge() {
    fileBadge.textContent = newFileCount;
    fileBadge.classList.toggle('hidden', newFileCount === 0);
  }

  // ---------- 文件 ----------

  async function loadFiles() {
    try {
      const resp = await fetch('/api/files?token=' + encodeURIComponent(token));
      if (!resp.ok) return;
      const files = await resp.json();
      fileList.innerHTML = '';
      if (files.length === 0) {
        fileList.innerHTML = '<div class="file-empty">暂无文件</div>';
        return;
      }
      for (const f of files) {
        const item = document.createElement('div');
        item.className = 'file-item';
        const a = document.createElement('a');
        a.textContent = '下载';
        a.href = `/api/files/${f.id}/download?token=${encodeURIComponent(token)}`;
        a.download = f.name;
        const name = document.createElement('span');
        name.className = 'fname';
        name.textContent = f.name;
        const size = document.createElement('span');
        size.className = 'fsize';
        size.textContent = formatSize(f.size);
        item.append(name, size, a);
        fileList.appendChild(item);
      }
    } catch (e) { /* 忽略 */ }
  }

  function formatSize(bytes) {
    if (bytes >= 1 << 30) return (bytes / (1 << 30)).toFixed(1) + ' GB';
    if (bytes >= 1 << 20) return (bytes / (1 << 20)).toFixed(1) + ' MB';
    if (bytes >= 1 << 10) return (bytes / (1 << 10)).toFixed(1) + ' KB';
    return bytes + ' B';
  }

  // ---------- 播放控制 ----------

  $('btnPlay').addEventListener('click', () => {
    if (video.paused) video.play().catch(() => {}); else video.pause();
  });
  $('btnMute').addEventListener('click', () => {
    video.muted = !video.muted;
    $('btnMute').textContent = video.muted ? '取消静音' : '静音';
  });
  $('btnFullscreen').addEventListener('click', () => {
    const wrap = $('videoWrap');
    if (document.fullscreenElement) document.exitFullscreen();
    else wrap.requestFullscreen().catch(() => {});
  });

  // ---------- 本地录制 ----------

  $('btnRecord').addEventListener('click', () => {
    const btn = $('btnRecord');
    if (mediaRecorder && mediaRecorder.state === 'recording') {
      mediaRecorder.stop();
      return;
    }
    try {
      const stream = video.captureStream();
      const mime = ['video/webm;codecs=vp9,opus', 'video/webm;codecs=vp8,opus', 'video/webm']
        .find(m => MediaRecorder.isTypeSupported(m));
      if (!mime) { showToast('当前浏览器不支持录制'); return; }
      recordedChunks = [];
      mediaRecorder = new MediaRecorder(stream, { mimeType: mime, videoBitsPerSecond: 2500000 });
      mediaRecorder.ondataavailable = e => { if (e.data.size) recordedChunks.push(e.data); };
      mediaRecorder.onstop = () => {
        const blob = new Blob(recordedChunks, { type: 'video/webm' });
        const a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = `课堂录制_${new Date().toISOString().replace(/[:.]/g, '-').slice(0, 19)}.webm`;
        a.click();
        URL.revokeObjectURL(a.href);
        btn.textContent = '● 录制';
        btn.classList.remove('recording');
        mediaRecorder = null;
      };
      mediaRecorder.start(1000);
      btn.textContent = '■ 停止';
      btn.classList.add('recording');
      showToast('开始录制，再次点击停止并保存');
    } catch (e) {
      showToast('录制失败：' + e.message);
    }
  });

  // ---------- 离开 ----------

  $('btnLeave').addEventListener('click', () => {
    if (!confirm('确定离开频道？')) return;
    manualClose = true;
    clearTimeout(reconnectTimer);
    clearSavedSession();
    try { ws && ws.close(); } catch (e) {}
    location.reload();
  });

  window.addEventListener('beforeunload', () => {
    manualClose = true;
    clearTimeout(reconnectTimer);
    try { ws && ws.close(); } catch (e) {}
  });

  // 启动欢迎页：最少展示 1.4s，会话探测结束后淡出
  const splash = $('splash');
  const splashMin = new Promise(r => setTimeout(r, 1400));
  Promise.all([splashMin, tryResume().catch(() => {})]).then(() => {
    splash.classList.add('hide');
    setTimeout(() => splash.remove(), 800);
  });
})();
