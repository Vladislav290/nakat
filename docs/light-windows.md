# Облегчённая Windows · Light Windows

Сценарий [`light.ps1`](/src/Nakat.Core/Deploy/Scripts/light.ps1) выполняется один раз во время установки, до создания пользователя. Журнал остаётся в `C:\Windows\Panther\nakat-light.log`.

*The script runs once during setup, before any user is created. Its log stays in `C:\Windows\Panther\nakat-light.log`.*

| Что / What | Подробности / Details |
| --- | --- |
| Убранные приложения / Removed apps | Clipchamp, News, Weather, Bing Search, Copilot, Get Help, Solitaire, Outlook, Power Automate, To Do, Dev Home, Feedback Hub, Phone Link, Family, Teams |
| Реклама и автоустановка / Ads and silent installs | `ContentDeliveryManager`, `DisableWindowsConsumerFeatures` |
| Телеметрия / Telemetry | `AllowTelemetry = 1`: только обязательные данные / required data only |
| Виджеты, снимки Recall / Widgets, Recall snapshots | `AllowNewsAndInterests = 0`, `DisableAIDataAnalysis = 1` |
| Поиск в «Пуске» / Start search | Без результатов из интернета / no web results |
| Edge | Не запускается заранее и не работает в фоне / no startup boost or background mode |

Список приложений взят из Windows 11 26H2, в других версиях он может отличаться. Защитник, обновления, SmartScreen, Microsoft Store, Фото, Xbox и драйверы не затрагиваются. Убранные приложения можно поставить из Microsoft Store.

*The app list is from Windows 11 26H2 and may differ in other versions. Defender, updates, SmartScreen, the Microsoft Store, Photos, Xbox and drivers are not touched. Removed apps can be reinstalled from the Microsoft Store.*
