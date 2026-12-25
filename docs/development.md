# Разработка и сборка

## Требования

- Unity **2021.3.35f1** и модуль Windows Build Support.
- Действующая лицензия Unity.
- Для проверки библиотеки из редактора — PostgreSQL 17, клиент `psql` и доступ к выделенной базе.
- Для генерации — Ollama и выбранная локальная модель, Python для озвучки, локальный рендерер или Kaggle CLI.

Клонируйте ветку `main` и добавьте папку в Unity Hub. Откройте **Alternative History → Open app scene**, затем нажмите **Play**. Для сборки выберите **Alternative History → Build Windows app**. Результат появится в `Build/AlternativeHistoryCinema`. Сборка также доступна в пакетном режиме:

```powershell
& 'путь-к-Unity.exe' -batchmode -nographics -quit -projectPath (Get-Location).Path -executeMethod AlternativeHistory.StoryBuild.BuildWindows -logFile unity-build.log
```

Чтобы собрать чистый пакет с мастером, запустите после сборки:

```powershell
.\portable\New-WindowsPackage.ps1 -Destination 'C:\Temp\StoryCinema-Windows'
```

Пакет берёт только сборку Unity, скрипты, публичный код подготовки Kaggle и пустую схему PostgreSQL. Папка назначения должна быть новой. Её можно перенести или заархивировать. Во время первого запуска мастер сам скачивает зависимости из источников поставщиков.

## PostgreSQL для редактора

Скрипт `Initialize-PostgreSQL.ps1` создаёт выделенную базу `alternative_history` и отдельную роль `alternative_history_app` в работающем локальном PostgreSQL. Для запуска скрипта нужен административный доступ через настроенный `psql`. Файл доступа приложения хранится в `%LOCALAPPDATA%\AlternativeHistory\pgpass.conf`. При наличии уже настроенной базы задайте переменные подключения.

| Переменная | Назначение |
| --- | --- |
| `ALT_HISTORY_DATA` | Каталог проектов, медиа и старых файлов JSON для одноразового импорта. |
| `ALT_HISTORY_MODELS` | Каталог локальных моделей и рендереров. |
| `ALT_HISTORY_PSQL` | Исполняемый файл psql. |
| `ALT_HISTORY_PGHOST`, `ALT_HISTORY_PGPORT` | Адрес и порт PostgreSQL. |
| `ALT_HISTORY_PGDATABASE`, `ALT_HISTORY_PGUSER` | База и роль приложения. |
| `ALT_HISTORY_PGPASSFILE` | Путь к конфигурации паролей PostgreSQL. |
| `ALT_HISTORY_PORTABLE_PGPORT` | Порт экземпляра PostgreSQL, который запускает переносимый пакет. |
| `ALT_HISTORY_KAGGLE_CLI`, `ALT_HISTORY_KAGGLE_OWNER` | Путь к Kaggle CLI и при необходимости имя аккаунта. |
| `ALT_HISTORY_FFMPEG`, `ALT_HISTORY_TESSERACT` | Путь к FFmpeg и Tesseract. |

## Проверка перед выпуском

1. Запустить сборку с новой базой, создать проект, изменить карточку, открыть предыдущую версию и проверить повторный запуск.
2. Проверить перенос JSON и сохранение кириллицы в PostgreSQL.
3. Открыть фильм, проверить синхронизацию, сохранить MP4 и воспроизвести его отдельно.
4. Проверить сценарии первого запуска с уже установленными и отсутствующими зависимостями. Настройка GPU требует действующего аккаунта Kaggle и выделенной квоты.

Из репозитория исключены каталоги данных, журналы, веса, локальные базы и файлы учётных данных. Проверьте staged diff перед публикацией.
