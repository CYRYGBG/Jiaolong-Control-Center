# SPDX-License-Identifier: GPL-3.0-only
"""Build a Windows patch installer using local originals. No third-party files are downloaded."""
import argparse
import gzip
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
NAME = "蛟龙游戏控制中心"
FILES = [NAME + ext for ext in (".dll", ".deps.json", ".exe")] + [
    "System.Management.dll", "System.ServiceProcess.ServiceController.dll"]
BASELINE = "42de75e7e12c755b9f4c94ef10fd6cc51e3ee6a1f2f4ef8d1afbe462e483e50a"


def digest(b):
    return hashlib.sha256(b).digest()


def delta(before, after):
    # Copy matching sequences from the local file; only store unmatched bytes.
    index = {}
    for i in range(len(before) - 15):
        index[before[i:i+16]] = i
    result = bytearray()
    start = pos = 0
    while pos + 16 <= len(after):
        offset = index.get(after[pos:pos+16])
        if offset is None:
            pos += 1
            continue
        if pos > start:
            result.extend(struct.pack("<i", -(pos - start)))
            result.extend(after[start:pos])
        size = 16
        while (pos+size < len(after) and offset+size < len(before)
               and after[pos+size] == before[offset+size]):
            size += 1
        result.extend(struct.pack("<ii", size, offset))
        pos += size
        start = pos
    if start < len(after):
        result.extend(struct.pack("<i", -(len(after)-start)))
        result.extend(after[start:])
    result.extend(bytes(4))
    return result


def package(original, build, out, test=False):
    if digest((original / FILES[0]).read_bytes()).hex() != BASELINE:
        raise ValueError("需要未修改的官方 0.3.15")
    manifest = json.loads((ROOT / "changes.json").read_text(encoding="utf-8-sig"))
    required = {v["file"]: bytes.fromhex(v["sha"]) for v in manifest.values() if "file" in v}
    runtime = NAME + ".runtimeconfig.json"
    required[runtime] = digest((build / runtime).read_bytes())
    blob = bytearray(struct.pack("<i", len(required)))
    for rel, expected in required.items():
        if digest((original / rel).read_bytes()) != expected:
            raise ValueError("原版依赖不匹配 " + rel)
        encoded = rel.encode()
        blob += struct.pack("<i", len(encoded)) + encoded + expected
    for i, name in enumerate(FILES):
        before = (original / name).read_bytes()
        after = (build / name).read_bytes()
        if i >= 3 and digest(after) != required["runtimes/win/lib/net6.0/" + name]:
            raise ValueError("运行库来源不匹配")
        patch = delta(before, after) if i < 3 else b""
        blob += digest(before) + digest(after) + struct.pack("<i", len(patch)) + patch
    out.parent.mkdir(parents=True, exist_ok=True)
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    with tempfile.TemporaryDirectory() as tmp:
        data = Path(tmp) / "payload.gz"
        data.write_bytes(gzip.compress(blob, mtime=0))
        options = (["/define:TEST", "/target:exe"] if test else
                   ["/target:winexe", "/win32manifest:" + str(ROOT / "installer/app.manifest")])
        subprocess.run([compiler, "/nologo", "/codepage:65001", "/optimize+", "/platform:x64",
                        "/r:System.Management.dll", "/r:System.Windows.Forms.dll",
                        "/resource:" + str(data) + ",delta", "/out:" + str(out),
                        *options, ROOT / "installer/Setup.cs", ROOT / "src/HardwareGate.cs"], cwd=ROOT, check=True)
    print(out.name, digest(out.read_bytes()).hex())


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("original", type=Path)
    args = parser.parse_args()
    package(args.original, ROOT / "local/official-src/bin/Release", ROOT / "dist/Jiaolong-Setup.exe")
