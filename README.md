# cad-mcp-open

[![tests](https://github.com/gipro73-web/cad-mcp-open/actions/workflows/tests.yml/badge.svg)](https://github.com/gipro73-web/cad-mcp-open/actions/workflows/tests.yml)

MCP-сервер и надстройка для **Autodesk Revit 2027.4** на C#/.NET 10. ИИ-агент работает с моделью через типизированные
инженерные команды: уровни, оси, фундаменты, арматура, виды, размеры, листы, спецификации. Произвольный код и удаление
элементов через сервер недоступны.

Это чистая выгрузка кода из рабочего проекта, без его истории, отчётов и данных объектов.

**Статус: черновик, не для выпуска документации.** Результат проверяет и принимает инженер.

## Как устроено

```
ИИ-агент → MCP (stdio) → CadMcp.Server → именованный канал → CadMcp.RevitHost внутри Revit → Revit API
```

| Папка | Что внутри |
|---|---|
| `src/CadMcp.Server` | MCP-сервер, есть имитация хоста для работы без Revit |
| `src/CadMcp.Engineering` | Планы армирования фундаментов, ГОСТ 34028, форматы листов |
| `src/CadMcp.Validation`, `src/CadMcp.Validation.Pdf` | Независимые проверки модели, спецификаций и PDF |
| `adapters/revit-host/src/CadMcp.Host.Core` | Протокол, каталог операций, правила записи (без Revit) |
| `adapters/revit-host/src/CadMcp.RevitHost` | Надстройка Revit |
| `adapters/revit-host/src/CadMcp.RevitCollector` | Отдельный сборщик данных модели, только чтение |
| `schemas`, `profiles`, `examples` | Схемы, нейтральный профиль и вымышленный фундамент |
| `docs/revit_host_v0/OPERATION_CATALOG.md` | Список операций |

## Что работает без Revit

Нужен .NET SDK 10.0.204 или новее в ветке 10.0. Проверялось на Windows.

```
dotnet test CadMcp.Server.slnx -c Release
dotnet test adapters/revit-host/CadMcp.Host.Core.slnx -c Release
dotnet run --project src/CadMcp.Server -c Release -- plan pad-footing --input examples/demo_footing_input.json --profile profiles/demo_neutral.json --run-id demo
dotnet run --project src/CadMcp.Server -c Release -- --fake
```

Третья команда строит план армирования вымышленного фундамента: координаты стержней, защитные слои, список вызовов и
перечень того, что инженер ещё не подтвердил. Четвёртая запускает MCP-сервер с имитацией Revit.

## С Revit

Нужны Windows и Revit 2027.4. Сборки Autodesk берутся из установленного Revit и здесь не распространяются.

```
dotnet build adapters/revit-host/CadMcp.RevitHost.slnx -c Release
```

Установка надстройки, подключение MCP-клиента и разрешение на запись описаны в [docs/INSTALL.md](docs/INSTALL.md).

Без разрешения оператора хост только читает. Запись возможна в пределах утверждённой области: документ, операции, срок.

## Ограничения

- Расчёта конструкций здесь нет: армирование приходит готовым на вход.
- `profiles/demo_neutral.json` содержит вымышленные имена. Для настоящей модели впишите имена из своего шаблона.
- Шаблоны и семейства Revit не входят.
- Часть тестов исходного проекта не включена, потому что они опирались на закрытые данные.
- Скрипты автоматической установки, подписи и выдачи разрешений на запись не включены.
- В комментариях встречаются номера внутренних задач и ссылки на документы, которых здесь нет.

## Лицензия

[Apache-2.0](LICENSE). Сторонний код указан в [NOTICE](NOTICE), библиотеки и их лицензии в [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
