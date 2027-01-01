"""Draws streaming/unavailable.png and tooheavy.png: the messages without a logo, which is put above the text later.

Needs Pillow and the Liberation Sans fonts. Drawn ahead because a Jellyfin server may have no fonts at all.
"""
import pathlib
import sys

from PIL import Image, ImageDraw, ImageFont

fonts = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "/usr/share/fonts/truetype/liberation")


def picture(name, lines):
    image = Image.new("RGB", (1280, 720), (0x26, 0x26, 0x26))  # the background of LogoCanvas, so a logo's card doesn't show
    draw = ImageDraw.Draw(image)
    for y, text, style, size, colour in lines:
        draw.text((640, y), text, font=ImageFont.truetype(str(fonts / f"LiberationSans-{style}.ttf"), size), fill=colour, anchor="mm")
    image.save(pathlib.Path(__file__).parent.parent / "streaming" / name, optimize=True)


WHITE, GREY = (255, 255, 255), (190, 190, 190)
picture("unavailable.png", [
    (462, "Sorry, this channel is temporarily unavailable", "Bold", 46, WHITE),
    (532, "It will start by itself if it comes back.", "Regular", 30, GREY),
    (576, "You can also switch to another channel.", "Regular", 30, GREY),
])
picture("tooheavy.png", [
    (454, "Stream transcoding for this channel", "Bold", 46, WHITE),
    (510, "is not possible on the current hardware", "Bold", 46, WHITE),
    (580, "There is nothing wrong with your device.", "Regular", 30, GREY),
    (624, "Try direct play, or watch on a TV or in another Jellyfin app.", "Regular", 30, GREY),
])
