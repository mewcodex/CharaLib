"""Build the three local character-card samples and their cover art."""

import argparse
import io
import json
import shutil
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

from pack import pack
from render_template import render

ROOT = Path(__file__).resolve().parents[2]
LIB = ROOT / "CharaLib"
DIST = LIB / "dist" / "cards"
TEMPLATES = LIB / "dist" / "templates"

SAMPLES = [
    ("Mathematician/dist/Mathematician/Mathematician.json",
     "Mathematician", "数学家", "1 · 2 · 3", "#94D6BF", "Mathematician.MathematicianCharacter", None),
    ("ConceptGeneration/dist/ConceptGeneration/ConceptGeneration.json",
     "ConceptGeneration", "ConceptGeneration", "◈", "#D4BDFF", "ConceptGeneration.ConceptCharacter", None),
    ("TimeMage/build/AeonglassMod/AeonglassMod.json",
     "Aeonglass", "永世沙漏", "⌛", "#FFD588", "AeonglassMod.PlayableAeonglass", "AeonglassMod.Bootstrap.Localize"),
]


def cover(title: str, symbol: str, accent: str) -> bytes:
    image = Image.new("RGB", (720, 930), "#171B28")
    draw = ImageDraw.Draw(image)
    draw.rounded_rectangle((27, 27, 692, 903), radius=28, outline=accent, width=3)
    draw.rounded_rectangle((48, 48, 671, 881), radius=20, outline="#414552", width=2)
    draw.line((105, 685, 615, 685), fill="#595C66", width=2)
    font_path = Path("C:/Windows/Fonts/msyh.ttc")
    font = ImageFont.truetype(str(font_path), 50 if len(title) < 10 else 42)
    draw.text((360, 743), title, font=font, fill="#F6F1E8", anchor="mm")
    small = ImageFont.truetype(str(font_path), 26)
    draw.text((360, 811), "杀戮尖塔 2  ·  角色卡", font=small, fill=accent, anchor="mm")
    draw.ellipse((165, 227, 555, 617), outline="#53576A", width=2)
    draw.ellipse((194, 256, 526, 588), outline=accent, width=3)
    if symbol == "⌛":
        draw.polygon([(285, 325), (435, 325), (362, 425), (435, 520), (285, 520), (358, 425)],
                     outline=accent, width=7)
        draw.polygon([(320, 495), (400, 495), (360, 455)], fill=accent)
    elif symbol == "◈":
        draw.polygon([(360, 312), (474, 422), (360, 532), (246, 422)], outline=accent, width=6)
        draw.polygon([(360, 368), (416, 422), (360, 476), (304, 422)], fill=accent)
    else:
        draw.text((360, 418), symbol, font=ImageFont.truetype(str(font_path), 64), fill=accent, anchor="mm")
    result = io.BytesIO()
    image.save(result, format="PNG", optimize=True)
    return result.getvalue()


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--character-art", type=Path, help="Unobstructed native selection scene, if captured by the preview probe.")
args = parser.parse_args()
TEMPLATES.mkdir(parents=True, exist_ok=True)
artwork = args.character_art or ROOT / "ModUploader/AeonglassMod/previews/Snipaste_2026-09-20_02-00-24.png"
with Image.open(artwork) as screenshot:
    width, height = screenshot.size
    screenshot.crop((round(width * .48), round(height * .019),
                     round(width * .875), round(height * .80))).save(TEMPLATES / "aeonglass-art.png", optimize=True)
    if args.character_art:
        screenshot.save(TEMPLATES / "aeonglass-tag-art.png", optimize=True)
    else:
        screenshot.crop((1450, 115, 2460, 1000)).save(TEMPLATES / "aeonglass-tag-art.png", optimize=True)
shutil.copyfile(LIB / "tools/render_template.py", TEMPLATES / "render_template.py")
for key in ("cover", "tag"):
    template = TEMPLATES / f"{key}.json"
    shutil.copyfile(LIB / f"templates/{key}.json", template)
    render(json.loads(template.read_text(encoding="utf-8")), template.parent).save(
        TEMPLATES / f"{key}.png", optimize=True
    )

for manifest, name, title, symbol, accent, character, after_models in SAMPLES:
    destination = DIST / f"{name}.png"
    description = ("能操纵时间的不朽存在。\n运转时间资源，甚至能够在战斗开始前就消灭入侵者。"
                   if name == "Aeonglass" else None)
    pack(ROOT / manifest,
         (TEMPLATES / "cover.png").read_bytes() if name == "Aeonglass" else cover(title, symbol, accent),
         destination, character, after_models, name == "Aeonglass", description=description)
    print(destination)
aeon = SAMPLES[-1]
pack(ROOT / aeon[0], (TEMPLATES / "tag.png").read_bytes(), DIST / "Aeonglass-Tag.png", aeon[5], aeon[6], True,
     description="能操纵时间的不朽存在。\n运转时间资源，甚至能够在战斗开始前就消灭入侵者。")
