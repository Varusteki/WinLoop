#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
WinLoop 图标「主图」生成器 —— 从头设计，只画图形本体，不画底色。

================================= 与 make_icons.py 的分工 =================================
本脚本产出 `icon-master.png`（透明背景、只有图形）+ 同名 `icon-master.json`
（记录该方案用的底色），交给同目录的 `make_icons.py` 合成：
    · 圆角矩形底色
    · 按用途分档（appIcon 撑满 / trayIcon 留边框）
    · 逐档缩放 + 手工打包多尺寸 ICO
**改图标只需要动本文件**，底色与打包规则不要在这里重复实现。

用法
----
    python redesign_master.py --preview       # 三方案对比图（不覆盖仓库文件）
    python redesign_master.py --inspect       # 16~32px 放大 10 倍，查小尺寸
    python redesign_master.py --master swipe  # 出主图到 probe-out/icon/
    python make_icons.py probe-out/icon       # 合成三套图标（自动读 json 里的底色）

三个方向（全部围绕「圆环」）
------------------------------
    menu       忠实还原    完整环 + 右上 45° 一格高亮，软件默认配色（银灰 + 亮蓝）
    menu_icon  忠实形态    同上，配色换成深底白环 + 橙格
    gap        旧方案      环留缺口、浮块高亮 —— **与软件实际渲染不一致**，仅供对照

设计约束（与审美无关，必须满足）
------------------------------
0. **形态必须与软件的默认渲染一致。** 图标是给用户"预告"菜单长什么样的，
   所以先对齐 BasicRadialMenu：完整环带（无缺口）+ 一个 45° 扇区整块变亮（无缝、
   不浮起），高亮格内外径与环完全一致。任何"为了好看"的造型化（缺口、浮块、
   外发光）都会让用户打开菜单时觉得"跟图标不一样"。
   **唯一允许的偏离是环的厚度**：软件内外比 0.56，图标取 0.44（更厚）。
   0.56 在 256px 下是一根细圈，做应用图标显虚；厚度不影响"形态"的辨识，
   只影响观感权重，所以这一处可以从视觉出发。
1. **16px 必须能认出来。** 托盘只显示 16px：高频细节（细线、小字、多段细分）
   降采样后都会糊成噪点。当前形态只有两个特征：环 + 一段变色，已经是最简。
2. **环的孔径不能太小。** 孔径太小，16px 下中心被填满，环就退化成圆盘，
   "圆环"这个语义整个丢掉。0.44 的孔径在 16px 下中心还剩约 5px；
   再往下调（试过 0.40/0.36）托盘里就开始糊成实心点。
3. **高亮色的选择看"与环的明度差"，不是看饱和度。** 实测银灰环 + 亮蓝格
   在 16px 下比白环 + 橙格更清楚 —— 橙与白亮度接近（L≈0.29 vs 0.92），
   降采样后糊成一片；蓝与银灰既有明度差又有色相差。改高亮色前先出 --inspect。
4. **底色与图形必须拉开对比。** 见 PALETTES。
5. **图形撑满画布。** `make_icons.py` 按 bbox 裁掉透明留白再缩放，
   留白会实打实吃掉图标大小。
"""

import json
import math
import os
import sys

from PIL import Image, ImageDraw, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import make_icons as mi          # 复用底色合成与分档参数，避免两套规则

# 4096 而不是 2048：logo 出 1024，需要 4 倍降采样才能让长斜边（弧线、箭头）
# 不带可见锯齿。图标侧再从 256 缩，只会更干净。
CANVAS = 4096
C = CANVAS // 2
R = 2000

FONT_CANDIDATES = [
    r"C:\Windows\Fonts\msyh.ttc",
    r"C:\Windows\Fonts\msyhbd.ttc",
    r"C:\Windows\Fonts\simhei.ttf",
]


# ============================ 调色板 ============================
# 每个方案一套；底色会写进 icon-master.json 供 make_icons.py 使用。

PALETTES = {
    # 忠实版：直接用软件默认配色（BasicRadialMenuConfig 的默认值）
    "menu":      dict(tile=(43, 46, 53),   mark=(192, 192, 192), accent=(0, 122, 255)),
    # 图标版：形态与软件一致，配色换成高对比（深底上的白 + 橙）
    "menu_icon": dict(tile=(43, 46, 53),   mark=(237, 239, 242), accent=(255, 122, 69)),
    "ring8":     dict(tile=(13, 91, 84),   mark=(246, 247, 245), accent=(255, 122, 69)),
    "gap":       dict(tile=(43, 46, 53),   mark=(237, 239, 242), accent=(255, 122, 69)),
    "ring8d":    dict(tile=(31, 41, 55),   mark=(237, 239, 242), accent=(255, 179, 71)),
}


def _rgba(c):
    return (c[0], c[1], c[2], 255)


# ============================ 绘图工具 ============================

def new_master():
    return Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))


SECTORS = 8
SECTOR_DEG = 360.0 / SECTORS
FIRST_AXIS = -90.0          # 第 1 格中心朝正上方（与 RadialMenu.FirstSectorAxisDeg 一致）
HIGHLIGHT = 1               # 右上 = Position2


def new_master():
    return Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))


def annular_wedge(cx, cy, r_in, r_out, a0_deg, a1_deg, steps=144):
    """环形楔形（外弧正向 + 内弧反向，闭合）的多边形点列。"""
    pts = []
    a0, a1 = math.radians(a0_deg), math.radians(a1_deg)
    for i in range(steps + 1):
        a = a0 + (a1 - a0) * i / steps
        pts.append((cx + r_out * math.cos(a), cy + r_out * math.sin(a)))
    for i in range(steps, -1, -1):
        a = a0 + (a1 - a0) * i / steps
        pts.append((cx + r_in * math.cos(a), cy + r_in * math.sin(a)))
    return pts


def load_font(size):
    for p in FONT_CANDIDATES:
        if os.path.exists(p):
            try:
                return ImageFont.truetype(p, size)
            except Exception:
                pass
    return ImageFont.load_default()


# ============================ 方案 1：八段圆环 ============================

def concept_ring8(pal=PALETTES["ring8"], r_in_ratio=0.46, gap_deg=3.0):
    """环被 8 条 3° 细缝分成 8 格，右上一格高亮。

    这就是径向菜单本身：8 个方向、一个已选中。孔径取 0.46R，
    16px 时中心还剩约 7px 的空洞，环不会退化成实心盘。
    """
    im = new_master()
    d = ImageDraw.Draw(im)
    mark = _rgba(pal["mark"])
    accent = _rgba(pal["accent"])
    r_in = R * r_in_ratio

    for k in range(SECTORS):
        axis = FIRST_AXIS + k * SECTOR_DEG
        half = (SECTOR_DEG - gap_deg) / 2.0
        color = accent if k == HIGHLIGHT else mark
        d.polygon(annular_wedge(C, C, r_in, R, axis - half, axis + half), fill=color)
    return im


# ============================ 方案 2：缺口环 ============================

def concept_menu(pal=PALETTES["menu"], r_in_ratio=0.44, span_deg=45.0):
    """**与软件实际渲染一致**：完整圆环 + 其中一格整块填高亮色。

    对照 BasicRadialMenu.cs：
      · 底层 = 外圆 − 内圆 的完整环带，无缺口、无缝隙
      · 8 个 45° 扇区初始透明；HighlightItem() 把选中的那一格 Fill 成高亮色
      · 环色 RingColor 默认 #C0C0C0，高亮色 HighlightColor 默认 #007AFF

    ⚠️ 内外比取 **0.44**（环厚 56%），比软件默认的 28/50=0.56 更厚。
    这是图标侧唯一一处刻意偏离：0.56 在 256px 下读作"一根细圈"，
    作为应用图标显得虚；0.44 才立得住。实测 0.44 在 16px 下中心孔仍有
    约 5px、蓝格形状更饱满，没有退化成实心盘。改这个值前先看 --inspect。
    """
    im = new_master()
    d = ImageDraw.Draw(im)
    mark = _rgba(pal["mark"])
    accent = _rgba(pal["accent"])
    r_in = R * r_in_ratio

    # 整环
    d.polygon(annular_wedge(C, C, r_in, R, 0, 360), fill=mark)

    # 高亮格：中心 −45°（Position2 右上），跨 45°，内外径与环完全一致
    axis = FIRST_AXIS + HIGHLIGHT * SECTOR_DEG
    d.polygon(annular_wedge(C, C, r_in, R,
                            axis - span_deg / 2, axis + span_deg / 2),
              fill=accent)
    return im


def concept_gap(pal=PALETTES["gap"], r_in_ratio=0.52, gap_deg=50.0):
    """**旧方案，仅供对照**：整环留缺口，缺口里浮一块高亮楔形。

    ⚠️ 与软件实际渲染**不一致** —— BasicRadialMenu 是"完整环 + 一格整块变亮"，
    并没有缺口，也没有浮起的块。这版是为了 16px 可辨性做的造型化处理，
    代价是失真：看起来像"环外挂了一块"，而不是"环的一截被选中"。
    保留此函数只为了在 --preview 里并排比较。
    """
    im = new_master()
    d = ImageDraw.Draw(im)
    mark = _rgba(pal["mark"])
    accent = _rgba(pal["accent"])
    r_in = R * r_in_ratio

    axis = FIRST_AXIS + HIGHLIGHT * SECTOR_DEG

    d.polygon(annular_wedge(C, C, r_in, R, axis + gap_deg / 2, axis + 360 - gap_deg / 2),
              fill=mark)

    inner_half = (gap_deg - 16.0) / 2.0
    d.polygon(annular_wedge(C, C, r_in * 1.10, R * 0.96, axis - inner_half, axis + inner_half),
              fill=accent)
    return im


# ============================ 旧方案：八段圆环 ============================

def concept_ring8_dot(pal=PALETTES["ring8d"], r_in_ratio=0.50, gap_deg=3.0, dot_ratio=0.17):
    """八段环 + 中心一枚实心点（对应产品里的"中心死区"）。

    小尺寸的保险版：16px 时孔被中心点填掉，降级成"实心圆盘 + 亮扇区"，
    仍然看得懂；48px 以上才显出"环 + 心"的结构。
    """
    im = concept_ring8(pal=pal, r_in_ratio=r_in_ratio, gap_deg=gap_deg)
    d = ImageDraw.Draw(im)
    r_dot = R * dot_ratio
    d.ellipse([C - r_dot, C - r_dot, C + r_dot, C + r_dot], fill=_rgba(pal["mark"]))
    return im


def concept_menu_icon():
    """同形态，配色换成图标版的深底白环 + 橙格。"""
    return concept_menu(PALETTES["menu_icon"])


CONCEPTS = {
    "menu": ("忠实还原 · 软件默认配色", concept_menu),
    "menu_icon": ("忠实形态 · 图标配色", concept_menu_icon),
    "gap": ("缺口环 · 浮块（旧）", concept_gap),
}


# ============================ 输出 ============================

def _composited(fn, key, size):
    master = fn()
    return mi.make_icon(master.crop(master.getbbox()), size,
                        bg=PALETTES[key]["tile"], **mi.APP)


def preview(out_path):
    sizes = [256, 96, 48, 32, 16]
    pad, gap, label_w = 20, 14, 200
    row_h = max(sizes) + pad * 2
    sheet_w = label_w + sum(s + gap for s in sizes) + pad
    sheet_h = row_h * len(CONCEPTS) + pad

    sheet = Image.new("RGB", (sheet_w, sheet_h), (250, 250, 250))
    d = ImageDraw.Draw(sheet)
    font = load_font(20)

    for row, (key, (name, fn)) in enumerate(CONCEPTS.items()):
        y0 = pad + row * row_h
        d.text((pad, y0 + row_h // 2 - 12), "%s  %s" % (key, name), fill=(30, 30, 30), font=font)
        x = label_w
        for s in sizes:
            icon = _composited(fn, key, s)
            sheet.paste(icon, (x, y0 + (row_h - s) // 2), icon)
            x += s + gap

    sheet.save(out_path, quality=95)
    print("preview -> %s (%dx%d)" % (out_path, sheet_w, sheet_h))


def inspect(out_path, zoom=10):
    """把 16/20/24/32 放大 10 倍（最近邻），看降采样后的真实像素。"""
    sizes = [16, 20, 24, 32]
    pad, gap, label_w = 20, 18, 200
    row_h = max(sizes) * zoom + 46
    sheet_w = label_w + sum(s * zoom + gap for s in sizes) + pad
    sheet_h = row_h * len(CONCEPTS) + pad

    sheet = Image.new("RGB", (sheet_w, sheet_h), (250, 250, 250))
    d = ImageDraw.Draw(sheet)
    font = load_font(20)

    for row, (key, (name, fn)) in enumerate(CONCEPTS.items()):
        y0 = pad + row * row_h
        d.text((pad, y0 + 4), "%s  %s" % (key, name), fill=(30, 30, 30), font=font)
        x = label_w
        for s in sizes:
            icon = _composited(fn, key, s)
            sheet.paste(icon.resize((s * zoom, s * zoom), Image.NEAREST), (x, y0 + 30))
            d.text((x, y0 + 30 + s * zoom + 2), str(s), fill=(90, 90, 90), font=font)
            x += s * zoom + gap

    sheet.save(out_path)
    print("inspect -> %s" % out_path)


def write_master(key, out_dir):
    master = CONCEPTS[key][1]()
    os.makedirs(out_dir, exist_ok=True)
    path = os.path.join(out_dir, "icon-master.png")
    master.save(path)

    bg = PALETTES[key]["tile"]
    with open(os.path.join(out_dir, "icon-master.json"), "w", encoding="utf-8") as f:
        json.dump({"concept": key, "bg": "#%02X%02X%02X" % bg}, f,
                  ensure_ascii=False, indent=2)

    bbox = master.getbbox()
    print("master  -> %s  %s  裁剪后 %dx%d  底色 #%02X%02X%02X"
          % (path, master.size, bbox[2] - bbox[0], bbox[3] - bbox[1], *bg))
    return path


def main():
    if "--preview" in sys.argv:
        preview(os.path.join(HERE, "_concept-preview.png"))
        return
    if "--inspect" in sys.argv:
        inspect(os.path.join(HERE, "_inspect.png"))
        return

    key = "ring8"
    if "--master" in sys.argv:
        i = sys.argv.index("--master")
        if i + 1 < len(sys.argv):
            key = sys.argv[i + 1].lower()
    if key not in CONCEPTS:
        raise SystemExit("未知方案 %s，可选：%s" % (key, ", ".join(CONCEPTS)))

    write_master(key, os.path.join(mi.REPO_ROOT, "probe-out", "icon"))


if __name__ == "__main__":
    main()
