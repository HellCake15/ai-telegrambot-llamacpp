# ai-telegram-bot-llamacpp

Telegram-бот для общения с **локальной** нейросетью через [llama.cpp](https://github.com/ggml-org/llama.cpp).
Без облаков и подписок: модель крутится у тебя на машине, бот лишь передаёт запросы по
OpenAI-совместимому API.

<p align="center">
  <b>Whitelist по Telegram ID · зашифрованная история · несколько чатов · фото и видео · любой OpenAI-совместимый сервер по IP и порту</b>
</p>

---

## Возможности

- 🔐 **Доступ только для своих** — белый список Telegram ID, незнакомцам бот не отвечает.
- 💬 **Несколько чатов** — независимые диалоги с автозаголовками, переименованием и удалением.
- 🗄 **Шифрование истории** — сообщения хранятся в SQLite в зашифрованном виде (AES-256-GCM).
- 🖼 **Медиа** — фото и стикеры отправляются модели как картинка; GIF и видео разбираются
  на кадры через `ffmpeg`; поддержка зрения определяется у модели автоматически.
- 🌐 **Любой OpenAI-совместимый сервер** — бот подключается по IP и порту: llama.cpp,
  vLLM, LM Studio, text-generation-webui и т.п., локально или по сети.
- ⚙️ **Гибкая настройка** — JSON-конфиг, отдельный файл с секретами, переменные окружения,
  интерактивный мастер `--setup`.
- 🪶 **Self-contained** — для запуска не нужен .NET: в релизах готовые сборки под Linux и Windows.

---

## Быстрый старт

### 1. Подними llama.cpp

Боту нужен запущенный `llama-server` (он же `llama serve`) с OpenAI-совместимым API.
Минимальный пример:

```bash
llama-server -m /path/to/model.gguf --host 0.0.0.0 --port 9931 -c 8192
```

- `--host 127.0.0.1` — если бот запущен на той же машине;
- `--host 0.0.0.0` — если бот на другой машине и подключается по IP.

Проверка, что сервер отвечает:

```bash
curl http://127.0.0.1:9931/v1/models
```

### 2. Скачай релиз

Возьми архив из [Releases](https://github.com/HellCake15/ai-telegrambot-llamacpp/releases):

| Платформа | Файл |
|---|---|
| Linux x64 | `ai-telegram-bot-<версия>-linux-x64.zip` |
| Windows x64 | `ai-telegram-bot-<версия>-win-x64.zip` |

Распакуй в любую папку (например, `~/ai-telegram-bot` или `C:\ai-telegram-bot`).

### 3. Введи токен и свой ID

**Способ А — мастер настройки (проще всего):**

```bash
./ai-telegram-bot --setup        # Linux
ai-telegram-bot.exe --setup      # Windows (cmd/PowerShell)
```

Мастер спросит токен, Telegram ID и адрес llama.cpp. Ответы сохранятся в
`appsettings.local.json` рядом с ботом.

**Способ Б — вручную:** создай рядом с ботом файл `appsettings.local.json`:

```json
{
  "Bot": {
    "Token": "123456789:AAExampleTokenFromBotFather",
    "Whitelist": [ 123456789 ]
  },
  "Llama": {
    "BaseUrl": "http://127.0.0.1:9931"
  }
}
```

**Способ В — переменные окружения** (удобно для systemd/Docker):

```bash
export TELEGRAM_BOT_TOKEN="123456789:AA..."
export TELEGRAM_WHITELIST="123456789"
export LLAMA_BASE_URL="http://127.0.0.1:9931"
```

> Токен выдаёт [@BotFather](https://t.me/BotFather), свой Telegram ID можно узнать у
> [@userinfobot](https://t.me/userinfobot).

### 4. Запусти

```bash
./ai-telegram-bot          # Linux
ai-telegram-bot.exe        # Windows
```

В консоли появится `✅ Бот @имя запущен` — пиши боту в Telegram.

---

## Настройка

Приоритет источников (позже перекрывает раньше):

1. `appsettings.json` — шаблон из релиза, **без секретов**;
2. `appsettings.local.json` — твои личные настройки (создаётся `--setup`, в git не попадает);
3. переменные окружения — `TELEGRAM_BOT_TOKEN`, `TELEGRAM_WHITELIST`, `LLAMA_BASE_URL`, `LLAMA_API_KEY`.

### Параметры

| Секция | Поле | По умолчанию | Описание |
|---|---|---|---|
| `Bot` | `Token` | — | Токен от @BotFather |
| `Bot` | `Whitelist` | `[]` | Массив Telegram ID с доступом |
| `Bot` | `SystemPrompt` | «Ты — полезный ассистент…» | Системная роль модели |
| `Bot` | `DenyReplyEnabled` | `true` | Отвечать ли незнакомцам «доступ запрещён» |
| `Llama` | `BaseUrl` | `http://127.0.0.1:9931` | Адрес llama.cpp API |
| `Llama` | `ApiKey` | `""` | Ключ, если сервер требует авторизацию |
| `Llama` | `Model` | `""` | Имя модели; пусто = модель сервера по умолчанию |
| `Llama` | `TimeoutMinutes` | `10` | Таймаут одного запроса к модели |
| `ModelSupport` | `Images` | `true` | Разрешить отправку картинок |
| `ModelSupport` | `Videos` | `true` | Разрешить GIF/видео (нужен `ffmpeg`) |
| `ModelSupport` | `Audio` | `false` | Разрешить голосовые |
| `Storage` | `DbPath` | `data/chats.db` | Файл базы (относительно папки бота) |
| `Storage` | `KeyPath` | `data/encryption.key` | Ключ шифрования |
| `Storage` | `MaxContextMessages` | `20` | Сколько сообщений держать в контексте |

Относительные пути (`data/...`) считаются от каталога бота, а не от текущей папки —
бот можно запускать откуда угодно.

---

## Подключение к llama.cpp

Бот — это только Telegram-интерфейс: он отправляет запросы на OpenAI-совместимый сервер
по адресу `Llama.BaseUrl` (IP и порт). Сам сервер может быть где угодно — на той же машине,
в локальной сети или за VPN.

```json
{
  "Llama": {
    "BaseUrl": "http://192.168.1.50:9931",
    "ApiKey": ""
  }
}
```

| Сценарий | `BaseUrl` | Что нужно |
|---|---|---|
| Бот и llama.cpp на одной машине | `http://127.0.0.1:9931` | llama слушает `127.0.0.1` |
| Бот отдельно, LLM на другом ПК | `http://192.168.1.50:9931` | llama слушает `0.0.0.0`, порт открыт в firewall |
| LLM за VPN | `http://10.8.0.5:9931` | поднятый VPN-туннель |

Проверка доступа с машины бота:

```bash
curl http://192.168.1.50:9931/v1/models
```

Если сервер требует ключ — задай `Llama.ApiKey` (уйдёт в заголовке `Authorization`).
Список моделей и текущая модель показываются в боте кнопкой «ℹ️ О модели»;
какая модель загружена — решает сам llama.cpp.

## Автозапуск

### Linux (systemd, пользовательский сервис)

```bash
mkdir -p ~/.config/systemd/user
cp scripts/ai-telegram-bot.service ~/.config/systemd/user/ai-telegram-bot.service
# отредактируй пути и пользователя внутри файла
systemctl --user daemon-reload
systemctl --user enable --now ai-telegram-bot
sudo loginctl enable-linger "$USER"     # запуск без входа в систему

systemctl --user status ai-telegram-bot
journalctl --user -u ai-telegram-bot -f
```

### Windows (Планировщик задач)

1. `Win+R` → `taskschd.msc` → «Создать задачу».
2. Триггер: «При входе в систему».
3. Действие: запуск `C:\ai-telegram-bot\ai-telegram-bot.exe`,
   «Рабочая папка» — `C:\ai-telegram-bot`.
4. На вкладке «Условия» сними галочку «Завершить задачу, если компьютер работает от батареи».

Для запуска службой без входа пользователя удобен [NSSM](https://nssm.cc/).

---

## Медиа и ffmpeg

- **Фото и стикеры** → конвертируются в JPEG и отправляются модели как изображение.
- **GIF, видео, видео-стикеры** → извлекается до 4 кадров через `ffmpeg`.
- **Анимированные стикеры `.tgs`** (Lottie) не поддерживаются.
- Если у загруженной модели нет зрения (нет `mmproj`), бот вежливо откажет, а не сломается.

`ffmpeg` нужен только для видео/GIF:

```bash
sudo apt install ffmpeg          # Debian/Ubuntu
sudo pacman -S ffmpeg            # Arch
winget install Gyan.FFmpeg       # Windows
choco install ffmpeg             # Windows (Chocolatey)
```

Если `ffmpeg` не нужен — поставь `"ModelSupport": { "Videos": false }`.

---

## Безопасность и данные

- История чатов хранится в **SQLite** (`data/chats.db`) в зашифрованном виде.
- Ключ **AES-256** лежит в `data/encryption.key`. Без него база нечитаема.
- **Бэкапь `chats.db` и `encryption.key` только вместе.** Потеря ключа = потеря истории.
- `appsettings.local.json` содержит токен — держи его в секрете (`chmod 600` на Linux мастер
  выставляет сам) и **не коммить** (он уже в `.gitignore`).
- Если токен утёк — перевыпусти его у @BotFather (`/revoke`).
- Не выставляй llama.cpp в интернет без авторизации: `Llama.ApiKey` + firewall.

Что бот создаёт сам:

```
ai-telegram-bot/
├── ai-telegram-bot(.exe)
├── appsettings.json          # шаблон (без секретов)
├── appsettings.local.json    # твои токены (не в git)
└── data/
    ├── chats.db              # история (зашифрована)
    └── encryption.key        # ключ AES-256 (chmod 600)
```

---

## Диагностика

| Команда | Что делает |
|---|---|
| `./ai-telegram-bot --version` | версия |
| `./ai-telegram-bot --help` | справка по ключам |
| `./ai-telegram-bot --setup` | мастер настройки |
| `./ai-telegram-bot --test-photo <file_id>` | прогнать фото через модель (проверка зрения) |
| `./ai-telegram-bot --test-video <путь>` | извлечь кадры из локального видеофайла |

Возможные проблемы:

- **`409 Conflict`** — запущено два экземпляра бота с одним токеном. Оставь один.
- **`❌ Токен бота не задан`** — выполни `--setup` или задай `TELEGRAM_BOT_TOKEN`.
- **«Сервер llama.cpp пока не отвечает»** — проверь `BaseUrl`, что `llama-server` запущен
  и слушает нужный адрес/порт.
- **Фото отклоняются** — у модели нет зрения (`mmproj`) или `ModelSupport.Images=false`.
- **Видео не обрабатывается** — не установлен `ffmpeg`.
- **История не читается после переноса** — забыт `encryption.key`.

---

## Сборка из исходников

Нужен [.NET SDK 8+](https://dotnet.microsoft.com/download).

```bash
dotnet build                       # обычная сборка
dotnet run                         # запуск из исходников

# релизные архивы под Linux и Windows (self-contained, один файл)
./scripts/build-release.sh 1.1.0
# → publish/release/ai-telegram-bot-1.1.0-{linux-x64,win-x64}.zip
```

Ручная публикация одного файла:

```bash
dotnet publish -c Debug -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish/linux
```

> Почему `Debug`, а не `Release`? ImageSharp 3.x требует лицензионный ключ для Release-сборок.
> Публикуем Debug с `-p:Optimize=true` — код оптимизирован, а лицензионная проверка не мешает.

---

## Структура проекта

```
├── Program.cs                    # точка входа, конфиг, диагностика
├── Bot/
│   ├── BotMenu.cs                # инлайн-меню и тексты
│   └── UpdateRouter.cs           # команды, кнопки, медиа, чаты
├── Services/
│   ├── ChatStore.cs              # SQLite-хранилище сессий
│   ├── EncryptionService.cs      # AES-256-GCM
│   ├── LlamaClient.cs            # клиент OpenAI-совместимого API
│   └── MediaService.cs           # скачивание и конвертация медиа
├── Settings/
│   ├── AppSettings.cs            # модель конфигурации
│   └── SetupWizard.cs            # мастер --setup
├── appsettings.json              # шаблон конфига (без секретов)
└── scripts/
    ├── ai-telegram-bot.service   # unit для systemd
    └── build-release.sh          # сборка релизов
```

---

## Лицензия

Код проекта — **MIT** (см. [LICENSE](LICENSE)).

Зависимости: [Telegram.Bot](https://github.com/TelegramBots/Telegram.Bot) (MIT),
[Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) (MIT),
[ImageSharp](https://github.com/SixLabors/ImageSharp) 3.x (Six Labors Split License,
бесплатна для open-source). `ffmpeg` — внешняя программа, распространяется отдельно.
