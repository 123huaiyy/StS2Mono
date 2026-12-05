"""Offline-transcode desktop BC1/BC3/BC7 .ctex textures in SlayTheSpire2.pck to iOS-native ASTC 4x4."""

import argparse
import concurrent.futures
import hashlib
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from package_ios import read_pack_index

CTEX_HDR = struct.Struct("<4s9I2H2I")
assert CTEX_HDR.size == 52
BC_FORMATS = {17, 19, 22}  # FORMAT_DXT1, FORMAT_DXT5, FORMAT_BPTC_RGBA
FORMAT_ASTC_4X4 = 35
DATA_FORMAT_IMAGE = 0

WORKER_GDSCRIPT = r'''extends SceneTree

func _init():
	var args = OS.get_cmdline_user_args()
	if args.size() != 1:
		push_error("usage: worker.gd -- <manifest.tsv>")
		quit(2)
		return
	var manifest_path = args[0]
	var mf = FileAccess.open(manifest_path, FileAccess.READ)
	if mf == null:
		push_error("failed to open manifest: " + manifest_path)
		quit(2)
		return

	var done := 0
	while not mf.eof_reached():
		var line = mf.get_line().strip_edges()
		if line.is_empty():
			continue
		var parts = line.split("\t")
		if parts.size() != 2:
			push_error("bad manifest line: " + line)
			quit(3)
			return
		var src_path = parts[0]
		var dst_path = parts[1]

		var f = FileAccess.open(src_path, FileAccess.READ)
		if f == null:
			push_error("failed to open src: " + src_path)
			quit(4)
			return
		var magic = f.get_buffer(4)
		if magic != PackedByteArray([0x47, 0x53, 0x54, 0x32]):
			push_error("bad GST2 magic in " + src_path)
			quit(4)
			return
		var ver = f.get_32()
		var w = f.get_32()
		var h = f.get_32()
		var dflags = f.get_32()
		var miplim = f.get_32()
		var r0 = f.get_32()
		var r1 = f.get_32()
		var r2 = f.get_32()
		var dfmt = f.get_32()
		var w2 = f.get_16()
		var h2 = f.get_16()
		var mips = f.get_32()
		var imgfmt = f.get_32()
		var payload = f.get_buffer(f.get_length() - 52)
		f.close()

		if ver != 1 or dfmt != 0:
			push_error("unsupported ctex header in " + src_path)
			quit(5)
			return

		var img = Image.create_from_data(w2, h2, mips > 0, imgfmt, payload)
		if img == null or img.is_empty():
			push_error("create_from_data failed for " + src_path)
			quit(5)
			return
		var err = img.decompress()
		if err != OK:
			push_error("decompress failed (" + str(err) + ") for " + src_path)
			quit(6)
			return
		err = img.compress(Image.COMPRESS_ASTC, Image.COMPRESS_SOURCE_GENERIC, Image.ASTC_FORMAT_4x4)
		if err != OK:
			push_error("ASTC compress failed (" + str(err) + ") for " + src_path)
			quit(7)
			return
		if img.get_format() != Image.FORMAT_ASTC_4x4 or img.get_width() != w2 or img.get_height() != h2 or img.get_mipmap_count() != mips:
			push_error("ASTC output invariant mismatch for " + src_path + " fmt=" + str(img.get_format()) + " dim=" + str(img.get_width()) + "x" + str(img.get_height()) + " mips=" + str(img.get_mipmap_count()))
			quit(8)
			return

		var tmp_path = dst_path + ".tmp." + str(OS.get_process_id())
		var of = FileAccess.open(tmp_path, FileAccess.WRITE)
		if of == null:
			push_error("failed to write " + tmp_path)
			quit(9)
			return
		of.store_buffer(magic)
		of.store_32(ver)
		of.store_32(w)
		of.store_32(h)
		of.store_32(dflags)
		of.store_32(miplim)
		of.store_32(r0)
		of.store_32(r1)
		of.store_32(r2)
		of.store_32(0)
		of.store_16(img.get_width())
		of.store_16(img.get_height())
		of.store_32(img.get_mipmap_count())
		of.store_32(img.get_format())
		of.store_buffer(img.get_data())
		of.close()

		var ren_err = DirAccess.rename_absolute(tmp_path, dst_path)
		if ren_err != OK:
			push_error("rename failed (" + str(ren_err) + "): " + tmp_path + " -> " + dst_path)
			quit(10)
			return
		done += 1

	print("WORKER_DONE " + str(done))
	quit(0)
'''


def expected_astc4x4_payload_size(w2: int, h2: int, mips: int) -> int:
    total = 0
    for level in range(mips + 1):
        mw = max(1, w2 >> level)
        mh = max(1, h2 >> level)
        total += ((mw + 3) // 4) * ((mh + 3) // 4) * 16
    return total


def validate_astc_ctex(path: Path, expected_meta: tuple[int, int, int, int, int, int]) -> bool:
    """Verify an ASTC .ctex file matches (w, h, dflags, w2, h2, mips) and exact ASTC 4x4 byte size."""
    if not path.is_file():
        return False
    w, h, dflags, w2, h2, mips = expected_meta
    expected_size = CTEX_HDR.size + expected_astc4x4_payload_size(w2, h2, mips)
    if path.stat().st_size != expected_size:
        return False
    with path.open("rb") as f:
        hdr = f.read(CTEX_HDR.size)
    if len(hdr) != CTEX_HDR.size:
        return False
    magic, ver, aw, ah, adflags, miplim, r0, r1, r2, dfmt, aw2, ah2, amips, imgfmt = CTEX_HDR.unpack(hdr)
    return (
        magic == b"GST2"
        and ver == 1
        and (aw, ah, adflags, aw2, ah2, amips) == (w, h, dflags, w2, h2, mips)
        and dfmt == DATA_FORMAT_IMAGE
        and imgfmt == FORMAT_ASTC_4X4
    )


def scan_bc_textures(pck_path: Path):
    """Return list of dicts describing every BC1/BC3/BC7 .ctex in pck_path."""
    items = []
    with pck_path.open("rb") as f:
        _, file_base, _, entries = read_pack_index(f)
        for name, (off, sz, digest, eflags) in entries.items():
            if not name.endswith((".bptc.ctex", ".s3tc.ctex")):
                continue
            if eflags != 0 or sz < CTEX_HDR.size:
                raise ValueError(f"unsupported BC entry flags/size: {name}")
            f.seek(file_base + off)
            hdr = f.read(CTEX_HDR.size)
            magic, ver, w, h, dflags, miplim, r0, r1, r2, dfmt, w2, h2, mips, imgfmt = CTEX_HDR.unpack(hdr)
            if magic != b"GST2" or ver != 1 or dfmt != DATA_FORMAT_IMAGE or imgfmt not in BC_FORMATS:
                raise ValueError(f"unexpected BC header in {name}: fmt={imgfmt}")
            if w2 % 4 != 0 or h2 % 4 != 0:
                raise ValueError(f"non-4px-aligned block dimensions in {name}: {w2}x{h2}")
            items.append({
                "name": name,
                "offset": file_base + off,
                "size": sz,
                "md5": digest.hex(),
                "meta": (w, h, dflags, w2, h2, mips),
                "imgfmt": imgfmt,
            })
    return items


def transcode_pck_bc_to_astc(pck_path: Path, cache_dir: Path, godot_bin: Path, workers: int) -> dict[str, Path]:
    """Ensure all BC textures in pck_path are transcoded to ASTC 4x4 in cache_dir; return {pck_entry_name: astc_path}."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    items = scan_bc_textures(pck_path)
    mapping: dict[str, Path] = {}
    todo = []
    for item in items:
        dst = cache_dir / f"{item['md5']}.astc.ctex"
        mapping[item["name"]] = dst
        if not validate_astc_ctex(dst, item["meta"]):
            todo.append((item, dst))

    print(f"[ASTC] Found {len(items)} BC textures: {len(items) - len(todo)} cached, {len(todo)} to encode.")
    if not todo:
        return mapping

    t0 = time.time()
    n_workers = max(1, min(workers, len(todo)))
    with tempfile.TemporaryDirectory(prefix="sts2-astc-", dir=cache_dir) as tmp_root_str:
        tmp_root = Path(tmp_root_str)
        worker_gd = tmp_root / "worker.gd"
        worker_gd.write_text(WORKER_GDSCRIPT, encoding="utf-8")

        # Extract uncached BC payloads sequentially from PCK for maximum disk throughput.
        extracted = []
        with pck_path.open("rb") as src:
            for idx, (item, dst) in enumerate(todo):
                src.seek(item["offset"])
                raw = src.read(item["size"])
                if hashlib.md5(raw).hexdigest() != item["md5"]:
                    raise ValueError(f"MD5 mismatch reading {item['name']}")
                tmp_src = tmp_root / f"{idx:05d}.ctex"
                tmp_src.write_bytes(raw)
                extracted.append((item["size"], tmp_src, dst, item))

        # Greedy largest-first bin packing across workers so all cores finish evenly.
        extracted.sort(key=lambda x: -x[0])
        bins: list[list[tuple[Path, Path]]] = [[] for _ in range(n_workers)]
        bin_loads = [0] * n_workers
        for sz, tmp_src, dst, _ in extracted:
            b = min(range(n_workers), key=lambda i: bin_loads[i])
            bins[b].append((tmp_src, dst))
            bin_loads[b] += sz

        def run_worker(worker_idx: int, pairs: list[tuple[Path, Path]]) -> tuple[int, int]:
            manifest = tmp_root / f"manifest_{worker_idx:02d}.tsv"
            manifest.write_text(
                "\n".join(f"{s}\t{d}" for s, d in pairs) + "\n",
                encoding="utf-8",
            )
            proc = subprocess.run(
                [str(godot_bin), "--headless", "--script", str(worker_gd), "--", str(manifest)],
                capture_output=True,
                text=True,
            )
            if proc.returncode != 0:
                raise RuntimeError(
                    f"Godot ASTC worker {worker_idx} exited {proc.returncode}:\nSTDOUT:\n{proc.stdout}\nSTDERR:\n{proc.stderr}"
                )
            return worker_idx, len(pairs)

        print(f"[ASTC] Launching {n_workers} parallel Godot 4.5.1 headless ASTC 4x4 workers...")
        completed = 0
        with concurrent.futures.ThreadPoolExecutor(max_workers=n_workers) as pool:
            futs = [pool.submit(run_worker, i, pairs) for i, pairs in enumerate(bins) if pairs]
            for fut in concurrent.futures.as_completed(futs):
                wid, cnt = fut.result()
                completed += cnt
                print(f"  worker {wid:02d} finished {cnt} textures ({completed}/{len(todo)}, {time.time() - t0:.1f}s)")

    # Final strict validation of every single output file.
    bad = [item["name"] for item in items if not validate_astc_ctex(mapping[item["name"]], item["meta"])]
    if bad:
        raise RuntimeError(f"{len(bad)} ASTC outputs failed strict validation, e.g. {bad[:5]}")

    total_astc_mb = sum(p.stat().st_size for p in mapping.values()) / (1024 * 1024)
    print(f"[ASTC] Validated all {len(items)} ASTC 4x4 textures ({total_astc_mb:.2f} MB) in {time.time() - t0:.1f}s.")
    return mapping


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pck", type=Path, required=True, help="Source SlayTheSpire2.pck")
    parser.add_argument("--cache-dir", type=Path, required=True, help="Cache directory for .astc.ctex files")
    parser.add_argument("--godot", type=Path, required=True, help="Path to Godot 4.5.1 console executable")
    parser.add_argument("--workers", type=int, default=min(16, max(1, os.cpu_count() or 4)))
    args = parser.parse_args()
    transcode_pck_bc_to_astc(args.pck, args.cache_dir, args.godot, args.workers)


if __name__ == "__main__":
    main()
