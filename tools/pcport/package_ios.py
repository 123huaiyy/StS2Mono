"""Package a local Windows game export with the existing Godot iOS host."""

import argparse
import hashlib
import json
import plistlib
import shutil
import struct
import tempfile
import zipfile
from pathlib import Path


APP = "Payload/sts2.app/"
PACK_HEADER = struct.Struct("<4s5I2Q")
PACK_ENTRY = struct.Struct("<QQ16sI")
VERSION = "0.114.0"
BUNDLE_ID = "cv.o.sts2.v0114"
ALLOWED_LEGACY_IDS = {"cv.o.sts2.v0111", "cv.o.sts2.v0113", "cv.o.sts2.v0114"}
MONO_PUBLISH_MANIFEST = ".godot/mono/publish/arm64/.dotnet-publish-manifest"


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
    # Retain the previous port's mobile window and logging settings (iPhone + iPad landscape).
    settings.update({
        "debug/file_logging/enable_file_logging": struct.pack("<II", 1, 1),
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


def write_pack(source, destination, release_info):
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
    added = bytearray()
    for name, data in replacements.items():
        added += bytes(-(index_offset + len(added) - file_base) % 16)
        entries[name] = index_offset + len(added) - file_base, len(data), hashlib.md5(data).digest(), 0
        added += data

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


def clone_zip_info(entry):
    """Build a clean ZipInfo without stale ZIP64 extra fields or offsets."""
    cloned = zipfile.ZipInfo(filename=entry.filename, date_time=entry.date_time)
    cloned.compress_type = entry.compress_type
    cloned.comment = entry.comment
    cloned.create_system = 3 if (entry.external_attr >> 16) else entry.create_system
    cloned.internal_attr = entry.internal_attr
    cloned.external_attr = entry.external_attr
    return cloned


def pack_app(source_ipa, game, out, release_info, version=VERSION, bundle_id=BUNDLE_ID):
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
                    write_pack(src, dst, release_info)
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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("legacy-ipa", "legacy-dotnet", "mono", "game", "game-assembly", "game-fixes", "out"):
        parser.add_argument("--" + arg, type=Path, required=True)
    parser.add_argument("--extra-dll", type=Path, action="append", default=[])
    args = parser.parse_args()
    release_info = (args.game / "release_info.json").read_bytes()
    if json.loads(release_info)["version"] != "v" + VERSION:
        parser.error("game directory does not contain v" + VERSION)
    args.out.mkdir(parents=True, exist_ok=True)
    dotnet = f"StS2-{VERSION}-dotnet.zip"
    ipa = f"StS2-{VERSION}-iOS.ipa"
    bridge = "StS2Mono.dylib"
    for name in (dotnet, ipa, bridge):
        if (args.out / name).exists():
            parser.error(f"output already exists: {args.out / name}")
    with tempfile.TemporaryDirectory(prefix="sts2-build-", dir=args.out) as stage:
        folder = Path(stage)
        pack_dotnet(args.legacy_dotnet, args.mono, args.game_assembly, args.game_fixes, folder / dotnet, args.extra_dll)
        pack_app(args.legacy_ipa, args.game, folder / ipa, release_info)
        shutil.copy2(args.mono / bridge, folder / bridge)
        for name in (dotnet, bridge, ipa):
            (folder / name).rename(args.out / name)


if __name__ == "__main__":
    main()
