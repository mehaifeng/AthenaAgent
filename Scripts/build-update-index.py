#!/usr/bin/env python3
"""Pack a deterministic Athena-app-<rid>.zip and build its gzipped HTTP Range file index."""
import argparse
import gzip
import hashlib
import json
import os
from pathlib import Path
import stat
import struct
import tarfile
import zipfile
import zlib

LOCAL_FILE_HEADER_SIG = b"PK\x03\x04"
S_IFMT = 0o170000
S_IFREG = 0o100000
S_IFLNK = 0o120000
FIXED_ZIP_DATE = (2026, 1, 1, 0, 0, 0)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def normalize_entry_path(raw: str) -> str:
    norm = raw.replace("\\", "/")
    while norm.startswith("./"):
        norm = norm[2:]
    if not norm or norm.startswith("/") or ".." in norm.split("/"):
        raise ValueError(f"Unsafe archive entry path: {raw!r}")
    return norm


def resolve_unix_mode(path: Path, rel_posix: str) -> int:
    """Compute canonical Unix permission bits for an app zip entry."""
    if os.name == "nt":
        # Windows hosts do not carry Unix +x bits; preserve standard 0644/0755 for executables.
        return 0o755 if rel_posix.lower().endswith((".exe", ".dll", ".sh")) else 0o644
    st = path.lstat()
    if stat.S_ISLNK(st.st_mode):
        raise RuntimeError(f"Symlink entry not supported in delta app zip: {rel_posix}")
    mode = stat.S_IMODE(st.st_mode) & 0o777
    return mode if mode != 0 else 0o644


def pack_deterministic_zip(source_dir: Path, zip_path: Path, exclude_top_level: set[str]) -> None:
    exclude_lower = {name.lower() for name in exclude_top_level}
    items: list[tuple[str, Path]] = []

    for root, dirs, files in os.walk(source_dir, followlinks=False):
        root_path = Path(root)
        rel_root = root_path.relative_to(source_dir)
        if rel_root == Path("."):
            dirs[:] = sorted(d for d in dirs if d.lower() not in exclude_lower)
        else:
            dirs.sort()
        for d in dirs:
            dpath = root_path / d
            if dpath.is_symlink():
                raise RuntimeError(f"Directory symlink not supported in delta app zip: {dpath.relative_to(source_dir)}")
        for fn in sorted(files):
            fpath = root_path / fn
            rel = fpath.relative_to(source_dir)
            if rel.parts[0].lower() in exclude_lower:
                continue
            if fpath.is_symlink():
                raise RuntimeError(f"File symlink not supported in delta app zip: {rel.as_posix()}")
            items.append((normalize_entry_path(rel.as_posix()), fpath))

    items.sort(key=lambda pair: pair[0])
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()

    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for rel_posix, fpath in items:
            unix_mode = resolve_unix_mode(fpath, rel_posix)
            zinfo = zipfile.ZipInfo(filename=rel_posix, date_time=FIXED_ZIP_DATE)
            zinfo.compress_type = zipfile.ZIP_DEFLATED
            # create_system=3 (Unix) with S_IFREG + mode lets .NET 10 ZipFile.ExtractToDirectory
            # restore Unix executable bits on Linux/macOS (including existing 1.13.4 updaters).
            zinfo.create_system = 3
            zinfo.external_attr = ((S_IFREG | unix_mode) & 0xFFFF) << 16
            zf.writestr(zinfo, fpath.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=6)


def build_index(zip_path: Path, output_path: Path) -> dict:
    archive_size = zip_path.stat().st_size
    archive_sha = sha256_file(zip_path)
    entries: list[dict] = []

    with zip_path.open("rb") as raw_f, zipfile.ZipFile(raw_f, "r") as zf:
        for info in zf.infolist():
            if info.is_dir():
                continue

            unix_attr = (info.external_attr >> 16) & 0xFFFF
            if (unix_attr & S_IFMT) == S_IFLNK:
                raise RuntimeError(f"Symlink entry not supported in delta app zip: {info.filename}")

            if info.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
                raise RuntimeError(
                    f"Unsupported zip compression method {info.compress_type} for {info.filename}"
                )

            # Parse Local File Header to locate the exact compressed payload offset.
            raw_f.seek(info.header_offset)
            lfh = raw_f.read(30)
            if len(lfh) != 30 or lfh[:4] != LOCAL_FILE_HEADER_SIG:
                raise RuntimeError(f"Invalid local file header at {info.header_offset} for {info.filename}")
            fname_len, extra_len = struct.unpack("<HH", lfh[26:30])
            data_offset = info.header_offset + 30 + fname_len + extra_len
            if data_offset + info.compress_size > archive_size:
                raise RuntimeError(
                    f"Compressed payload out of bounds for {info.filename}: "
                    f"{data_offset}+{info.compress_size} > {archive_size}"
                )

            raw_f.seek(data_offset)
            compressed_bytes = raw_f.read(info.compress_size)
            if len(compressed_bytes) != info.compress_size:
                raise RuntimeError(f"Short read for {info.filename}")

            if info.compress_type == zipfile.ZIP_DEFLATED:
                uncompressed = zlib.decompress(compressed_bytes, -zlib.MAX_WBITS)
            else:
                uncompressed = compressed_bytes

            if len(uncompressed) != info.file_size:
                raise RuntimeError(
                    f"Decompressed size mismatch for {info.filename}: "
                    f"expected {info.file_size}, got {len(uncompressed)}"
                )

            if (zlib.crc32(uncompressed) & 0xFFFFFFFF) != info.CRC:
                raise RuntimeError(f"CRC-32 mismatch after direct range slice for {info.filename}")

            norm_path = normalize_entry_path(info.filename)
            unix_mode = unix_attr & 0o777
            if unix_mode == 0:
                unix_mode = 0o644

            entries.append(
                {
                    "path": norm_path,
                    "sha256": hashlib.sha256(uncompressed).hexdigest(),
                    "size": info.file_size,
                    "offset": data_offset,
                    "compressedSize": info.compress_size,
                    "method": info.compress_type,
                    "mode": unix_mode,
                }
            )

    entries.sort(key=lambda e: e["path"])
    payload = {
        "format": 1,
        "archive": zip_path.name,
        "archiveSha256": archive_sha,
        "archiveSize": archive_size,
        "files": entries,
    }
    json_bytes = json.dumps(payload, separators=(",", ":"), ensure_ascii=False).encode("utf-8")

    output_path.parent.mkdir(parents=True, exist_ok=True)
    with output_path.open("wb") as out_f:
        with gzip.GzipFile(filename="", mode="wb", fileobj=out_f, compresslevel=9, mtime=0) as gz:
            gz.write(json_bytes)

    return payload


def pack_deterministic_runtime(runtime_dir: Path, output_path: Path, archive_type: str) -> tuple[str, int]:
    """Pack BrowserRuntime/ deterministically (preserving symlinks/modes, mtime=0) so mirror hardlink reuse always hits."""
    if not runtime_dir.is_dir():
        raise RuntimeError(f"Missing BrowserRuntime directory: {runtime_dir}")
    output_path.parent.mkdir(parents=True, exist_ok=True)
    if output_path.exists():
        output_path.unlink()

    if archive_type == "zip":
        entries: list[tuple[str, Path]] = []
        for root, dirs, files in os.walk(runtime_dir, followlinks=False):
            dirs.sort()
            for fn in sorted(files):
                fpath = Path(root) / fn
                rel = Path("BrowserRuntime") / fpath.relative_to(runtime_dir)
                entries.append((rel.as_posix(), fpath))
        entries.sort(key=lambda pair: pair[0])
        with zipfile.ZipFile(output_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
            for rel_posix, fpath in entries:
                unix_mode = resolve_unix_mode(fpath, rel_posix)
                zinfo = zipfile.ZipInfo(filename=rel_posix, date_time=FIXED_ZIP_DATE)
                zinfo.compress_type = zipfile.ZIP_DEFLATED
                zinfo.create_system = 3
                zinfo.external_attr = ((S_IFREG | unix_mode) & 0xFFFF) << 16
                zf.writestr(zinfo, fpath.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=6)
        return sha256_file(output_path), output_path.stat().st_size

    if archive_type != "tar.gz":
        raise ValueError(f"Unsupported runtime archive type: {archive_type}")

    def normalize_tarinfo(ti: tarfile.TarInfo) -> tarfile.TarInfo:
        ti.uid = 0
        ti.gid = 0
        ti.uname = ""
        ti.gname = ""
        ti.mtime = 0
        return ti

    def add_tree_sorted(tf: tarfile.TarFile, current: Path, arc_prefix: Path) -> None:
        ti = tf.gettarinfo(str(current), arcname=arc_prefix.as_posix())
        tf.addfile(normalize_tarinfo(ti))
        for child in sorted(current.iterdir(), key=lambda p: p.name):
            child_arc = arc_prefix / child.name
            if child.is_symlink():
                cti = tf.gettarinfo(str(child), arcname=child_arc.as_posix())
                tf.addfile(normalize_tarinfo(cti))
            elif child.is_dir():
                add_tree_sorted(tf, child, child_arc)
            elif child.is_file():
                cti = tf.gettarinfo(str(child), arcname=child_arc.as_posix())
                with child.open("rb") as f:
                    tf.addfile(normalize_tarinfo(cti), f)

    with output_path.open("wb") as raw_f:
        with gzip.GzipFile(filename="", mode="wb", fileobj=raw_f, compresslevel=6, mtime=0) as gz:
            with tarfile.open(fileobj=gz, mode="w", format=tarfile.PAX_FORMAT) as tf:
                add_tree_sorted(tf, runtime_dir, Path("BrowserRuntime"))

    return sha256_file(output_path), output_path.stat().st_size


def main() -> None:
    parser = argparse.ArgumentParser(description="Pack deterministic Athena app/runtime archives and HTTP Range index.")
    sub = parser.add_subparsers(dest="cmd", required=True)

    p_pack = sub.add_parser("pack", help="Pack a directory into deterministic zip and generate .index.json.gz")
    p_pack.add_argument("source_dir", help="Input directory")
    p_pack.add_argument("zip_path", help="Output Athena-app-<rid>.zip")
    p_pack.add_argument("index_path", help="Output Athena-app-<rid>.index.json.gz")
    p_pack.add_argument("--exclude", action="append", default=[], help="Top-level directory/file name to exclude")

    p_idx = sub.add_parser("index", help="Build .index.json.gz from an existing zip")
    p_idx.add_argument("zip_path", help="Input zip")
    p_idx.add_argument("index_path", help="Output .index.json.gz")

    p_rt = sub.add_parser("pack-runtime", help="Pack BrowserRuntime/ deterministically (tar.gz or zip)")
    p_rt.add_argument("runtime_dir", help="Path to BrowserRuntime directory")
    p_rt.add_argument("output_path", help="Output archive path")
    p_rt.add_argument("--type", choices=["tar.gz", "zip"], required=True, help="Archive format")

    args = parser.parse_args()
    if args.cmd == "pack-runtime":
        rt_sha, rt_size = pack_deterministic_runtime(
            Path(args.runtime_dir).resolve(),
            Path(args.output_path).resolve(),
            args.type,
        )
        print(f"Created {Path(args.output_path).name} ({rt_size} bytes, sha256 {rt_sha})", flush=True)
        return

    zip_path = Path(args.zip_path).resolve()
    index_path = Path(args.index_path).resolve()

    if args.cmd == "pack":
        pack_deterministic_zip(Path(args.source_dir).resolve(), zip_path, set(args.exclude))

    payload = build_index(zip_path, index_path)
    idx_sha = sha256_file(index_path)
    idx_size = index_path.stat().st_size
    print(
        f"Created {zip_path.name} ({payload['archiveSize']} bytes, sha256 {payload['archiveSha256']}) "
        f"+ {index_path.name} ({idx_size} bytes, {len(payload['files'])} files, sha256 {idx_sha})",
        flush=True,
    )


if __name__ == "__main__":
    main()
