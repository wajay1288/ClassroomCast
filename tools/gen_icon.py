"""生成立体应用图标：深青绿渐变圆角方块 + 白色校徽（投影/高光 3D 效果）。"""
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance
import math, os

SRC = r"C:/Users/ThinkPad/.kimi-code/sessions/wd_thinkpad_f2a239b6dea3/session_8ec7690d-11df-4c62-adb2-2e169b630816/media/f_bb1b67a8-24b5-4b99-ba98-3a22b607c49e.png"
OUT = r"C:/Users/ThinkPad/ClassroomCast/src/Teacher/wwwroot/assets"
os.makedirs(OUT, exist_ok=True)

S = 1024  # 主尺寸，后续缩放

def rounded_gradient(size, radius, top, bottom):
    """圆角方块 + 竖直渐变 + 顶部径向高光（3D 立体感）"""
    # 竖直渐变
    grad = Image.new("RGB", (1, size))
    for y in range(size):
        t = y / (size - 1)
        c = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
        grad.putpixel((0, y), c)
    grad = grad.resize((size, size))

    # 顶部径向高光
    hi = Image.new("L", (size, size), 0)
    d = ImageDraw.Draw(hi)
    cx, cy, r = size * 0.5, size * 0.28, size * 0.75
    for i in range(60, 0, -1):
        rr = r * i / 60
        alpha = int(70 * (1 - i / 60))
        d.ellipse([cx - rr, cy - rr, cx + rr, cy + rr], fill=alpha)
    hi = hi.filter(ImageFilter.GaussianBlur(40))
    white = Image.new("RGB", (size, size), (255, 255, 255))
    grad = Image.composite(white, grad, hi.point(lambda v: v))

    # 底部内阴影（压暗下缘增加厚度感）
    shade = Image.new("L", (size, size), 0)
    d2 = ImageDraw.Draw(shade)
    d2.rectangle([0, size * 0.75, size, size], fill=60)
    shade = shade.filter(ImageFilter.GaussianBlur(50))
    black = Image.new("RGB", (size, size), (0, 20, 16))
    grad = Image.composite(black, grad, shade)

    # 圆角蒙版
    mask = Image.new("L", (size, size), 0)
    dm = ImageDraw.Draw(mask)
    dm.rounded_rectangle([0, 0, size - 1, size - 1], radius=radius, fill=255)

    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    out.paste(grad.convert("RGBA"), (0, 0), mask)
    return out, mask

def main():
    base, mask = rounded_gradient(S, int(S * 0.22), (18, 148, 122), (8, 74, 62))

    # 校徽（白色镂空 PNG，取左侧正方形）
    logo = Image.open(SRC).convert("RGBA")
    emblem = logo.crop((0, 0, logo.height, logo.height))
    es = int(S * 0.62)
    emblem = emblem.resize((es, es), Image.LANCZOS)
    ex, ey = (S - es) // 2, int(S * 0.19)

    # 3D：投影（右下柔和黑影）
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    alpha = emblem.split()[3].point(lambda v: v)  # 校徽 alpha
    blk = Image.new("RGBA", (es, es), (0, 30, 25, 160))
    blk.putalpha(alpha.point(lambda v: int(v * 0.55)))
    shadow.alpha_composite(blk, (ex + 10, ey + 16))
    shadow = shadow.filter(ImageFilter.GaussianBlur(14))
    base.alpha_composite(shadow)

    # 3D：顶部微高光（左上白色偏移，模拟受光面）
    glow = Image.new("RGBA", (es, es), (255, 255, 255, 60))
    glow.putalpha(alpha.point(lambda v: int(v * 0.35)))
    base.alpha_composite(glow, (ex - 4, ey - 6))

    # 校徽本体
    base.alpha_composite(emblem, (ex, ey))

    # 顶部玻璃光泽条（横幅式高光，增强立体感）
    gloss = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    dg = ImageDraw.Draw(gloss)
    dg.rounded_rectangle([0, 0, S - 1, int(S * 0.42)], radius=int(S * 0.22), fill=(255, 255, 255, 26))
    gloss.putalpha(Image.composite(gloss.split()[3], Image.new("L", (S, S), 0), mask))
    base.alpha_composite(gloss)

    base.save(os.path.join(OUT, "icon-512.png"))
    base.resize((192, 192), Image.LANCZOS).save(os.path.join(OUT, "icon-192.png"))

    # ICO（多尺寸）：exe 图标与 favicon
    sizes = [(256, 256), (48, 48), (32, 32), (16, 16)]
    base.save(os.path.join(OUT, "app.ico"), sizes=sizes)
    base.resize((64, 64), Image.LANCZOS).save(os.path.join(OUT, "favicon.ico"), sizes=[(64, 64), (32, 32), (16, 16)])

    # 复制白色原 logo 与校徽供页面使用
    logo.save(os.path.join(OUT, "logo-white.png"))
    emblem_full = logo.crop((0, 0, logo.height, logo.height))
    emblem_full.save(os.path.join(OUT, "emblem-white.png"))
    print("done:", os.listdir(OUT))

main()
