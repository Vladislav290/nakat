# Чужие разработки · Third-party components

| | Лицензия / License | Зачем / Purpose |
| --- | --- | --- |
| [wimlib](https://wimlib.net) 1.14.5, `native/libwim-15.dll` | LGPL 2.1 или новее / or later: [`COPYING.txt`](native/COPYING.txt), [`COPYING.LGPL.txt`](native/COPYING.LGPL.txt) | LZX, XPRESS, LZMS; правка / editing `boot.wim` |
| [deGDID](https://github.com/yegors/deGDID), commit `3a5d5a9`, `native/degdid` | MIT: [`LICENSE`](native/degdid/LICENSE) | Удаление GDID / GDID removal |
| [.NET 11](https://github.com/dotnet/runtime) | MIT | Среда выполнения / runtime |

wimlib подключается как отдельная DLL без изменений. Чтобы собрать программу со своей версией, замените `native/libwim-15.dll` и запустите `build.ps1`. Исходный код библиотеки: <https://wimlib.net>.

*wimlib is used unmodified as a separate DLL. To build with your own version, replace `native/libwim-15.dll` and run `build.ps1`. Library source: <https://wimlib.net>.*
