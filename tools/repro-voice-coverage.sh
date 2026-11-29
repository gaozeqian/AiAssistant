#!/usr/bin/env bash
# 复现 Voice.Tests 在 --coverage 下的测试宿主崩溃（CodeCoverage 管道断开，退出码 7）。
#
# 用法: bash tools/repro-voice-coverage.sh [次数] [--help]
#   次数   默认 10，范围 1-50
# 退出码: 0 未复现 / 1 复现到崩溃 / 2 用法错误
#
# 判据: 单次运行中「failed: 0 但进程退出码非 0」即为覆盖率收集器崩溃，不是测试失败。
set -euo pipefail

usage() {
  cat <<'EOF'
用法: bash tools/repro-voice-coverage.sh [次数]

在 --coverage 下重复运行 AiAssistant.Voice.Tests，统计测试宿主崩溃次数。
崩溃判据: 0 个测试失败但进程退出码非 0（CodeCoverage 管道断开）。

退出码: 0 未复现 / 1 复现到崩溃 / 2 用法错误
EOF
}

case "${1:-}" in
  -h|--help) usage; exit 0 ;;
esac

RUNS="${1:-10}"
if ! [[ "$RUNS" =~ ^[0-9]+$ ]] || (( RUNS < 1 || RUNS > 50 )); then
  usage >&2
  exit 2
fi

REPO_ROOT="$(git rev-parse --show-toplevel)"
cd "$REPO_ROOT"

COVERAGE_DIR="$REPO_ROOT/artifacts/test-results/coverage"
mkdir -p "$COVERAGE_DIR"
CRASHES=0

for ((i = 1; i <= RUNS; i++)); do
  LOG="$REPO_ROOT/artifacts/tmp/voice-coverage-$i.log"
  mkdir -p "$(dirname "$LOG")"

  set +e
  dotnet test tests/AiAssistant.Voice.Tests/AiAssistant.Voice.Tests.csproj -c Release \
    --coverage --coverage-output-format cobertura \
    --coverage-output "$COVERAGE_DIR/voice-$i.cobertura.xml" >"$LOG" 2>&1
  code=$?
  set -e

  failed=$(grep -E '^  failed: ' "$LOG" | awk '{print $2}' | tail -1)
  failed=${failed:-0}

  if (( code != 0 && failed == 0 )); then
    CRASHES=$((CRASHES + 1))
    echo "run $i: COLLECTOR CRASH (exit=$code, failed=0) -> $LOG"
  elif (( code != 0 )); then
    echo "run $i: TEST FAILURE (exit=$code, failed=$failed) -> $LOG"
  else
    echo "run $i: ok"
  fi
done

echo "---"
echo "runs=$RUNS collectorCrashes=$CRASHES"
if (( CRASHES > 0 )); then
  echo "复现成功：该 flake 存在，CI 需要对这一 step 做重试并记录计数，而不是直接判红。"
  exit 1
fi

echo "未复现：当前环境下该 flake 未出现，建议在 CI 的同一镜像上再跑一轮。"
exit 0
