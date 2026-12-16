# ai-telegram-bot-llamacpp

Telegram-бот для общения с **локальной** нейросетью через [llama.cpp](https://github.com/ggml-org/llama.cpp).
Модель крутится у тебя на машине, бот лишь передаёт запросы по OpenAI-совместимому API.
Доступ можно закрыть белым списком или продавать за Telegram Stars.

<p align="center">
  <b>Whitelist по Telegram ID · модели · системные роли · Telegram Stars · группы · админ-панель · API рекламы · зашифрованная история · фото и видео</b>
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
- 🧠 **Модели** — кнопка «Модели»: список из конфига и/или из `/v1/models`; выбор
  запоминается, переключаться можно без SSH и перезапуска.
- 🎭 **Системные роли** — готовые пресеты и своя роль для каждого пользователя/чата.
- ⭐ **Telegram Stars** — подписка с датой окончания, доступ навсегда или цены на
  отдельные модели; режим и цены задаёт владелец в конфиге.
- 👥 **Группы** — работа по упоминанию, доступ только у своих, случайные реплики.
- 🛠 **Админ-панель** — нагрузка, температура, RAM/диск, аптайм; перезагрузка и
  выключение машины из Telegram.
- 📣 **API рекламы** — локальный HTTP-эндпоинт для рассылки в чаты и группы.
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

Если моделей много и не хочется каждый раз вспоминать флаги, в архиве есть
`scripts/start-models.sh` — простой запуск моделей в фоне:

```bash
./scripts/start-models.sh list        # какие модели найдены
./scripts/start-models.sh start 1     # запустить первую в фоне
./scripts/start-models.sh status      # pid, порт и ответ /v1/models
./scripts/start-models.sh stop        # остановить
./scripts/start-models.sh logs -f     # лог сервера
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
3. переменные окружения — `TELEGRAM_BOT_TOKEN`, `TELEGRAM_WHITELIST`, `LLAMA_BASE_URL`,
   `LLAMA_API_KEY`, `TELEGRAM_ADMIN_IDS`, `ADS_API_KEY`.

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
| `Models` | `Enabled` | `true` | Показывать кнопку «Модели» |
| `Models` | `AutoFromServer` | `true` | Добавлять модели из `/v1/models` |
| `Models` | `List` | `[]` | Свои модели: `Name`, `BaseUrl`, `Model`, `PriceStars` |
| `Welcome` | `Text` | `""` | Текст на `/start` (HTML); пусто = стандартный |
| `Welcome` | `PhotoPath` / `PhotoUrl` | `""` | Картинка к приветствию (файл или ссылка) |
| `Prompts` | `AllowUserChange` | `true` | Разрешить пользователям менять роль |
| `Prompts` | `Presets` | `[]` | Готовые роли: `Name`, `Text` |
| `Admin` | `Ids` | `[]` | Telegram ID админов; пусто = первый из whitelist |
| `Admin` | `AllowReboot` | `false` | Разрешить перезагрузку/выключение |
| `Access` | `Mode` | `free` | `free` / `subscription` / `lifetime` / `both` |
| `Access` | `SubscriptionDays` | `30` | Длина подписки в днях |
| `Access` | `SubscriptionPrice` | `100` | Цена подписки в звёздах |
| `Access` | `LifetimePrice` | `500` | Цена доступа навсегда |
| `Access` | `WhitelistPrice` | `0` | Цена покупного whitelist; 0 = как `LifetimePrice` |
| `Access` | `ShowMenu` | `true` | Показывать пункт «Доступ» и принимать `/buy` |
| `Groups` | `RequireMention` | `true` | Отвечать только на упоминание |
| `Groups` | `RequireAllowedInviter` | `true` | Выходить, если добавил человек без доступа |
| `Groups` | `OnlyAllowedCanAsk` | `true` | Отвечать только тем, у кого есть доступ |
| `RandomChatter` | `Enabled` | `true` | Разрешить случайные реплики в группах |
| `RandomChatter` | `MinMinutes` / `MaxMinutes` | `120` / `480` | Интервал между репликами |
| `RandomChatter` | `MaxPerDay` | `3` | Максимум реплик в день |
| `Ads` | `Enabled` | `false` | Включить HTTP-API рекламы |
| `Ads` | `Host` / `Port` | `127.0.0.1` / `8099` | Адрес API |
| `Ads` | `ApiKey` | `""` | Ключ доступа к API |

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

---

## Модели и роутер llama.cpp

Кнопка **🧠 Модели** (`/models`) показывает список моделей и запоминает выбор
за пользователем, а в группе — за группой. Поддерживаются оба способа.

### 1. Роутер llama.cpp (рекомендуется)

Один процесс, много GGUF, загрузка нужной модели по имени:

```bash
llama serve \
  --models-dir ~/models \                 # каталог с .gguf
  --models-max 1 \                        # держать в памяти одну модель
  --host 0.0.0.0 --port 9931
```

- `GET /v1/models` — все модели из каталога;
- `"model": "<имя>"` в запросе — llama сама подгрузит нужную (с `--models-max 1`
  выгрузит предыдущую);
- `--metrics`, `--props`, `--slots` включают эндпоинты для админ-панели.

Необязательный пресет параметров на каждую модель (`--models-preset presets.ini`):

```ini
[model-name]
ctx-size = 32768
n-gpu-layers = 99
mmproj = /path/to/mmproj.gguf
```

Бот подхватит такие модели сам, если `Models.AutoFromServer = true`.

### 2. Несколько инстансов и список адресов

Каждый llama на своём порту, бот просто переключает `BaseUrl`:

```json
"Models": {
  "Enabled": true,
  "AutoFromServer": false,
  "List": [
    { "Name": "Основная", "BaseUrl": "http://127.0.0.1:9931", "Model": "", "Description": "Qwen4 35B" },
    { "Name": "Быстрая", "BaseUrl": "http://192.168.1.50:9932", "ApiKey": "sk-...", "Model": "qwen3-8b", "PriceStars": 50 },
    { "BaseUrl": "https://api.example.com", "ApiKey": "sk-...", "Model": "gpt-4o-mini" }
  ]
}
```

| Поле | Значение |
|---|---|
| `Name` | подпись на кнопке; можно не писать — возьмётся из `Model` или из адреса |
| `BaseUrl` | хост сервера; пусто = `Llama.BaseUrl` |
| `ApiKey` | API-ключ этого сервера; пусто = `Llama.ApiKey` |
| `Model` | имя модели в API; пусто = модель по умолчанию |
| `Description` | описание (показывается в списке) |
| `PriceStars` | цена доступа к модели в звёздах (0 = бесплатно) |

Так можно держать в одном списке и локальную llama, и машину в сети, и облачный
OpenAI-совместимый сервер — у каждого свой хост и свой ключ. Ключи в лог не пишутся.

Выбор хранится в `profiles.model`, поэтому после перезапуска бота остаётся прежним.
Кнопка «🌐 По умолчанию» сбрасывает выбор.

### 3. `scripts/start-models.sh` — все модели одним сервером

Скрипт сам находит `.gguf` (включая кэши HuggingFace), склеивает шарды,
подключает `mmproj` как зрение, генерирует `~/.llama-models.ini` и поднимает
роутер `--models-preset ... --models-max 1`:

```bash
./scripts/start-models.sh list      # что найдено
./scripts/start-models.sh start     # поднять роутер со всеми моделями
./scripts/start-models.sh status    # pid, порт и список /v1/models
./scripts/start-models.sh preset    # показать сгенерированный INI
./scripts/start-models.sh stop      # остановить
./scripts/start-models.sh logs -f   # лог
```

Модели грузятся по запросу, поэтому оперативная память не съедается сразу.
Порт и контекст задаются переменными `PORT` и `CTX`.

### 4. Список моделей сервера в боте

Модели из `/v1/models` бот опрашивает раз в 5 минут и складывает в отдельный
список. Админ открывает **🛠 Админка → 🧠 Модели сервера** и для каждой модели
задаёт:

- показывать ли её пользователям (✅/⬜);
- цену в звёздах (0 — бесплатно);
- при необходимости удаляет или добавляет вручную.

Ручное добавление: `model` (используется `Llama.BaseUrl`) или `url|model`
(свой сервер). Модели из `Models.List` в конфиге тоже остаются в списке.

---

## Telegram-канал

Бот умеет публиковать посты в канал: тексты от модели и мемы из коллекции.

1. Включи в конфиге `Channel.Enabled` (по умолчанию выключено).
2. Добавь бота в канал **администратором** с правом публикации.
3. Напиши боту в личку `/channel` — там настройки канала.

Управлять каналом может **отдельная роль**, а не весь белый список:
в `/channel → 👥 Редакторы` добавь Telegram ID редакторов. Админ бота может
всегда. Если `Channel.RequireSubscription = true`, редактору ещё нужен
действующий доступ/подписка.

Что настраивается прямо в боте:

- автопост вкл/выкл, интервал (`MinMinutes`–`MaxMinutes`), лимит в день;
- тексты и мемы по отдельности;
- системная роль для постов и тема канала;
- подпись к мемам;
- «📤 Пост сейчас» и «😂 Мем сейчас».

Мемы добавляются фото/GIF/видео с подписью `#мем` (или `#meme`) — файл
сохраняется в `Channel.MemesDir`, подпись после тега становится подписью мема.
Коллекция и удаление — в `/channel → 😂 Мемы`.

---

## Песочница кода (бета)

`Sandbox.Enabled = false` по умолчанию — это осознанно: бот умеет выполнять
команды сборки. Включай, только если понимаешь риск.

Что делает:

1. Принимает ZIP/TAR/7z/RAR документом в личке.
2. Распаковывает **в отдельный каталог** `Sandbox.RootDir` (защита от zip-slip).
3. Определяет тип проекта: .NET, Node.js, Python, Rust, Go, Java/Maven,
   Gradle, CMake, Makefile, Web.
4. Показывает карточку проекта: тип, число файлов, кнопки:
   - **🤖 Создать / изменить** — опиши задачу текстом, модель вернёт JSON
     с новыми файлами, бот применит их внутри песочницы и запустит сборку;
   - **🔨 Собрать** — выполнить обнаруженную команду сборки;
   - **📂 Файлы** — список файлов;
   - **🗑 Удалить** — удалить проект и каталог.

Можно создать проект с нуля кнопкой «➕ Новый проект» — модель сгенерирует файлы
по описанию. Правки применяются только внутри каталога проекта: пути с `..`
и абсолютные пути отклоняются.

Команды выполняются через `bubblewrap` (`bwrap`), если он установлен:
без сети (если `Sandbox.Network = false`), с доступом только к каталогу проекта.
Если `bwrap` нет — команда выполняется обычным процессом с таймаутом
(`Sandbox.TimeoutMinutes`). Поэтому не включай песочницу на сервере,
которому не доверяешь.

```json
"Sandbox": {
  "Enabled": false,
  "RootDir": "sandbox",
  "MaxUploadMB": 20,
  "MaxContextChars": 24000,
  "TimeoutMinutes": 5,
  "BuildAfterEdit": true,
  "Network": false,
  "AllowModelCommands": false
}
```

---

## Системные роли

`Prompts.Presets` — готовые роли, `Prompts.AllowUserChange` — разрешить их менять.
Пользователь открывает **🎭 Роль** (`/role`) и выбирает пресет, пишет свою роль
текстом или сбрасывает к роли по умолчанию (`Bot.SystemPrompt`).

```json
"Prompts": {
  "AllowUserChange": true,
  "Presets": [
    { "Name": "Программист", "Text": "Ты — опытный программист. Давай конкретные решения и код." },
    { "Name": "Кратко", "Text": "Отвечай 1–3 предложениями, без воды." }
  ]
}
```

Роль хранится в `profiles.prompt` (в группе — своя для группы).

---

## Платный доступ (Telegram Stars)

Режим продажи задаёт владелец в конфиге:

| `Access.Mode` | Что продаётся |
|---|---|
| `free` | ничего: только белый список (по умолчанию) |
| `subscription` | подписка на `SubscriptionDays` дней |
| `lifetime` | разовая покупка доступа навсегда |
| `whitelist` | гость покупает звёздами место в белом списке (навсегда) |
| `both` | подписка + навсегда |
| `all` | подписка + навсегда + покупной whitelist |

```json
"Access": {
  "Mode": "all",
  "SubscriptionDays": 30,
  "SubscriptionPrice": 100,
  "LifetimePrice": 500,
  "WhitelistPrice": 800
}
```

- Белый список из конфига и админы получают доступ всегда, без оплаты.
- **Покупной whitelist**: после оплаты ID автоматически записывается в таблицу
  `whitelist` и человек считается своим — меню, группы, доступ навсегда. Звёзды
  за покупку получает владелец бота (Telegram Stars), отдельная настройка не нужна.
- Цены — в звёздах; `0` = бесплатная активация (удобно для теста).
- Подписка хранится датой окончания в БД; продление считается от
  `max(сейчас, дата окончания)`, то есть не сгорает.
- Покупка модели (`PriceStars`) — навсегда и отдельно от доступа к боту.
- Оплата только в личке; в группе бот попросит оформить её в личном чате.
- `/buy` или **🎟 Доступ** — витрина; успешные платежи пишутся в таблицу `payments`.

---

## Группы

Добавь бота в группу — он запомнит её и будет отвечать:

- **«@бот, что такое X»** — отвечает на вопрос (само упоминание из текста вырезается);
- **«@бот» под фото/GIF/стикером/видео** — читает и разбирает вложение;
- **@бот ответом (реплаем) на чужое сообщение** — без текста читает именно это сообщение
  и отвечает на него;
- **просто «@бот» без текста** — показывает меню;
- только когда его упомянули `@username` или ответили на его сообщение (`RequireMention`);
- **меню не показывается тем, кого нет в белом списке/без доступа** — им бот отвечает
  отказом (`OnlyAllowedCanAsk`);
- если добавивший бота человек сам без доступа — бот скажет об этом и выйдет
  (поставь `RequireAllowedInviter = false`, чтобы этого не делать);
- `/start`, `/help`, `/model`, `/models`, `/role`, `/settings` работают и в группе.

```json
"Groups": {
  "Enabled": true,
  "RequireMention": true,
  "RequireAllowedInviter": true,
  "OnlyAllowedCanAsk": true
}
```

**Случайные реплики** включаются в «⚙️ Настройки» группы: бот раз в
`MinMinutes…MaxMinutes` минут пишет короткую реплику по контексту, но не больше
`MaxPerDay` в день.

```json
"RandomChatter": {
  "Enabled": true,
  "MinMinutes": 120,
  "MaxMinutes": 480,
  "MaxPerDay": 3,
  "ContextMessages": 8
}
```

---

## Админ-панель

`Admin.Ids` — Telegram ID администраторов (пусто = первый из `Bot.Whitelist`).
Кнопка **🛠 Админка** (или `/admin`) показывает:

- состояние llama.cpp: адрес, модель, занятые слоты (`--slots`);
- нагрузку, ядра, RAM, диск, температуру (`/sys/class/thermal`), аптайм;
- перезагрузку и выключение машины с подтверждением.

```json
"Admin": {
  "Ids": [ 1719148327 ],
  "AllowReboot": true,
  "RebootCommand": "sudo -n systemctl reboot",
  "ShutdownCommand": "sudo -n systemctl poweroff"
}
```

Управление питанием работает только на Linux и только если `sudo` не спрашивает
пароль. Одна строка в `sudoers` (`sudo visudo -f /etc/sudoers.d/ai-telegram-bot`):

```
hellcake15 ALL=(root) NOPASSWD: /usr/bin/systemctl reboot, /usr/bin/systemctl poweroff
```

Путь к `systemctl` сверь с `command -v systemctl`. `AllowReboot = false`
полностью выключает управление питанием, даже для админа.

Ту же статистику без Telegram можно посмотреть командой `--test-stats`.

---

## API рекламы

Локальный HTTP-эндпоинт для рассылки объявлений в чаты и группы, где бот уже есть.

```json
"Ads": {
  "Enabled": true,
  "Host": "127.0.0.1",
  "Port": 8099,
  "ApiKey": "длинный-случайный-ключ"
}
```

```bash
# в конкретный чат
curl -s http://127.0.0.1:8099/ad \
  -H "X-Api-Key: ключ" -H "Content-Type: application/json" \
  -d '{"text": "Привет из рекламного API", "chat_id": 1719148327}'

# во все известные группы
curl -s http://127.0.0.1:8099/ad \
  -H "X-Api-Key: ключ" -H "Content-Type: application/json" \
  -d '{"text": "Объявление", "groups": true}'

# во все известные чаты, с картинкой
curl -s http://127.0.0.1:8099/ad \
  -H "X-Api-Key: ключ" -H "Content-Type: application/json" \
  -d '{"photo": "https://example.com/banner.jpg", "text": "Акция", "all": true}'
```

Ответ: `{"sent": 3, "failed": 0, "targets": 3}`. `GET /health` → `{"ok":true}`.
API слушает только `127.0.0.1` по умолчанию; наружу не выставляй без ключа и firewall.
С пустым `Ads.ApiKey` (или env `ADS_API_KEY`) API не запускается — это защита.
Рассылка из самой админки (**📣 Рассылка в группы**) делает то же самое без HTTP.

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
| `./ai-telegram-bot --test-stats` | нагрузка, RAM, диск, температура, аптайм, состояние llama.cpp |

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
./scripts/build-release.sh 1.3.0
# → publish/release/ai-telegram-bot-1.3.0-{linux-x64,win-x64}.zip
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
│   └── UpdateRouter.cs           # команды, кнопки, медиа, чаты, группы, оплата, админка
├── Services/
│   ├── ChatStore.cs              # SQLite-хранилище сессий
│   ├── ChatStore.Extras.cs       # профили, покупки, группы, известные чаты, платежи
│   ├── EncryptionService.cs      # AES-256-GCM
│   ├── LlamaClient.cs            # клиент OpenAI-совместимого API (несколько адресов)
│   ├── ModelCatalog.cs           # список моделей: конфиг + /v1/models
│   ├── MediaService.cs           # скачивание и конвертация медиа
│   ├── AdminService.cs           # статистика машины, reboot/shutdown
│   ├── AdsServer.cs              # HTTP-API рассылки
│   └── RandomChatterService.cs   # случайные реплики в группах
├── Settings/
│   ├── AppSettings.cs            # модель конфигурации
│   └── SetupWizard.cs            # мастер --setup
├── appsettings.json              # шаблон конфига (без секретов)
└── scripts/
    ├── ai-telegram-bot.service   # unit для systemd
    ├── start-models.sh           # запуск моделей llama.cpp в фоне
    └── build-release.sh          # сборка релизов
```

---

## Лицензия

Код проекта — **MIT** (см. [LICENSE](LICENSE)).

Зависимости: [Telegram.Bot](https://github.com/TelegramBots/Telegram.Bot) (MIT),
[Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) (MIT),
[ImageSharp](https://github.com/SixLabors/ImageSharp) 3.x (Six Labors Split License,
бесплатна для open-source). `ffmpeg` — внешняя программа, распространяется отдельно.
