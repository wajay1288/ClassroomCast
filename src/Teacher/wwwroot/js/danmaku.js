/* 弹幕引擎：rAF 匀速平滑滚动 + 轨道防重叠 + 自然节奏
 * 参考 Bilibili：恒定像素速度、从右向左、轨道复用、允许轻度叠字 */
const Danmaku = (() => {
  let layer = null;
  let items = [];          // { el, x, speed, width, lane }
  let lanes = [];          // 每条轨道最后一个弹幕的 { el, x, width, speed }
  let rafId = null;
  let lastTs = 0;

  const LANE_H = 36;       // 轨道高度
  const LANE_TOP = 10;     // 首行距顶
  const GAP = 60;          // 同轨道两条弹幕的最小间隔（px）
  const BASE_DURATION = 9; // 基准穿越时长（秒），实际 ±12% 随机

  function init(el) {
    layer = el;
    if (!rafId) {
      lastTs = performance.now();
      rafId = requestAnimationFrame(tick);
    }
    new ResizeObserver(rebuildLanes).observe(el);
  }

  function rebuildLanes() {
    const n = laneCount();
    lanes = new Array(n).fill(null);
    items = items.filter(it => it.lane < n);
  }

  function laneCount() {
    if (!layer) return 1;
    return Math.max(1, Math.floor((layer.clientHeight * 0.62 - LANE_TOP) / LANE_H));
  }

  // 匀速：速度 = (容器宽 + 文本宽) / 时长，长短文本视觉速度一致
  function speedFor(width) {
    const dur = BASE_DURATION * (0.88 + Math.random() * 0.24);
    return (layer.clientWidth + width) / dur;
  }

  // 找一条可以安全进入的轨道：上一条的尾部已完全进入屏幕且拉开间隔
  function pickLane(speed, width) {
    const now = performance.now();
    const W = layer.clientWidth;
    for (let i = 0; i < lanes.length; i++) {
      const last = lanes[i];
      if (!last) return i;
      const tailX = last.x + last.width;             // 上一条的右缘位置
      if (tailX < W - GAP) {
        // 追碰预判：若新弹幕更快，估算其穿越期间是否能追上
        if (speed <= last.speed) return i;
        const catchUpT = (W + GAP) / (speed - last.speed); // 追上路程所需秒
        const remainT = (last.x + last.width) / last.speed; // 上一条完全滚出所需秒
        if (catchUpT > remainT) return i;
      }
    }
    return Math.floor(Math.random() * lanes.length); // 全忙：随机叠放（B 站同款）
  }

  function shoot(text, color, mine) {
    if (!layer || !text) return;
    rebuildLanes();
    const el = document.createElement('div');
    el.className = 'danmaku-item' + (mine ? ' mine' : '');
    el.textContent = text;
    if (color && !mine) el.style.color = color;
    el.style.left = '0px';
    layer.appendChild(el);

    const width = el.offsetWidth;
    const speed = speedFor(width);
    const lane = pickLane(speed, width);
    const item = {
      el,
      x: layer.clientWidth + 2,   // 从右缘外出发
      speed,
      width,
      lane
    };
    el.style.top = (LANE_TOP + lane * LANE_H) + 'px';
    items.push(item);
    lanes[lane] = item;
  }

  function tick(ts) {
    const dt = Math.min(0.05, (ts - lastTs) / 1000); // 切后台后回来不跳帧
    lastTs = ts;
    for (let i = items.length - 1; i >= 0; i--) {
      const it = items[i];
      it.x -= it.speed * dt;
      if (it.x + it.width < -8) {
        it.el.remove();
        items.splice(i, 1);
        if (lanes[it.lane] === it) lanes[it.lane] = null;
        continue;
      }
      it.el.style.transform = `translate3d(${it.x}px,0,0)`;
    }
    rafId = requestAnimationFrame(tick);
  }

  return { init, shoot };
})();
