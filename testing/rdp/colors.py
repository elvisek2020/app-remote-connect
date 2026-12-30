"""Porovná body v PNG (RGB, 8 bitů) s očekávanými barvami: colors.py soubor x,y=rrggbb ..."""
import struct
import sys
import zlib

data, position, compressed = open(sys.argv[1], "rb").read(), 8, b""
while position < len(data):
    length, kind = struct.unpack(">I4s", data[position:position + 8])
    body = data[position + 8:position + 8 + length]
    if kind == b"IHDR":
        width, height, depth, color = struct.unpack(">IIBB", body[:10])
        assert (depth, color) == (8, 2), "čekám RGB po 8 bitech"
    elif kind == b"IDAT":
        compressed += body
    position += length + 12
raw, stride = zlib.decompress(compressed), width * 3
rows, previous = [], bytearray(stride)
for y in range(height):
    start = y * (stride + 1)
    mode, line = raw[start], bytearray(raw[start + 1:start + 1 + stride])
    for i in range(stride):
        a = line[i - 3] if i >= 3 else 0
        b, c = previous[i], previous[i - 3] if i >= 3 else 0
        if mode == 1: line[i] = (line[i] + a) & 255
        elif mode == 2: line[i] = (line[i] + b) & 255
        elif mode == 3: line[i] = (line[i] + (a + b) // 2) & 255
        elif mode == 4:
            p = a + b - c
            d = (abs(p - a), abs(p - b), abs(p - c))
            line[i] = (line[i] + (a if d[0] <= d[1] and d[0] <= d[2] else b if d[1] <= d[2] else c)) & 255
    rows.append(line)
    previous = line
ok = True
for argument in sys.argv[2:]:
    place, want = argument.split("=")
    x, y = map(int, place.split(","))
    got, want = tuple(rows[y][x * 3:x * 3 + 3]), tuple(bytes.fromhex(want))
    # Komprese obrazu je ztrátová, drobná odchylka je v pořádku.
    good = max(abs(g - w) for g, w in zip(got, want)) <= 12
    ok &= good
    print(f"         {place}: {bytes(got).hex()}, čekám {bytes(want).hex()}{'' if good else '  NESEDÍ'}")
sys.exit(not ok)
