# -*- coding: utf-8 -*-
"""只读静态分析 nrd_renderer_ipc.dll：PE 头 / 节区 / 导入 / 导出 / 字符串 / UUID。
用法: python _analyze_nrd_ipc.py
样本只读，不写回样本目录。
"""
import pefile, re, sys, os, uuid

SAMPLE = r"D:\ProgramFiles\GameViewer\bin\nrd_renderer_ipc.dll"
pe = pefile.PE(SAMPLE, fast_load=False)

print("=== FILE ===")
print("size", os.path.getsize(SAMPLE))
fh = pe.FILE_HEADER
print("machine 0x%X  sections %d  timestamp 0x%X  chars 0x%X" % (
    fh.Machine, fh.NumberOfSections, fh.TimeDateStamp, fh.Characteristics))
oh = pe.OPTIONAL_HEADER
print("image base 0x%X  entry 0x%X  subsystem %d  dllchars 0x%X" % (
    oh.ImageBase, oh.AddressOfEntryPoint, oh.Subsystem, oh.DllCharacteristics))
print("sizeOfImage 0x%X  sizeOfHeaders 0x%X" % (oh.SizeOfImage, oh.SizeOfHeaders))

print("\n=== SECTIONS ===")
for s in pe.sections:
    print("%-8s vaddr 0x%08X vsize 0x%08X raw 0x%08X rawsize 0x%08X chars 0x%X" % (
        s.Name.rstrip(b"\0").decode(errors="replace"),
        s.VirtualAddress, s.Misc_VirtualSize, s.PointerToRawData, s.SizeOfRawData, s.Characteristics))

print("\n=== EXPORTS ===")
if hasattr(pe, "DIRECTORY_ENTRY_EXPORT"):
    ed = pe.DIRECTORY_ENTRY_EXPORT
    print("DllName:", ed.name.decode(errors="replace") if ed.name else "?")
    for exp in sorted(ed.symbols, key=lambda e: e.ordinal):
        print("ord %-4d rva 0x%08X name %s" % (
            exp.ordinal, exp.address, exp.name.decode(errors="replace") if exp.name else "(unnamed)"))
else:
    print("no export directory")

print("\n=== IMPORTS ===")
if hasattr(pe, "DIRECTORY_ENTRY_IMPORT"):
    for entry in pe.DIRECTORY_ENTRY_IMPORT:
        dll = entry.dll.decode(errors="replace")
        funcs = []
        for imp in entry.imports:
            if imp.name:
                funcs.append(imp.name.decode(errors="replace"))
            else:
                funcs.append("ordinal#%d" % imp.ordinal)
        print("--- %s (%d)" % (dll, len(funcs)))
        for f in funcs:
            print("    ", f)
else:
    print("no import directory")

print("\n=== RESOURCE / VERSION ===")
if hasattr(pe, "VS_VERSIONINFO"):
    for entry in pe.FileInfo[0]:
        if hasattr(entry, "StringTable"):
            for st in entry.StringTable:
                for k, v in st.entries.items():
                    print(k.decode(errors="replace"), "=", v.decode(errors="replace"))

# raw bytes for strings
data = open(SAMPLE, "rb").read()

print("\n=== ASCII STRINGS (len>=4) ===")
for m in re.finditer(rb"[\x20-\x7e]{4,}", data):
    s = m.group().decode(errors="replace")
    print("off 0x%08X  %s" % (m.start(), s))

print("\n=== UTF-16LE STRINGS (len>=4) ===")
for m in re.finditer(rb"(?:[\x20-\x7e]\x00){4,}", data):
    s = m.group().decode("utf-16-le", errors="replace")
    print("off 0x%08X  %s" % (m.start(), s))

print("\n=== UUID SCAN ===")
# GUID: 16 bytes in mixed-endian; try uuid.UUID(bytes=...)
found = set()
for i in range(0, len(data) - 16):
    chunk = data[i:i+16]
    try:
        u = uuid.UUID(bytes_le=chunk)
        if u.variant in (uuid.RFC_4122, uuid.RESERVED_MICROSOFT) and 1 <= u.version <= 5:
            found.add((i, str(u)))
    except Exception:
        pass
for off, u in sorted(found):
    print("off 0x%08X  %s" % (off, u))
if not found:
    print("no RFC4122/microsoft GUID")

# RTTI / PDB hints
print("\n=== RTTI / PDB HINTS ===")
for pat in [rb".?AV", rb"??_R", rb"\.pdb", rb"nrd", rb"webrtc", rb"protobuf", rb"protobuf",
            rb"NamedPipe", rb"\\\\.\\", rb"mailslot", rb"SharedMem", rb"rpc", rb"RPC"]:
    idx = 0
    while True:
        j = data.find(pat, idx)
        if j < 0:
            break
        ctx = data[max(0,j-16):j+64]
        print("pat %r off 0x%08X ctx %r" % (pat, j, ctx))
        idx = j + 1
