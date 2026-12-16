"""Synthetic CLI regression. Run with the path to the Release CLI DLL."""
import hashlib
from pathlib import Path
import struct
import subprocess
import sys
import tempfile

APP = Path(sys.argv[1]).resolve()
BLOCK = 65536


def run(*args, fail=False):
    p = subprocess.run(["dotnet", APP, *args], cwd=root, stdout=subprocess.PIPE,
                       stderr=subprocess.STDOUT, text=True, errors="replace")
    if (p.returncode != 0) != fail:
        raise RuntimeError(f"{args} returned {p.returncode}: {p.stdout[-800:]}")
    return p.stdout


def check_package(path):
    data = path.read_bytes()
    count = struct.unpack_from(">I", data, 16)[0]
    table = struct.unpack_from(">I", data, 24)[0]
    offset, size = struct.unpack_from(">QQ", data, 0x410)
    assert offset + size == len(data)
    entries = {}
    for i in range(count):
        entry, pos, length = struct.unpack_from(">I12xII", data, table + i * 32)
        entries[entry] = (pos, data[pos:pos + length])
    start, checks = entries[0x1002]
    expected = bytes(offset // BLOCK * 4) + b"".join(
        hashlib.sha256(data[i:i + BLOCK]).digest()[:4] for i in range(offset, len(data), BLOCK))
    assert checks == expected
    m = entries[0x1001][1]
    assert int.from_bytes(m[328:334], "little") == len(data)
    assert m[334:336] == b"XY" and m[350:352] == b"ZW"
    return start + offset // BLOCK * 4, entries[0x1001][0], m, entries[0x1000][1]


with tempfile.TemporaryDirectory() as work:
    root = Path(work)
    meta = root / "Image0" / "sce_sys"
    meta.mkdir(parents=True)
    (root / "Image0/sample.bin").write_bytes(b"roundtrip" * 25000)
    cid = "XX0000-TEST00001_00-" + "0" * 16
    gp4 = root / "sample.gp4"
    gp4.write_text(f'<psproject><volume><volume_type>pkg_ps4_app</volume_type>'
                   f'<package content_id="{cid}" title_id="TEST00001" title="Sample"/></volume>'
                   '<files><file targ_path="sample.bin" orig_path="sample.bin" '
                   'pfs_compression="disable"/></files></psproject>')
    original = bytearray(416)
    struct.pack_into("<4sHHHHHHI", original, 0, b"plgo", 0, 0, 1, 1, 1, 1, 416)
    original[64:100] = cid.encode()
    struct.pack_into("<II", original, 0xd8, 320, 16)
    struct.pack_into("<II", original, 0xf8, 336, 16)
    original[334:336], original[350:352] = b"XY", b"ZW"
    dat = meta / "playgo-chunk.dat"
    dat.write_bytes(original)
    (meta / "playgo-chunk.sha").write_bytes(b"obsolete" * 75000)
    build = ("build", gp4, "Image0")
    run(*build, "--out", "legacy.pkg")
    assert "PlayGo" in run("validate", "legacy.pkg", "--playgo", fail=True)
    run(*build, "--out", "base.pkg", "--refresh-playgo")
    run("validate", "base.pkg", "--playgo")
    first, pos, m, param = check_package(root / "base.pkg")
    run("repack", "base.pkg", "--refresh-playgo", "--out", "repacked.pkg")
    check_package(root / "repacked.pkg")
    run("dumppfsc", "base.pkg", "image.dat")
    run("dumpinner", "base.pkg", "base.pfs")
    assert int.from_bytes(m[344:350], "little") == (root / "base.pfs").stat().st_size
    (meta / "param.sfo").write_bytes(param)
    (root / "Image0/sample.bin").unlink()
    import_args = (*build, "--pfsc-input", "image.dat", "--out")
    run(*import_args, "copy.pkg")
    assert check_package(root / "copy.pkg")[3] == param
    run("dumppfsc", "copy.pkg", "copy.dat")
    assert (root / "image.dat").read_bytes() == (root / "copy.dat").read_bytes()
    run(*import_args, "image.dat", fail=True)
    assert (root / "image.dat").read_bytes() == (root / "copy.dat").read_bytes()
    damaged = bytearray((root / "image.dat").read_bytes())
    damaged[12:16] = bytes(4)
    (root / "invalid.dat").write_bytes(damaged)
    assert "block size" in run(*build, "--pfsc-input", "invalid.dat", "--out", "invalid.pkg", fail=True)
    assert not (root / "invalid.pkg").exists()
    print("PASS build, repack, independent SHA, sizes, flags, PFSC import, input protection")
    for at, message in [(first, "checksum mismatch"), (pos + 328, "size mismatch")]:
        broken = bytearray((root / "base.pkg").read_bytes())
        broken[at] ^= 1
        (root / "bad.pkg").write_bytes(broken)
        assert message in run("validate", "bad.pkg", "--playgo", fail=True)
    for at, value in [(10, 2), (0xf8, 320), (0xd8, 1024), (320, 1)]:
        invalid = original.copy()
        struct.pack_into("<H", invalid, at, value)
        dat.write_bytes(invalid)
        assert "PlayGo" in run(*import_args, "invalid.pkg", fail=True)
        assert not (root / "invalid.pkg").exists()
    assert dat.read_bytes() == invalid
    assert not list(root.glob("*.tmp"))
    print("PASS stale table, bad checksum, bad size, unsupported maps and cleanup")
    if "--large" in sys.argv:
        # Keep valid D32 metadata and put the only differing byte beyond 2 GiB.
        for i in range(2):
            with (root / f"{i}.pfs").open("wb") as stream:
                stream.write((root / "base.pfs").read_bytes())
                stream.seek(2**31 + 17)
                stream.write(bytes([i]))
                stream.truncate(2**31 + BLOCK)
        assert "offset 0x80000011" in run("pfscompare", "0.pfs", "1.pfs")
        print("PASS 64-bit pfscompare offset")
