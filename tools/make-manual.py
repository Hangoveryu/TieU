"""Build the Chinese quick reference from the checked-in manual and synthetic UI captures.

Run from the repository root on Windows with reportlab 5.1.3 and Microsoft YaHei.
"""
from pathlib import Path
import re
from xml.etree import ElementTree

from reportlab.lib.colors import HexColor
from reportlab.lib.pagesizes import A4
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen.canvas import Canvas


ROOT = Path(__file__).resolve().parents[1]
VERSION = ElementTree.parse(ROOT / "Directory.Build.props").findtext("PropertyGroup/Version")
DOCS = ROOT / "docs"
SOURCE = DOCS / "用户使用手册.md"
WIDTH, HEIGHT = A4
ACCENT = "#1259be"
INK = "#14233c"
TEXT = "#293b57"
MUTED = "#546780"
LEFT = 39
FULL = WIDTH - 2 * LEFT


def wrap(text, length, font, size):
    line = ""
    words = re.findall(r"[ -~]+|.", text)
    for word in words:
        if word.isascii() and pdfmetrics.stringWidth(word, font, size) > length:
            parts = list(word)
        else:
            parts = [word]
        for item in parts:
            if pdfmetrics.stringWidth(line + item, font, size) > length and item not in "、，。；：！？）》」":
                yield line.rstrip()
                line = ""
            line += item.lstrip() if not line else item
    if line:
        yield line.rstrip()


def draw_page(canvas, number, chapter, total):
    def write(x, y, text, size, color, font="Regular"):
        canvas.setFillColor(HexColor(color))
        canvas.setFont(font, size)
        canvas.drawString(x, HEIGHT - y, text)

    def rule(top, width=FULL, color="#d4dfea"):
        canvas.setStrokeColor(HexColor(color))
        canvas.setLineWidth(.65)
        canvas.line(LEFT, HEIGHT - top, LEFT + width, HEIGHT - top)

    headline, *sections = chapter.strip().split("\n### ")
    title, intro = headline.strip().split("\n", 1)
    image = re.search(r"!\[.*?\]\((.+?)\)", intro)
    if image:
        intro = intro[:image.start()]
    canvas.bookmarkPage(str(number))
    canvas.addOutlineEntry(title, str(number))
    canvas.drawImage(str(ROOT / "assets/tieu-2/icon-64.png"), LEFT, HEIGHT-47, 23, 23, mask="auto")
    write(LEFT+31, 42, "贴友   TieU", 13, INK, "Strong")
    write(WIDTH-186, 41, "使用手册   /   Windows 和 Android", 10, MUTED)
    rule(61)
    write(LEFT, 109, title, 26, INK, "Strong")
    write(LEFT, 137, intro.strip(), 11.2, ACCENT)
    if pdfmetrics.stringWidth(intro.strip(), "Regular", 11.2) > FULL:
        raise ValueError("Intro too long")
    y = 177
    picture_width = 194
    screen_bottom = 0
    if image:
        picture_height = picture_width * 544 / 414
        canvas.drawImage(str(DOCS/image[1]), WIDTH-LEFT-picture_width, HEIGHT-164-picture_height,
                         picture_width, picture_height, mask="auto")
        screen_bottom = 164 + picture_height
    for idx, section in enumerate(sections):
        if idx == 2 and image:
            y = max(y, screen_bottom + 28)
        narrow = image and idx < 2
        room = FULL - (picture_width+24 if narrow else 0)
        heading, *points = section.strip().splitlines()
        write(LEFT, y, heading, 14, INK, "Strong")
        y += 23
        for point in points:
            if not point.strip():
                continue
            assert point.startswith("- ")
            canvas.setFillColor(HexColor(ACCENT))
            canvas.circle(LEFT+2.5, HEIGHT-y+3.7, 1.8, fill=1, stroke=0)
            for line in wrap(point[2:], room-15, "Regular", 11.3):
                write(LEFT+13, y, line, 11.3, TEXT)
                y += 18.6
            y += 6
        y += 17
    if y-40 > 778:
        raise ValueError(f"Page {number} overflow at {y-40}")
    rule(786)
    write(LEFT, 808, f"贴友  {VERSION}     /     本地剪贴板历史", 9.4, MUTED)
    write(WIDTH-90, 808, f"0{number}   /   0{total}", 9.4, ACCENT, "Strong")
    canvas.showPage()


def main():
    for name, file in [("Regular", "msyh.ttc"), ("Strong", "msyhbd.ttc")]:
        pdfmetrics.registerFont(TTFont(name, "C:/Windows/Fonts/" + file, subfontIndex=0))
    source = SOURCE.read_text(encoding="utf-8").replace(chr(96), "")
    header, *chapters = source.split("\n## ")
    if not VERSION or VERSION not in header:
        raise ValueError("Manual and project version differ")
    result = Canvas(str(SOURCE.with_suffix(".pdf")), pagesize=A4, invariant=True, pageCompression=1)
    result.setAuthor("TieU contributors")
    result.setTitle(header.splitlines()[0].lstrip("# "))
    for number, chapter in enumerate(chapters, 1):
        draw_page(result, number, chapter, len(chapters))
    result.save()


if __name__ == "__main__":
    main()
