"""
Prints the game's HUD layout table (ClientStructs: HudLayoutAddon) straight from ffxiv_dx11.exe.

Each line is: table position, Hud sheet row, flags, addon name. The HUD editor's element list
selects by table position (callback 2 with values [3, position]), not by Hud sheet row; the two
only match for hotbars 1-10 and the pet hotbar.

The table is found with ClientStructs' signature for HudLayoutAddon.GetArrayPointer
("4C 8D 0D ?? ?? ?? ?? 4C 8D 1D ?? ?? ?? ?? 90", RIP-relative address at offset 3).
Entries are 16 bytes: char* name, uint Hud row, uint flags. The table ends at the first entry
whose name pointer doesn't point into the executable.

Usage: python hudtable.py "<game folder>/game/ffxiv_dx11.exe"
"""
import re
import struct
import sys

if len(sys.argv) != 2:
    sys.exit("usage: python hudtable.py <path to ffxiv_dx11.exe>")

exe = open(sys.argv[1], "rb").read()

# PE headers: image base and sections, to turn file offsets into addresses and back.
pe = struct.unpack_from("<I", exe, 0x3C)[0]
section_count = struct.unpack_from("<H", exe, pe + 6)[0]
optional_size = struct.unpack_from("<H", exe, pe + 20)[0]
image_base = struct.unpack_from("<Q", exe, pe + 24 + 24)[0]

sections = []
for i in range(section_count):
    o = pe + 24 + optional_size + i * 40
    virtual_size, rva, raw_size, raw = struct.unpack_from("<IIII", exe, o + 8)
    sections.append((rva, max(virtual_size, raw_size), raw))


def offset_to_rva(offset):
    for rva, size, raw in sections:
        if raw <= offset < raw + size:
            return rva + offset - raw
    return None


def rva_to_offset(rva):
    for start, size, raw in sections:
        if start <= rva < start + size:
            return raw + rva - start
    return None


pattern = re.compile(rb"\x4C\x8D\x0D....\x4C\x8D\x1D....\x90", re.S)
hits = [m.start() for m in pattern.finditer(exe)]
if len(hits) != 1:
    sys.exit(f"signature matched {len(hits)} times; ClientStructs may have a newer one")

instruction = offset_to_rva(hits[0])
displacement = struct.unpack_from("<i", exe, hits[0] + 3)[0]
table = rva_to_offset(instruction + 7 + displacement)

position = 0
while True:
    name_pointer, row, flags = struct.unpack_from("<QII", exe, table + position * 16)
    name_offset = rva_to_offset(name_pointer - image_base) if name_pointer >= image_base else None
    if name_offset is None:
        break

    name = exe[name_offset:exe.index(b"\0", name_offset)].decode(errors="replace")
    print(position, row, hex(flags), name)
    position += 1
