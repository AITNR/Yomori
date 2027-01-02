"""Stage only the production entry point and assets served by Yomori.Web."""
import argparse
from pathlib import Path
import re
import shutil


def stage_web_client(dist: Path, destination: Path) -> int:
    # Match the Web host's file allowlist. Never copy source maps, fixtures or stale chunks.
    index = dist / "index.html"
    if not index.is_file() or index.resolve() != index:
        raise SystemExit("远程 Web 缺少生产构建的 index.html，或入口指向其他位置")
    html = index.read_text(encoding="utf-8-sig")
    urls = re.findall(r'''\b(?:src|href)=["']([^"']*)["']''', html)
    if (not all(re.fullmatch(r"/assets/[A-Za-z0-9_-]+\.(?:js|css)", url) for url in urls)
            or {Path(url).suffix for url in urls} != {".js", ".css"}):
        raise SystemExit("远程 Web 首页必须引用本地 /assets/ 下的生产 JS 和 CSS")
    files = ["index.html", *sorted({url[1:] for url in urls})]
    for name in files:
        asset = dist / name
        if asset.resolve() != asset or not asset.is_file() or not asset.stat().st_size:
            raise SystemExit(f"远程 Web 资源缺失、为空或指向其他位置：{name}")
    if destination.exists():
        raise SystemExit("远程 Web 暂存目录已存在，请使用干净的构建输出")
    (destination / "assets").mkdir(parents=True)
    for name in files:
        shutil.copyfile(dist / name, destination / name)
    return len(files)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dist", type=Path)
    parser.add_argument("wwwroot", type=Path)
    args = parser.parse_args()
    print(f"Staged {stage_web_client(args.dist.resolve(), args.wwwroot)} Web files")
