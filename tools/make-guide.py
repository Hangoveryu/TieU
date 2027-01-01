"""Generate the Chinese TieU user guide. Only the output directory is written.

Run on Windows with ReportLab and pypdf. Optional --render uses pdftoppm.
"""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import shutil
import subprocess

from pypdf import PdfReader
from reportlab.graphics.barcode.qrencoder import QRCode, QRErrorCorrectLevel
from reportlab.lib.colors import HexColor
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas


HERE = Path(__file__).resolve().parents[1] / "out/friend-guide"
LOGO = HERE.parents[1] / "assets/tieu-2/icon-256.png"
NAME = "TieU-2.4.0-guide-zh-CN"
PDF = HERE / f"{NAME}.pdf"
URL = "https://github.com/Hangoveryu/TieU/releases"
RELEASE = f"{URL}/tag/v2.4.0"
SHIZUKU = "https://shizuku.rikka.app/zh-hans/guide/setup/"
LIMIT = "https://developer.android.com/develop/background-work/services/fgs/timeout"
FILES = ["tieu-setup-2.4.0-x64.exe", "tieu-portable-2.4.0-x64.zip", "tieu-android-1.0.0.apk"]
DOWNLOADS = [f"{URL}/download/v2.4.0/{file}" for file in FILES]
W, H = 502, 712
L, R = 35, W - 35
INK, BODY, DIM = "#0B2052", "#243759", "#516381"
BLUE, NAVY, YELLOW = "#0049CB", "#002B91", "#FFCA19"
PALE, LINE, CREAM, WHITE = "#EFF5FF", "#D8E2F3", "#FFF7DA", "#FFFFFF"
PAGES = ["下载与安装", "电脑上手", "配对与互传", "自动更新", "排查与隐私"]
fonts = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts"
for name, file in (("regular", "msyh.ttc"), ("bold", "msyhbd.ttc"), ("num", "segoeuib.ttf")):
    pdfmetrics.registerFont(TTFont(name, str(fonts / file), subfontIndex=0))


def label(x, y, s, size=12, font="regular", col=BODY, align="left", end=None):
    """All positions measured from top, y is the baseline."""
    width = pdfmetrics.stringWidth(s, font, size)
    begin = x - width * {"left": 0, "right": 1, "center": .5}[align]
    if begin < 0 or begin + width > (end or R) + .1:
        raise ValueError(f"text overflow on p{c.getPageNumber()} end {begin+width:.1f}: {s}")
    face = pdfmetrics.getFont(font).face
    for letter in s:
        if ord(letter) not in face.charWidths and not letter.isspace():
            raise ValueError(f"missing glyph {letter!r} in {font}")
    c.setFont(font, size)
    c.setFillColor(HexColor(col))
    c.drawString(begin, H-y, s)
    return width


def lines(x, y, values, size=12.2, step=20, col=BODY, end=None):
    for i, value in enumerate(values):
        label(x, y + step*i, value, size, col=col, end=end)


def box(x, y, w, h, fill, r=0):
    c.setFillColor(HexColor(fill))
    c.roundRect(x, H-y-h, w, h, r, stroke=0, fill=1)


def stroke(x, y, xx, yy, col=LINE, width=.8):
    c.setLineWidth(width)
    c.setStrokeColor(HexColor(col))
    c.line(x, H-y, xx, H-yy)


def dot(x, y, r, color):
    c.setFillColor(HexColor(color))
    c.circle(x, H-y, r, fill=1, stroke=0)


def arrow(x, y, xx, color=BLUE):
    direction = 1 if xx>x else -1
    stroke(x, y, xx, y, color, 1.6)
    for dy in (-4, 4):
        stroke(xx-direction*5, y+dy, xx, y, color, 1.6)


def link(rect, target):
    x, y, right, lowest = rect
    b = (x, H-lowest, right, H-y)
    if isinstance(target, int):
        c.linkRect("", f"p{target}", b, relative=0, thickness=0)
    else:
        c.linkURL(target, b, relative=0, thickness=0)


def ulink(x, y, text, url, size=11.6):
    w = label(x, y, text, size, "bold", BLUE)
    stroke(x, y+3, x+w, y+3, BLUE, .6)
    link((x, y-size-3, x+w, y+7), url)


def section(x, y, title):
    label(x, y, title, 15.3, "bold", INK)


def number(x, y, index):
    dot(x, y, 10, YELLOW)
    label(x, y+4, str(index), 11.7, "num", INK, "center")


def item(y, i, title, *body):
    number(L+10, y-5, i)
    label(L+31, y, title, 14, "bold", INK)
    lines(L+31, y+22, body)


def row(y, title, *body, x=151):
    label(L, y, title, 12.1, "bold", BLUE, end=x-5)
    lines(x, y, body, 12.1, 19.8)


def frame(i, title, intro):
    c.bookmarkPage(f"p{i}")
    c.addOutlineEntry(PAGES[i-1], f"p{i}", 0)
    c.setLineCap(1)
    c.setLineJoin(1)
    c.drawImage(str(LOGO), L-3, H-46, 26, 26, mask="auto")
    label(L+29, 38, "贴友 TieU", 12, "bold", INK)
    label(L+100, 38, "使用指南", 10, col=DIM)
    link((L, 19, L+151, 48), 1)
    label(R, 38, "Windows 2.4.0   /   Android 1.0.0", 10, "num", DIM, "right")
    stroke(L, 56, R, 56)
    label(L, 98, title, 26.4, "bold", INK)
    label(L, 125, intro, 12.2, col=DIM)
    stroke(L, 659, R, 659)
    for n, name in enumerate(PAGES, 1):
        x = L + (n-1)*78
        if n == i:
            stroke(x, 659, x+32, 659, BLUE, 2.7)
        label(x, 682, name, 9.9, "bold" if n == i else "regular", BLUE if n == i else DIM)
        link((x-2, 664, x+69, 696), n)
    label(R, 682, f"{i:02} / 05", 10.2, "num", INK, "right")


def code(x, y, scale=1.9):
    """QR carries only the public release URL. Do not put a pairing key here."""
    qr = QRCode(5, QRErrorCorrectLevel.M)
    qr.addData(RELEASE)
    qr.make()
    n = qr.getModuleCount()
    size = (n+8)*scale
    box(x, y, size, size, WHITE, 3)
    for j in range(n):
        for k in range(n):
            if qr.isDark(j, k):
                box(x+(k+4)*scale, y+(j+4)*scale, scale+.03, scale+.03, INK)
    link((x, y, x+size, y+size), RELEASE)


def download():
    frame(1, "先在电脑上装好贴友", "只想找回刚才复制的内容，装电脑版就够了。要跨设备粘贴，再装手机版。")
    box(L, 149, R-L, 114, NAVY, 10)
    label(L+16, 181, "打开官方下载页", 17, "bold", WHITE)
    label(L+16, 205, "点这里打开 GitHub，或用手机相机扫码。", 12, col=WHITE)
    label(L+16, 228, "这是下载入口。设备配对请看第 3 页。", 11.4, col="#D9E8FF")
    label(L+16, 250, "github.com/Hangoveryu/TieU/releases/tag/v2.4.0", 10.4, "num", YELLOW)
    link((L, 149, R-108, 263), RELEASE)
    code(R-101, 163.25)
    section(L, 297, "点文件名下载，电脑版二选一")
    for i, (y, name, notes) in enumerate([
        (331, "安装版 · 推荐", ["适用 Windows 10 / 11 x64，需 .NET Framework 4.8。", "电脑端未签名。核对来源后安装，打开「贴友 2」。"]),
        (425, "便携版", ["完整解压到可写的本地文件夹，运行 TieU.exe。", "保留 portable.flag。两版各存各的记录，一次只开一个。"]),
        (519, "手机版 · 可选", ["适用能安装 APK 的 Android 10 及以上设备。", "核对下载来源，点文件安装，再打开「贴友 TieU」。"]),
    ]):
        label(L, y, name, 12.6, "bold", INK)
        ulink(151, y, FILES[i], DOWNLOADS[i], 12.1)
        lines(151, y+24, notes, 11.55, 19.6)
        if i < 2:
            stroke(L, y+63, R, y+63)
    box(L, 589, R-L, 50, CREAM, 7)
    label(L+14, 610, "第一次用？先试一遍", 11.9, "bold", INK)
    label(L+14, 628, "在记事本分两次复制不同的句子。点一下空行，按 Alt+C 选回第一句。", 11.6)
    link((L, 589, R, 639), 2)
    c.showPage()


def desktop():
    frame(2, "把刚才那句话贴回来", "贴友只记启动后的复制。默认保留 5 天，置顶不过期。关掉面板仍会记录。")
    box(L, 148, R-L, 98, PALE, 9)
    for x, key, note in [(109,"Ctrl+C","在原应用复制"),(250,"Alt+C","点入目标框后唤起"),(392,"Enter","贴回选中的记录")]:
        box(x-40, 165, 80, 35, "#C6D7F5", 6)
        box(x-40, 162, 80, 35, WHITE, 6)
        label(x, 185, key, 16.5, "num", BLUE, "center")
        label(x, 226, note, 11.4, "bold", INK, "center")
    arrow(162, 180, 196)
    arrow(304, 180, 338)
    section(L, 281, "看面板左下角，确认会贴到哪里")
    row(310, "回贴到", "会复核原输入框。直接点记录，或按上下键选好后按 Enter。", x=125)
    row(337, "粘贴到窗口", "只能确认原窗口，接收位置由应用决定。先确认光标在哪。", x=125)
    row(364, "仅复制", "只会放到剪贴板。切回目标输入框，自己按 Ctrl+V。", x=125)
    stroke(L, 384, R, 384)
    section(L, 414, "面板打开时，试试这些操作")
    for j, (k, s) in enumerate([
        ("直接打字", "输入一小段文字筛选。Esc 清除条件或收起面板。"),
        ("Alt + 1 到 9", "按住 Alt 选前九条，松开 Alt 使用。Ctrl+C 可仅复制。"),
        ("F2", "预览图片或编辑文字。Ctrl+Enter 使用选区或全文。"),
        ("Ctrl+P", "置顶常用记录，拖动可排序。右上角图钉则是固定面板。"),
        ("Ctrl+M", "依次选几条文字，按 Enter 预览合并内容。"),
        ("Ctrl+O", "在浏览器打开选中的网页链接。先看清网址再打开。"),
        ("Ctrl+Z", "误删单条记录后，6 秒内可撤销。"),
    ]):
        row(442+j*23, k, s, x=125)
    box(L, 597, R-L, 44, CREAM, 7)
    lines(L+12, 615, ["按 Ctrl 和逗号键打开设置。在「常规」开启「用 Win+V 唤起贴友」后，", "改按 Win+V。右键托盘图标退出贴友，Win+V 就会交还系统。"], 11.25, 17.3)
    c.showPage()


def device(x, y, phone):
    """Original vector pictograms, intentionally not screenshots."""
    if phone:
        box(x-11, y-20, 22, 40, BLUE, 4.3)
        box(x-8.4, y-16, 16.8, 30, WHITE, 1.5)
        dot(x, y+16.7, 1.2, YELLOW)
    else:
        box(x-25, y-17, 50, 32, BLUE, 3.2)
        box(x-22, y-14, 44, 25, WHITE, 1.3)
        box(x-3, y+14, 6, 4, BLUE)
        box(x-13, y+18, 26, 2.8, BLUE, 1.4)
    for j in range(3):
        a = 5 if phone else 12
        stroke(x-a, y-6+j*4, x+(a if j<2 else a*.25), y-6+j*4, YELLOW if j == 0 else BLUE, 1.8)


def pairing():
    frame(3, "扫一扫，先试手动互传", "电脑和手机连到同一可信局域网。只传文字和链接，不传图片、文件或备注。")
    item(166, 1, "电脑生成配对码", "按 Alt+C，打开「设置 → 同步」，点「生成配对码」。保持页面打开。", "配对码 2 分钟内有效，只给自己的手机扫，请勿截图或转发。")
    item(257, 2, "手机扫码，核对电脑地址", "在「贴友 TieU」点「扫码配对」，允许相机，核对后点「确认配对」。", "如已进入手机历史，先点「配对电脑」。建议两端都先不勾选已有历史。")
    item(348, 3, "手机显示「已连接电脑」后，两边各试一次", "用两句不同的普通文字，先试下面两条路径。手动发送无需 Shizuku。")
    box(L, 392, R-L, 123, PALE, 8)
    device(88, 445, False)
    device(413, 445, True)
    label(88, 490, "电脑", 11.5, "bold", INK, "center")
    label(413, 490, "手机", 11.5, "bold", INK, "center")
    label(250, 419, "电脑复制后，轻点手机贴友里的新记录", 11.4, "bold", INK, "center")
    arrow(132, 432, 368)
    arrow(368, 462, 132)
    label(250, 486, "手机复制后，打开贴友点「发送剪贴板」", 11.4, "bold", INK, "center")
    lines(L, 541, ["手机点记录后，回到输入框长按粘贴。电脑收到记录后，用 Alt+C 选取。", "初次配对不会自动替换系统剪贴板。想直接粘贴，按第 4 页开启自动更新。"], 11.8)
    section(L, 597, "想把原来的记录也带过去？")
    lines(L, 620, ["电脑同步页点「发送已有记录…」。手机同步设置里点「同步已有历史」。", "只在发送端操作。每端最多补传 500 条，先检查隐私。补传不改当前剪贴板。"],11.5,18.5)
    c.showPage()


def automation():
    frame(4, "让另一端直接粘贴", "默认关闭。只更新剪贴板，仍由你按粘贴。新文字可能覆盖原有图片和富文本。")
    section(L, 164, "先在手机开启后台读取")
    lines(L, 188, ["这是实验功能，需额外授权。Shizuku 的权限范围较广，只给可信的应用授权。", "不想授权也能继续用第 3 页的方法。"], 11.9, 19.5)
    item(243, 1, "安装并启动 Shizuku", "请从官方渠道下载。Android 11 及以上可用无线调试，部分手机", "需要连接电脑。非 Root 手机重启后需再次启动 Shizuku。")
    ulink(L+31, 310, "查看 Shizuku 官方启动指南", SHIZUKU)
    item(348, 2, "在贴友右上角点「同步设置」", "开启「后台自动读取」，点「继续」，在 Shizuku 中确认授权。返回后", "看首页是否显示「自动读取中」。手机新复制的文字现在也会自动发送。")
    stroke(L, 412, R, 412)
    section(L, 445, "在哪边想直接粘贴，就在哪边开启更新")
    row(474, "手机 → 电脑", "电脑「设置 → 同步」勾选", "「用手机新复制的文字更新电脑剪贴板」。", x=142)
    row(529, "电脑 → 手机", "手机「同步设置」开启「自动更新手机剪贴板」，", "点「允许更新」。这个开关需要后台读取正在工作。", x=142)
    box(L, 574, R-L, 68, CREAM, 7)
    label(L+14, 595, "先在空白输入框试一次", 12, "bold", INK)
    lines(L+14, 615, ["电脑复制一句普通文字，稍等后在手机长按粘贴。再用手机复制另一句，", "在电脑记事本按 Ctrl+V。无需点历史，发送或打开链接前先核对内容。"], 11.45, 17)
    c.showPage()


def support():
    frame(5, "为什么粘贴出来还是旧内容？", "先看接收端的贴友历史。记录已经到了，就可以直接点选使用，再查自动更新。")
    section(L, 165, "历史里有，直接粘贴却没变")
    lines(L, 189, ["先看两端自动更新开关下的提示。「仅存历史」表示这条没有写入系统剪贴板。", "有更新的本机复制、剪贴板受保护或被占用时，贴友可能跳过写入。"], 11.8, 19.6)
    box(L, 227, R-L, 91, PALE, 8)
    for i, t in enumerate(["甲", "乙", "丙"]):
        x = 80+i*39
        box(x-15, 245, 30, 30, YELLOW if i == 2 else WHITE, 5)
        label(x, 266, t, 14, "bold", INK, "center")
    arrow(183, 260, 235)
    device(265, 260, True)
    arrow(290, 260, 341)
    box(379, 245, 30, 30, YELLOW, 5)
    label(394, 266, "丙", 14, "bold", INK, "center")
    for x, t in [(119,"锁屏时已收到三条"),(265,"手机解锁"),(394,"粘贴最后一条")]:
        label(x, 301, t, 11.4, "bold", INK, "center")
    row(343, "锁屏", "同一次同步中，锁屏时在线收到的文字先存历史。解锁后", "更新最后一条，不限锁屏时长。系统恢复读取可能有延迟。", x=120)
    row(393, "断线", "短暂断线后自动重连，只补写最近 30 秒内的最后一条。", "主动补传历史或暂停前的积压记录只进历史。", x=120)
    row(443, "电脑开机", "安装版勾选「登录 Windows 后在后台启动」。自启后剪贴板", "一直为空时，可接续手机自动读取且仍有效、未送达的最后一条", "普通文字或链接，不限时间。验证码不参与。", x=120)
    stroke(L, 504, R, 504)
    section(L, 533, "历史里也没有")
    lines(L, 556, ["让电脑解锁，确认双方在同一局域网，贴友没有暂停。手机若显示「继续同步」，", "点一下恢复。后台读取中断时，检查 Shizuku 后点「重试读取」。"],11.75,19)
    ulink(L, 600, "Android 后台时限说明", LIMIT, 11.25)
    label(171, 600, "省电限制或系统时限可能中断同步，需重新打开贴友。",11.15)
    lines(L, 623, ["复制密码前，两端分别点「暂停同步」，电脑也要暂停记录。验证码同步默认关闭。", "删除或解绑只影响本机，对方副本需另删。两端历史均未额外加密。"],11.25,17.2,col=DIM)
    c.showPage()


def build():
    global c
    c = canvas.Canvas(str(PDF), pagesize=(W,H), invariant=1, pageCompression=1)
    c.setAuthor("TieU")
    c.setTitle("贴友 TieU 使用指南 | Windows 2.4.0 与 Android 1.0.0")
    c.setSubject("下载、安装、回贴、局域网配对与常见问题")
    c.setCreator("TieU")
    for draw in (download, desktop, pairing, automation, support):
        draw()
    c.save()


def check():
    doc = PdfReader(PDF)
    assert len(doc.pages) == len(doc.outline) == len(PAGES)
    urls = set()
    internals = 0
    for page in doc.pages:
        assert len(page.extract_text()) > 200
        assert "/Widget" not in str(page.get("/Annots"))
        for ref in page["/Annots"]:
            item = ref.get_object()
            assert item["/Subtype"] == "/Link"
            if "/A" in item:
                urls.add(item["/A"]["/URI"])
            else:
                assert "/Dest" in item
                internals += 1
    assert urls == {RELEASE, SHIZUKU, LIMIT, *DOWNLOADS}
    assert internals >= 30
    assert all(name in doc.pages[0].extract_text() for name in FILES)
    print(f"{PDF.name} {PDF.stat().st_size:,} B, {len(doc.pages)} pages, {len(urls)} URLs, {internals} local links")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--render", action="store_true")
    args = parser.parse_args()
    HERE.mkdir(exist_ok=True, parents=True)
    build()
    check()
    if args.render:
        folder = HERE / "tmp" / "pdfs"
        folder.mkdir(exist_ok=True, parents=True)
        subprocess.run([shutil.which("pdftoppm") or "pdftoppm", "-r", "120", "-png", str(PDF), str(folder / "page")], check=True)
