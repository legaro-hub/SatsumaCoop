# Сборка из исходников

Этот раздел нужен разработчикам. Для игры скачайте готовую DLL из [Releases](https://github.com/legaro-hub/SatsumaCoop/releases/tag/v0.3.16-b010).

## Зависимости

- Windows PowerShell.
- Установленные My Summer Car и MSCLoader. Сборка читает библиотеки из `mysummercar_Data/Managed`, включая `MSCLoader.dll` и `0Harmony.dll`.
- Современный компилятор Roslyn `csc.exe`; проверялся компилятор из Visual Studio Build Tools.

Библиотеки игры, Unity, MSCLoader и Harmony не включены в репозиторий.

## Команда

Из корня репозитория:

```powershell
.\Build.ps1 -GamePath 'D:\Games\My Summer Car'
```

Если Roslyn находится в другом месте:

```powershell
.\Build.ps1 -GamePath 'D:\Games\My Summer Car' -Compiler 'C:\BuildTools\Roslyn\csc.exe'
```

Можно передать путь к компилятору через `MSC_CSC_PATH`. Параметр `-BuildNumber` меняет номер создаваемой сборки; по умолчанию он равен **10**. Не раздавайте изменённый код под номером уже опубликованной DLL: участникам нужна одна и та же сборка.

Результат: `bin/SatsumaCoop-0.3.16-b010.dll`. Это одна библиотека с CLR2-метаданными. Скрипт проверяет совпадение номера в имени файла и версии мода. Он не запускает игру и не устанавливает DLL в Mods.

Исходники сетевого слоя `src/MSCCoop.Net` компилируются вместе с `src/MSCCoop`. Отдельная сетевая DLL не нужна.

Изменения отправляйте небольшими PR с описанием поведения и фактически выполненных проверок. Сохранения, логи с личными данными и игровые DLL в Git не добавляйте.
