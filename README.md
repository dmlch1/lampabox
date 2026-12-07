# LampaBox

Единое Windows-приложение «всё-в-одном» для просмотра фильмов с ноутбука или ПК: объединяет интерфейс **Lampa** (`cf.lampa.mx` по умолчанию, с быстрым переключением на `http://bylampa.online` и другие зеркала), фоновый торрент-стриминг **TorrServer MatriX**, парсер раздач (**JacRed `jr.maxvol.pro` / Jackett**) и внешний плеер (**MPV / PotPlayer / MPC-HC / VLC**) в одном окне.

## Возможности

- **1 ярлык — всё запускается само:** при открытии `LampaBox` автоматически поднимает `TorrServer MatriX` в фоне (без окна консоли) и корректно останавливает его при выходе (через Win32 Job Object — без зависших процессов).
- **Без браузерных ошибок Mixed Content и CORS:** встроенный локальный прокси WebView2 (`torrserver.lampabox.local` и `parser.lampabox.local`) прозрачно проксирует запросы к TorrServer и парсеру по HTTPS внутри приложения.
- **Автоустановка в 1 клик:** если `TorrServer-windows-amd64.exe` ещё не скачан, приложение само загрузит последний релиз с `YouROK/TorrServer` на GitHub. Если нет плеера — скачает portable-сборку **mpv.net** в папку приложения или автоматически подхватит установленный `mpv`, `PotPlayer`, `MPC-HC`, `MPC-BE` или `VLC`.
- **Автонастройка Lampa:** автоматически прописывает в `Lampa.Storage` адрес TorrServer и парсера (`https://jr.maxvol.pro` или ваш локальный Jackett).
- **Синхронизация прогресса просмотра:** при использовании `mpv.exe` приложение читает текущую позицию через Named Pipe IPC (`--input-ipc-server`) и передаёт таймкод обратно в Lampa.
- **Бережёт SSD ноутбука:** по умолчанию настраивает кэш TorrServer в оперативной памяти (128 МБ, настраивается).
- **Автообновление:** при каждом запуске проверяет наличие новой версии на GitHub Releases, скачивает обновление в фоне и устанавливает его по кнопке «Обновить и перезапустить» или автоматически при закрытии (к следующему открытию уже будет новая версия).
- **Быстрые клавиши:** `F11` — полноэкранный режим, `Esc` — выход из полноэкранного режима.

## Сборка `.exe` на Windows 10 / 11

Требуется [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
.\scripts\build-windows.ps1
```

Готовый автономный файл появится в `publish\win-x64\LampaBox.exe` (не требует установленного .NET на целевом ноутбуке; нужен только стандартный Microsoft Edge WebView2 Runtime, который уже есть в Windows 10/11).

Также в `.github/workflows/build-windows.yml` настроен GitHub Actions — при пуше на GitHub можно скачать готовый `LampaBox.exe` из вкладки **Actions → Artifacts**.

## Структура проекта

- `src/LampaBox.Core` — управление настройками (`%LocalAppData%\LampaBox\settings.json`), загрузчик релизов GitHub, менеджер процесса `TorrServer`, клиент TorrServer API, поиск/запуск плееров + MPV IPC, генератор JS-моста для Lampa.
- `src/LampaBox.App` — WPF-оболочка на базе `Microsoft.Web.WebView2`, панель состояния, окно настроек, трей и Win32 Job Object.
- `src/LampaBox.Tests` — модульные xUnit-тесты для `LampaBox.Core`.
