#!/bin/bash
# Chạy đo tốc độ đường in GDI vào "Microsoft Print to PDF" (in ra file, không tốn giấy). Dùng: bench-all.sh <nhãn> [repeat]
cd "$(dirname "$0")/../.."
TAG=${1:-run}; REP=${2:-4}
EXE="src/PrinterTool/bin/Release/net8.0-windows10.0.19041.0/PrinterTool.exe"
mkdir -p BanTest/speed/out
for f in text-1page.pdf text-2page.pdf photo-12mp.jpg photo-1600.jpg; do
  b=${f%.*}
  for m in "" "--mono"; do
    suffix=${m:+-mono}
    echo "== $f $m"
    "$EXE" --cli bench-print BanTest/speed/inputs/$f --to-file "BanTest/speed/out/$TAG-$b$suffix.pdf" --repeat $REP $m 2>&1 | grep -E "^RUN|WARM"
  done
done
