"""Erzeugt Assets/PdfSicht.ico (mehrere Groessen) mit PIL."""
import sys
from PIL import Image, ImageDraw, ImageFont

def draw(size: int) -> Image.Image:
    s = size
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    m = s * 0.12
    fold = s * 0.26
    left, top, right, bottom = m, s * 0.04, s - m, s * 0.96
    # Blatt mit Eselsohr
    body = [(left, top), (right - fold, top), (right, top + fold), (right, bottom), (left, bottom)]
    d.polygon(body, fill=(250, 250, 250, 255), outline=(120, 120, 120, 255))
    d.polygon([(right - fold, top), (right - fold, top + fold), (right, top + fold)], fill=(205, 205, 205, 255), outline=(120, 120, 120, 255))
    # rotes Band
    band_top, band_bottom = s * 0.50, s * 0.80
    d.rectangle([left - s * 0.06, band_top, right + s * 0.02, band_bottom], fill=(200, 40, 40, 255))
    if s >= 24:
        try:
            font = ImageFont.truetype("segoeuib.ttf", int(s * 0.24))
        except OSError:
            font = ImageFont.load_default()
        text = "PDF"
        bbox = d.textbbox((0, 0), text, font=font)
        tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
        cx = (left - s * 0.06 + right + s * 0.02) / 2
        cy = (band_top + band_bottom) / 2
        d.text((cx - tw / 2 - bbox[0], cy - th / 2 - bbox[1]), text, font=font, fill=(255, 255, 255, 255))
    # Textzeilen
    if s >= 32:
        for i in range(3):
            y = s * (0.18 + i * 0.09)
            d.rectangle([left + s * 0.08, y, right - fold * (1.0 if i == 0 else 0.3), y + max(1, s * 0.03)], fill=(170, 170, 170, 255))
    return img

out = sys.argv[1]
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
big = draw(256)
big.save(out, format="ICO", sizes=[(x, x) for x in sizes], append_images=[draw(x) for x in sizes if x != 256])
print("ok", out)
