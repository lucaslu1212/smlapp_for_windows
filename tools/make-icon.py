"""生成 SmlApp 图标（纯标准库，无需 PIL）。

设计：淡蓝渐变圆角方块 + 白色显示器 + 绿色在线点（呼应主色 #07C160）。
输出：src/SmlApp/Assets/SmlApp.ico（16~256 多尺寸）+ build/icon-preview/*.png 预览。

用法：python tools/make-icon.py
"""

import math
import os
import struct
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ICO_PATH = os.path.join(ROOT, "src", "SmlApp", "Assets", "SmlApp.ico")
PREVIEW_DIR = os.path.join(ROOT, "build", "icon-preview")

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SS = 4  # 超采样倍数

# 淡蓝渐变（左上 → 右下）
BG_TOP = (207, 238, 252)
BG_BOTTOM = (137, 205, 240)
WHITE = (255, 255, 255)
GREEN = (7, 193, 96)
CLEAR = (0, 0, 0, 0)

# 几何比例（相对画布边长）；小尺寸单独调参，保证 16px 下可辨识
CORNER_R = 0.225
GEO_LARGE = {
    "screen": (0.195, 0.235, 0.805, 0.645, 0.050),   # x0, y0, x1, y1, radius
    "neck": (0.455, 0.645, 0.545, 0.700),
    "base": (0.335, 0.700, 0.665, 0.752, 0.024),
    "dot": (0.712, 0.338, 0.040),                     # cx, cy, r
}
GEO_SMALL = {
    "screen": (0.170, 0.220, 0.830, 0.645, 0.055),
    "neck": (0.450, 0.645, 0.550, 0.700),
    "base": (0.320, 0.700, 0.680, 0.756, 0.024),
    "dot": (0.735, 0.325, 0.058),
}


def geometry(size):
    return GEO_SMALL if size <= 32 else GEO_LARGE


def in_rrect(x, y, x0, y0, x1, y1, r):
    if x < x0 or x > x1 or y < y0 or y > y1:
        return False
    if r <= 0:
        return True
    if x < x0 + r and y < y0 + r:
        return (x - (x0 + r)) ** 2 + (y - (y0 + r)) ** 2 <= r * r
    if x > x1 - r and y < y0 + r:
        return (x - (x1 - r)) ** 2 + (y - (y0 + r)) ** 2 <= r * r
    if x < x0 + r and y > y1 - r:
        return (x - (x0 + r)) ** 2 + (y - (y1 - r)) ** 2 <= r * r
    if x > x1 - r and y > y1 - r:
        return (x - (x1 - r)) ** 2 + (y - (y1 - r)) ** 2 <= r * r
    return True


def color_at(u, v, geo):
    if not in_rrect(u, v, 0.0, 0.0, 1.0, 1.0, CORNER_R):
        return CLEAR

    # 白色显示器（屏幕 + 支架 + 底盘）
    if in_rrect(u, v, *geo["screen"]):
        pass
    elif geo["neck"][0] <= u <= geo["neck"][2] and geo["neck"][1] <= v <= geo["neck"][3]:
        pass
    elif in_rrect(u, v, *geo["base"]):
        pass
    else:
        t = (u + v) * 0.5
        return (
            int(BG_TOP[0] + (BG_BOTTOM[0] - BG_TOP[0]) * t),
            int(BG_TOP[1] + (BG_BOTTOM[1] - BG_TOP[1]) * t),
            int(BG_TOP[2] + (BG_BOTTOM[2] - BG_TOP[2]) * t),
            255,
        )

    # 屏幕上的在线点
    cx, cy, cr = geo["dot"]
    if (u - cx) ** 2 + (v - cy) ** 2 <= cr * cr:
        return (*GREEN, 255)

    return (*WHITE, 255)


def render(size):
    n = size * SS
    geo = geometry(size)
    buf = bytearray(n * n * 4)
    for py in range(n):
        v = (py + 0.5) / n
        row = py * n * 4
        for px in range(n):
            u = (px + 0.5) / n
            r, g, b, a = color_at(u, v, geo)
            i = row + px * 4
            buf[i] = r
            buf[i + 1] = g
            buf[i + 2] = b
            buf[i + 3] = a

    out = bytearray(size * size * 4)
    area = SS * SS
    for y in range(size):
        for x in range(size):
            rs = gs = bs = als = 0
            for dy in range(SS):
                base = ((y * SS + dy) * n + x * SS) * 4
                for dx in range(SS):
                    i = base + dx * 4
                    rs += buf[i]
                    gs += buf[i + 1]
                    bs += buf[i + 2]
                    als += buf[i + 3]
            j = (y * size + x) * 4
            out[j] = rs // area
            out[j + 1] = gs // area
            out[j + 2] = bs // area
            out[j + 3] = als // area
    return bytes(out)


def png_bytes(w, h, rgba):
    raw = bytearray()
    stride = w * 4
    for y in range(h):
        raw.append(0)
        raw.extend(rgba[y * stride:(y + 1) * stride])

    def chunk(tag, data):
        return (struct.pack(">I", len(data)) + tag + data +
                struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF))

    ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) +
            chunk(b"IDAT", zlib.compress(bytes(raw), 9)) + chunk(b"IEND", b""))


def write_ico(path, images):
    count = len(images)
    header = struct.pack("<HHH", 0, 1, count)
    offset = 6 + 16 * count
    entries = b""
    payload = b""
    for size, png in images:
        dim = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(png), offset)
        offset += len(png)
        payload += png
    with open(path, "wb") as f:
        f.write(header + entries + payload)


def main():
    os.makedirs(os.path.dirname(ICO_PATH), exist_ok=True)
    os.makedirs(PREVIEW_DIR, exist_ok=True)

    images = []
    for size in SIZES:
        rgba = render(size)
        png = png_bytes(size, size, rgba)
        images.append((size, png))
        with open(os.path.join(PREVIEW_DIR, f"icon-{size}.png"), "wb") as f:
            f.write(png)
        print(f"rendered {size}x{size}")

    write_ico(ICO_PATH, images)
    print("wrote", ICO_PATH, os.path.getsize(ICO_PATH), "bytes")

    # 16px 最近邻放大 8 倍，便于目检
    small = open(os.path.join(PREVIEW_DIR, "icon-16.png"), "rb").read()
    # 直接用已计算的像素重绘放大版
    rgba16 = render(16)
    scale = 8
    big = bytearray(16 * scale * 16 * scale * 4)
    for y in range(16 * scale):
        for x in range(16 * scale):
            si = ((y // scale) * 16 + (x // scale)) * 4
            di = (y * 16 * scale + x) * 4
            big[di:di + 4] = rgba16[si:si + 4]
    with open(os.path.join(PREVIEW_DIR, "icon-16-zoom.png"), "wb") as f:
        f.write(png_bytes(16 * scale, 16 * scale, bytes(big)))
    print("previews in", PREVIEW_DIR)


if __name__ == "__main__":
    main()
