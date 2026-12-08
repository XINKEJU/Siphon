#!/usr/bin/env python3
"""生成 Siphon 的 Windows 图标资源（纯标准库，无第三方依赖）。

用法：
    python windows/tools/make_icons.py

产出（写入 windows/src/Siphon.Windows/Assets）：
    AppIcon.ico          应用图标：圆角矩形品牌底 + 白色下载箭头（16…256 共 10 档）
    SiphonTray.ico       托盘图标（浅色任务栏）
    SiphonTrayDark.ico   托盘图标（深色任务栏，多一圈浅色描边与背景分离）
    ThumbPlay.ico        任务栏缩略图工具栏按钮：继续全部
    ThumbPause.ico       任务栏缩略图工具栏按钮：暂停全部
    ThumbMini.ico        任务栏缩略图工具栏按钮：下载小窗

设计要点：
- Windows 不会像 macOS 那样给图标套圆角遮罩，方形满铺图标在桌面/任务栏上会显得生硬，
  因此底板直接画成圆角矩形（半径 ≈ 22% 边长），四角留透明。
- 所有尺寸都由 512×512 母版按面积平均下采样得到，小尺寸不出现锯齿；
  下采样在预乘 alpha 空间进行，避免透明边缘发黑。
- ICO 内部条目全部使用 PNG 压缩（Vista 起支持），256 档也不会超 64 KB 上限。
"""

import math
import os
import struct
import zlib

MASTER = 512
APP_SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
TRAY_SIZES = [16, 20, 24, 32, 40, 48, 64, 128]
THUMB_SIZES = [16, 24, 32]

# 品牌渐变：左上浅蓝 → 中段蓝 → 右下紫（与既有 AppIcon 配色一致）。
STOPS = [
    (0.00, (138, 216, 255)),
    (0.48, (61, 139, 255)),
    (1.00, (107, 75, 224)),
]


def gradient(t):
    t = max(0.0, min(1.0, t))
    for i in range(len(STOPS) - 1):
        t0, c0 = STOPS[i]
        t1, c1 = STOPS[i + 1]
        if t <= t1:
            k = (t - t0) / (t1 - t0) if t1 > t0 else 0.0
            return tuple(c0[j] + (c1[j] - c0[j]) * k for j in range(3))
    return STOPS[-1][1]


def sd_round_rect(x, y, cx, cy, hw, hh, r):
    dx = abs(x - cx) - (hw - r)
    dy = abs(y - cy) - (hh - r)
    ox = max(dx, 0.0)
    oy = max(dy, 0.0)
    return math.hypot(ox, oy) + min(max(dx, dy), 0.0) - r


def sd_capsule(x, y, ax, ay, bx, by, r):
    pax, pay = x - ax, y - ay
    bax, bay = bx - ax, by - ay
    denom = bax * bax + bay * bay
    h = 0.0 if denom == 0 else (pax * bax + pay * bay) / denom
    h = max(0.0, min(1.0, h))
    return math.hypot(pax - bax * h, pay - bay * h) - r


def sd_triangle(x, y, p0, p1, p2, r):
    """等边三角形的 SDF（带圆角），用于「继续」图标。"""
    def edge(ax, ay, bx, by):
        ex, ey = bx - ax, by - ay
        wx, wy = x - ax, y - ay
        t = max(0.0, min(1.0, (wx * ex + wy * ey) / (ex * ex + ey * ey)))
        return math.hypot(wx - ex * t, wy - ey * t)

    d = min(edge(*p0, *p1), edge(*p1, *p2), edge(*p2, *p0))
    # 判断点是否在三角形内部（顺时针/逆时针通用）。
    def sign(ax, ay, bx, by):
        return (x - ax) * (by - ay) - (bx - ax) * (y - ay)

    s0, s1, s2 = sign(*p0, *p1), sign(*p1, *p2), sign(*p2, *p0)
    inside = (s0 >= 0 and s1 >= 0 and s2 >= 0) or (s0 <= 0 and s1 <= 0 and s2 <= 0)
    # 内部为负、外部为正，再整体外扩 r 得到圆角三角形。
    return (-d if inside else d) - r


def cover(d, aa=1.0):
    """SDF → 覆盖率（0..1）。"""
    return max(0.0, min(1.0, 0.5 - d / aa))


def glyph_download(x, y, s):
    """白色下载箭头 + 底部横条（沿用既有品牌图形）。"""
    shaft = sd_capsule(x, y, 0.50 * s, 0.22 * s, 0.50 * s, 0.62 * s, 0.058 * s)
    left = sd_capsule(x, y, 0.50 * s, 0.68 * s, 0.24 * s, 0.42 * s, 0.058 * s)
    right = sd_capsule(x, y, 0.50 * s, 0.68 * s, 0.76 * s, 0.42 * s, 0.058 * s)
    bar = sd_capsule(x, y, 0.28 * s, 0.81 * s, 0.72 * s, 0.81 * s, 0.052 * s)
    return min(shaft, left, right, bar)


def glyph_play(x, y, s):
    return sd_triangle(x, y,
                       (0.36 * s, 0.28 * s), (0.36 * s, 0.72 * s), (0.72 * s, 0.50 * s),
                       0.035 * s)


def glyph_pause(x, y, s):
    a = sd_capsule(x, y, 0.37 * s, 0.30 * s, 0.37 * s, 0.70 * s, 0.055 * s)
    b = sd_capsule(x, y, 0.63 * s, 0.30 * s, 0.63 * s, 0.70 * s, 0.055 * s)
    return min(a, b)


def glyph_mini(x, y, s):
    """小窗：圆角窗口外框 + 底部状态条。"""
    outer = sd_round_rect(x, y, 0.5 * s, 0.47 * s, 0.27 * s, 0.21 * s, 0.07 * s)
    inner = sd_round_rect(x, y, 0.5 * s, 0.47 * s, 0.205 * s, 0.145 * s, 0.035 * s)
    frame = max(outer, -inner)
    strip = sd_capsule(x, y, 0.38 * s, 0.76 * s, 0.62 * s, 0.76 * s, 0.035 * s)
    return min(frame, strip)


def render_master(kind):
    """渲染 512×512 母版，返回预乘 alpha 的 float RGBA 平面数组。"""
    s = float(MASTER)
    tile_hw = s / 2 - 1.0
    radius = 0.22 * s
    out = [0.0] * (MASTER * MASTER * 4)

    glyph_fn = {
        "app": glyph_download,
        "tray": glyph_download,
        "tray-dark": glyph_download,
        "play": glyph_play,
        "pause": glyph_pause,
        "mini": glyph_mini,
    }[kind]

    for py in range(MASTER):
        y = py + 0.5
        for px in range(MASTER):
            x = px + 0.5
            idx = (py * MASTER + px) * 4

            d_tile = sd_round_rect(x, y, s / 2, s / 2, tile_hw, tile_hw, radius)
            a_tile = cover(d_tile)
            if a_tile <= 0.0:
                continue

            base = gradient((x + y) / (2 * s))
            # 左上角轻微高光，给底板一点体积感。
            glow = max(0.0, 1.0 - math.hypot(x, y) / (0.75 * s)) * 0.20
            r = base[0] + (255 - base[0]) * glow
            g = base[1] + (255 - base[1]) * glow
            b = base[2] + (255 - base[2]) * glow

            if kind == "tray-dark":
                # 深色任务栏上需要一圈浅色描边，否则彩色底板会融进背景。
                ring = cover(abs(d_tile + 2.0) - 2.0)
                r = r + (255 - r) * ring * 0.85
                g = g + (255 - g) * ring * 0.85
                b = b + (255 - b) * ring * 0.85

            a_glyph = cover(glyph_fn(x, y, s))
            if a_glyph > 0.0:
                r = r + (248 - r) * a_glyph
                g = g + (252 - g) * a_glyph
                b = b + (255 - b) * a_glyph

            out[idx] = r * a_tile
            out[idx + 1] = g * a_tile
            out[idx + 2] = b * a_tile
            out[idx + 3] = 255.0 * a_tile
    return out


def downsample(master, target):
    """面积平均下采样（预乘空间），返回非预乘 RGBA bytes。"""
    scale = MASTER / target
    result = bytearray(target * target * 4)
    for ty in range(target):
        y0, y1 = ty * scale, (ty + 1) * scale
        rows = []
        iy = int(math.floor(y0))
        while iy < y1 and iy < MASTER:
            w = min(iy + 1, y1) - max(iy, y0)
            if w > 0:
                rows.append((iy, w))
            iy += 1
        for tx in range(target):
            x0, x1 = tx * scale, (tx + 1) * scale
            acc = [0.0, 0.0, 0.0, 0.0]
            ix = int(math.floor(x0))
            cols = []
            while ix < x1 and ix < MASTER:
                w = min(ix + 1, x1) - max(ix, x0)
                if w > 0:
                    cols.append((ix, w))
                ix += 1
            for iy2, wy in rows:
                base = iy2 * MASTER * 4
                for ix2, wx in cols:
                    w = wx * wy
                    i = base + ix2 * 4
                    acc[0] += master[i] * w
                    acc[1] += master[i + 1] * w
                    acc[2] += master[i + 2] * w
                    acc[3] += master[i + 3] * w
            area = scale * scale
            a = acc[3] / area
            o = (ty * target + tx) * 4
            if a <= 0.5:
                continue
            result[o] = min(255, max(0, int(round(acc[0] / acc[3] * 255.0))))
            result[o + 1] = min(255, max(0, int(round(acc[1] / acc[3] * 255.0))))
            result[o + 2] = min(255, max(0, int(round(acc[2] / acc[3] * 255.0))))
            result[o + 3] = min(255, max(0, int(round(a))))
    return bytes(result)


def png_bytes(w, h, rgba):
    raw = bytearray()
    for y in range(h):
        raw.append(0)
        raw += rgba[y * w * 4:(y + 1) * w * 4]

    def chunk(tag, data):
        return (struct.pack(">I", len(data)) + tag + data
                + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF))

    header = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
            + chunk(b"IDAT", zlib.compress(bytes(raw), 9)) + chunk(b"IEND", b""))


def write_ico(path, images):
    """images: [(size, png_bytes)]，全部以 PNG 条目写入。"""
    count = len(images)
    header = struct.pack("<HHH", 0, 1, count)
    offset = 6 + 16 * count
    entries = bytearray()
    blob = bytearray()
    for size, data in images:
        entries += struct.pack("<BBBBHHII",
                               size if size < 256 else 0,
                               size if size < 256 else 0,
                               0, 0, 1, 32, len(data), offset)
        blob += data
        offset += len(data)
    with open(path, "wb") as fh:
        fh.write(header + bytes(entries) + bytes(blob))
    return 6 + 16 * count + len(blob)


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    assets = os.path.join(root, "src", "Siphon.Windows", "Assets")
    os.makedirs(assets, exist_ok=True)

    masters = {
        "app": render_master("app"),
        "tray": None,          # 与 app 相同，直接复用
        "tray-dark": render_master("tray-dark"),
        "play": render_master("play"),
        "pause": render_master("pause"),
        "mini": render_master("mini"),
    }
    masters["tray"] = masters["app"]

    def build(kind, sizes):
        images = []
        for size in sizes:
            rgba = downsample(masters[kind], size)
            images.append((size, png_bytes(size, size, rgba)))
        return images

    outputs = [
        ("AppIcon.ico", build("app", APP_SIZES)),
        ("SiphonTray.ico", build("tray", TRAY_SIZES)),
        ("SiphonTrayDark.ico", build("tray-dark", TRAY_SIZES)),
        ("ThumbPlay.ico", build("play", THUMB_SIZES)),
        ("ThumbPause.ico", build("pause", THUMB_SIZES)),
        ("ThumbMini.ico", build("mini", THUMB_SIZES)),
    ]

    for name, images in outputs:
        path = os.path.join(assets, name)
        size = write_ico(path, images)
        print(f"{name:22s} {size:>8d} bytes  sizes={[s for s, _ in images]}")

    # 预览图（方便人工目检），放在仓库外的临时目录。
    preview = os.path.join(os.path.dirname(root), ".workbuddy", "tmp", "icon-preview")
    os.makedirs(preview, exist_ok=True)
    for kind in ("app", "tray-dark", "play", "pause", "mini"):
        rgba = downsample(masters[kind], 256)
        with open(os.path.join(preview, f"{kind}_256.png"), "wb") as fh:
            fh.write(png_bytes(256, 256, rgba))
    for size in (16, 32, 48):
        rgba = downsample(masters["app"], size)
        with open(os.path.join(preview, f"app_{size}.png"), "wb") as fh:
            fh.write(png_bytes(size, size, rgba))
    print("preview ->", preview)


if __name__ == "__main__":
    main()
