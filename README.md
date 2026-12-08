# ai-telegram-bot-llamacpp

Telegram-бот для общения с **локальной** нейросетью через [llama.cpp](https://github.com/ggml-org/llama.cpp).
Без облаков и подписок: модель крутится у тебя на машине, бот лишь передаёт запросы по
OpenAI-совместимому API.

<p align="center">
  <b>Whitelist по Telegram ID · зашифрованная история · несколько чатов · фото и видео · переключение моделей прямо из Telegram</b>
</p>

---

## Возможности

- 🔐 **Доступ только для своих** — белый список Telegram ID, незнакомцам бот не отвечает.
- 💬 **Несколько чатов** — независимые диалоги с автозаголовками, переименованием и удалением.
- 🗄 **Шифрование истории** — сообщения хранятся в SQLite в зашифрованном виде (AES-256-GCM).
- 🖼 **Медиа** — фото и стикеры отправляются модели как картинка; GIF и видео разбираются
  на кадры через `ffmpeg`; поддержка зрения определяется у модели автоматически.
- 🧠 **Выбор модели из Telegram** — кнопка «Модели» перезапускает llama.cpp с выбранной
  моделью (локально или по SSH) и ждёт её загрузки.
- ⚙️ **Гибкая настройка** — JSON-конфиг, отдельный файл с секретами, переменные окружения,
  интерактивный мастер `--setup`.
- 🪶 **Self-contained** — для запуска не нужен .NET: в релизах готовые сборки под Linux и Windows.

---

## Быстрый старт

### 1. Подними llama.cpp

Боту нужен запущенный `llama-server` (он же `llama serve`) с OpenAI-совместимым API.
Минимальный пример:

```bash
llama-server -m /path/to/model.gguf --host 127.0.0.1 --port 9931 -c 8192
```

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

Мастер спросит токен, Telegram ID, адрес llama.cpp и (по желанию) параметры управления
моделями. Ответы сохранятся в `appsettings.local.json` рядом с ботом.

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
| `Server` | `Enabled` | `false` | Включить управление моделями из Telegram |
| `Server` | `Mode` | `local` | `local` — скрипт на этой же машине, `ssh` — на удалённой |
| `Server` | `Host` / `User` / `Port` | — | Параметры SSH (для `Mode=ssh`) |
| `Server` | `KeyPath` | `""` | Приватный SSH-ключ (без пароля) |
| `Server` | `ScriptPath` | `~/start_qwen4.sh` | Скрипт управления моделями |
| `Server` | `RestartTimeoutSeconds` | `300` | Сколько ждать загрузки модели |

Относительные пути (`data/...`) считаются от каталога бота, а не от текущей папки —
бот можно запускать откуда угодно.

---

## Управление моделями из Telegram

Кнопка **«🧠 Модели»** (и команда `/models`) показывает модели, найденные на llama-сервере,
и переключает их одним нажатием. Текущая помечена ✅, наличие зрения — 👁.

Бот работает через скрипт `scripts/start_qwen4.sh`. Установка:

```bash
cp scripts/start_qwen4.sh ~/start_qwen4.sh
chmod +x ~/start_qwen4.sh
```

Скрипт сам находит `*.gguf` в каталогах кэша (по умолчанию `~/.cache/llama.cpp` и `~/models`,
меняется через `CACHE_ROOTS`), подключает `mmproj-*.gguf` как зрение и умеет:

```bash
~/start_qwen4.sh list          # список моделей
~/start_qwen4.sh json          # список для бота
~/start_qwen4.sh status        # запущен ли сервер
~/start_qwen4.sh use 2         # выбрать модель №2 (или часть имени)
~/start_qwen4.sh start-bg      # перезапустить сервер в фоне
~/start_qwen4.sh stop          # остановить
```

Полезные переменные: `LLAMA_BIN` (путь к бинарнику), `CTX`, `PORT`, `HOST`, `EXTRA_ARGS`.

Затем в `appsettings.local.json`:

```json
{
  "Server": {
    "Enabled": true,
    "Mode": "local",
    "ScriptPath": "/home/user/start_qwen4.sh"
  }
}
```

Для `Mode: "ssh"` дополнительно укажи `Host`, `User`, `Port` и `KeyPath` — вход должен
быть по ключу без пароля (бот не умеет вводить пароль).

При переключении сервер llama.cpp перезапускается, поэтому текущий запрос к модели
оборвётся — это нормально. Бот при этом остаётся онлайн.

---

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
| `./ai-telegram-bot --test-models` | список моделей на llama-сервере |
| `./ai-telegram-bot --test-photo <file_id>` | прогнать фото через модель (проверка зрения) |
| `./ai-telegram-bot --test-video <путь>` | извлечь кадры из локального видеофайла |

Частые проблемы:

- **`409 Conflict`** — запущено два экземпляра бота с одним токеном. Оставь один.
- **`❌ Токен бота не задан`** — выполни `--setup` или задай `TELEGRAM_BOT_TOKEN`.
- **«Сервер llama.cpp пока не отвечает»** — проверь `BaseUrl`, что `llama-server` запущен
  и слушает нужный адрес/порт.
- **Фото отклоняются** — у модели нет зрения (`mmproj`) или `ModelSupport.Images=false`.
- **«Управление моделями не настроено»** — `Server.Enabled=false` или неверный `ScriptPath`.
- **Видео не обрабатывается** — не установлен `ffmpeg`.
- **История не читается после переноса** — забыт `encryption.key`.

---

## Сборка из исходников

Нужен [.NET SDK 8+](https://dotnet.microsoft.com/download).

```bash
dotnet build                       # обычная сборка
dotnet run                         # запуск из исходников

# релизные архивы под Linux и Windows (self-contained, один файл)
./scripts/build-release.sh 1.0.0
# → publish/release/ai-telegram-bot-1.0.0-{linux-x64,win-x64}.zip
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
│   └── UpdateRouter.cs           # команды, кнопки, медиа, чаты, модели
├── Services/
│   ├── ChatStore.cs              # SQLite-хранилище сессий
│   ├── EncryptionService.cs      # AES-256-GCM
│   ├── LlamaClient.cs            # клиент OpenAI-совместимого API
│   ├── MediaService.cs           # скачивание и конвертация медиа
│   └── ServerControlService.cs   # управление моделями (local/ssh)
├── Settings/
│   ├── AppSettings.cs            # модель конфигурации
│   └── SetupWizard.cs            # мастер --setup
├── appsettings.json              # шаблон конфига (без секретов)
└── scripts/
    ├── start_qwen4.sh            # менеджер моделей llama.cpp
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
