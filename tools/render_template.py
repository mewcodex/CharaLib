"""Render the CharaLib cover and paper tag as editable PNG templates."""

import argparse
import hashlib
import json
from functools import lru_cache
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont, ImageOps


def render(data: dict, root: Path) -> Image.Image:
    width, height = data.get("size", [750, 1050])
    sx, sy = width / 750, height / 1050
    paper = data.get("paper", "#f3f2ee")
    ink = data.get("ink", "#111214")
    accent = data.get("accent", "#c3a2e8")
    dark = data.get("dark", "#0a0d14")
    muted = "#55575e"
    tag = data["style"] == "tag"
    image = Image.new("RGB", (width, height), paper)
    draw = ImageDraw.Draw(image)

    def point(x, y):
        return round(x * sx), round(y * sy)

    def box(left, top, right, bottom):
        return (*point(left, top), *point(right, bottom))

    @lru_cache
    def font(size, style="body"):
        size = max(1, round(size * min(sx, sy)))
        custom = data.get("fonts", {}).get(style)
        if custom:
            return ImageFont.truetype(str(root / custom), size)
        font_dir = Path("C:/Windows/Fonts")
        candidates = {
            "serif": ("NotoSerifSC-VF.ttf", "simsun.ttc", "Georgia.ttf"),
            "heading": ("NotoSerifSC-VF.ttf", "simsun.ttc", "Georgiab.ttf"),
            "bold": ("msyhbd.ttc", "msyh.ttc", "DejaVuSans-Bold.ttf"),
            "body": ("msyh.ttc", "msjh.ttc", "DejaVuSans.ttf"),
            "mono": ("consola.ttf", "DejaVuSansMono.ttf"),
        }[style]
        for candidate in candidates:
            try:
                face = ImageFont.truetype(str(font_dir / candidate) if (font_dir / candidate).is_file() else candidate, size)
            except OSError:
                continue
            if candidate == "NotoSerifSC-VF.ttf":
                face.set_variation_by_axes([790 if style == "heading" else 550])
            return face
        return ImageFont.load_default(size=size)

    def text(x, y, value, size, color=ink, *, style="body", anchor="la", limit=None):
        value = str(value)
        face = font(size, style)
        if limit is not None and draw.textlength(value, font=face) > limit * sx:
            value = value.rstrip()
            while value and draw.textlength(value + "…", font=face) > limit * sx:
                value = value[:-1]
            value += "…"
        draw.text(point(x, y), value, fill=color, font=face, anchor=anchor)

    def rule(y, inset, color="#a6a39c"):
        draw.line(box(inset, y, 750 - inset, y), fill=color, width=max(1, round(sy)))

    def art(bounds, center):
        left, top, right, bottom = bounds
        if data.get("artwork"):
            with Image.open(root / data["artwork"]) as source:
                fitted = ImageOps.fit(source.convert("RGB"), (right - left, bottom - top),
                                      Image.Resampling.LANCZOS, centering=tuple(center))
                image.paste(fitted, (left, top))
        else:
            draw.rectangle(bounds, fill=dark)

    def header(inset):
        draw.rectangle(box(inset, 28, inset + 164, 62), fill=accent)
        text(inset + 82, 45, "CharaLib · 角色卡", 14, style="bold", anchor="mm")
        draw.ellipse(box(359, 29, 391, 61), fill=paper, outline=ink, width=max(1, round(sx)))
        draw.ellipse(box(367, 37, 383, 53), fill=ink)
        text(750 - inset, 44, f"适配 {data.get('game', '')}", 13,
             ink if tag else paper, style="bold", anchor="rm")

    def metric(x, y, value, label, size=34):
        if value == "":
            return
        text(x, y, value, size, style="bold")
        label_x = x + draw.textlength(str(value), font=font(size, "bold")) / sx + 7
        text(label_x, y + size * .62, label, 13, muted)

    def footer(inset, y):
        rule(y - 12, inset, "#b0aaa1")
        text(inset, y, data.get("id", ""), 15, style="mono", limit=340)
        author = data.get("author", "")
        version = data.get("version", "")
        metadata = "  ·  ".join(part for part in [f"BY {author}" if author else "", f"v{version}" if version else ""] if part)
        text(inset, y + 27, metadata, 12, muted, style="mono", limit=475)
        text(750 - inset, y + 27, "拖入游戏导入", 13, anchor="ra")

    title = data["title"]
    subtitle = data.get("subtitle", "")
    tagline = data.get("tagline", "")
    description = data.get("description", "")
    hp, count = data.get("hp", ""), data.get("cards", "")
    if not tag:
        art(box(0, 0, 750, 870), data.get("center", [.50, .50]))
        shade = Image.new("RGBA", (width, round(870 * sy)), (7, 10, 18, 0))
        left = [
            .84 - .29 * x / (150 * sx) if x < 150 * sx
            else .55 * max(0, 1 - (x / sx - 150) / 160)
            for x in range(width)
        ]
        top = [.72 * max(0, 1 - y / (140 * sy)) for y in range(shade.height)]
        mask = Image.frombytes("L", shade.size, bytes(
            round(255 * (1 - (1 - row) * (1 - column))) for row in top for column in left
        ))
        shade.putalpha(mask)
        image.paste(shade, (0, 0), shade)
        header(36)
        if any("\u3400" <= glyph <= "\u9fff" for glyph in title):
            size = min(104, 632 // max(1, len(title)))
            for index, glyph in enumerate(title):
                text(40, 100 + index * (size + 4), glyph, size, "#ffffff", style="heading", anchor="lt")
            for index, glyph in enumerate(subtitle[:28]):
                if glyph != " ":
                    text(54 + size, 100 + index * 17, glyph, 14, accent, style="mono", anchor="la")
        else:
            text(38, 110, title, 72, "#ffffff", style="heading", limit=650)
            text(42, 196, subtitle, 18, accent, style="mono", limit=580)
        draw.rectangle(box(0, 870, 750, 878), fill=accent)
        text(36, 898, tagline, 24, style="serif", limit=474)
        text(36, 932, description, 13.5, muted, limit=474)
        metric(540, 898, hp, "生命")
        metric(642, 898, count, "张牌")
        stamp = hashlib.sha256(str(data.get("id", title)).encode()).digest()
        code = data.get("print_id") or f"{stamp[:2].hex().upper()}-{stamp[2:4].hex().upper()}"
        stripe = 164 / 64
        for index in range(32):
            x = 36 + index * 2 * stripe
            stripe_width = 1.6 if stamp[index // 8] & (1 << (index % 8)) else .6
            draw.rectangle(box(x, 975, x + stripe * stripe_width, 1009), fill=ink)
        text(36, 1014, code, 11, style="mono", limit=164)
        author = data.get("author", "")
        if author:
            text(216, 996, f"BY {author}", 12, muted, style="mono", limit=265)
        if data.get("version"):
            text(216, 1012, f"v{data['version']}", 12, muted, style="mono")
        text(714, 1012, "拖入游戏导入", 12, anchor="ra")
    else:
        header(40)
        art(box(40, 84, 710, 461), data.get("center", [.50, .50]))
        text(40, 491, title, 88, style="heading", anchor="lt", limit=525)
        text(710, 537, subtitle, 15, style="mono", anchor="ra", limit=170)
        author = data.get("author", "")
        text(710, 560, f"BY {author}" if author else "", 12, muted, style="mono", anchor="ra", limit=170)
        text(40, 595, tagline, 24, style="serif", anchor="lt", limit=670)
        text(40, 632, description, 15, muted, limit=670)

        rule(683, 40, ink)
        text(40, 705, "初始", 13, style="bold")
        metric(132, 696, hp, "生命", 29)
        metric(229, 696, count, "张牌", 29)
        rule(745, 40)
        text(40, 760, "遗物", 13, style="bold")
        text(132, 759, data.get("relic", ""), 17, style="bold", limit=145)
        text(283, 761, data.get("relic_text", ""), 13, muted, limit=426)
        rule(796, 40)
        text(40, 819, "成分", 13, style="bold")
        composition = [(label, amount) for label, amount in data.get("composition", []) if amount > 0]
        total = sum(amount for _, amount in composition)
        x = 132
        for index, (label, amount) in enumerate(composition):
            end = x + 578 * amount / total
            draw.rectangle(box(x, 811, end, 823), fill=[ink, accent, "#d4cec1"][index % 3], outline=ink)
            text(x + 3, 828, f"{label} {round(100 * amount / total)}%", 12, limit=end - x - 6)
            x = end
        rule(860, 40)
        text(40, 879, "关键词", 13, style="bold")
        x = 132
        for word in data.get("keywords", []):
            chip_width = draw.textlength(word, font=font(13)) / sx + 20
            if x + chip_width > 710:
                break
            draw.rounded_rectangle(box(x, 874, x + chip_width, 899), radius=max(1, round(4 * sx)), outline=ink)
            text(x + chip_width / 2, 886, word, 13, anchor="mm")
            x += chip_width + 7
        rule(914, 40, ink)
        footer(40, 966)

    mask = Image.new("L", (width, height))
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, width - 1, height - 1), radius=round(36 * sx), fill=255)
    image.putalpha(mask)
    return image


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("template", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    render(json.loads(args.template.read_text(encoding="utf-8")), args.template.parent).save(args.output, optimize=True)


if __name__ == "__main__":
    main()
