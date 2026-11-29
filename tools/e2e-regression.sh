#!/bin/bash
# 示例端到端回归：起服务端（后台）→ 跑客户端（前台，限时）→ 收割输出。
# 判定：客户端输出里出现预期业务痕迹即通过。
#
# 用法：bash tools/e2e-regression.sh

set -u
cd "$(dirname "$0")/.." || exit 1

PASS=0
FAIL=0
FAILED_CASES=()

start_server() {
  local dir="$1"; shift
  ( cd "$dir" && exec dotnet run --no-build -c Debug -- "$@" ) > /tmp/e2e-server.log 2>&1 &
  echo $!
}

wait_port() {
  local port="$1" deadline=$((SECONDS + 60))
  while [ $SECONDS -lt $deadline ]; do
    if (echo > /dev/tcp/127.0.0.1/"$port") 2>/dev/null; then return 0; fi
    sleep 0.3
  done
  return 1
}

# 按端口找监听进程的 PID（Windows netstat 输出）。
pid_on_port() {
  netstat -ano 2>/dev/null | grep -E "TCP.*:$1 .*LISTENING" | awk '{print $NF}' | head -1
}

# 结束服务端：先按 PID 树，再按端口兜底。
# `dotnet run` 会派生子进程，Git Bash 的 pkill -P 抓不到真实监听者，
# 不兜底就会把端口留到下一次运行，表现为「端口只允许使用一次」。
kill_tree() {
  local pid="$1" port="${2:-}"
  pkill -P "$pid" 2>/dev/null
  kill "$pid" 2>/dev/null
  wait "$pid" 2>/dev/null

  if [ -n "$port" ]; then
    local owner; owner=$(pid_on_port "$port")
    if [ -n "$owner" ]; then
      taskkill //F //PID "$owner" > /dev/null 2>&1
    fi
    # 等端口真正释放（TIME_WAIT 不算占用）
    local deadline=$((SECONDS + 10))
    while [ $SECONDS -lt $deadline ] && [ -n "$(pid_on_port "$port")" ]; do sleep 0.3; done
  fi
}

# run_case <名称> <服务端目录或 -> <服务端参数> <客户端目录> <客户端参数> <期望> <端口>
run_case() {
  local name="$1" sdir="$2" sargs="$3" cdir="$4" cargs="$5" expect="$6" port="$7"

  echo "──────── $name ────────"

  # 预检：端口被占用时直接判失败并指明原因，而不是让服务端 bind 失败后
  # 客户端连到「别人的」端口上得到误导性结果。
  local busy; busy=$(pid_on_port "$port")
  if [ -n "$busy" ]; then
    echo "  ✘ 端口 $port 已被 PID $busy 占用（上一轮残留？）"
    FAIL=$((FAIL + 1)); FAILED_CASES+=("$name:端口占用")
    return
  fi

  local spid=""
  if [ "$sdir" != "-" ]; then
    spid=$(start_server "$sdir" $sargs)
    if ! wait_port "$port"; then
      echo "  ✘ 服务端未在 60s 内监听 $port"
      kill_tree "$spid" "$port"
      FAIL=$((FAIL + 1)); FAILED_CASES+=("$name:服务端未就绪")
      return
    fi
    echo "  ✓ 服务端就绪（$port）"
  fi

  local out rc
  out=$( cd "$cdir" && timeout 90 dotnet run --no-build -c Debug -- $cargs 2>&1 )
  rc=$?

  [ -n "$spid" ] && kill_tree "$spid" "$port"

  if echo "$out" | grep -qE "$expect"; then
    echo "  ✓ 客户端输出匹配：$expect"
    PASS=$((PASS + 1))
  else
    echo "  ✘ 未匹配：$expect（退出码 $rc）"
    echo "$out" | tail -30 | sed 's/^/    | /'
    if [ -n "$spid" ]; then
      echo "  --- 服务端日志 ---"
      tail -15 /tmp/e2e-server.log | sed 's/^/    | /'
    fi
    FAIL=$((FAIL + 1)); FAILED_CASES+=("$name")
  fi
}

echo "════════ 示例端到端回归 ════════"
echo "开始：$(date '+%H:%M:%S')"
echo

# 104：服务端 2404 + 客户端
run_case "104 服务端↔客户端（总召唤/命令/时钟）" \
  "examples/104/cs104-server" "" \
  "examples/104/cs104-client1" "" \
  "Interrogation|ACTIVATION|INTERROGATED|Total" \
  2404

# 104：自带服务端的等待确认示例（24104）
run_case "104 命令等待确认（自包含）" \
  "-" "" \
  "examples/104/cs104-waitasync-command" "" \
  "确认|Confirmed|confirm|Timeout|超时|成功" \
  24104

# 103 FT1.2 over TCP
run_case "103 从站↔主站（FT1.2 over TCP）" \
  "examples/103/cs103-slave-tcp" "" \
  "examples/103/cs103-master-tcp" "" \
  "召唤|复位|测量|ASDU|链路" \
  2406

# 103 over 104（许继）：从站模拟器 2403 + 验收工具
run_case "103 许继 APDU 主站↔从站" \
  "examples/103/cs103-slave-xuji" "2403" \
  "examples/103/cs103-xuji-interop" "2403" \
  "通过|PASS|✓|定值" \
  2403

# 101 平衡式 over TCP（与 104 共用 2404，必须串行跑）
run_case "101 从站↔主站（平衡式 over TCP）" \
  "examples/101/cs101-slave-tcp" "" \
  "examples/101/cs101-master-tcp" "" \
  "ACTIVATION_CON|INTERROGATED|TYPEID" \
  2404

echo
echo "════════ 结果 ════════"
echo "通过 $PASS，失败 $FAIL"
if [ $FAIL -gt 0 ]; then
  printf '失败用例：%s\n' "${FAILED_CASES[@]}"
  exit 1
fi
echo "结束：$(date '+%H:%M:%S')"
