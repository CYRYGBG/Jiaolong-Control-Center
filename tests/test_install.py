# SPDX-License-Identifier: GPL-3.0-only
"""Run the installer logic only on a private test copy, never on the live installation."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "installer"))
from package import FILES, NAME, package


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("original", type=Path)
    orig = parser.parse_args().original.resolve()
    build = ROOT / "local/official-src/bin/Release"
    spec = json.loads((ROOT / "changes.json").read_text(encoding="utf-8-sig"))
    with tempfile.TemporaryDirectory() as temp:
        tmp = Path(temp)
        tool = tmp / "Fixture.exe"
        package(orig, build, tool, test=True)
        target = tmp / "fixture"
        target.mkdir()
        (target / ".test-fixture").touch()
        paths = FILES + [NAME + ".runtimeconfig.json"] + [v["file"] for v in spec.values() if "file" in v]
        for rel in paths:
            dst = target / rel
            dst.parent.mkdir(exist_ok=True, parents=True)
            shutil.copyfile(orig / rel, dst)
        config = target / "AppMachineInfo"
        config.write_bytes(b"keep")
        backup = target / "Jiaolong-Original-0.3.15"
        def expect(condition):
            if not condition:
                raise RuntimeError("installer assertion failed")
        def run(cmd="install", fail=0, allowed=True, ok=True):
            r = subprocess.run([tool,target,cmd,str(fail),"yes" if allowed else "no"], capture_output=True)
            expect(r.returncode == (0 if ok else 1))
            expect(config.read_bytes() == b"keep")
            return r.stdout.strip()
        def same(source):
            for name in FILES:
                expect((target/name).read_bytes() == (source/name).read_bytes())

        expect(run("status") == b"0")
        run(allowed=False,ok=False)
        same(orig)
        expect(not backup.exists())
        for rel in [FILES[0], "Assets/background.png", NAME+".runtimeconfig.json"]:
            path = target / rel
            path.write_bytes(b"bad")
            run(ok=False)
            expect(path.read_bytes() == b"bad" and not backup.exists())
            shutil.copyfile(orig / rel,path)
        for n in range(1,6):
            run(fail=n,ok=False)
            same(orig)
        run()
        same(build)
        expect(run("status") == b"1")
        for n in range(1,6):
            run("restore",fail=n,ok=False)
            same(build)
        saved = backup / FILES[0]
        expect(saved.read_bytes() == (orig/FILES[0]).read_bytes())
        saved.write_bytes(b"bad")
        run("restore",ok=False)
        same(build)
        shutil.copyfile(orig/FILES[0],saved)
        shutil.copyfile(orig/FILES[1],target/FILES[1])
        expect(run("status") == b"2")
        run("restore",allowed=False)
        same(orig)
        run()
        same(build)
        run("restore")
        same(orig)
        for rel in paths:
            expect((target/rel).read_bytes() == (orig/rel).read_bytes())
        expect(not list(target.glob("*.tmp")))
        print("PASS: compatibility, original hash, resources, backup corruption, mixed state,")
        print("10 injected rollback points, repeat install and exact restore; configuration preserved.")


if __name__ == "__main__":
    main()
