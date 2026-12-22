#!/usr/bin/env python3
"""Draws made-up receipts in a dot-matrix style and "photographs" them, to measure how well the agent reads.

Everything here is invented (stores, tax numbers, items); never put a real receipt in this repository.
Also two PDFs: an invoice with real text on two pages, and a scanned receipt (a picture only).
Usage: make_receipts.py <output folder>   writes NN-name.jpg with expected.json, and pdf-NN-name.pdf with
expected-pdf.json. The pictures are always the same.
"""
import json
import sys
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

FONT = "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf"
TAX = 12345678  # the made-up number of the tax office's own examples (its check digit is wrong)
COLUMNS, PITCH, CELL_W, CELL_H = 42, 5, 9, 17  # characters per line, pixels per dot, dots per character
MARGIN = 130


def eur(cents):
    return f"{cents / 100:.2f}"


# Items: (text, quantity, unit, price in cents, layout). Layouts: "single" (name and amount on one line),
# "pq" (price * quantity below the name), "pq-above", "qp" (quantity * price below), "x" (2 x 1,29 below).
RECEIPTS = [
    dict(name="wood", store="TRGOVINA BREZA d.o.o.", when="2026-12-19 17:42:08", items=[
        ("MLEKO 3,5% 1L", 2, "KOS", 129, "pq"), ("KRUH BELI 500G", 1, "KOS", 259, "single"),
        ("JABOLKA RDEČA", 1.234, "KG", 199, "qp"), ("SIR GAUDA 300G", 2, "KOS", 465, "pq")],
        photo=dict(share=.75, tilt=4, table="wood")),
    dict(name="fuel", store="BENCINSKI SERVIS JAVOR", when="2026-12-12 07:15:51", items=[
        ("DIZEL", 31.42, "L", 147, "pq"), ("KAVA ESPRESSO", 2, "KOS", 140, "pq"), ("ČOKOLADA TEMNA", 1, "KOS", 219, "pq")],
        photo=dict(share=.55, tilt=-7, table="grey", shadow="soft")),
    dict(name="shadow", store="MARKET ŽIVA d.o.o.", when="2026-12-03 19:26:40", items=[
        ("BANANE", .852, "KG", 169, "pq-above"), ("JOGURT NAVADNI 180G", 4, "KOS", 49, "pq-above"),
        ("ŠAMPON 250ML", 1, "KOS", 379, "pq-above"), ("TESTENINE 500G", 3, "KOS", 115, "pq-above"),
        ("OLIVNO OLJE 1L", 1, "KOS", 1099, "pq-above")],
        photo=dict(share=.7, tilt=3, table="wood", shadow="hard")),
    dict(name="far", store="PEKARNA KLAS", when="2026-12-21 08:03:12", items=[
        ("ROGLJIČ Z MASLOM", 3, "KOS", 135, "x"), ("BUREK SIRNI", 2, "KOS", 320, "x"), ("KAVA Z MLEKOM", 1, "KOS", 190, "single")],
        photo=dict(share=.38, tilt=11, table="dark", perspective=.05)),
    dict(name="long", store="VELETRGOVINA GABER d.d.", when="2026-12-16 16:58:33", items=[
        ("MLEKO BREZ LAKTOZE 1L", 6, "KOS", 145, "pq"), ("JAJCA M 10/1", 1, "KOS", 329, "pq"), ("PARADIŽNIK", .612, "KG", 299, "pq"),
        ("PIŠČANČJE PRSI", .934, "KG", 899, "pq"), ("RIŽ DOLGOZRNATI 1KG", 2, "KOS", 219, "pq"), ("PRALNI PRAŠEK 3KG", 1, "KOS", 1249, "pq"),
        ("TOALETNI PAPIR 10/1", 2, "KOS", 459, "pq"), ("KROMPIR", 2.485, "KG", 89, "pq"), ("MINERALNA VODA 1,5L", 6, "KOS", 65, "pq"),
        ("MASLO 250G", 3, "KOS", 289, "pq"), ("KEFIR 500G", 2, "KOS", 125, "pq"), ("MED CVETLIČNI 450G", 1, "KOS", 689, "pq")],
        photo=dict(share=.42, tilt=-3, table="wood", shadow="soft")),
    dict(name="faint", store="ŽELEZNINA HRAST", when="2026-11-28 11:37:05", items=[
        ("VIJAKI 4X40 100/1", 2, "KOS", 485, "pq"), ("ŽARNICA LED E27", 5, "KOS", 240, "pq"), ("SILIKON BELI", 1, "KOS", 675, "pq")],
        photo=dict(share=.75, tilt=2, table="grey", ink=125, perspective=.06, shadow="soft")),
    dict(name="no-code", store="TRŽNICA SONČEK", when="2026-12-08 10:20:00", code=False, items=[
        ("POMARANČE", 1.655, "KG", 209, "qp"), ("SOLATA ENDIVIJA", 2, "KOS", 150, "qp"), ("ČEBULA RDEČA", .745, "KG", 159, "qp")],
        photo=dict(share=.6, tilt=6, table="wood", shadow="hard")),
    # Thin, worn print, a little out of focus: the kind the years and quantities were misread on.
    dict(name="worn", store="DROGERIJA MODRAS", when="2026-12-06 18:36:29", dot=.27, items=[
        ("ZOBNA PASTA 75ML", 2, "KOS", 238, "pq"), ("MILO TEKOČE 500ML", 3, "KOS", 186, "pq"), ("ROBČKI PAPIRNATI", 6, "KOS", 65, "pq"),
        ("KREMA ZA ROKE", 1, "KOS", 520, "pq")],
        photo=dict(share=.7, tilt=-5, table="wood", ink=135, blur=2.6, shadow="soft")),
    # A big weekly shop: the paper is four times as long as it is wide.
    dict(name="very-long", store="HIPERMARKET JASEN", when="2026-12-18 12:09:47", items=[
        (text, qty, "KG" if isinstance(qty, float) else "KOS", price, "pq") for text, qty, price in [
            ("MOKA BELA 1KG", 2, 99), ("SLADKOR 1KG", 1, 125), ("SOL MORSKA", 1, 79), ("KVAS SVEŽ", 3, 35), ("OCET JABOLČNI", 1, 189),
            ("PAPRIKA RDEČA", .486, 349), ("KUMARE", .718, 229), ("KORENJE", 1.052, 119), ("LIMONE", .395, 279), ("HRUŠKE", 1.317, 249),
            ("SMETANA KISLA", 2, 129), ("SKUTA 500G", 2, 235), ("MOZZARELLA", 4, 109), ("PRŠUT 100G", 1, 459), ("SALAMA", 1, 389),
            ("TUNA V OLJU", 5, 169), ("FIŽOL 400G", 3, 95), ("KORUZA 340G", 2, 115), ("PIRE PARADIŽNIK", 2, 139), ("ČAJ ZELIŠČNI", 1, 219),
            ("KAKAV 200G", 1, 299), ("PIŠKOTI", 2, 175), ("SOK POMARANČNI", 3, 199), ("PIVO 0,5L", 6, 119), ("DETERGENT", 1, 349),
            ("GOBICE 3/1", 1, 145)]],
        photo=dict(share=.4, tilt=2, table="wood")),
]


def fiscal_code(tax, when, seed):
    rng = np.random.default_rng(seed)
    zoi = int.from_bytes(rng.bytes(16), "big")
    digits = f"{zoi:039d}{tax:08d}{when[2:4]}{when[5:7]}{when[8:10]}{when[11:13]}{when[14:16]}{when[17:19]}"
    return f"{zoi:032x}", digits + str(sum(map(int, digits)) % 10)


def line_total(item):
    return int(round(item[1] * item[3] + 1e-9))


def text_lines(r, zoi):
    """(text, scale) per printed line; scale 2 is double width and height."""
    date, time = r["when"].split(" ")
    y, m, d = date.split("-")
    wide = COLUMNS // 2 >= len(r["store"])
    out = [(r["store"].center(COLUMNS // 2) if wide else r["store"].center(COLUMNS), 2 if wide else 1),
           ("Vzorčna ulica 12, 1000 Ljubljana".center(COLUMNS), 1), (f"ID za DDV: SI{TAX}".center(COLUMNS), 1), ("", 1),
           ("Račun št.: P1-B2-004518", 1), (f"Datum: {d}.{m}.{y}  Ura: {time[:5]}", 1), ("-" * COLUMNS, 1)]
    for item in r["items"]:
        text, qty, unit, price, layout = item
        total = eur(line_total(item))
        q = f"{qty:.2f}" if unit in ("KOS", "L") else f"{qty:.3f}"
        if layout == "single":
            out.append((text.ljust(COLUMNS - len(total)) + total, 1))
            continue
        if layout == "x":
            row = f"  {qty} x {eur(price).replace('.', ',')}"
            total = total.replace(".", ",")
            row = row.ljust(COLUMNS - len(total)) + total
        elif layout == "qp":
            row = f"  {q} {unit} * {eur(price)} = {total}"
        elif unit == "KOS":
            row = f"  {eur(price)} * {q} {unit} = {total}"
        else:
            row = f"  {price / 100:.3f} * {q} {unit} = {total}"
        out += [(row, 1), (text, 1)] if layout == "pq-above" else [(text, 1), (row, 1)]
    total = sum(map(line_total, r["items"]))
    vat = int(round(total * 22 / 122))
    out += [("-" * COLUMNS, 1), ("ZA PLAČILO EUR".ljust(COLUMNS // 2 - len(eur(total))) + eur(total), 2), ("", 1),
            ("DDV 22%  osnova " + eur(total - vat) + "  DDV " + eur(vat), 1), ("Plačano: kartica".ljust(COLUMNS - len(eur(total))) + eur(total), 1),
            ("", 1), ("ZOI: " + zoi, 1), ("EOR: 1a2b3c4d-5e6f-7a8b-9c0d-1e2f3a4b5c6d", 1), ("Hvala za nakup!".center(COLUMNS), 1)]
    return out, total


def glyph(ch, cache={}):
    """The dots of one character: the font at the size of the dot grid."""
    if ch not in cache:
        big = Image.new("L", (CELL_W * 8, CELL_H * 8), 0)
        ImageDraw.Draw(big).text((0, 0), ch, font=ImageFont.truetype(FONT, int(CELL_W * 8 / .602)), fill=255)
        cache[ch] = np.asarray(big.resize((CELL_W, CELL_H), Image.BOX)) > 105
    return cache[ch]


def draw(r, seed, ink):
    rng = np.random.default_rng(seed)
    zoi, digits = fiscal_code(TAX, r["when"], seed)
    lines, total = text_lines(r, zoi)
    width = COLUMNS * CELL_W * PITCH + 2 * MARGIN
    code = r.get("code", True)
    height = 2 * MARGIN + sum((CELL_H + 3) * PITCH * s for _, s in lines) + (520 if code else 0)
    paper = np.full((height, width), 243, np.float32)
    y = MARGIN
    for text, scale in lines:
        pitch = PITCH * scale
        for i, ch in enumerate(text):
            for gy, gx in zip(*np.nonzero(glyph(ch))):
                c = (int(MARGIN + (i * CELL_W + gx + .5) * pitch), int(y + (gy + .5) * pitch))
                cv2.circle(paper, c, max(1, int(pitch * r.get("dot", .42))), float(ink + rng.normal(0, 14)), -1, cv2.LINE_AA)
        y += (CELL_H + 3) * pitch
    if code:
        qr = cv2.QRCodeEncoder.create().encode(digits)
        qr = cv2.resize(qr, None, fx=14, fy=14, interpolation=cv2.INTER_NEAREST).astype(np.float32)
        x = (width - qr.shape[1]) // 2
        paper[y + 20:y + 20 + qr.shape[0], x:x + qr.shape[1]] = np.where(qr > 128, 243, ink)
    return paper, digits if code else None, total


def table(kind, w, h, rng):
    base = {"wood": (70, 115, 165), "grey": (128, 131, 134), "dark": (52, 46, 44)}[kind]  # BGR
    img = np.full((h, w, 3), base, np.float32)
    noise = cv2.resize(rng.normal(0, 1, (h // 40, w // 400 + 2)).astype(np.float32), (w, h), interpolation=cv2.INTER_CUBIC)
    fine = cv2.resize(rng.normal(0, 1, (h // 4, w // 60)).astype(np.float32), (w, h), interpolation=cv2.INTER_LINEAR)
    grain = noise * 14 + fine * 6 if kind == "wood" else cv2.resize(rng.normal(0, 1, (h // 3, w // 3)).astype(np.float32), (w, h)) * 5
    return img + grain[..., None]


def photograph(paper, seed, share, tilt, table_kind, perspective=.025, shadow=None, blur=1.3, w=3024, h=4032):
    rng = np.random.default_rng(seed + 1000)
    ph, pw = paper.shape
    width = share * w
    scale = min(width / pw, .93 * h / (ph + pw * np.sin(np.radians(abs(tilt)))))
    a = np.radians(tilt)
    corners = np.array([[-pw, -ph], [pw, -ph], [pw, ph], [-pw, ph]], np.float32) / 2 * scale
    # A pinhole camera held slightly aslant: the far edge is smaller, the proportions follow.
    f = .75 * h
    rx = perspective * 6
    pts = []
    for x, y in corners @ np.array([[np.cos(a), np.sin(a)], [-np.sin(a), np.cos(a)]], np.float32):
        z = f + y * np.sin(rx)
        pts.append([w / 2 + f * x / z, h / 2 + f * y * np.cos(rx) / z])
    m = cv2.getPerspectiveTransform(np.array([[0, 0], [pw, 0], [pw, ph], [0, ph]], np.float32), np.array(pts, np.float32))
    img = table(table_kind, w, h, rng)
    if scale < .8:
        paper = cv2.GaussianBlur(paper, (0, 0), .45 / scale)
    colour = cv2.merge([paper * .955, paper * .985, paper])
    mask = cv2.warpPerspective(np.ones((ph, pw), np.float32), m, (w, h), flags=cv2.INTER_LINEAR)
    drop = cv2.GaussianBlur(np.roll(mask, (18, 14), (0, 1)), (0, 0), 14)  # the paper's own shadow on the table
    img *= (1 - .45 * drop)[..., None]
    img = img * (1 - mask[..., None]) + cv2.warpPerspective(colour, m, (w, h), flags=cv2.INTER_LINEAR) * mask[..., None]
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    light = 1 - .12 * ((xx / w - .3) ** 2 + (yy / h - .3) ** 2)
    if shadow == "soft":
        light *= 1 - .45 / (1 + np.exp(-(xx / w + .5 * yy / h - .85) * 9))
    elif shadow == "hard":  # somebody's hand and phone
        edge = (xx - .55 * w) * .8 + (yy - .45 * h) * .6
        light *= 1 - .5 / (1 + np.exp(np.clip(-edge / 25, -60, 60)))
    img = cv2.GaussianBlur(img * light[..., None], (0, 0), blur) + rng.normal(0, 4, img.shape)
    return np.clip(img, 0, 255).astype(np.uint8)


# ---------- PDFs ----------

INVOICE = dict(store="PAPIRNICA VRBA d.o.o.", when="2026-12-17", items=[
    ("Pisarniški papir A4 80 g", 5, "kos", 489), ("Kemični svinčnik moder", 12, "kos", 85), ("Mapa s sponko siva", 4, "kos", 329),
    ("Toner črn 26X", 1, "kos", 11890), ("Lepilni trak 19 mm", 6, "kos", 115), ("Zvezek A5 črtast", 10, "kos", 149),
    ("Koledar stenski 2027", 2, "kos", 790), ("Kuverte C5 bele 100/1", 3, "kos", 645), ("Barvni kartoni A3", 2.5, "m2", 312),
    ("Flomaster za tablo", 8, "kos", 175), ("Škarje pisarniške", 2, "kos", 560), ("Baterije AA 4/1", 3, "kos", 399)])
SCANNED = dict(name="scan", store="CVETLIČARNA SPOMINČICA", when="2026-12-11 15:21:19", items=[
    ("ŠOPEK MEŠANI", 1, "KOS", 1850, "pq"), ("ORHIDEJA BELA", 2, "KOS", 1290, "pq"), ("ZEMLJA ZA ROŽE 5L", 3, "KOS", 345, "pq"),
    ("GNOJILO TEKOČE", 1, "KOS", 599, "pq")])


def comma(cents):
    """1.234,56, as Slovenian invoices print amounts."""
    return f"{cents / 100:,.2f}".translate(str.maketrans(",.", ".,"))


def invoice_pdf(path):
    """Small print (6.5 points), as many invoices have: where the picture alone gets hard to read."""
    from reportlab.lib.pagesizes import A4
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.pdfgen.canvas import Canvas
    pdfmetrics.registerFont(TTFont("Body", FONT.replace("SansMono", "Sans")))
    c = Canvas(path, pagesize=A4)
    y, m, d = INVOICE["when"].split("-")
    amounts = [line_total(i) for i in INVOICE["items"]]

    def rows(first, last, top):
        c.setFont("Body", 6.5)
        for x, text in ((40, "Zap."), (70, "Naziv"), (330, "Količina"), (385, "EM"), (420, "Cena"), (500, "Znesek")):
            c.drawString(x, top, text)
        c.line(40, top - 4, 555, top - 4)
        for n in range(first, last):
            text, qty, unit, price = INVOICE["items"][n]
            at = top - 20 - (n - first) * 18
            c.drawString(40, at, f"{n + 1}.")
            c.drawString(70, at, text)
            c.drawRightString(370, at, f"{qty:.2f}".replace(".", ","))
            c.drawString(385, at, unit)
            c.drawRightString(450, at, comma(price))
            c.drawRightString(555, at, comma(amounts[n]))
        return top - 20 - (last - first) * 18

    c.setFont("Body", 15)
    c.drawString(40, 790, INVOICE["store"])
    c.setFont("Body", 6.5)
    for n, text in enumerate(("Vzorčna cesta 7, 2000 Maribor", f"ID za DDV: SI{TAX}", "", "Kupec: Janez Primer, Vzorčna ulica 1, 1000 Ljubljana", "",
                              "Račun št. 2026-0817", f"Datum izdaje: {d}.{m}.{y}", f"Datum storitve: {d}.{m}.{y}", "Rok plačila: 16.01.2027")):
        c.drawString(40, 772 - n * 13, text)
    at = rows(0, 8, 630)
    c.drawRightString(555, at - 8, "Prenos na naslednjo stran: " + comma(sum(amounts[:8])))
    c.drawRightString(555, 30, "Stran 1 od 2")
    c.showPage()
    c.setFont("Body", 6.5)
    c.drawString(40, 800, INVOICE["store"] + "   Račun št. 2026-0817")
    at = rows(8, len(amounts), 770)
    total = sum(amounts)
    vat = int(round(total * 22 / 122))
    for n, (text, amount) in enumerate((("Osnova za DDV 22 %", total - vat), ("DDV 22 %", vat), ("ZA PLAČILO EUR", total))):
        c.setFont("Body", 8 if n == 2 else 6.5)
        c.drawString(330, at - 20 - n * 18, text)
        c.drawRightString(555, at - 20 - n * 18, comma(amount))
    c.setFont("Body", 6.5)
    c.drawString(40, at - 110, "Znesek nakažite na račun SI56 0000 0000 0000 000, sklic SI00 2026-0817. Hvala za zaupanje.")
    c.drawRightString(555, 30, "Stran 2 od 2")
    c.save()
    return total


def scanned_pdf(path):
    """The receipt on the glass of a scanner: A4, 200 dots per inch, slightly turned, with a little noise."""
    paper, _, total = draw(SCANNED, 77, 70)
    w, h = 1654, 2339
    scale = 640 / paper.shape[1]  # 80 mm wide
    m = cv2.getRotationMatrix2D((paper.shape[1] / 2, 0), 1.2, scale)
    m[:, 2] += (w / 2 - paper.shape[1] / 2, 90)
    page = cv2.warpAffine(cv2.GaussianBlur(paper, (0, 0), .45 / scale), m, (w, h), flags=cv2.INTER_LINEAR, borderValue=250)
    page = np.clip(page + np.random.default_rng(77).normal(0, 3, page.shape), 0, 255).astype(np.uint8)
    Image.fromarray(page).save(path, "PDF", resolution=200, quality=85)
    return total


def pdfs(out):
    expected = []
    for name, write, r in (("pdf-01-invoice.pdf", invoice_pdf, INVOICE), ("pdf-02-scan.pdf", scanned_pdf, SCANNED)):
        total = write(str(out / name))
        expected.append(dict(file=name, store=r["store"], date=r["when"][:10], totalMinor=total,
                             lines=[dict(text=i[0], qty=i[1], totalMinor=line_total(i)) for i in r["items"]]))
    (out / "expected-pdf.json").write_text(json.dumps(expected, ensure_ascii=False, indent=1), encoding="utf-8")


def main(folder):
    out = Path(folder)
    out.mkdir(parents=True, exist_ok=True)
    expected = []
    for n, r in enumerate(RECEIPTS, 1):
        p = dict(r["photo"])
        paper, digits, total = draw(r, n, p.pop("ink", 60))
        photo = photograph(paper, n, p.pop("share"), p.pop("tilt"), p.pop("table"), **p)
        name = f"{n:02d}-{r['name']}.jpg"
        cv2.imwrite(str(out / name), photo, [cv2.IMWRITE_JPEG_QUALITY, 90])
        expected.append(dict(file=name, store=r["store"], date=r["when"][:10], totalMinor=total, 
                             lines=[dict(text=i[0], qty=i[1], totalMinor=line_total(i)) for i in r["items"]]))
    (out / "expected.json").write_text(json.dumps(expected, ensure_ascii=False, indent=1), encoding="utf-8")
    pdfs(out)


if __name__ == "__main__":
    main(sys.argv[1])
