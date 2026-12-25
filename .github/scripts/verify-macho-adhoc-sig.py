#!/usr/bin/env python3
"""Verify that a cross-published macOS Mach-O 64-bit binary has a valid ad-hoc LC_CODE_SIGNATURE."""

import struct
import sys
from pathlib import Path

MH_MAGIC_64 = 0xFEEDFACF
CPU_TYPE_X86_64 = 0x01000007
CPU_TYPE_ARM64 = 0x0100000C
LC_CODE_SIGNATURE = 0x1D
CSMAGIC_EMBEDDED_SIGNATURE = 0xFADE0CC0
CSMAGIC_CODEDIRECTORY = 0xFADE0C02

ARCH_TO_CPUTYPE = {
    "osx-x64": CPU_TYPE_X86_64,
    "osx-arm64": CPU_TYPE_ARM64,
}


def verify(binary_path: Path, expected_rid: str) -> None:
    if expected_rid not in ARCH_TO_CPUTYPE:
        raise ValueError(f"Unsupported RID '{expected_rid}'; expected one of {sorted(ARCH_TO_CPUTYPE)}")

    data = binary_path.read_bytes()
    if len(data) < 32:
        raise ValueError(f"{binary_path}: file too small ({len(data)} bytes) to be a 64-bit Mach-O binary")

    magic, cputype, _cpusubtype, _filetype, ncmds, sizeofcmds, _flags, _reserved = struct.unpack_from("<IIIIIIII", data, 0)
    if magic != MH_MAGIC_64:
        raise ValueError(f"{binary_path}: expected MH_MAGIC_64 (0x{MH_MAGIC_64:08X}), got 0x{magic:08X}")

    expected_cpu = ARCH_TO_CPUTYPE[expected_rid]
    if cputype != expected_cpu:
        raise ValueError(f"{binary_path}: expected cputype 0x{expected_cpu:08X} for {expected_rid}, got 0x{cputype:08X}")

    if 32 + sizeofcmds > len(data):
        raise ValueError(f"{binary_path}: load commands exceed file size")

    offset = 32
    sig_found = False
    for _ in range(ncmds):
        cmd, cmdsize = struct.unpack_from("<II", data, offset)
        if cmdsize < 8 or offset + cmdsize > len(data):
            raise ValueError(f"{binary_path}: invalid load command size {cmdsize} at offset {offset}")

        if cmd == LC_CODE_SIGNATURE:
            if cmdsize < 16:
                raise ValueError(f"{binary_path}: truncated LC_CODE_SIGNATURE command")
            dataoff, datasize = struct.unpack_from("<II", data, offset + 8)
            if datasize < 12 or dataoff + datasize != len(data):
                raise ValueError(
                    f"{binary_path}: LC_CODE_SIGNATURE range [{dataoff}, {dataoff + datasize}) does not end at EOF ({len(data)})"
                )
            sb_magic, sb_length, blob_count = struct.unpack_from(">III", data, dataoff)
            if sb_magic != CSMAGIC_EMBEDDED_SIGNATURE:
                raise ValueError(
                    f"{binary_path}: expected CSMAGIC_EMBEDDED_SIGNATURE (0x{CSMAGIC_EMBEDDED_SIGNATURE:08X}), got 0x{sb_magic:08X}"
                )
            if sb_length > datasize or blob_count < 1:
                raise ValueError(f"{binary_path}: invalid SuperBlob header (length={sb_length}, count={blob_count})")

            has_codedir = False
            for idx in range(blob_count):
                _blob_type, blob_off = struct.unpack_from(">II", data, dataoff + 12 + idx * 8)
                abs_off = dataoff + blob_off
                if abs_off + 4 <= len(data):
                    (inner_magic,) = struct.unpack_from(">I", data, abs_off)
                    if inner_magic == CSMAGIC_CODEDIRECTORY:
                        has_codedir = True
                        break
            if not has_codedir:
                raise ValueError(f"{binary_path}: SuperBlob does not contain a CodeDirectory (0x{CSMAGIC_CODEDIRECTORY:08X})")

            sig_found = True
            print(
                f"OK: {binary_path.name} ({expected_rid}) Mach-O 64-bit ad-hoc signature verified "
                f"(size={len(data)}, LC_CODE_SIGNATURE=[{dataoff}..{dataoff + datasize}], blobs={blob_count})"
            )
            break

        offset += cmdsize

    if not sig_found:
        raise ValueError(f"{binary_path}: missing LC_CODE_SIGNATURE load command")


def main() -> int:
    if len(sys.argv) != 3:
        print(f"Usage: {sys.argv[0]} <binary-path> <osx-x64|osx-arm64>", file=sys.stderr)
        return 2
    try:
        verify(Path(sys.argv[1]), sys.argv[2])
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
