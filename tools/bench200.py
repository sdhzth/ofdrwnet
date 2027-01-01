#!/usr/bin/env python3
"""一键 200 DPI 基准回归（对齐 zc310/ofd-benchmark 口径）。

用法：
    python tools/bench200.py --benchmark <ofd-benchmark根目录> --fixtures <ofd-fixtures/testdata> [--out <dir>]

依次执行 999/intro/zsbk 三样本：
  1) OFD→PNG(200DPI)、OFD→PDF、OFD→SVG 适配器导出，记录耗时与产物体积；
  2) 直接调用官方 tools/compare_png.compare、compare_pdf.compare、compare_text.compare
     计算 full-page / content / fg-F1 / SSIM / 文字提取相似度；
  3) 汇总为 JSON（含 A/B 基线对比能力）与控制台表格。

依赖：Python 3.10+、Pillow、numpy、PyMuPDF(fitz)、cairosvg（与官方 benchmark 一致）；
      以及已编译的 <benchmark>/bin/sdhzth-ofdrwnet-{png,pdf,svg}[-dev]/ 适配器 DLL。
不修改基准仓库任何文件，不上传结果。
"""

import argparse
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

SAMPLES = ("999", "intro", "zsbk")


def load_module(path):
    spec = importlib.util.spec_from_file_location(path.stem, str(path))
    mod = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = mod
    spec.loader.exec_module(mod)
    return mod


def run_measured(cmd, env):
    t0 = time.perf_counter()
    p = subprocess.run(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    return p.returncode, time.perf_counter() - t0, p.stderr.decode("utf-8", "replace")


def dir_bytes(d):
    return sum(p.stat().st_size for p in Path(d).rglob("*") if p.is_file())


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--benchmark", required=True, help="ofd-benchmark 根目录")
    ap.add_argument("--fixtures", required=True, help="ofd-fixtures/testdata 目录")
    ap.add_argument("--suffix", default="-dev", help="适配器目录后缀（-dev 或空串）")
    ap.add_argument("--out", default=None, help="产物根目录（默认 <cwd>/bench200-out）")
    ap.add_argument("--no-compare", action="store_true", help="只导出不计算质量指标")
    args = ap.parse_args()

    bench = Path(args.benchmark)
    fixtures = Path(args.fixtures)
    tools = bench / "tools"
    out = Path(args.out) if args.out else Path.cwd() / "bench200-out"
    out.mkdir(parents=True, exist_ok=True)
    env = os.environ.copy()
    fonts = Path.home() / ".local/share/fonts/hanzi-fonts"
    if fonts.is_dir() and not env.get("NETOFD_FONTS"):
        env["NETOFD_FONTS"] = str(fonts)

    comparers = {}
    if not args.no_compare:
        sys.path.insert(0, str(tools))
        for mod_name in ("compare_pdf", "compare_png", "compare_svg", "compare_text"):
            try:
                comparers[mod_name] = load_module(tools / f"{mod_name}.py")
            except Exception as e:
                print(f"[bench200] 指标模块 {mod_name} 不可用：{e}", file=sys.stderr)

    bin_dir = bench / "bin"
    adapters = {
        "png": bin_dir / f"sdhzth-ofdrwnet-png{args.suffix}" / "OfdrwNetPng.dll",
        "pdf": bin_dir / f"sdhzth-ofdrwnet-pdf{args.suffix}" / "OfdrwNetPdf.dll",
        "svg": bin_dir / f"sdhzth-ofdrwnet-svg{args.suffix}" / "OfdrwNetSvg.dll",
    }
    result = {"out": str(out), "samples": {}}
    print(f"{'file':<6} {'kind':<4} {'exit':>4} {'sec':>8} {'bytes':>11}  metrics")
    print("-" * 100)
    for name in SAMPLES:
        ofd = fixtures / "ofdrw" / f"{name}.ofd"
        entry = result["samples"].setdefault(name, {})
        for kind, dll in adapters.items():
            if not dll.is_file():
                print(f"[bench200] 缺少适配器 {dll}", file=sys.stderr)
                continue
            target = out / kind / name
            if target.exists():
                shutil.rmtree(target)
            target.mkdir(parents=True, exist_ok=True)
            dst = (target / f"{name}.pdf") if kind == "pdf" else target
            code, elapsed, err = run_measured(["dotnet", str(dll), str(ofd), str(dst)], env)
            size = (Path(dst).stat().st_size if kind == "pdf" else dir_bytes(target))
            info = {"exit": code, "seconds": round(elapsed, 3), "bytes": size}
            metrics = ""
            if code == 0 and comparers:
                try:
                    if kind == "png":
                        sim, content, f1, ssim = comparers["compare_png"].compare(
                            fixtures / "suwell" / name, target, name)
                        info["quality"] = {"full_page": sim, "content": content,
                                           "fg_f1": f1, "ssim": ssim}
                        metrics = f"SSIM={ssim:.2f}% fgF1={f1:.2f}%"
                    elif kind == "svg" and "compare_svg" in comparers:
                        sim, content, f1, ssim = comparers["compare_svg"].compare(
                            fixtures / "suwell" / name, target, name)
                        info["quality"] = {"full_page": sim, "content": content,
                                           "fg_f1": f1, "ssim": ssim}
                        metrics = f"SSIM={ssim:.2f}% fgF1={f1:.2f}%"
                    elif kind == "pdf":
                        sim, md, ident, content, f1, ssim = comparers["compare_pdf"].compare(
                            str(fixtures / "suwell" / f"{name}.pdf"),
                            str(target / f"{name}.pdf"), 200)
                        rlen, slen, ratio, tsim = comparers["compare_text"].compare(
                            str(fixtures / "suwell" / f"{name}.pdf"),
                            str(target / f"{name}.pdf"))
                        info["quality"] = {"full_page": sim, "identical": ident,
                                           "content": content, "fg_f1": f1, "ssim": ssim,
                                           "text_similarity": tsim, "ref_chars": rlen, "pdf_chars": slen}
                        metrics = f"SSIM={ssim:.2f}% fgF1={f1:.2f}% text={tsim:.2f}%"
                except Exception as e:
                    info["quality_error"] = str(e)
                    metrics = f"QUALITY_ERR: {str(e)[:60]}"
            entry[kind] = info
            print(f"{name:<6} {kind:<4} {code:>4} {elapsed:8.3f} {size:>11}  {metrics}")
            if code != 0:
                print(err[-1000:], file=sys.stderr)

    report = out / "bench200.json"
    report.write_text(json.dumps(result, ensure_ascii=False, indent=2, default=str), encoding="utf-8")
    print(f"[bench200] 汇总：{report}")


if __name__ == "__main__":
    main()
