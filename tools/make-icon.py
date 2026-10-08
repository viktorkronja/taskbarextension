# Usage: python tools/make-icon.py . preview.png   (needs Pillow; writes app.ico and Package/Assets/*.png)
"""Taskbar Extension icon: a blue taskbar with two icon squares, and a lighter tile docked to its left.

Geometry is on a 16-unit grid. Each size is drawn on its own, with edges snapped to that size's pixel grid and
supersampled 8x, so small sizes (tray, 16-32 px) stay crisp instead of being blurred down from a big render.
"""
import math
import os
import sys
from PIL import Image, ImageDraw

SS = 8  # supersampling

# 16-grid geometry: (left, top, right, bottom, radius)
TILE = (1, 3, 5, 12, 1.8)
BAR = (6, 3, 15, 12, 2.0)
SQUARES = [(7, 6, 10, 9, 0.7), (11, 6, 14, 9, 0.7)]

TILE_COLORS = ((0x9C, 0xD0, 0xFF), (0x62, 0xA8, 0xFF))   # top, bottom
BAR_COLORS = ((0x3A, 0x7B, 0xFF), (0x1F, 0x4F, 0xD9))
SQUARE_COLOR = (255, 255, 255, 245)


def snap(v, unit):
    return math.floor(v * unit + 0.5) * SS


def vertical_gradient(w, h, top, bottom):
    grad = Image.new('RGBA', (1, h))
    for y in range(h):
        t = y / max(1, h - 1)
        grad.putpixel((0, y), tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3)) + (255,))
    return grad.resize((w, h))


def shape(canvas, rect, unit, colors=None, fill=None):
    l, t, r, b, radius = rect
    box = (snap(l, unit), snap(t, unit), snap(r, unit) - 1, snap(b, unit) - 1)
    rad = max(1, int(radius * unit * SS))
    mask = Image.new('L', canvas.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle(box, radius=rad, fill=255)
    if colors:
        layer = Image.new('RGBA', canvas.size, (0, 0, 0, 0))
        grad = vertical_gradient(box[2] - box[0] + 1, box[3] - box[1] + 1, *colors)
        layer.paste(grad, (box[0], box[1]))
    else:
        layer = Image.new('RGBA', canvas.size, fill)
    canvas.alpha_composite(Image.composite(layer, Image.new('RGBA', canvas.size, (0, 0, 0, 0)), mask))


def render(size):
    unit = size / 16
    canvas = Image.new('RGBA', (size * SS, size * SS), (0, 0, 0, 0))
    shape(canvas, TILE, unit, colors=TILE_COLORS)
    shape(canvas, BAR, unit, colors=BAR_COLORS)
    for square in SQUARES:
        shape(canvas, square, unit, fill=SQUARE_COLOR)
    return canvas.resize((size, size), Image.BOX)


def main(repo, preview):
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    images = {s: render(s) for s in sizes}
    images[256].save(os.path.join(repo, 'app.ico'), sizes=[(s, s) for s in sizes],
                     append_images=[images[s] for s in sizes if s != 256])
    for name, s in [('Square44x44Logo.png', 44), ('Square150x150Logo.png', 150), ('StoreLogo.png', 50)]:
        render(s).save(os.path.join(repo, 'Package', 'Assets', name))

    # Preview: big, and the small sizes at 1:1 and 4x on dark and light backgrounds.
    sheet = Image.new('RGBA', (900, 330), (32, 32, 32, 255))
    sheet.paste(Image.new('RGBA', (900, 165), (243, 243, 243, 255)), (0, 165))
    big = images[256].resize((150, 150), Image.LANCZOS)
    for row, y in enumerate((8, 173)):
        sheet.alpha_composite(big, (8, y))
        x = 180
        for s in (16, 20, 24, 32, 48):
            img = images[s]
            sheet.alpha_composite(img, (x, y + 4))
            zoom = img.resize((s * 4 if s <= 24 else s * 2, s * 4 if s <= 24 else s * 2), Image.NEAREST)
            sheet.alpha_composite(zoom, (x, y + 60))
            x += zoom.width + 18
    sheet.save(preview)


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2])
