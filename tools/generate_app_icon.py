from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter


ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / "src" / "PartReuse.App" / "Assets"
ASSETS.mkdir(parents=True, exist_ok=True)

SIZE = 1024
canvas = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))

# Soft cyan halo around the mark. It remains subtle at large size and disappears
# naturally when Windows renders the 16/24 px variants.
glow = Image.new("RGBA", canvas.size, (0, 0, 0, 0))
glow_draw = ImageDraw.Draw(glow)
glow_draw.rounded_rectangle((54, 54, 970, 970), radius=218, outline=(14, 165, 233, 150), width=42)
glow = glow.filter(ImageFilter.GaussianBlur(34))
canvas.alpha_composite(glow)

draw = ImageDraw.Draw(canvas)
draw.rounded_rectangle(
    (72, 72, 952, 952),
    radius=205,
    fill=(3, 20, 34, 255),
    outline=(56, 189, 248, 255),
    width=28,
)
draw.rounded_rectangle(
    (102, 102, 922, 922),
    radius=174,
    outline=(16, 78, 116, 255),
    width=10,
)

top = (512, 188)
right_top = (795, 350)
center = (512, 514)
left_top = (229, 350)
left_bottom = (229, 674)
bottom = (512, 836)
right_bottom = (795, 674)

draw.polygon((top, right_top, center, left_top), fill=(56, 189, 248, 255))
draw.polygon((left_top, center, bottom, left_bottom), fill=(14, 116, 192, 255))
draw.polygon((right_top, right_bottom, bottom, center), fill=(2, 78, 150, 255))

edge = (186, 230, 253, 255)
for points in (
    (top, right_top, right_bottom, bottom, left_bottom, left_top, top),
    (left_top, center, right_top),
    (center, bottom),
):
    draw.line(points, fill=edge, width=24, joint="curve")

# Machined through-hole: a strong, readable reuse/CAD cue at taskbar size.
hole = ((512, 355), (650, 435), (650, 593), (512, 673), (374, 593), (374, 435))
draw.polygon(hole, fill=(3, 17, 29, 255), outline=(125, 211, 252, 255), width=22)
inner = ((512, 410), (602, 462), (602, 566), (512, 618), (422, 566), (422, 462))
draw.polygon(inner, fill=(7, 39, 62, 255), outline=(14, 165, 233, 255), width=14)

# Export a crisp in-app source and a true multi-resolution Windows icon.
png_path = ASSETS / "PartReuseStudio.png"
canvas.resize((256, 256), Image.Resampling.LANCZOS).save(png_path)

ico_path = ASSETS / "PartReuseStudio.ico"
canvas.save(
    ico_path,
    format="ICO",
    sizes=[(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)],
)

print(png_path)
print(ico_path)
