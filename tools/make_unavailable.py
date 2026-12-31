"""Draws streaming/unavailable.png: the "channel unavailable" message without a logo, which is put above the text later.

Needs Pillow and the Liberation Sans fonts. Drawn ahead because a Jellyfin server may have no fonts at all.
"""
import pathlib
import sys

from PIL import Image, ImageDraw, ImageFont

fonts = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "/usr/share/fonts/truetype/liberation")
image = Image.new("RGB", (1280, 720), (0x26, 0x26, 0x26))  # the background of LogoCanvas, so a logo's card doesn't show
draw = ImageDraw.Draw(image)


def line(y, text, style, size, colour):
    draw.text((640, y), text, font=ImageFont.truetype(str(fonts / f"LiberationSans-{style}.ttf"), size), fill=colour, anchor="mm")


line(462, "Sorry, this channel is temporarily unavailable", "Bold", 46, (255, 255, 255))
line(532, "It will start by itself if it comes back.", "Regular", 30, (190, 190, 190))
line(576, "You can also switch to another channel.", "Regular", 30, (190, 190, 190))
image.save(pathlib.Path(__file__).parent.parent / "streaming" / "unavailable.png", optimize=True)
