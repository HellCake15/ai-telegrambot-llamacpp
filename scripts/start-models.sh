#!/usr/bin/env bash
# =====================================================================
#  start-models.sh — запуск всех моделей llama.cpp через роутер
#
#  Скрипт находит все *.gguf (включая кэши HuggingFace), собирает
#  пресет llama.cpp и поднимает ОДИН сервер в режиме роутера:
#  модели грузятся по запросу, поэтому RAM не съедается сразу.
#
#  Команды:
#    ./start-models.sh list             список найденных моделей
#    ./start-models.sh start            запустить роутер в фоне (все модели)
#    ./start-models.sh stop             остановить сервер
#    ./start-models.sh restart          перезапустить
#    ./start-models.sh status           pid, порт и список /v1/models
#    ./start-models.sh logs [-f]        лог сервера (по умолчанию 50 строк)
#    ./start-models.sh preset           показать сгенерированный пресет
#    ./start-models.sh                  то же, что status
#
#  Переменные окружения:
#    PORT=9931            порт сервера
#    CTX=131072           размер контекста (для каждой модели)
#    LLAMA=~/.llama-app/llama
#    MODELS_DIR=~/models  где искать модели (плюс кэши HuggingFace)
#    EXTRA="--foo"        дополнительные флаги llama serve
#
#  Каждый *.gguf считается моделью; шарды (-00002-of-...) склеиваются,
#  mmproj-*.gguf из того же каталога подключается как зрение.
# =====================================================================
set -euo pipefail

LLAMA="${LLAMA:-$HOME/.llama-app/llama}"
MODELS_DIR="${MODELS_DIR:-$HOME/models}"
PRESET="$HOME/.llama-models.ini"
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

mmproj_in_dir() {
  find "$1" -maxdepth 1 \( -type f -o -type l \) -name '*mmproj*' 2>/dev/null | head -1
}

# имя модели: для кэша HF — репозиторий, иначе имя файла
model_name_for() {
  local dir="$1" base="$2" name
  if [[ "$dir" == *"/models--"*"/snapshots/"* ]]; then
    local repo="${dir#*"/models--"}"
    repo="${repo%%"/snapshots"/*}"
    name="${repo%%--*}/${repo#*--}"
  else
    name="${base%.gguf}"
  fi
  # убираем суффикс шарда -00001-of-00002
  name=$(printf '%s' "$name" | sed -E 's/-[0-9]+-of-[0-9]+$//')
  echo "$name"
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
    # одна модель на каталог кэша
    if [ -n "${seen[$dir]:-}" ]; then continue; fi
    seen["$dir"]=1

    name=$(model_name_for "$dir" "$base")
    NAMES+=("$name"); FILES+=("$f"); VISION+=("${mmproj_of[$dir]:-}")
  done < <(find_all | sort -V)

  # mmproj мог встретиться после модели — добираем
  local i
  for i in "${!FILES[@]}"; do
    if [ -z "${VISION[$i]:-}" ]; then
      dir=$(dirname "${FILES[$i]}")
      VISION[$i]=$(mmproj_in_dir "$dir")
    fi
  done
  return 0
}

list_models() {
  if [ "${#FILES[@]}" -eq 0 ]; then
    echo "Модели не найдены ($MODELS_DIR и кэши)."
    return 1
  fi
  echo "Найденные модели (${#FILES[@]}):"
  local i mm
  for i in "${!FILES[@]}"; do
    mm=""; [ -n "${VISION[$i]:-}" ] && mm=" [vision]"
    printf "  %2d) %s%s\n" "$((i+1))" "${NAMES[$i]}" "$mm"
  done
}

# ---------- пресет ----------
# INI: [alias] / model = путь / mmproj = путь / ctx-size = N
sanitize_alias() {
  local s="$1"
  s=$(printf '%s' "$s" | tr '/\\' '--' | tr -cd '[:alnum:]._ -')
  s="${s#"${s%%[![:space:]]*}"}"
  s="${s%"${s##*[![:space:]]}"}"
  [ -n "$s" ] || s="model"
  echo "${s:0:64}"
}

write_preset() {
  scan
  [ "${#FILES[@]}" -gt 0 ] || { echo "❌ Модели не найдены."; exit 1; }

  local -A used=()
  mkdir -p "$(dirname "$PRESET")"
  local tmp="$PRESET.tmp"
  : > "$tmp"
  local i alias mm n
  for i in "${!FILES[@]}"; do
    alias=$(sanitize_alias "${NAMES[$i]}")
    n=2
    while [ -n "${used[$alias]:-}" ]; do
      alias="$(sanitize_alias "${NAMES[$i]}")($n)"; n=$((n+1))
    done
    used["$alias"]=1

    {
      echo "[$alias]"
      echo "model = ${FILES[$i]}"
      [ -n "${VISION[$i]:-}" ] && echo "mmproj = ${VISION[$i]}"
      echo "ctx-size = $CTX"
      echo
    } >> "$tmp"
  done
  mv "$tmp" "$PRESET"
  echo "$PRESET"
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
  if server_running; then
    echo "⚠️  Сервер уже запущен (pid $(server_pid)). Сначала: $0 stop"
    exit 1
  fi

  local preset
  preset=$(write_preset)

  mkdir -p "$(dirname "$LOG")"
  local args=(serve --models-preset "$preset" --models-max 1
    -cmoe -ngl all -lzm on -np 1 -fa on -ctk q4_0 -ctv q4_0
    --host 0.0.0.0 --port "$PORT" --props --slots --metrics)
  # shellcheck disable=SC2206
  [ -n "${EXTRA:-}" ] && args+=(${EXTRA})

  echo "🚀 Запуск роутера llama.cpp: ${#FILES[@]} модел(ей)"
  echo "   пресет: $preset"
  echo "   ctx=$CTX  port=$PORT  лог: $LOG"

  nohup "$LLAMA" "${args[@]}" </dev/null >> "$LOG" 2>&1 &
  local pid=$!
  echo "$pid" > "$PIDFILE"

  sleep 2
  if ! alive "$pid"; then
    echo "❌ Сервер не запустился. Последние строки лога:"
    tail -n 20 "$LOG" || true
    rm -f "$PIDFILE"
    exit 1
  fi
  echo "✅ Запущен в фоне (pid $pid). Модели грузятся по запросу — проверь: $0 status"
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
  echo "пресет:  $PRESET"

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
rows = data.get("data", [])
print("моделей: ", len(rows))
for m in rows:
    mods = (m.get("architecture") or {}).get("input_modalities") or []
    vision = " [vision]" if "image" in mods else ""
    print("  -", m.get("id"), vision)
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

# ---------- main ----------
cmd="${1:-status}"
case "$cmd" in
  list|ls)      scan; list_models ;;
  start)        start_server ;;
  stop)         stop_server ;;
  restart)      stop_server; sleep 1; start_server ;;
  status)       scan; status_cmd ;;
  logs)         logs_cmd "${2:-}" ;;
  preset)       scan; write_preset >/dev/null 2>&1 || true; echo "Пресет: $PRESET"; echo; cat "$PRESET" 2>/dev/null || echo "(ещё не создан — запусти $0 start)" ;;
  use)          echo "ℹ️  Роутер использует все модели сразу; выбор одной больше не нужен." ;;
  -h|--help|help) sed -n '2,26p' "$0" ;;
  *)            echo "Неизвестная команда: $cmd"; echo "Справка: $0 help"; exit 1 ;;
esac
