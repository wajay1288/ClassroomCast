"""并发压测：N 个学生同时连接，统计各自收到的字节数与帧数。"""
import asyncio, json, time, random
import urllib.request
import websockets

BASE = "http://192.168.2.203:8080"
N = 12
DURATION = 15

def join(password, nick):
    req = urllib.request.Request(
        BASE + "/api/join",
        data=json.dumps({"password": password, "nickname": nick}).encode(),
        headers={"Content-Type": "application/json"}, method="POST")
    return json.load(urllib.request.urlopen(req))["token"]

async def viewer(i, results):
    token = await asyncio.to_thread(join, "790919", f"压测{i:02d}")
    got_bytes = 0
    got_frames = 0
    t0 = time.time()
    try:
        async with websockets.connect(f"ws://192.168.2.203:8080/ws?token={token}", max_size=None) as ws:
            while time.time() - t0 < DURATION:
                try:
                    msg = await asyncio.wait_for(ws.recv(), timeout=5)
                except asyncio.TimeoutError:
                    continue
                if isinstance(msg, bytes):
                    got_bytes += len(msg)
                    got_frames += 1
    except Exception as e:
        results[i] = (got_bytes, got_frames, f"err:{e}")
        return
    results[i] = (got_bytes, got_frames, "ok")

async def main():
    results = {}
    t0 = time.time()
    await asyncio.gather(*(viewer(i, results) for i in range(N)))
    el = time.time() - t0
    total = sum(r[0] for r in results.values())
    okc = sum(1 for r in results.values() if r[2] == "ok")
    print(f"{N} 客户端 / {el:.0f}s: 成功 {okc}, 总流量 {total/1e6:.1f}MB, "
          f"平均每端 {total/N/1e6:.2f}MB, 帧数 {min(r[1] for r in results.values())}~{max(r[1] for r in results.values())}")
    for i in sorted(results):
        b, f, st = results[i]
        if st != "ok":
            print(f"  [{i}] {st} bytes={b} frames={f}")

asyncio.run(main())
