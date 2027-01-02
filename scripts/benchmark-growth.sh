#!/usr/bin/env bash
# 長期資料量評估：以固定種子的假資料量測延遲、記憶體與容量，報告寫入 artifacts/benchmarks/。
# 只使用新建的暫存資料庫與本機測試服務，不接受既有資料庫、網址或憑證。
#
#   scripts/benchmark-growth.sh [--size small|medium|large|all] [--seed 整數] [--baseline 報告.json]
#
# 退出碼：0 完整，1 結果不完整或量測失敗，2 參數無效
set -euo pipefail
cd "$(dirname "$0")/.."

usage() { echo "$1" >&2; echo "用法：scripts/benchmark-growth.sh [--size small|medium|large|all] [--seed 整數] [--baseline 報告.json]" >&2; exit 2; }

size=all seed=20261222 baseline=
while (($#)); do
    (($# >= 2)) || usage "$1 無效，或缺少值。"
    case $1 in
        --size) size=$2 ;;
        --seed) seed=$2 ;;
        --baseline) baseline=$2; [[ -n $baseline ]] || usage "--baseline 不可為空白。" ;;
        *) usage "不支援 $1。評估只使用假資料，不可指定量測目標。" ;;
    esac
    shift 2
done
case $size in
    all) sizes='small medium large' ;;
    small | medium | large) sizes=$size ;;
    *) usage "--size 須為 small、medium、large 或 all。" ;;
esac
[[ $seed =~ ^(0|[1-9][0-9]{0,8})$ ]] || usage "--seed 須為 0 至 999999999 的整數。"
if [[ -n $baseline ]]; then
    [[ $baseline == *.json && -f $baseline ]] || usage "--baseline 須為本機的 .json 報告。"
    jq -e '.kind == "nextcuex-growth" and .formatVersion == 1 and .status == "complete"' "$baseline" > /dev/null 2>&1 ||
        usage "--baseline 不是完整的報告，或格式不同（需要 jq 檢查）。"
    baseline=$(realpath "$baseline")
fi

# 測試服務也會讀取環境變數，移除後才不會用到操作者為其他用途設定的路徑或憑證
while read -r name; do unset "$name"; done < <(compgen -e | grep -i '^NextCueX_' || true)

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
trap 'exit 130' INT TERM

commit=$(git rev-parse HEAD)
[[ -z $(git status --porcelain) ]] || commit+=-dirty
echo "建置 Release"
dotnet build --configuration Release --nologo --verbosity quiet

# 資料庫與瀏覽器的暫存檔都放在同一個目錄，中斷時才能一併清除
run() {
    env TMPDIR="$work" NEXTCUEX_GROWTH_WORK="$work" NEXTCUEX_GROWTH_SEED="$seed" NEXTCUEX_GROWTH_SIZES="$sizes" NEXTCUEX_GROWTH_COMMIT="$commit" \
        NEXTCUEX_GROWTH_BASELINE="$baseline" NEXTCUEX_GROWTH_OUTPUT="$PWD/artifacts/benchmarks" "$@" \
        dotnet test --configuration Release --no-build --nologo --filter "FullyQualifiedName~GrowthBenchmark"
}

result=0 broken=
for name in $sizes; do
    echo "量測 $name（為避開限流，每組約需 8 分鐘）"
    run NEXTCUEX_GROWTH_STAGE=measure NEXTCUEX_GROWTH_SIZE="$name" > "$work/$name.log" 2>&1 || { result=1 broken+="$name "; tail -n 40 "$work/$name.log" >&2; }
done
run NEXTCUEX_GROWTH_STAGE=publish NEXTCUEX_GROWTH_BROKEN="$broken" > "$work/publish.log" 2>&1 || result=1
if [[ -f $work/summary.txt ]]; then
    cat "$work/summary.txt"
else
    result=1
    tail -n 40 "$work/publish.log" >&2
fi
exit "$result"
