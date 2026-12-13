#!/usr/bin/env bash
# =====================================================================
#  start-models.sh — простой запуск моделей llama.cpp в фоне
#
#  Команды:
#    ./start-models.sh list             список найденных моделей
#    ./start-models.sh use <N|имя>      выбрать модель по умолчанию
#    ./start-models.sh start [N|имя|путь]  запустить в фоне
#    ./start-models.sh stop             остановить сервер
#    ./start-models.sh restart [N|имя]  перезапустить
#    ./start-models.sh status           pid, порт и ответ /v1/models
#    ./start-models.sh logs [-f]        лог сервера (по умолчанию 50 строк)
#    ./start-models.sh                  то же, что status
#
#  Переменные окружения:
#    PORT=9931            порт сервера
#    CTX=131072           размер контекста
#    LLAMA=~/.llama-app/llama
#    MODELS_DIR=~/models  где искать модели (плюс кэши HuggingFace)
#    EXTRA="--foo"        дополнительные флаги llama serve
#
#  Каталог с *.gguf считается одной моделью; mmproj-*.gguf рядом
#  подключается как зрение. Модель выбирается номером или частью имени.
# =====================================================================
set -euo pipefail

LLAMA="${LLAMA:-$HOME/.llama-app/llama}"
MODELS_DIR="${MODELS_DIR:-$HOME/models}"
STATE="$HOME/.models_bg_current"
PIDFILE="$HOME/.models_bg.pid"
LOG="${LOG:-$HOME/logs/serve.log}"
CTX="${CTX:-131072}"
PORT="${PORT:-9931}"

# ---------- поиск моделей ----------
declare -a NAMES=() FILES=() VISION=()

find_all() {
  local r
  for r in "$MODELS_DIR" \
           "$HOME/papochka/localfolder/ssd/cache" \
           "$HOME/papochka/localfolder/ssd/aimodels" \
           "$HOME/.cache/llama.cpp"; do
    [ -d "$r" ] && find "$r" \( -type f -o -type l \) -name '*.gguf' 2>/dev/null
  done
}

# главный .gguf в каталоге (первый шард, без mmproj)
main_gguf_in_dir() {
  find "$1" -maxdepth 1 \( -type f -o -type l \) -name '*.gguf' \
       ! -name '*mmproj*' 2>/dev/null | sort -V | head -1
}

mmproj_in_dir() {
  find "$1" -maxdepth 1 \( -type f -o -type l \) -name '*mmproj*' 2>/dev/null | head -1
}

scan() {
  local -A mmproj_of=() seen=()
  local f dir base name
  NAMES=(); FILES=(); VISION=()

  while IFS= read -r f; do
    [ -n "$f" ] || continue
    dir=$(dirname "$f"); base=$(basename "$f")
    case "$base" in
      *mmproj*) mmproj_of["$dir"]="$f"; continue ;;
    esac
    # многочастные модели: берём только первый шард
    if [[ "$base" =~ -[0-9]+-of-[0-9]+\.gguf$ ]] && [[ ! "$base" =~ -00001-of- ]]; then
      continue
    fi
    if [[ "$dir" == *"/models--"*"/snapshots/"* ]]; then
      local repo="${dir#*"/models--"}"
      repo="${repo%%"/snapshots"/*}"
      name="${repo%%--*}/${repo#*--}"
      [ -n "${seen[$dir]:-}" ] && continue
      seen["$dir"]=1
    else
      name="${base%.gguf}"
    fi
    NAMES+=("$name"); FILES+=("$f"); VISION+=("")
  done < <(find_all | sort -V)

  local i
  for i in "${!FILES[@]}"; do
    dir=$(dirname "${FILES[$i]}")
    if [ -n "${mmproj_of[$dir]:-}" ]; then
      VISION[$i]="${mmproj_of[$dir]}"
    fi
  done
  return 0
}

current_path() {
  [ -s "$STATE" ] && cat "$STATE" || true
}

list_models() {
  if [ "${#FILES[@]}" -eq 0 ]; then
    echo "Модели не найдены ($MODELS_DIR и кэши)."
    return 1
  fi
  local cur i mm mark
  cur=$(current_path)
  echo "Найденные модели:"
  for i in "${!FILES[@]}"; do
    mark=""; [ "${FILES[$i]}" = "$cur" ] && mark="  ← текущая"
    mm="";   [ -n "${VISION[$i]:-}" ] && mm=" [vision]"
    printf "  %2d) %s%s%s\n" "$((i+1))" "${NAMES[$i]}" "$mm" "$mark"
  done
}

# номер/часть имени -> индекс в массивах
pick() {
  local arg="$1" i
  if [[ "$arg" =~ ^[0-9]+$ ]]; then
    i=$((arg-1))
    [ "$i" -ge 0 ] && [ "$i" -lt "${#FILES[@]}" ] && { echo "$i"; return 0; }
    return 1
  fi
  for i in "${!FILES[@]}"; do
    if [[ "${NAMES[$i]}" == *"$arg"* ]]; then echo "$i"; return 0; fi
  done
  return 1
}

find_index_by_path() {
  local p="$1" i
  for i in "${!FILES[@]}"; do
    [ "${FILES[$i]}" = "$p" ] && { echo "$i"; return 0; }
  done
  return 1
}

# ---------- сервер ----------
server_pid() {
  local pid=""
  if [ -s "$PIDFILE" ]; then
    pid=$(cat "$PIDFILE" 2>/dev/null || true)
    if [ -n "$pid" ] && alive "$pid"; then echo "$pid"; return 0; fi
  fi
  pid=$(pgrep -f "$LLAMA serve" 2>/dev/null | head -1 || true)
  [ -n "$pid" ] && echo "$pid"
}

# процесс жив (зомби не считается)
alive() {
  local st
  st=$(ps -o stat= -p "$1" 2>/dev/null || true)
  [ -n "$st" ] && [[ "$st" != *Z* ]]
}

server_running() { [ -n "$(server_pid)" ]; }

stop_server() {
  local pid
  pid=$(server_pid || true)
  if [ -z "$pid" ]; then
    rm -f "$PIDFILE"
    echo "Сервер не запущен"
    return 0
  fi
  kill "$pid" 2>/dev/null || true
  local n=0
  while alive "$pid" && [ "$n" -lt 100 ]; do sleep 0.1; n=$((n+1)); done
  kill -9 "$pid" 2>/dev/null || true
  pkill -f "$LLAMA serve" 2>/dev/null || true
  rm -f "$PIDFILE"
  echo "🛑 Сервер остановлен (pid $pid)"
}

start_server() {
  local arg="${1:-}" idx="" path="" mm=""

  scan
  if server_running; then
    echo "⚠️  Сервер уже запущен (pid $(server_pid)). Сначала: $0 stop"
    exit 1
  fi

  if [ -n "$arg" ]; then
    if [ -d "$arg" ]; then
      path=$(main_gguf_in_dir "$arg")
      mm=$(mmproj_in_dir "$arg")
      [ -n "$path" ] || { echo "❌ В каталоге нет *.gguf: $arg"; exit 1; }
    elif [ -f "$arg" ]; then
      path="$arg"
      mm=$(mmproj_in_dir "$(dirname "$arg")")
    elif idx=$(pick "$arg"); then
      path="${FILES[$idx]}"; mm="${VISION[$idx]:-}"
    else
      echo "❌ Модель '$arg' не найдена."
      list_models
      exit 1
    fi
  elif [ -s "$STATE" ] && [ -f "$(current_path)" ]; then
    path=$(current_path)
    idx=$(find_index_by_path "$path" || true)
    [ -n "$idx" ] && mm="${VISION[$idx]:-}"
  elif [ -s "$HOME/.qwen4_current_model" ] && [ -d "$(cat "$HOME/.qwen4_current_model")" ]; then
    # подхватываем модель, выбранную в start_qwen4.sh
    path=$(main_gguf_in_dir "$(cat "$HOME/.qwen4_current_model")")
    mm=$(mmproj_in_dir "$(cat "$HOME/.qwen4_current_model")")
  elif [ "${#FILES[@]}" -eq 1 ]; then
    path="${FILES[0]}"; mm="${VISION[0]:-}"
  else
    echo "Модель не выбрана. Доступные:"
    list_models
    echo
    echo "Запуск:  $0 start <N|имя>"
    exit 1
  fi

  [ -f "$path" ] || { echo "❌ Файл модели не найден: $path"; exit 1; }
  mkdir -p "$(dirname "$LOG")"

  local args=(serve -m "$path"
    -cmoe -ngl all -lzm on -np 1 -c "$CTX" -fa on -ctk q4_0 -ctv q4_0
    --host 0.0.0.0 --port "$PORT")
  if [ -n "$mm" ]; then
    args+=(--mmproj "$mm")
  else
    args+=(--no-mmproj)
  fi
  # shellcheck disable=SC2206
  [ -n "${EXTRA:-}" ] && args+=(${EXTRA})

  local shown="${path##*/}"
  echo "🚀 Запуск: ${shown%.gguf}"
  [ -n "$mm" ] && echo "   + vision: $(basename "$mm")"
  echo "   ctx=$CTX  port=$PORT  лог: $LOG"

  nohup "$LLAMA" "${args[@]}" </dev/null >> "$LOG" 2>&1 &
  local pid=$!
  echo "$pid" > "$PIDFILE"

  sleep 2
  if ! alive "$pid"; then
    echo "❌ Модель не запустилась. Последние строки лога:"
    tail -n 15 "$LOG" || true
    rm -f "$PIDFILE"
    exit 1
  fi
  echo "$path" > "$STATE"
  echo "✅ Запущен в фоне (pid $pid). Модель грузится — проверь: $0 status"
}

status_cmd() {
  local pid
  pid=$(server_pid || true)
  if [ -n "$pid" ]; then
    echo "сервер:  запущен (pid $pid)"
  else
    echo "сервер:  остановлен"
  fi
  echo "порт:    $PORT"
  echo "лог:     $LOG"

  local json
  json=$(curl -s --max-time 2 "http://127.0.0.1:$PORT/v1/models" || true)
  if [ -z "$json" ]; then
    echo "API:     не отвечает (грузится или выключен)"
    return 0
  fi
  echo "API:     отвечает"
  printf '%s' "$json" | python3 -c '
import json, sys
try:
    data = json.load(sys.stdin)
except Exception:
    raise SystemExit
for m in data.get("data", []):
    print("модель: ", m.get("id"))
' 2>/dev/null || true
}

logs_cmd() {
  mkdir -p "$(dirname "$LOG")"
  touch "$LOG"
  if [ "${1:-}" = "-f" ]; then
    tail -n 100 -f "$LOG"
  else
    tail -n "${LINES:-50}" "$LOG"
  fi
}

use_cmd() {
  local idx
  scan
  if [ "${#FILES[@]}" -eq 0 ]; then echo "Модели не найдены."; exit 1; fi
  if idx=$(pick "$1"); then
    echo "${FILES[$idx]}" > "$STATE"
    echo "✅ Выбрана: ${NAMES[$idx]}"
  else
    echo "❌ Модель '$1' не найдена."
    list_models
    exit 1
  fi
}

# ---------- main ----------
cmd="${1:-status}"
case "$cmd" in
  list|ls)      scan; list_models ;;
  use)          [ $# -ge 2 ] || { echo "Использование: $0 use <N|имя>"; exit 1; }
                use_cmd "$2" ;;
  start)        start_server "${2:-}" ;;
  stop)         stop_server ;;
  restart)      stop_server; sleep 1; start_server "${2:-}" ;;
  status)       scan; status_cmd ;;
  logs)         logs_cmd "${2:-}" ;;
  -h|--help|help) sed -n '2,26p' "$0" ;;
  *)            echo "Неизвестная команда: $cmd"; echo "Справка: $0 help"; exit 1 ;;
esac
