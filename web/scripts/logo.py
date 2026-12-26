"""Makes the pictures of the logo from web/public/favicon.svg. Needs: pip install cairosvg pillow. Run it in the root of the repository."""
import io

import cairosvg
from PIL import Image

svg = open("web/public/favicon.svg").read()
desktop = "src/Ctrack.ReceiptAgent.Desktop/Assets/"


def png(size, colour="#007a47", maskable=False):
    s = svg.replace("#007a47", colour)
    if maskable:  # phones cut their own shape out of it: no corners, and the drawing well inside
        s = s.replace(' rx="7"', "").replace("<path", '<g transform="translate(16 16) scale(.8) translate(-16 -16)"><path').replace("</svg>", "</g></svg>")
    return Image.open(io.BytesIO(cairosvg.svg2png(s.encode(), output_width=size, output_height=size))).convert("RGB" if maskable else "RGBA")


png(192).save("web/public/icon-192.png")
png(512).save("web/public/icon-512.png")
png(512, maskable=True).save("web/public/icon-maskable-512.png")
png(256).save(desktop + "logo.png")
for name, colour in (("green", "#007a47"), ("amber", "#c77700"), ("grey", "#6b7570"), ("red", "#b3261e")):
    png(64, colour).save(desktop + f"tray-{name}.png")
sizes = (16, 20, 24, 32, 48, 64, 256)
png(256).save(desktop + "app.ico", sizes=[(n, n) for n in sizes], append_images=[png(n) for n in sizes[:-1]])
