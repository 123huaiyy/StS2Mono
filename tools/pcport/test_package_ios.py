import hashlib
import io
import plistlib
import shutil
import struct
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path

from package_ios import (
    APP,
    BUNDLED_DOTNET_DIR,
    DYLIB_INSTALL_NAME,
    LC_LOAD_DYLIB,
    LC_SEGMENT_64,
    MH_MAGIC_64,
    MONO_PUBLISH_MANIFEST,
    PACK_ENTRY,
    PACK_HEADER,
    clone_zip_info,
    inject_load_dylib,
    list_load_dylibs,
    pack_all_in_one,
    pack_app,
    read_pack_index,
    write_pack,
)


def make_test_pack(extra_payload=b""):
    project = b"ECFG" + struct.pack("<I", 0)
    entries_data = [("project.binary", project)]
    if extra_payload:
        entries_data.append(("extra.bin", extra_payload))
    file_base = 112
    body = bytearray()
    index_entries = []
    for name, payload in entries_data:
        body += bytes(-len(body) % 16)
        offset = len(body)
        body += payload
        index_entries.append((name, offset, len(payload), hashlib.md5(payload).digest(), 0))
    index_offset = file_base + len(body)
    header = PACK_HEADER.pack(b"GDPC", 3, 4, 5, 1, 2, file_base, index_offset)
    directory = bytearray(struct.pack("<I", len(index_entries)))
    for name, offset, size, digest, flags in index_entries:
        label = name.encode("utf-8")
        label += bytes(-len(label) % 4)
        directory += struct.pack("<I", len(label)) + label + PACK_ENTRY.pack(offset, size, digest, flags)
    return header.ljust(file_base, b"\0") + bytes(body) + bytes(directory)


def audit_zip_local_headers(zip_path):
    """Return a list of local-vs-central ZIP/ZIP64 header inconsistencies."""
    problems = []
    with open(zip_path, "rb") as raw, zipfile.ZipFile(zip_path) as zf:
        for info in zf.infolist():
            raw.seek(info.header_offset)
            lh = raw.read(30)
            sig, _ver, flags, _comp, _mt, _md, crc, csz, usz, fnlen, exlen = struct.unpack("<4sHHHHHIIIHH", lh)
            if sig != b"PK\x03\x04":
                problems.append(f"{info.filename}: bad local header signature {sig!r}")
                continue
            raw.read(fnlen)
            ex = raw.read(exlen)
            lh_usz, lh_csz = usz, csz
            pos = 0
            z64_blocks = 0
            while pos + 4 <= len(ex):
                eid, esz = struct.unpack_from("<HH", ex, pos)
                edata = ex[pos + 4:pos + 4 + esz]
                if eid == 1:
                    z64_blocks += 1
                    if esz == 16:
                        lh_usz, lh_csz = struct.unpack_from("<QQ", edata, 0)
                    else:
                        problems.append(f"{info.filename}: invalid local ZIP64 extra size {esz}")
                pos += 4 + esz
            if z64_blocks > 1:
                problems.append(f"{info.filename}: duplicate local ZIP64 extra blocks ({z64_blocks})")
            if lh_usz != info.file_size:
                problems.append(f"{info.filename}: local usz={lh_usz} != cd usz={info.file_size}")
            if lh_csz != info.compress_size:
                problems.append(f"{info.filename}: local csz={lh_csz} != cd csz={info.compress_size}")
            if not (flags & 0x08) and crc != info.CRC:
                problems.append(f"{info.filename}: local crc={crc:#x} != cd crc={info.CRC:#x}")
    return problems


class PackageIosTest(unittest.TestCase):
    def test_windows_pack_gets_empty_ios_mono_manifest(self):
        source = io.BytesIO(make_test_pack())
        packaged = io.BytesIO()

        write_pack(source, packaged, b'{"version":"v0.113.1"}')

        packaged.seek(0)
        _, file_base, index_offset, entries = read_pack_index(packaged)
        offset, size, digest, flags = entries[MONO_PUBLISH_MANIFEST]
        self.assertLessEqual(file_base + offset, index_offset)
        self.assertEqual((size, digest, flags), (0, hashlib.md5(b"").digest(), 0))
        self.assertIn("project.binary", entries)
        self.assertIn("release_info.json", entries)

    def test_clone_zip_info_strips_stale_zip64_extra_and_sets_unix_system(self):
        src = zipfile.ZipInfo(APP + "sts2", (2026, 3, 16, 12, 0, 0))
        src.compress_type = zipfile.ZIP_STORED
        src.create_system = 0
        src.external_attr = 0x81ED0000
        src.extra = struct.pack("<HHQQ", 1, 16, 2149487252, 2149487252)
        src.extract_version = 45
        src.create_version = 45
        src.file_size = 2149487252
        src.compress_size = 2149487252

        cloned = clone_zip_info(src)
        self.assertEqual(cloned.extra, b"")
        self.assertEqual(cloned.create_system, 3)
        self.assertEqual(cloned.external_attr, 0x81ED0000)
        self.assertEqual(cloned.extract_version, 20)
        self.assertEqual(cloned.file_size, 0)

    def test_repackaging_zip64_legacy_ipa_has_consistent_headers_and_extracts_cleanly(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            legacy_ipa = root / "legacy.ipa"
            game_dir = root / "game"
            game_dir.mkdir()
            out_ipa = root / "out.ipa"

            legacy_plist = plistlib.dumps({
                "CFBundleIdentifier": "cv.o.sts2.v0113",
                "CFBundleDisplayName": "杀戮尖塔2 0.113.1",
                "CFBundleExecutable": "sts2",
                "CFBundleName": "sts2",
                "CFBundleVersion": "0.113.1",
                "CFBundleShortVersionString": "0.113.1",
            })
            legacy_pck = make_test_pack(b"A" * 64)
            new_pck = make_test_pack(b"B" * 4096)
            (game_dir / "SlayTheSpire2.pck").write_bytes(new_pck)
            new_release_info = b'{"version":"v0.114.0"}'

            # Build a legacy IPA where sts2.pck uses ZIP64 and Info.plist carries a
            # stale CD-only ZIP64 relative-header-offset extra block (like >2 GiB v0.113.1).
            with zipfile.ZipFile(legacy_ipa, "w") as zf:
                for dir_name in ("Payload/", APP):
                    d = zipfile.ZipInfo(dir_name)
                    d.external_attr = 0x41ED0010
                    zf.writestr(d, b"")
                exe = zipfile.ZipInfo(APP + "sts2")
                exe.compress_type = zipfile.ZIP_STORED
                exe.external_attr = 0x81ED0000
                zf.writestr(exe, b"\xcf\xfa\xed\xfe" + b"\x00" * 60)
                pck = zipfile.ZipInfo(APP + "sts2.pck")
                pck.compress_type = zipfile.ZIP_STORED
                pck.external_attr = 0x81A40000
                with zf.open(pck, "w", force_zip64=True) as dst:
                    dst.write(legacy_pck)
                plist_zi = zipfile.ZipInfo(APP + "Info.plist")
                plist_zi.compress_type = zipfile.ZIP_DEFLATED
                plist_zi.external_attr = 0x81A40000
                zf.writestr(plist_zi, legacy_plist)
                rel_zi = zipfile.ZipInfo(APP + "release_info.json")
                rel_zi.compress_type = zipfile.ZIP_DEFLATED
                rel_zi.external_attr = 0x81A40000
                zf.writestr(rel_zi, b'{"version":"v0.113.1"}')

            pack_app(legacy_ipa, game_dir, out_ipa, new_release_info)

            self.assertEqual(audit_zip_local_headers(out_ipa), [])
            with zipfile.ZipFile(out_ipa) as zf:
                self.assertIsNone(zf.testzip())
                names = zf.namelist()
                self.assertEqual(names[-1], APP + "sts2.pck")
                self.assertLess(names.index(APP + "Info.plist"), names.index(APP + "sts2.pck"))
                parsed = plistlib.loads(zf.read(APP + "Info.plist"))
                self.assertEqual(parsed["CFBundleIdentifier"], "cv.o.sts2.v0114")
                self.assertEqual(parsed["CFBundleExecutable"], "sts2")
                exe_info = zf.getinfo(APP + "sts2")
                self.assertEqual(exe_info.create_system, 3)
                self.assertEqual(exe_info.external_attr >> 16, 0o100755)

            tar_bin = shutil.which("tar")
            if tar_bin:
                extract_dir = root / "extracted"
                extract_dir.mkdir()
                proc = subprocess.run(
                    [tar_bin, "-xf", str(out_ipa), "-C", str(extract_dir)],
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(proc.returncode, 0, msg=proc.stderr)
                self.assertEqual(proc.stderr.strip(), "")
                extracted_plist = plistlib.loads((extract_dir / APP / "Info.plist").read_bytes())
                self.assertEqual(extracted_plist["CFBundleIdentifier"], "cv.o.sts2.v0114")

    def test_write_pack_astc_replacement_and_project_binary_tuning(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            project = b"ECFG" + struct.pack("<I", 0)
            bc_name = ".godot/imported/hero.png-0123456789abcdef.bptc.ctex"
            s3tc_name = ".godot/imported/bg.png-fedcba9876543210.s3tc.ctex"
            imp1 = (
                '[remap]\n\nimporter="texture"\ntype="CompressedTexture2D"\n'
                f'path.bptc="res://{bc_name}"\n'
            ).encode("utf-8")
            imp2 = (
                '[remap]\n\nimporter="texture"\ntype="CompressedTexture2D"\n'
                f'path.s3tc="res://{s3tc_name}"\n'
            ).encode("utf-8")

            entries_data = [
                ("project.binary", project),
                (bc_name, b"OLD_BPTC_PAYLOAD" * 8),
                (s3tc_name, b"OLD_S3TC_PAYLOAD" * 8),
                ("images/hero.png.import", imp1),
                ("images/bg.png.import", imp2),
                ("keep.bin", b"UNCHANGED_BYTES"),
            ]
            file_base = 112
            body = bytearray()
            index_entries = []
            for name, payload in entries_data:
                body += bytes(-len(body) % 16)
                offset = len(body)
                body += payload
                index_entries.append((name, offset, len(payload), hashlib.md5(payload).digest(), 0))
            index_offset = file_base + len(body)
            header = PACK_HEADER.pack(b"GDPC", 3, 4, 5, 1, 2, file_base, index_offset)
            directory = bytearray(struct.pack("<I", len(index_entries)))
            for name, offset, size, digest, flags in index_entries:
                label = name.encode("utf-8")
                label += bytes(-len(label) % 4)
                directory += struct.pack("<I", len(label)) + label + PACK_ENTRY.pack(offset, size, digest, flags)
            src_pack = io.BytesIO(header.ljust(file_base, b"\0") + bytes(body) + bytes(directory))

            astc1 = root / "hero.astc.ctex"
            astc2 = root / "bg.astc.ctex"
            astc1.write_bytes(b"GST2_ASTC_HERO_DATA")
            astc2.write_bytes(b"GST2_ASTC_BG_DATA")

            out_pack = io.BytesIO()
            write_pack(
                src_pack,
                out_pack,
                b'{"version":"v0.114.0"}',
                astc_map={bc_name: astc1, s3tc_name: astc2},
            )

            out_pack.seek(0)
            _, out_base, _, out_entries = read_pack_index(out_pack)
            self.assertNotIn(bc_name, out_entries)
            self.assertNotIn(s3tc_name, out_entries)
            self.assertIn(".godot/imported/hero.png-0123456789abcdef.astc.ctex", out_entries)
            self.assertIn(".godot/imported/bg.png-fedcba9876543210.astc.ctex", out_entries)
            self.assertIn(MONO_PUBLISH_MANIFEST, out_entries)

            off, sz, digest, _ = out_entries["images/hero.png.import"]
            out_pack.seek(out_base + off)
            rewritten_imp1 = out_pack.read(sz)
            self.assertEqual(hashlib.md5(rewritten_imp1).digest(), digest)
            self.assertIn(b'path.astc="res://.godot/imported/hero.png-0123456789abcdef.astc.ctex"', rewritten_imp1)
            self.assertNotIn(b"path.bptc=", rewritten_imp1)

            off, sz, digest, _ = out_entries[".godot/imported/hero.png-0123456789abcdef.astc.ctex"]
            out_pack.seek(out_base + off)
            self.assertEqual(out_pack.read(sz), b"GST2_ASTC_HERO_DATA")

            off, sz, digest, _ = out_entries["keep.bin"]
            out_pack.seek(out_base + off)
            self.assertEqual(out_pack.read(sz), b"UNCHANGED_BYTES")

            off, sz, _, _ = out_entries["project.binary"]
            out_pack.seek(out_base + off)
            proj = out_pack.read(sz)
            self.assertIn(b"debug/settings/gdscript/always_track_call_stacks", proj)
            self.assertIn(b"application/run/flush_stdout_on_print", proj)

    def test_inject_load_dylib_and_pack_all_in_one(self):
        # Build a minimal valid 64-bit Mach-O with one __TEXT segment (1 section at offset 4096)
        # and one existing LC_LOAD_DYLIB.
        existing_name = b"@rpath/sts2.framework/sts2\x00"
        existing_size = (24 + len(existing_name) + 7) & ~7
        existing_cmd = struct.pack("<6I", LC_LOAD_DYLIB, existing_size, 24, 2, 0x00010000, 0x00010000) + existing_name
        existing_cmd = existing_cmd.ljust(existing_size, b"\x00")

        seg_size = 72 + 80
        seg_cmd = bytearray(seg_size)
        struct.pack_into("<2I", seg_cmd, 0, LC_SEGMENT_64, seg_size)
        seg_cmd[8:14] = b"__TEXT"
        struct.pack_into("<I", seg_cmd, 64, 1)  # nsects = 1
        struct.pack_into("<I", seg_cmd, 72 + 48, 4096)  # section offset = 4096

        sizeofcmds = len(seg_cmd) + len(existing_cmd)
        macho = bytearray(8192)
        struct.pack_into("<8I", macho, 0, MH_MAGIC_64, 0x0100000C, 0, 2, 2, sizeofcmds, 0, 0)
        macho[32:32 + len(seg_cmd)] = seg_cmd
        macho[32 + len(seg_cmd):32 + sizeofcmds] = existing_cmd
        macho[4096:4100] = b"CODE"

        injected = inject_load_dylib(bytes(macho), DYLIB_INSTALL_NAME)
        self.assertEqual(
            list_load_dylibs(injected),
            ["@rpath/sts2.framework/sts2", DYLIB_INSTALL_NAME],
        )
        # Idempotent if called a second time
        self.assertEqual(inject_load_dylib(injected, DYLIB_INSTALL_NAME), injected)
        # Code bytes untouched
        self.assertEqual(injected[4096:4100], b"CODE")

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_ipa = root / "base.ipa"
            dylib_file = root / "StS2Mono.dylib"
            dotnet_zip = root / "dotnet.zip"
            out_ipa = root / "all_in_one.ipa"

            dylib_file.write_bytes(b"FAKE_DYLIB_PAYLOAD")
            with zipfile.ZipFile(dotnet_zip, "w", zipfile.ZIP_DEFLATED) as dz:
                dz.writestr("dotnet/sts2.dll", b"STS2_DLL")
                dz.writestr("dotnet/System.Private.CoreLib.dll", b"CORELIB")
                dz.writestr("dotnet/GodotSharp.dll", b"GODOTSHARP")
                dz.writestr("dotnet/ignore.pdb", b"PDB_SKIP")

            with zipfile.ZipFile(base_ipa, "w") as bz:
                for d in ("Payload/", APP):
                    zi = zipfile.ZipInfo(d)
                    zi.external_attr = 0x41ED0010
                    bz.writestr(zi, b"")
                exe_zi = zipfile.ZipInfo(APP + "sts2")
                exe_zi.external_attr = 0x81ED0000
                bz.writestr(exe_zi, bytes(macho))
                pck_zi = zipfile.ZipInfo(APP + "sts2.pck")
                pck_zi.external_attr = 0x81A40000
                bz.writestr(pck_zi, make_test_pack(b"PCKDATA"))

            fp = pack_all_in_one(base_ipa, dylib_file, dotnet_zip, out_ipa)
            self.assertTrue(fp.startswith("v0.114.0-"))
            self.assertEqual(audit_zip_local_headers(out_ipa), [])

            with zipfile.ZipFile(out_ipa) as zf:
                self.assertIsNone(zf.testzip())
                names = zf.namelist()
                self.assertEqual(names[-1], APP + "sts2.pck")
                self.assertIn(APP + "Frameworks/StS2Mono.dylib", names)
                self.assertIn(APP + BUNDLED_DOTNET_DIR + "/sts2.dll", names)
                self.assertIn(APP + BUNDLED_DOTNET_DIR + "/.bundle_fingerprint", names)
                self.assertNotIn(APP + BUNDLED_DOTNET_DIR + "/ignore.pdb", names)
                self.assertLess(names.index(APP + "Frameworks/StS2Mono.dylib"), names.index(APP + "sts2.pck"))
                self.assertLess(names.index(APP + BUNDLED_DOTNET_DIR + "/sts2.dll"), names.index(APP + "sts2.pck"))
                self.assertIn(DYLIB_INSTALL_NAME, list_load_dylibs(zf.read(APP + "sts2")))
                self.assertEqual(zf.getinfo(APP + "Frameworks/StS2Mono.dylib").external_attr >> 16, 0o100755)


if __name__ == "__main__":
    unittest.main()
