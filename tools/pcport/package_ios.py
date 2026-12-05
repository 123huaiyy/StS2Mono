"""Package a local Windows game export with the existing Godot iOS host."""

import argparse
import hashlib
import json
import os
import plistlib
import re
import shutil
import struct
import tempfile
import zipfile
from pathlib import Path


APP = "Payload/sts2.app/"
PACK_HEADER = struct.Struct("<4s5I2Q")
PACK_ENTRY = struct.Struct("<QQ16sI")
IMPORT_BC_PATH_RE = re.compile(rb'^(path\.(?:bptc|s3tc)="res://)([^"\r\n]+?)(\.(?:bptc|s3tc)\.ctex)(")', re.M)
VERSION = "0.114.0"
BUNDLE_ID = "cv.o.sts2.v0114"
ALLOWED_LEGACY_IDS = {"cv.o.sts2.v0111", "cv.o.sts2.v0113", "cv.o.sts2.v0114"}
MONO_PUBLISH_MANIFEST = ".godot/mono/publish/arm64/.dotnet-publish-manifest"
DYLIB_INSTALL_NAME = "@rpath/StS2Mono.dylib"
BUNDLED_DOTNET_DIR = "StS2MonoDotnet"
MH_MAGIC_64 = 0xFEEDFACF
LC_LOAD_DYLIB = 0x0C
LC_SEGMENT_64 = 0x19
LC_CODE_SIGNATURE = 0x1D
LC_LOAD_WEAK_DYLIB = 0x80000018
LC_REEXPORT_DYLIB = 0x8000001F


def uint(data, offset):
    return struct.unpack_from("<I", data, offset)[0]


def update_project(data):
    if not data.startswith(b"ECFG"):
        raise ValueError("unexpected project.binary signature")
    settings = {}
    pos = 8
    for _ in range(uint(data, 4)):
        key_size = uint(data, pos)
        pos += 4
        key = data[pos:pos + key_size].decode("utf-8")
        pos += key_size
        value_size = uint(data, pos)
        pos += 4
        settings[key] = data[pos:pos + value_size]
        pos += value_size
    if pos != len(data):
        raise ValueError("unexpected project.binary length")
    # Retain the previous port's mobile window and logging settings (iPhone + iPad landscape),
    # and disable release-unnecessary GDScript stack tracking & synchronous stdout flushes.
    settings.update({
        "debug/file_logging/enable_file_logging": struct.pack("<II", 1, 1),
        "debug/settings/gdscript/always_track_call_stacks": struct.pack("<II", 1, 0),
        "application/run/flush_stdout_on_print": struct.pack("<II", 1, 0),
        "display/window/handheld/orientation": struct.pack("<II", 2, 6),
        "display/window/ios/hide_home_indicator": struct.pack("<II", 1, 0),
        "ios/launch_screen_image_mode": struct.pack("<II", 4, 6) + b"center\0\0",
    })
    packed = bytearray(b"ECFG" + struct.pack("<I", len(settings)))
    for key, value in settings.items():
        name = key.encode("utf-8")
        packed += struct.pack("<I", len(name)) + name + struct.pack("<I", len(value)) + value
    return packed


def read_pack_index(source):
    header = source.read(PACK_HEADER.size)
    magic, format_version, major, minor, patch, flags, file_base, index_offset = PACK_HEADER.unpack(header)
    if (magic, format_version, major, minor, patch, flags) != (b"GDPC", 3, 4, 5, 1, 2):
        raise ValueError("expected an unencrypted Godot 4.5.1 v3 pack")
    source.seek(index_offset)
    directory = source.read()
    entries = {}
    pos = 4
    for _ in range(uint(directory, 0)):
        length = uint(directory, pos)
        pos += 4
        name = directory[pos:pos + length].rstrip(b"\0").decode("utf-8")
        pos += length
        offset, size, digest, entry_flags = PACK_ENTRY.unpack_from(directory, pos)
        if file_base + offset + size > index_offset or name in entries:
            raise ValueError(f"invalid resource entry: {name}")
        entries[name] = offset, size, digest, entry_flags
        pos += PACK_ENTRY.size
    if pos != len(directory):
        raise ValueError("unexpected resource directory length")
    return header, file_base, index_offset, entries


def astc_entry_name(name):
    if name.endswith(".bptc.ctex"):
        return name[:-len(".bptc.ctex")] + ".astc.ctex"
    if name.endswith(".s3tc.ctex"):
        return name[:-len(".s3tc.ctex")] + ".astc.ctex"
    raise ValueError(f"expected .bptc.ctex or .s3tc.ctex entry name: {name}")


def rewrite_import_for_astc(raw, astc_targets):
    matched = []

    def repl(m):
        orig = (m.group(2) + m.group(3)).decode("utf-8")
        if orig not in astc_targets:
            return m.group(0)
        matched.append(orig)
        return b'path.astc="res://' + m.group(2) + b'.astc.ctex"'

    updated = IMPORT_BC_PATH_RE.sub(repl, raw)
    return updated, matched


def file_md5_and_size(path):
    h = hashlib.md5()
    total = 0
    with path.open("rb") as f:
        while chunk := f.read(4 * 1024 * 1024):
            h.update(chunk)
            total += len(chunk)
    return h.digest(), total


def write_pack(source, destination, release_info, astc_map=None):
    header, file_base, index_offset, entries = read_pack_index(source)
    project = entries["project.binary"]
    if project[3] != 0:
        raise ValueError("project.binary uses unsupported flags")
    source.seek(file_base + project[0])
    data = source.read(project[1])
    if hashlib.md5(data).digest() != project[2]:
        raise ValueError("project.binary digest does not match its directory entry")
    replacements = {
        "project.binary": update_project(data),
        "release_info.json": release_info,
        # Match the empty cache manifest created by StS2Mono. The Godot iOS
        # host only probes for Mono after it accepts this packed manifest.
        MONO_PUBLISH_MANIFEST: b"",
    }

    if not astc_map:
        added = bytearray()
        for name, payload in replacements.items():
            added += bytes(-(index_offset + len(added) - file_base) % 16)
            entries[name] = index_offset + len(added) - file_base, len(payload), hashlib.md5(payload).digest(), 0
            added += payload

        destination.write(header[:32] + struct.pack("<Q", index_offset + len(added)))
        source.seek(PACK_HEADER.size)
        left = index_offset - PACK_HEADER.size
        while left:
            chunk = source.read(min(left, 8 * 1024 * 1024))
            if not chunk:
                raise ValueError("incomplete resource pack")
            destination.write(chunk)
            left -= len(chunk)
        destination.write(added)
        destination.write(struct.pack("<I", len(entries)))
        for name, entry in entries.items():
            label = name.encode("utf-8")
            label += bytes(-len(label) % 4)
            destination.write(struct.pack("<I", len(label)) + label + PACK_ENTRY.pack(*entry))
        return

    # Compact streaming repack: replace desktop BC textures with iOS-native ASTC 4x4
    # and remap their .import pointers to path.astc without leaving ~1 GB of dead bytes.
    astc_targets = set(astc_map.keys())
    rewritten_targets = set()
    plan = []  # list of (out_name, kind, ref, size, digest, flags)

    for name, (off, sz, digest, eflags) in entries.items():
        if name in replacements:
            continue
        if name in astc_map:
            astc_path = Path(astc_map[name])
            astc_md5, astc_sz = file_md5_and_size(astc_path)
            plan.append((astc_entry_name(name), "file", astc_path, astc_sz, astc_md5, 0))
            continue
        if name.endswith(".import"):
            source.seek(file_base + off)
            raw_imp = source.read(sz)
            new_imp, matched = rewrite_import_for_astc(raw_imp, astc_targets)
            if matched:
                rewritten_targets.update(matched)
                plan.append((name, "bytes", new_imp, len(new_imp), hashlib.md5(new_imp).digest(), 0))
                continue
        plan.append((name, "source", file_base + off, sz, digest, eflags))

    if rewritten_targets != astc_targets:
        missing = len(astc_targets - rewritten_targets)
        extra = len(rewritten_targets - astc_targets)
        raise ValueError(f"ASTC .import remap mismatch: missing={missing}, extra={extra}")

    for name, payload in replacements.items():
        plan.append((name, "bytes", payload, len(payload), hashlib.md5(payload).digest(), 0))

    # Assign 16-byte-aligned offsets relative to file_base so header index_offset is known upfront.
    out_entries = []
    rel_pos = 0
    for out_name, kind, ref, sz, digest, eflags in plan:
        pad = (-rel_pos) % 16
        rel_pos += pad
        out_entries.append((out_name, kind, ref, pad, rel_pos, sz, digest, eflags))
        rel_pos += sz

    new_index_offset = file_base + rel_pos
    destination.write(header[:32] + struct.pack("<Q", new_index_offset))
    if file_base > PACK_HEADER.size:
        destination.write(bytes(file_base - PACK_HEADER.size))

    for out_name, kind, ref, pad, _off, sz, _digest, _eflags in out_entries:
        if pad:
            destination.write(bytes(pad))
        if kind == "bytes":
            destination.write(ref)
        elif kind == "file":
            with ref.open("rb") as af:
                shutil.copyfileobj(af, destination, 4 * 1024 * 1024)
        elif kind == "source":
            source.seek(ref)
            left = sz
            while left:
                chunk = source.read(min(left, 8 * 1024 * 1024))
                if not chunk:
                    raise ValueError(f"incomplete resource entry: {out_name}")
                destination.write(chunk)
                left -= len(chunk)
        else:
            raise ValueError(f"unknown plan kind: {kind}")

    destination.write(struct.pack("<I", len(out_entries)))
    for out_name, _kind, _ref, _pad, off, sz, digest, eflags in out_entries:
        label = out_name.encode("utf-8")
        label += bytes(-len(label) % 4)
        destination.write(struct.pack("<I", len(label)) + label + PACK_ENTRY.pack(off, sz, digest, eflags))


def clone_zip_info(entry):
    """Build a clean ZipInfo without stale ZIP64 extra fields or offsets."""
    cloned = zipfile.ZipInfo(filename=entry.filename, date_time=entry.date_time)
    cloned.compress_type = entry.compress_type
    cloned.comment = entry.comment
    cloned.create_system = 3 if (entry.external_attr >> 16) else entry.create_system
    cloned.internal_attr = entry.internal_attr
    cloned.external_attr = entry.external_attr
    return cloned


def pack_app(source_ipa, game, out, release_info, version=VERSION, bundle_id=BUNDLE_ID, astc_map=None):
    with zipfile.ZipFile(source_ipa) as previous, zipfile.ZipFile(out, "x") as result:
        info = plistlib.loads(previous.read(APP + "Info.plist"))
        if info.get("CFBundleIdentifier") not in ALLOWED_LEGACY_IDS:
            raise ValueError(f"unexpected app host bundle id: {info.get('CFBundleIdentifier')}")
        # Preserve iPhone + iPad device family, orientations, icons, and file sharing.
        info.update({
            "CFBundleIdentifier": bundle_id,
            "CFBundleDisplayName": "杀戮尖塔2 " + version,
            "CFBundleVersion": version,
            "CFBundleShortVersionString": version,
            "UIDeviceFamily": [1, 2],
            "UIFileSharingEnabled": True,
            "LSSupportsOpeningDocumentsInPlace": True,
            "UISupportedInterfaceOrientations": [
                "UIInterfaceOrientationLandscapeLeft",
                "UIInterfaceOrientationLandscapeRight",
            ],
            "UISupportedInterfaceOrientations~ipad": [
                "UIInterfaceOrientationLandscapeLeft",
                "UIInterfaceOrientationLandscapeRight",
            ],
        })
        entries = previous.infolist()
        pck_name = APP + "sts2.pck"
        pck_entries = [entry for entry in entries if entry.filename == pck_name]
        if len(pck_entries) != 1:
            raise ValueError(f"expected exactly one {pck_name} entry, found {len(pck_entries)}")
        # Write all small metadata/executable/framework entries before the >2 GiB sts2.pck
        # so Info.plist and Mach-O binaries stay at standard ZIP 2.0 offsets (<2 GiB).
        ordered_entries = [entry for entry in entries if entry.filename != pck_name] + pck_entries
        for entry in ordered_entries:
            name = entry.filename
            dst_info = clone_zip_info(entry)
            if name == pck_name:
                with (game / "SlayTheSpire2.pck").open("rb") as src, result.open(dst_info, "w", force_zip64=True) as dst:
                    write_pack(src, dst, release_info, astc_map=astc_map)
            elif name == APP + "release_info.json":
                result.writestr(dst_info, release_info)
            elif name == APP + "Info.plist":
                result.writestr(dst_info, plistlib.dumps(info, sort_keys=False))
            else:
                with previous.open(entry) as src, result.open(dst_info, "w") as dst:
                    shutil.copyfileobj(src, dst, 1024 * 1024)


def pack_dotnet(previous_dotnet, mono, game_assembly, game_fixes, out, extra_assemblies=None):
    replacements = {}
    mono_dotnet = mono / "dotnet"
    if mono_dotnet.is_dir():
        for item in sorted(mono_dotnet.iterdir()):
            if item.is_file() and not item.name.endswith(".pdb"):
                replacements["dotnet/" + item.name] = item
    replacements.update({
        "dotnet/sts2.dll": game_assembly,
        "dotnet/StS2Mono.GameFixes.dll": game_fixes,
        "dotnet/0Harmony.dll": mono / "dotnet/0Harmony.dll",
        "dotnet/StS2Mono.Harmony.dll": mono / "dotnet/StS2Mono.Harmony.dll",
    })
    if extra_assemblies:
        for dll in extra_assemblies:
            replacements["dotnet/" + dll.name] = dll
    with zipfile.ZipFile(previous_dotnet) as previous, zipfile.ZipFile(out, "x", zipfile.ZIP_DEFLATED) as result:
        previous.getinfo("dotnet/GodotSharp.dll")
        previous.getinfo("dotnet/System.Private.CoreLib.dll")
        for entry in previous.infolist():
            if entry.filename not in replacements and not entry.filename.endswith(".pdb"):
                result.writestr(clone_zip_info(entry), previous.read(entry))
        for name, path in replacements.items():
            result.write(path, name)


def inject_load_dylib(macho_bytes, install_name=DYLIB_INSTALL_NAME):
    """Append an LC_LOAD_DYLIB command into a 64-bit little-endian Mach-O header's zero padding."""
    if len(macho_bytes) < 32:
        raise ValueError("Mach-O binary too small")
    buf = bytearray(macho_bytes)
    magic, _cputype, _cpusubtype, _filetype, ncmds, sizeofcmds, _flags, _reserved = struct.unpack_from("<8I", buf, 0)
    if magic != MH_MAGIC_64:
        raise ValueError(f"unsupported Mach-O magic: {magic:#x} (expected 64-bit little-endian)")

    off = 32
    header_end = 32 + sizeofcmds
    if header_end > len(buf):
        raise ValueError("Mach-O load commands extend past EOF")

    min_sec_off = len(buf)
    for _ in range(ncmds):
        if off + 8 > header_end:
            raise ValueError("truncated Mach-O load command")
        cmd, cmdsize = struct.unpack_from("<2I", buf, off)
        if cmdsize < 8 or off + cmdsize > header_end:
            raise ValueError(f"invalid Mach-O load command size {cmdsize} at {off:#x}")
        if cmd == LC_SEGMENT_64:
            segname = bytes(buf[off + 8:off + 24]).rstrip(b"\0")
            nsects = struct.unpack_from("<I", buf, off + 64)[0]
            if segname == b"__TEXT":
                soff = off + 72
                for _ in range(nsects):
                    sec_off = struct.unpack_from("<I", buf, soff + 48)[0]
                    if 0 < sec_off < min_sec_off:
                        min_sec_off = sec_off
                    soff += 80
        elif cmd in (LC_LOAD_DYLIB, LC_LOAD_WEAK_DYLIB, LC_REEXPORT_DYLIB):
            str_off = struct.unpack_from("<I", buf, off + 8)[0]
            existing = bytes(buf[off + str_off:off + cmdsize]).split(b"\0", 1)[0].decode("utf-8", "replace")
            if existing == install_name:
                return bytes(buf)
        elif cmd == LC_CODE_SIGNATURE:
            raise ValueError("cannot inject LC_LOAD_DYLIB into a pre-signed Mach-O without stripping LC_CODE_SIGNATURE first")
        off += cmdsize

    name_bytes = install_name.encode("utf-8") + b"\x00"
    cmdsize = (24 + len(name_bytes) + 7) & ~7
    if header_end + cmdsize > min_sec_off:
        raise ValueError(
            f"insufficient Mach-O header padding: need {cmdsize} bytes, only {min_sec_off - header_end} available"
        )
    if any(buf[header_end:header_end + cmdsize]):
        raise ValueError("non-zero bytes found in Mach-O header padding area")

    dylib_cmd = struct.pack("<6I", LC_LOAD_DYLIB, cmdsize, 24, 2, 0x00010000, 0x00010000) + name_bytes
    dylib_cmd = dylib_cmd.ljust(cmdsize, b"\x00")
    buf[header_end:header_end + cmdsize] = dylib_cmd
    struct.pack_into("<2I", buf, 16, ncmds + 1, sizeofcmds + cmdsize)
    return bytes(buf)


def list_load_dylibs(macho_bytes):
    """Return all LC_LOAD_DYLIB / LC_LOAD_WEAK_DYLIB / LC_REEXPORT_DYLIB install names in a 64-bit Mach-O."""
    magic, _cputype, _cpusubtype, _filetype, ncmds, sizeofcmds, _flags, _reserved = struct.unpack_from("<8I", macho_bytes, 0)
    if magic != MH_MAGIC_64:
        raise ValueError(f"unsupported Mach-O magic: {magic:#x}")
    off = 32
    header_end = 32 + sizeofcmds
    names = []
    for _ in range(ncmds):
        cmd, cmdsize = struct.unpack_from("<2I", macho_bytes, off)
        if cmd in (LC_LOAD_DYLIB, LC_LOAD_WEAK_DYLIB, LC_REEXPORT_DYLIB):
            str_off = struct.unpack_from("<I", macho_bytes, off + 8)[0]
            names.append(macho_bytes[off + str_off:off + cmdsize].split(b"\0", 1)[0].decode("utf-8", "replace"))
        off += cmdsize
    return names


def make_unix_zip_info(filename, mode=0o100644, compress_type=zipfile.ZIP_DEFLATED, date_time=(2026, 4, 1, 0, 0, 0)):
    zi = zipfile.ZipInfo(filename=filename, date_time=date_time)
    zi.compress_type = compress_type
    zi.create_system = 3
    zi.external_attr = (mode & 0xFFFF) << 16
    return zi


def pack_all_in_one(base_ipa, dylib_path, dotnet_zip, out_ipa, version=VERSION):
    """Create a self-contained single-IPA build with StS2Mono.dylib injected and dotnet/ bundled inside the app."""
    dylib_bytes = Path(dylib_path).read_bytes()
    dotnet_files = {}
    with zipfile.ZipFile(dotnet_zip) as dz:
        for entry in dz.infolist():
            if entry.is_dir():
                continue
            rel = entry.filename
            if rel.startswith("dotnet/"):
                rel = rel[len("dotnet/"):]
            if not rel or "/" in rel or rel.endswith(".pdb"):
                continue
            dotnet_files[rel] = dz.read(entry)
    for required in ("sts2.dll", "System.Private.CoreLib.dll", "GodotSharp.dll"):
        if required not in dotnet_files:
            raise ValueError(f"dotnet zip missing required assembly: {required}")

    fp = hashlib.sha256()
    fp.update(version.encode("utf-8"))
    fp.update(hashlib.sha256(dylib_bytes).digest())
    for name in sorted(dotnet_files):
        fp.update(name.encode("utf-8") + b"\0")
        fp.update(hashlib.sha256(dotnet_files[name]).digest())
    fingerprint = f"v{version}-{fp.hexdigest()[:16]}\n".encode("utf-8")

    dylib_entry_name = APP + "Frameworks/StS2Mono.dylib"
    bundled_prefix = APP + BUNDLED_DOTNET_DIR + "/"
    exe_name = APP + "sts2"
    pck_name = APP + "sts2.pck"

    with zipfile.ZipFile(base_ipa) as src, zipfile.ZipFile(out_ipa, "x") as dst:
        entries = src.infolist()
        pck_entries = [e for e in entries if e.filename == pck_name]
        if len(pck_entries) != 1:
            raise ValueError(f"expected exactly one {pck_name} entry, found {len(pck_entries)}")
        non_pck = [
            e for e in entries
            if e.filename != pck_name
            and e.filename != dylib_entry_name
            and not e.filename.startswith(bundled_prefix)
        ]

        has_frameworks_dir = any(e.filename == APP + "Frameworks/" for e in non_pck)
        if not has_frameworks_dir:
            fw_dir = make_unix_zip_info(APP + "Frameworks/", mode=0o040755, compress_type=zipfile.ZIP_STORED)
            fw_dir.external_attr |= 0x10
            dst.writestr(fw_dir, b"")

        for entry in non_pck:
            zi = clone_zip_info(entry)
            if entry.filename == exe_name:
                patched_exe = inject_load_dylib(src.read(entry), DYLIB_INSTALL_NAME)
                dst.writestr(zi, patched_exe)
            else:
                with src.open(entry) as s, dst.open(zi, "w") as d:
                    shutil.copyfileobj(s, d, 1024 * 1024)

        # Write StS2Mono.dylib and bundled dotnet/ BEFORE >2 GiB sts2.pck so every Mach-O & DLL
        # stays at standard ZIP 2.0 offsets (<2 GiB) for all iOS signers & installers.
        dst.writestr(make_unix_zip_info(dylib_entry_name, mode=0o100755, compress_type=zipfile.ZIP_DEFLATED), dylib_bytes)

        dn_dir = make_unix_zip_info(bundled_prefix, mode=0o040755, compress_type=zipfile.ZIP_STORED)
        dn_dir.external_attr |= 0x10
        dst.writestr(dn_dir, b"")
        for name in sorted(dotnet_files):
            dst.writestr(
                make_unix_zip_info(bundled_prefix + name, mode=0o100644, compress_type=zipfile.ZIP_DEFLATED),
                dotnet_files[name],
            )
        dst.writestr(
            make_unix_zip_info(bundled_prefix + ".bundle_fingerprint", mode=0o100644, compress_type=zipfile.ZIP_DEFLATED),
            fingerprint,
        )

        pck_entry = pck_entries[0]
        pck_zi = clone_zip_info(pck_entry)
        with src.open(pck_entry) as s, dst.open(pck_zi, "w", force_zip64=True) as d:
            shutil.copyfileobj(s, d, 4 * 1024 * 1024)

    return fingerprint.decode("utf-8").strip()


def resolve_astc_map(pck_path, cache_dir, godot_bin=None, workers=None):
    import transcode_astc

    if godot_bin is not None:
        return transcode_astc.transcode_pck_bc_to_astc(
            pck_path,
            cache_dir,
            godot_bin,
            workers or min(16, max(1, os.cpu_count() or 4)),
        )
    items = transcode_astc.scan_bc_textures(pck_path)
    mapping = {}
    missing = []
    for item in items:
        dst = cache_dir / f"{item['md5']}.astc.ctex"
        if not transcode_astc.validate_astc_ctex(dst, item["meta"]):
            missing.append(item["name"])
        else:
            mapping[item["name"]] = dst
    if missing:
        raise RuntimeError(f"{len(missing)} ASTC textures missing/invalid in {cache_dir} (pass --godot to encode), e.g. {missing[:3]}")
    return mapping


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assemble-all-in-one", action="store_true",
                        help="Fast mode: combine an existing base IPA + StS2Mono.dylib + dotnet.zip into a single All-in-One IPA")
    parser.add_argument("--base-ipa", type=Path, default=None)
    parser.add_argument("--dylib", type=Path, default=None)
    parser.add_argument("--dotnet-zip", type=Path, default=None)
    parser.add_argument("--out-ipa", type=Path, default=None)
    parser.add_argument("--all-in-one", action="store_true",
                        help="Also emit StS2-<version>-iOS-AllInOne.ipa alongside the standalone three-piece release")
    for arg in ("legacy-ipa", "legacy-dotnet", "mono", "game", "game-assembly", "game-fixes", "out"):
        parser.add_argument("--" + arg, type=Path, required=False, default=None)
    parser.add_argument("--extra-dll", type=Path, action="append", default=[])
    parser.add_argument("--astc-cache", type=Path, default=None, help="Cache dir of iOS-native ASTC 4x4 .ctex files")
    parser.add_argument("--godot", type=Path, default=None, help="Godot 4.5.1 console binary for missing ASTC textures")
    parser.add_argument("--astc-workers", type=int, default=None)
    args = parser.parse_args()

    if args.assemble_all_in_one:
        for req in ("base_ipa", "dylib", "dotnet_zip", "out_ipa"):
            if getattr(args, req) is None:
                parser.error(f"--assemble-all-in-one requires --{req.replace('_', '-')}")
        if args.out_ipa.exists():
            parser.error(f"output already exists: {args.out_ipa}")
        args.out_ipa.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="sts2-aio-", dir=args.out_ipa.parent) as stage:
            staged = Path(stage) / args.out_ipa.name
            fp = pack_all_in_one(args.base_ipa, args.dylib, args.dotnet_zip, staged)
            staged.rename(args.out_ipa)
        print(f"Created All-in-One IPA: {args.out_ipa} (fingerprint={fp})")
        return

    for arg in ("legacy_ipa", "legacy_dotnet", "mono", "game", "game_assembly", "game_fixes", "out"):
        if getattr(args, arg) is None:
            parser.error(f"--{arg.replace('_', '-')} is required")
    release_info = (args.game / "release_info.json").read_bytes()
    if json.loads(release_info)["version"] != "v" + VERSION:
        parser.error("game directory does not contain v" + VERSION)
    args.out.mkdir(parents=True, exist_ok=True)
    dotnet = f"StS2-{VERSION}-dotnet.zip"
    ipa = f"StS2-{VERSION}-iOS.ipa"
    aio_ipa = f"StS2-{VERSION}-iOS-AllInOne.ipa"
    bridge = "StS2Mono.dylib"
    outputs = [dotnet, ipa, bridge] + ([aio_ipa] if args.all_in_one else [])
    for name in outputs:
        if (args.out / name).exists():
            parser.error(f"output already exists: {args.out / name}")
    astc_map = None
    if args.astc_cache is not None:
        astc_map = resolve_astc_map(args.game / "SlayTheSpire2.pck", args.astc_cache, args.godot, args.astc_workers)
    with tempfile.TemporaryDirectory(prefix="sts2-build-", dir=args.out) as stage:
        folder = Path(stage)
        pack_dotnet(args.legacy_dotnet, args.mono, args.game_assembly, args.game_fixes, folder / dotnet, args.extra_dll)
        pack_app(args.legacy_ipa, args.game, folder / ipa, release_info, astc_map=astc_map)
        shutil.copy2(args.mono / bridge, folder / bridge)
        if args.all_in_one:
            pack_all_in_one(folder / ipa, folder / bridge, folder / dotnet, folder / aio_ipa)
        for name in outputs:
            (folder / name).rename(args.out / name)


if __name__ == "__main__":
    main()
