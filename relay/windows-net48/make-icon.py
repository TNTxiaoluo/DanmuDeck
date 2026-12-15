# Draws Assets/relay.ico (the Android launcher's cast glyph on the relay pink).
import sys
from PIL import Image, ImageDraw
S = 1024
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)
d.rounded_rectangle([40, 40, S - 40, S - 40], radius=220, fill=(0xC2, 0x49, 0x6A, 255))
u = S / 24 * 0.62          # glyph units -> pixels
ox = oy = S / 2 - 12 * u    # centre the 24-unit glyph
def P(x, y): return (ox + x * u, oy + y * u)
w = int(2 * u)
white = (255, 255, 255, 255)
# screen outline: top edge, right edge, bottom-right edge, left stub
d.rounded_rectangle([*P(1, 3), *P(23, 21)], radius=int(2 * u), outline=white, width=w)
# open the lower-left part of the frame
d.rectangle([*P(-0.5, 8), *P(14, 22.5)], fill=(0xC2, 0x49, 0x6A, 255))
d.rectangle([*P(1, 3), *P(3, 8)], fill=white)
d.rectangle([*P(14, 19), *P(21, 21)], fill=white)
# waves
for r in (11, 7):
    x0, y0 = P(1 - r, 21 - r); x1, y1 = P(1 + r, 21 + r)
    d.arc([x0, y0, x1, y1], 270, 360, fill=white, width=w)
x0, y0 = P(1 - 3, 21 - 3); x1, y1 = P(1 + 3, 21 + 3)
d.pieslice([x0, y0, x1, y1], 270, 360, fill=white)
img.save(sys.argv[1], sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
img.resize((256, 256), Image.LANCZOS).save(sys.argv[1].replace(".ico", ".png"))
