#!/usr/bin/env bash
# Собирает релизные архивы под Linux и Windows в publish/release.
#   ./scripts/build-release.sh [версия]
set -euo pipefail

VERSION="${1:-1.0.0}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="$ROOT/publish/release"
NAME="ai-telegram-bot-$VERSION"

cd "$ROOT"
rm -rf "$OUT"
mkdir -p "$OUT"

# ImageSharp 3.x проверяет лицензию только в Release, поэтому публикуем
# Debug-конфигурацию, но с включённой оптимизацией (поведение как у Release).
PUBLISH_ARGS=(
  -c Debug
  --self-contained true
  -p:Optimize=true
  -p:PublishSingleFile=true
  -p:IncludeNativeLibrariesForSelfExtract=true
  -p:EnableCompressionInSingleFile=true
  -p:DebugType=none
)

for RID in linux-x64 win-x64; do
  echo "▶ $RID"
  STAGE="$OUT/$NAME-$RID"
  dotnet publish -r "$RID" "${PUBLISH_ARGS[@]}" -o "$STAGE"

  # в архив кладём конфиг-шаблон, инструкцию и скрипт моделей
  cp "$ROOT/appsettings.json" "$STAGE/appsettings.json"
  cp "$ROOT/README.md" "$STAGE/README.md"
  mkdir -p "$STAGE/scripts"
  cp "$ROOT/scripts/ai-telegram-bot.service" "$STAGE/scripts/ai-telegram-bot.service"
  cp "$ROOT/scripts/start-models.sh" "$STAGE/scripts/start-models.sh"
  chmod +x "$STAGE/scripts/start-models.sh"

  # убираем отладочные артефакты
  rm -f "$STAGE"/*.pdb

  ARCHIVE="$OUT/$NAME-$RID.zip"
  (cd "$OUT" && zip -qr "$(basename "$ARCHIVE")" "$(basename "$STAGE")")
  rm -rf "$STAGE"
  echo "✅ $ARCHIVE"
done

echo
ls -lh "$OUT"
