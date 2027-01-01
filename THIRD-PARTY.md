# Чужие разработки · Third-party components

| | Лицензия / License | Зачем / Purpose |
| --- | --- | --- |
| [wimlib](https://wimlib.net) 1.14.5, `native/libwim-15.dll` | LGPL 2.1 или новее / or later: [`COPYING.txt`](native/COPYING.txt), [`COPYING.LGPL.txt`](native/COPYING.LGPL.txt) | LZX, XPRESS, LZMS; правка / editing `boot.wim` |
| [deGDID](https://github.com/yegors/deGDID), commit `3a5d5a9`, `native/degdid` | MIT: [`LICENSE`](native/degdid/LICENSE) | Удаление GDID / GDID removal |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress) 1.0.0 | MIT | Чтение описания плейбуков / reading playbook descriptions |
| [.NET 11](https://github.com/dotnet/runtime) | MIT | Среда выполнения / runtime |

Не входят в «Накат» и скачиваются у авторов, только когда вы этого просите / *not included, downloaded from their authors only when you ask*:

| | Лицензия / License |
| --- | --- |
| [AME Wizard Core](https://github.com/Ameliorated-LLC/trusted-uninstaller-cli) 0.8.4 | MIT |
| [FSOS-X](https://fsosx.com) R13, FrameSync Labs | PolyForm Noncommercial 1.0.0 |

wimlib подключается как отдельная DLL без изменений. Чтобы собрать программу со своей версией, замените `native/libwim-15.dll` и запустите `build.ps1`. Исходный код библиотеки: <https://wimlib.net>.

*wimlib is used unmodified as a separate DLL. To build with your own version, replace `native/libwim-15.dll` and run `build.ps1`. Library source: <https://wimlib.net>.*
