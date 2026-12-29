"""打包发布文件。需要 Python 3.9+ 和 .NET 8 SDK。

用法：python tools/Release/release.py <语言包文件夹> <输出文件夹>

先用 jp2sc 生成语言包（pack-cdn 或 pack-local），再运行本脚本：
构建 exe，打出 Full（工具 + 语言包）和 ToolOnly（只有工具）两个 zip，并写出 SHA256SUMS.txt。
"""
import hashlib
import json
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
NAME = "AzurPromiliaJP2SC"
PACK_FILES = ("chs_tables.bin.gz", "pack_meta.json", "static_text.json")


def as_txt(src: Path) -> bytes:
    """记事本能直接看的文本：UTF-8 带 BOM，CRLF 换行。"""
    text = src.read_text(encoding="utf-8-sig").replace("\r\n", "\n").replace("\n", "\r\n")
    return b"\xef\xbb\xbf" + text.encode("utf-8")


def main() -> None:
    pack, out = Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve()
    version = re.search(r"<Version>([\d.]+)</Version>", (ROOT / f"{NAME}.csproj").read_text(encoding="utf-8")).group(1)
    meta = json.loads((pack / "pack_meta.json").read_text(encoding="utf-8"))
    for name, sha in meta["FileSha256"].items():
        assert hashlib.sha256((pack / name).read_bytes()).hexdigest() == sha, f"语言包文件损坏：{name}"

    out.mkdir(parents=True, exist_ok=True)
    build = out / "_build"
    subprocess.run(
        ["dotnet", "publish", str(ROOT / f"{NAME}.csproj"), "-c", "Release", "-r", "win-x64", "--self-contained", "false",
         "-p:PublishSingleFile=true", "-o", str(build), "--nologo", "-v", "q"], check=True)

    tool = {
        f"{NAME}.exe": (build / f"{NAME}.exe").read_bytes(),
        "README.txt": as_txt(ROOT / "tools/Release/README.txt"),
        "LICENSE.txt": as_txt(ROOT / "LICENSE"),
        "THIRD-PARTY-NOTICES.txt": as_txt(ROOT / "THIRD-PARTY-NOTICES.md"),
    }
    shutil.rmtree(build)
    full = tool | {f"LanguagePack/{f}": (pack / f).read_bytes() for f in PACK_FILES}

    sums = []
    for zip_name, files in ((f"{NAME}-v{version}-Full-SC{meta['ResourceVersion']}.zip", full), (f"{NAME}-v{version}-ToolOnly.zip", tool)):
        with zipfile.ZipFile(out / zip_name, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
            for name, data in files.items():
                z.writestr(f"{NAME}/{name}", data)
        sums.append(f"{hashlib.sha256((out / zip_name).read_bytes()).hexdigest()}  {zip_name}")
    (out / "SHA256SUMS.txt").write_text("\n".join(sums) + "\n", encoding="utf-8", newline="\n")
    print(f"标签：v{version}-SC{meta['ResourceVersion']}", *sums, sep="\n")


if __name__ == "__main__":
    main()
