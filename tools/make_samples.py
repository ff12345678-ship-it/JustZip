#!/usr/bin/env python3
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Generate test archive and polyglot samples in samples/ using Python 3.13 stdlib."""

from __future__ import annotations

import argparse
import os
import shutil
import struct
import subprocess
import tempfile
import zipfile
from pathlib import Path

# 最小合法 JPEG（SOI + APP0 + SOS + 熵数据 + EOI）
MINIMAL_JPEG = bytes([
    0xFF, 0xD8,
    0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
    0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
    0x11, 0x22, 0xFF, 0x00, 0x33, 0x44,
    0xFF, 0xD9,
])


class EncodedZipInfo(zipfile.ZipInfo):
    """绕过 zipfile 的 UTF-8 标志，按指定编码写入文件名。"""

    def __init__(self, filename: str, encoding: str, *args, **kwargs):
        super().__init__(filename, *args, **kwargs)
        self._custom_encoding = encoding

    def _encodeFilenameFlags(self):
        return self.filename.encode(self._custom_encoding), self.flag_bits & ~0x800


def write_encoded_zip(path: Path, encoding: str | None, entries: list[tuple[str, bytes]]) -> None:
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for name, data in entries:
            if encoding is None:
                zf.writestr(name, data)
            else:
                zi = EncodedZipInfo(name, encoding)
                zf.writestr(zi, data)


def make_fake_mp4_bytes(mdat_payload_size: int = 1024 * 1024) -> bytes:
    ftyp = struct.pack(">I", 20) + b"ftyp" + b"isom" + b"\x00\x00\x02\x00" + b"isom"
    mdat_hdr = struct.pack(">I", 8 + mdat_payload_size) + b"mdat"
    return ftyp + mdat_hdr + os.urandom(mdat_payload_size)


def create_samples(out_dir: Path, sevenzip: str | None, big: bool) -> list[tuple[str, int, int | None]]:
    out_dir.mkdir(parents=True, exist_ok=True)
    records: list[tuple[str, int, int | None]] = []

    def record(p: Path, carrier_len: int | None = None) -> None:
        records.append((p.name, p.stat().st_size, carrier_len))

    # 1. 编码样本
    encoding_specs: list[tuple[str, str | None, list[str]]] = [
        ("sjis.zip", "cp932", [
            "新しいフォルダ/写真_01.jpg",
            "新しいフォルダ/旅行メモ.txt",
            "新しいフォルダ/資料/見積書.pdf",
            "音楽/プレイリスト.txt",
        ]),
        ("gbk.zip", "cp936", [
            "新建文件夹/学习资料.txt",
            "新建文件夹/项目总结.docx",
            "新建文件夹/图片/风景_01.jpg",
            "备份/配置文件.ini",
        ]),
        ("big5.zip", "cp950", [
            "新增資料夾/說明.txt",
            "新增資料夾/會議紀錄.txt",
            "新增資料夾/照片/台北_01.jpg",
            "備份/設定.json",
        ]),
        ("euckr.zip", "cp949", [
            "새 폴더/사진.jpg",
            "새 폴더/문서/보고서.txt",
            "새 폴더/메모.txt",
            "백업/설정.ini",
        ]),
        ("utf8_noflag.zip", "utf-8", [
            "新建文件夹/测试_UTF8无标志.txt",
            "新しいフォルダ/テスト.txt",
            "새 폴더/테스트.txt",
        ]),
        ("utf8_flag.zip", None, [
            "新建文件夹/测试_UTF8有标志.txt",
            "新しいフォルダ/テスト.txt",
            "새 폴더/테스트.txt",
        ]),
    ]

    for fname, enc, names in encoding_specs:
        p = out_dir / fname
        write_encoded_zip(p, enc, [(n, f"sample content for {n}\n".encode("utf-8")) for n in names])
        record(p)

    # 2. 智能解压样本
    write_encoded_zip(out_dir / "single_file.zip", None, [("readme.txt", b"single file\n")])
    record(out_dir / "single_file.zip")

    write_encoded_zip(out_dir / "single_folder.zip", None, [
        ("MyProject/src/main.cs", b"class Program {}\n"),
        ("MyProject/README.md", b"# MyProject\n"),
    ])
    record(out_dir / "single_folder.zip")

    write_encoded_zip(out_dir / "multi_root.zip", None, [
        ("alpha.txt", b"a\n"),
        ("beta/info.txt", b"b\n"),
        ("gamma.txt", b"c\n"),
    ])
    record(out_dir / "multi_root.zip")

    write_encoded_zip(out_dir / "macosx_junk.zip", None, [
        ("AppRelease/app.exe", b"MZ"),
        ("AppRelease/readme.txt", b"hello\n"),
        ("__MACOSX/AppRelease/._app.exe", b"junk"),
        (".DS_Store", b"junk"),
    ])
    record(out_dir / "macosx_junk.zip")

    write_encoded_zip(out_dir / "empty.zip", None, [])
    record(out_dir / "empty.zip")

    # 3. 图种/视频种
    sample_zip_bytes = (out_dir / "single_folder.zip").read_bytes()

    p_jpg = out_dir / "photo_with_zip.jpg"
    p_jpg.write_bytes(MINIMAL_JPEG + sample_zip_bytes)
    record(p_jpg, len(MINIMAL_JPEG))

    mp4_bytes = make_fake_mp4_bytes(1024 * 1024)
    p_mp4 = out_dir / "video_with_zip.mp4"
    p_mp4.write_bytes(mp4_bytes + sample_zip_bytes)
    record(p_mp4, len(mp4_bytes))

    p_mp4_junk = out_dir / "video_with_zip_and_junk.mp4"
    p_mp4_junk.write_bytes(mp4_bytes + sample_zip_bytes + os.urandom(100))
    record(p_mp4_junk, len(mp4_bytes))

    sz_exe = sevenzip or shutil.which("7z") or shutil.which("7z.exe")
    if sz_exe:
        try:
            with tempfile.TemporaryDirectory() as tmp:
                tmp_path = Path(tmp)
                src_dir = tmp_path / "payload"
                src_dir.mkdir()
                (src_dir / "hello.txt").write_text("hello 7z\n", encoding="utf-8")
                archive_7z = tmp_path / "payload.7z"
                subprocess.run([sz_exe, "a", "-t7z", str(archive_7z), str(src_dir)], check=True, stdout=subprocess.DEVNULL)
                p_mp4_7z = out_dir / "video_with_7z.mp4"
                p_mp4_7z.write_bytes(mp4_bytes + archive_7z.read_bytes())
                record(p_mp4_7z, len(mp4_bytes))
        except (OSError, subprocess.SubprocessError) as exc:
            print(f"[提示] 调用 7z.exe 失败 ({exc})，跳过生成 video_with_7z.mp4")
    else:
        print("[提示] 未找到 7z.exe，跳过生成 video_with_7z.mp4")

    # 4. 恶意样本 zipslip.zip
    p_slip = out_dir / "zipslip.zip"
    with zipfile.ZipFile(p_slip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for bad_name in ["../../evil.txt", "/tmp/evil.txt", "C:/evil2.txt", "con.txt"]:
            zi = zipfile.ZipInfo(bad_name)
            zf.writestr(zi, f"evil: {bad_name}\n".encode("utf-8"))
    record(p_slip)

    # 5. --big 选项：约 5GB video_with_zip_5g.mp4
    if big:
        p_big = out_dir / "video_with_zip_5g.mp4"
        ftyp = struct.pack(">I", 20) + b"ftyp" + b"isom" + b"\x00\x00\x02\x00" + b"isom"
        mdat_payload_size = 5 * 1024 * 1024 * 1024  # 5 GiB
        mdat_largesize = 16 + mdat_payload_size
        mdat_hdr = struct.pack(">I", 1) + b"mdat" + struct.pack(">Q", mdat_largesize)
        carrier_len = len(ftyp) + len(mdat_hdr) + mdat_payload_size
        with open(p_big, "wb") as f:
            f.write(ftyp)
            f.write(mdat_hdr)
            f.seek(mdat_payload_size - 1, os.SEEK_CUR)
            f.write(b"\x00")
            f.write(sample_zip_bytes)
        record(p_big, carrier_len)

    return records


def main() -> None:
    parser = argparse.ArgumentParser(description="生成 JustZip 测试样本")
    parser.add_argument("--out", type=Path, default=Path("samples"), help="输出目录，默认 samples/")
    parser.add_argument("--sevenzip", type=str, default=None, help="7z.exe 路径")
    parser.add_argument("--big", action="store_true", help="生成约 5GB 的 video_with_zip_5g.mp4")
    args = parser.parse_args()

    records = create_samples(args.out, args.sevenzip, args.big)
    print(f"\n已生成 {len(records)} 个样本到 {args.out.resolve()}:")
    print(f"{'文件名':<32} {'总大小(bytes)':>14} {'载体长度(期望偏移)':>18}")
    print("-" * 68)
    for name, size, carrier_len in records:
        cl_str = str(carrier_len) if carrier_len is not None else "-"
        print(f"{name:<32} {size:>14,} {cl_str:>18}")


if __name__ == "__main__":
    main()
