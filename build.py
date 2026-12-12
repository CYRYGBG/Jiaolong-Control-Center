"""Generate the modified desktop project from the user's local 0.3.15 installation."""
import argparse
from pathlib import Path
import hashlib
import json
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent
ORIGINAL = "42de75e7e12c755b9f4c94ef10fd6cc51e3ee6a1f2f4ef8d1afbe462e483e50a"


def check(data, expected, name):
    if hashlib.sha256(data).hexdigest() != expected:
        raise SystemExit(f"文件版本不匹配，已中止：{name}")


def child(root, name):
    result = (root / name).resolve()
    if not result.is_relative_to(root.resolve()):
        raise ValueError("清单路径越界")
    return result


def run(*args):
    subprocess.run(args, cwd=ROOT, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original", type=Path, help="未经修改的官方 0.3.15 程序目录")
    original = parser.parse_args().original.resolve()
    assembly = original / "蛟龙游戏控制中心.dll"
    check(assembly.read_bytes(), ORIGINAL, assembly.name)
    manifest = json.loads((ROOT / "changes.json").read_text(encoding="utf-8-sig"))
    local = ROOT / "local"
    local.mkdir(exist_ok=True)
    dest = local / "official-src"
    if dest.exists():
        raise SystemExit("已存在 local/official-src。请在新解压目录中重建，以免覆盖已有修改。")
    helper = ROOT / "tools/baml2xaml"
    run("dotnet", "build", helper, "-c", "Release", "-v:q")
    with tempfile.TemporaryDirectory(dir=local) as tmp:
        baseline = Path(tmp) / "input"
        output = Path(tmp) / "project"
        run("ilspycmd", "-p", "-o", baseline, assembly)
        run("dotnet", helper / "bin/Release/net8.0/baml2xaml.dll", assembly, baseline)
        for name, item in manifest.items():
            out = child(output, name)
            out.parent.mkdir(exist_ok=True, parents=True)
            if "source" in item:
                data = child(ROOT / "src", item["source"]).read_bytes()
            elif "file" in item:
                data = child(original, item["file"]).read_bytes()
                check(data, item["sha"], name)
            else:
                data = child(baseline, name).read_bytes()
                if "binary" in item:
                    check(data, item["binary"], name)
                else:
                    lines = data.decode("utf-8-sig").splitlines()
                    check("\n".join(lines).encode(), item["before"], name)
                    for start, end, replacement in reversed(item["edits"]):
                        lines[start:end] = replacement
                    data = ("\n".join(lines) + "\n").encode()
            out.write_bytes(data)
        output.rename(dest)
    run("dotnet", "build", dest, "-c", "Release", "-v:q")
    print("本地构建完成。未安装、启动或修改系统设置。")


if __name__ == "__main__":
    main()
