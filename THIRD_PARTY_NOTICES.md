# Сторонние компоненты

Лицензии взяты из описаний самих пакетов NuGet тех версий, что записаны в `packages.lock.json`, 19.12.2026.

## Код в репозитории

| Компонент | Лицензия | Где |
|---|---|---|
| [BIMwright rvt-mcp](https://github.com/bimwright/rvt-mcp), Copyright 2026 Khoa Le | Apache-2.0 | `adapters/revit-host/third_party/bimwright/` |

## Пакеты, которые попадают в собранный сервер

В репозитории их нет, NuGet скачивает их при сборке.

| Пакет | Версия | Лицензия |
|---|---|---|
| [ModelContextProtocol.Core](https://csharp.sdk.modelcontextprotocol.io/) | 2.4.1 | Apache-2.0 |
| Microsoft.Extensions.AI.Abstractions | 10.11.0 | MIT |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.14 | MIT |
| Microsoft.Extensions.Logging.Abstractions | 10.0.14 | MIT |
| [PdfPig](https://github.com/UglyToad/PdfPig) | 0.1.16 | Apache-2.0 |
| [PDFtoImage](https://github.com/sungaila/PDFtoImage) | 5.4.0 | MIT |
| SkiaSharp и SkiaSharp.NativeAssets (Win32, macOS, Linux.NoDependencies) | 4.150.1 | MIT |
| [bblanchon.PDFium](https://github.com/bblanchon/pdfium-binaries) (Win32, macOS, Linux) | 152.0.7961 | Apache-2.0 |

Внутри SkiaSharp и PDFium есть нативные библиотеки со своими лицензиями. Если распространяете **собранный** сервер,
приложите тексты лицензий этих пакетов и файлы `THIRD-PARTY-NOTICES`, которые лежат в некоторых из них.

## Только для тестов

| Пакет | Версия | Лицензия |
|---|---|---|
| xunit, xunit.assert, xunit.core, xunit.extensibility.* | 2.9.2 | Apache-2.0 |
| xunit.analyzers | 1.16.0 | Apache-2.0 |
| xunit.abstractions | 2.0.3 | Указана ссылкой на лицензию проекта [xunit](https://github.com/xunit/xunit) |
| xunit.runner.visualstudio | 2.8.2 | Apache-2.0 |
| Microsoft.NET.Test.Sdk, Microsoft.TestPlatform.*, Microsoft.CodeCoverage | 17.12.0 | MIT |
| Newtonsoft.Json | 13.0.1 | MIT |

## Чего здесь нет

Сборки Autodesk Revit API берутся из установленного Revit и не распространяются. Autodesk и Revit являются товарными знаками
Autodesk, Inc. Проект с Autodesk не связан.
