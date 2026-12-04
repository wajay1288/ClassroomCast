"""抓取服务器推流样本：加入频道，收取二进制帧并即时落盘。"""
import asyncio, json, struct
import urllib.request
import websockets

BASE = "http://192.168.2.203:8080"

def join(password, nick):
    req = urllib.request.Request(
        BASE + "/api/join",
        data=json.dumps({"password": password, "nickname": nick}).encode(),
        headers={"Content-Type": "application/json"}, method="POST")
    return json.load(urllib.request.urlopen(req))["token"]

def boxes(buf):
    out, off = [], 0
    while off + 8 <= len(buf):
        size, typ = struct.unpack(">I4s", buf[off:off+8])
        out.append((typ.decode(), size))
        if size < 8: break
        off += size
    return out

async def main():
    token = join("222068", "抓样" + str(__import__("random").randint(100,999)))
    print("token:", token)
    out = open("probe_out.mp4", "wb")
    try:
        async with websockets.connect(f"{BASE.replace('http','ws')}/ws?token={token}", max_size=None) as ws:
            for i in range(8):
                try:
                    msg = await asyncio.wait_for(ws.recv(), timeout=25)
                except asyncio.TimeoutError:
                    print(f"[{i}] timeout")
                    break
                if isinstance(msg, bytes):
                    out.write(msg)
                    out.flush()
                    print(f"bin[{i}] {len(msg)} bytes, boxes={boxes(msg)[:6]}")
                else:
                    print(f"txt[{i}] {msg[:120]}")
    finally:
        out.close()
    print("saved probe_out.mp4")

asyncio.run(main())
