"""WPF bez Segoe UI hned spadne. Uloží DejaVu pod názvy písem z Windows a vypíše jejich zápis do registru.
Písma ikon mají místo písmen čtverečky jako ve Windows, aby bylo vidět, když je text omylem zdědí."""
from fontTools.ttLib import TTFont

FONTS = "/wine/drive_c/windows/Fonts/"
SOURCE = "/usr/share/fonts/truetype/dejavu/"
print('REGEDIT4\n\n[HKEY_LOCAL_MACHINE\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Fonts]')
for family in ["Segoe UI", "Segoe UI Variable", "Arial", "Tahoma", "Consolas", "Segoe MDL2 Assets", "Segoe Fluent Icons", "Segoe UI Symbol"]:
    for file, style in [("DejaVuSans.ttf", "Regular"), ("DejaVuSans-Bold.ttf", "Bold")]:
        font = TTFont(SOURCE + file)
        if family in ("Segoe MDL2 Assets", "Segoe Fluent Icons"):
            box = font.getBestCmap()[0x25A1]
            for table in font["cmap"].tables:
                if table.isUnicode():
                    table.cmap.update({code: box for code in table.cmap if code < 0x2000})
        for record in font["name"].names:
            if record.nameID in (1, 16):
                record.string = family
            elif record.nameID == 4:
                record.string = f"{family} {style}"
            elif record.nameID == 6:
                record.string = f"{family.replace(' ', '')}-{style}"
        name = family.replace(" ", "") + style + ".ttf"
        font.save(FONTS + name)
        print(f'"{family} {style} (TrueType)"="{name}"')
