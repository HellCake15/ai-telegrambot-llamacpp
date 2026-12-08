#!/usr/bin/env bash
# =====================================================================
#  Менеджер моделей llama.cpp с переключением на лету.
#
#  Бот (секция Server в appsettings.json) вызывает этот скрипт так:
#    <скрипт> json          → список моделей в JSON
#    <скрипт> use <N|имя>   → выбрать модель
#    <скрипт> start-bg      → перезапустить сервер с выбранной моделью в фоне
#
#  Команды:
#    ./start_qwen4.sh               запустить выбранную модель
#    ./start_qwen4.sh list          показать все найденные модели
#    ./start_qwen4.sh json          список моделей в JSON (для бота)
#    ./start_qwen4.sh status        запущен ли сервер и какая модель
#    ./start_qwen4.sh use <N|имя>   выбрать модель (номер или часть имени)
#    ./start_qwen4.sh <N|имя>       выбрать и запустить (перезапустит сервер)
#    ./start_qwen4.sh start-bg      перезапустить сервер в фоне
#    ./start_qwen4.sh stop          остановить запущенный сервер
#
#  Переменные окружения:
#    LLAMA_BIN=<путь>   бинарник llama.cpp      (по умолчанию ~/.llama-app/llama)
#    CACHE_ROOTS="..."  каталоги с *.gguf через пробел
#    CTX=<токенов>      размер контекста        (по умолчанию 131072)
#    PORT=<порт>        порт сервера            (по умолчанию 9931)
#    HOST=<адрес>       адрес прослушивания     (по умолчанию 127.0.0.1)
#    EXTRA_ARGS="..."   дополнительные флаги llama.cpp
#
#  Модели ищутся автоматически: каталог с *.gguf считается одной моделью,
#  а mmproj-*.gguf рядом подключается как зрение (vision).
# =====================================================================
set -euo pipefail

LLAMA="${LLAMA_BIN:-$HOME/.llama-app/llama}"
CACHE_ROOTS="${CACHE_ROOTS:-$HOME/.cache/llama.cpp $HOME/models}"
STATE_FILE="${STATE_FILE:-$HOME/.llama_current_model}"
PID_FILE="${PID_FILE:-$HOME/.llama_current.pid}"
LOG_FILE="${LOG_FILE:-$HOME/logs/serve.log}"
CTX="${CTX:-131072}"
PORT="${PORT:-9931}"
HOST="${HOST:-127.0.0.1}"
EXTRA_ARGS="${EXTRA_ARGS:-}"

# ---------- поиск моделей ----------
declare -A MAIN MMPROJ
declare -a DIRS=()

find_all() {
  local root
  for root in $CACHE_ROOTS; do
    [ -d "$root" ] && find "$root" \( -type f -o -type l \) -name '*.gguf' 2>/dev/null
  done
}

scan() {
  MAIN=(); MMPROJ=(); DIRS=()
  local f dir base
  while IFS= read -r f; do
    dir=$(dirname "$f"); base=$(basename "$f")
    case "$base" in
      *mmproj*)
        MMPROJ["$dir"]="$f" ;;
      *)
        # при разделении на части отдаём предпочтение файлу 00001-of-
        if [ -z "${MAIN[$dir]:-}" ] || [[ "$base" == *00001-of-* ]]; then
          MAIN["$dir"]="$f"
        fi ;;
    esac
  done < <(find_all | sort)

  mapfile -t DIRS < <(printf '%s\n' "${!MAIN[@]}" | sort)
}

model_name() {
  # models--AUTHOR--NAME/snapshots/HASH/file.gguf  ->  AUTHOR/NAME
  local dir="$1"
  if [[ "$dir" == *"/models--"*"/snapshots/"* ]]; then
    local repo="${dir#*"/models--"}"
    repo="${repo%%"/snapshots"/*}"
    echo "${repo%%--*}/${repo#*--}"
  else
    basename "$dir"
  fi
}

list_models() {
  local i=1 cur d mark mm
  cur=$(cat "$STATE_FILE" 2>/dev/null || true)
  if [ "${#DIRS[@]}" -eq 0 ]; then
    echo "Модели не найдены в каталогах: $CACHE_ROOTS"
    return 1
  fi
  echo "Найденные модели:"
  for d in "${DIRS[@]}"; do
    mark=""; [ "$d" = "$cur" ] && mark="  ← текущая"
    mm="";   [ -n "${MMPROJ[$d]:-}" ] && mm=" [vision]"
    printf "  %2d) %s%s%s\n" "$i" "$(model_name "$d")" "$mm" "$mark"
    i=$((i+1))
  done
}

select_model() {
  local arg="$1" d chosen="" matches=0
  if [[ "$arg" =~ ^[0-9]+$ ]]; then
    d="${DIRS[$((arg-1))]:-}"
    [ -n "$d" ] || { echo "❌ Нет модели с номером $arg"; exit 1; }
    chosen="$d"
  else
    for d in "${DIRS[@]}"; do
      if [[ "$(model_name "$d")" == *"$arg"* ]]; then
        chosen="$d"; matches=$((matches+1))
      fi
    done
    [ -n "$chosen" ] || { echo "❌ Модель '$arg' не найдена"; exit 1; }
    [ "$matches" -gt 1 ] && echo "⚠️  Найдено несколько совпадений, выбрана первая"
  fi
  echo "$chosen" > "$STATE_FILE"
  echo "✅ Выбрана модель: $(model_name "$chosen")"
}

server_pid() {
  local pid
  pid=$(cat "$PID_FILE" 2>/dev/null || true)
  if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
    echo "$pid"; return 0
  fi
  # резервный поиск по командной строке
  pgrep -f "$LLAMA serve" 2>/dev/null | head -1
}

stop_server() {
  local pid
  pid=$(server_pid || true)
  if [ -n "$pid" ]; then
    kill "$pid" 2>/dev/null || true
    for _ in $(seq 1 20); do
      kill -0 "$pid" 2>/dev/null || break
      sleep 0.5
    done
    kill -9 "$pid" 2>/dev/null || true
    rm -f "$PID_FILE"
    echo "🛑 Сервер остановлен"
  else
    echo "Сервер не запущен"
  fi
}

# JSON-список моделей для телеграм-бота: [{id,name,vision,current}, ...]
print_json() {
  local i=1 cur d name vision current first=1
  cur=$(cat "$STATE_FILE" 2>/dev/null || true)
  printf '['
  for d in "${DIRS[@]}"; do
    name=$(model_name "$d")
    vision=false; [ -n "${MMPROJ[$d]:-}" ] && vision=true
    current=false; [ "$d" = "$cur" ] && current=true
    [ "$first" -eq 0 ] && printf ','
    first=0
    name=${name//\\/\\\\}
    name=${name//\"/\\\"}
    printf '{"id":%d,"name":"%s","vision":%s,"current":%s}' "$i" "$name" "$vision" "$current"
    i=$((i+1))
  done
  printf ']\n'
}

status_cmd() {
  local cur pid running=no
  cur=$(cat "$STATE_FILE" 2>/dev/null || true)
  pid=$(server_pid || true)
  [ -n "$pid" ] && running=yes
  echo "running=$running"
  [ -n "$pid" ] && echo "pid=$pid"
  if [ -n "$cur" ]; then echo "current=$(model_name "$cur")"; else echo "current=none"; fi
}

# Остановить сервер и запустить выбранную модель в фоне (для бота).
start_bg() {
  mkdir -p "$(dirname "$LOG_FILE")"
  stop_server >/dev/null 2>&1 || true
  sleep 1
  nohup "$0" start >> "$LOG_FILE" 2>&1 &
  echo "🚀 Запуск в фоне (pid $!), лог: $LOG_FILE"
}

start_server() {
  local dir="${1:-}"
  [ -n "$dir" ] || dir=$(cat "$STATE_FILE" 2>/dev/null || true)
  if [ -z "$dir" ] || [ -z "${MAIN[$dir]:-}" ]; then
    echo "Модель не выбрана. Список доступных:"
    list_models || true
    echo
    echo "Запуск:  $0 list | use <N|имя> | <N|имя>"
    exit 1
  fi

  local model="${MAIN[$dir]}" mm="${MMPROJ[$dir]:-}"
  local args=(serve -m "$model"
    -cmoe -ngl all -lzm on -np 1 -c "$CTX" -fa on -ctk q4_0 -ctv q4_0
    --host "$HOST" --port "$PORT")

  if [ -n "$mm" ]; then
    args+=(--mmproj "$mm")
  fi

  # shellcheck disable=SC2206
  [ -n "$EXTRA_ARGS" ] && args+=($EXTRA_ARGS)

  echo "🚀 Запуск: $(model_name "$dir")"
  [ -n "$mm" ] && echo "   + vision (mmproj: $(basename "$mm"))"
  echo "   ctx=$CTX  host=$HOST  port=$PORT"
  echo $$ > "$PID_FILE"
  exec "$LLAMA" "${args[@]}"
}

# ---------- main ----------
cmd="${1:-start}"
case "$cmd" in
  list|ls)
    scan; list_models ;;
  json)
    scan; print_json ;;
  status)
    status_cmd ;;
  start-bg)
    start_bg ;;
  use)
    [ $# -ge 2 ] || { echo "Использование: $0 use <N|имя>"; exit 1; }
    scan; select_model "$2" ;;
  stop)
    stop_server ;;
  start)
    scan
    if [ $# -ge 2 ]; then
      select_model "$2"
      start_server "$(cat "$STATE_FILE")"
    else
      start_server
    fi ;;
  -h|--help|help)
    sed -n '2,30p' "$0" ;;
  *)
    # всё остальное считаем номером/именем модели: выбрать и запустить
    scan; select_model "$cmd"; start_server "$(cat "$STATE_FILE")" ;;
esac
