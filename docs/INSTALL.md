# Установка и подключение

Нужны Windows 11, Revit 2027.4, .NET SDK 10.0.204 или новее в ветке 10.0 и MCP-клиент, который запускает серверы через stdio.
Права администратора не нужны. Команды для PowerShell, выполнять из корня репозитория.

**Начинайте на копии модели.** Проект в статусе черновика. Эта открытая сборка компилируется и проходит тесты, но в самом
Revit отдельно не проверялась: там работала сборка из закрытого исходного проекта.

## 1. Проверить без Revit

```powershell
dotnet test CadMcp.Server.slnx -c Release
dotnet test adapters/revit-host/CadMcp.Host.Core.slnx -c Release
```

## 2. Поставить надстройку

Закройте Revit: загруженную надстройку нельзя перезаписать. Если у вас уже стоит другая сборка `CadMcp.RevitHost`,
сначала сохраните её копию: команды ниже заменят файлы.

```powershell
dotnet build adapters/revit-host/src/CadMcp.RevitHost/CadMcp.RevitHost.csproj -c Release
$addins = "$env:APPDATA\Autodesk\Revit\Addins\2027"
New-Item -ItemType Directory -Force "$addins\CadMcp.RevitHost"
Copy-Item adapters/revit-host/src/CadMcp.RevitHost/bin/Release/* "$addins\CadMcp.RevitHost" -Recurse -Force
Copy-Item adapters/revit-host/CadMcp.RevitHost.addin $addins -Force
```

Если Revit стоит не в `C:\Program Files\Autodesk\Revit 2027`, добавьте к сборке `-p:RevitInstallDir="путь"`.

Сборка не подписана, поэтому Revit при запуске спросит, загружать ли её. Выбирайте «Load Once».

Запускайте эти команды в обычном окне PowerShell. Из приложений, упакованных в MSIX, файлы в `%APPDATA%` могут попасть в
личное хранилище приложения, и Revit их не увидит.

Журнал надстройки: `%LOCALAPPDATA%\CadMcp\host\host.log`. После запуска Revit в нём должна появиться строка `started pid=...`.

## 3. Собрать сервер

```powershell
dotnet publish src/CadMcp.Server/CadMcp.Server.csproj -c Release -o "$env:USERPROFILE\CadMcp\server"
```

## 4. Подключить MCP-клиент

Claude Code:

```powershell
claude mcp add --scope user cad-mcp -- "$env:USERPROFILE\CadMcp\server\CadMcp.Server.exe" --toolset production
claude mcp get cad-mcp
```

Другим клиентам нужны те же команда и аргументы в их формате, обычно так:

```json
{
  "mcpServers": {
    "cad-mcp": {
      "command": "C:\\Users\\ИМЯ\\CadMcp\\server\\CadMcp.Server.exe",
      "args": ["--toolset", "production"]
    }
  }
}
```

| Параметр | Когда нужен |
|---|---|
| `--toolset production` | Обычная работа, 77 инструментов. Это значение по умолчанию |
| `--pid НОМЕР` | Запущено несколько Revit с надстройкой, сервер отвечает `TARGET_AMBIGUOUS` |
| `--fake` | Попробовать подключение без Revit, ответы имитируются |

## 5. Проверить

Откройте модель в Revit и попросите агента вызвать `revit_host_status`, затем `revit_list_documents`. Первый ответит
состоянием надстройки, второй перечислит открытые документы. Запись в этот момент запрещена, это нормально.

## 6. Разрешить запись

Без файла разрешений надстройка только читает. Разрешение даёт человек, а не агент: создайте
`%LOCALAPPDATA%\CadMcp\host\policy.json`.

```json
{
  "schema": "cadmcp-host-policy-v1",
  "write_enabled": true,
  "allowed_roots": ["D:\\CadMcpTest"],
  "scopes": [
    {
      "document_path": "D:\\CadMcpTest\\copy.rvt",
      "creation_guid": "GUID из ответа revit_list_documents",
      "operations": ["model.*", "view.*", "annot.*", "sheet.*", "schedule.*"],
      "expires_utc": "2027-01-31T18:00:00Z",
      "approved_by": "Имя инженера"
    }
  ]
}
```

- Путь и `creation_guid` должны совпасть с открытым документом. Модель должна быть сохранена и лежать внутри `allowed_roots`.
- Путь нужен настоящий локальный: ярлыки, подключённые диски и символические ссылки не принимаются.
- `operations`: точное имя или группа со звёздочкой. Имена перечислены в [каталоге операций](revit_host_v0/OPERATION_CATALOG.md).
  Сохранение файла, `doc.save`, в пример намеренно не включено.
- После `expires_utc` запись снова запрещена. Чтобы запретить её сразу, поставьте `"write_enabled": false` или удалите файл.
- Чужие элементы надстройка не меняет. Разрешить это можно полем `task_area` с номерами элементов или категориями.

Файл защищает от ошибок агента, но не от враждебной программы: любая программа под вашей учётной записью может его изменить.
Не давайте агенту править его самому.

## Если не работает

| Ответ | Что проверить |
|---|---|
| `HOST_UNAVAILABLE` | Запущен ли Revit, разрешена ли загрузка надстройки, есть ли `started` в `host.log` |
| `TARGET_AMBIGUOUS` | Открыто несколько Revit: закройте лишний или задайте `--pid` |
| `WRITE_NOT_APPROVED` | Текст ответа называет причину: нет файла, другой путь, истёк срок, операция не разрешена |
| `NOT_OWNED`, `MANUAL_EDIT_DETECTED` | Элемент создан не надстройкой или изменён вручную |

## Удалить

```powershell
claude mcp remove cad-mcp -s user
Remove-Item "$env:APPDATA\Autodesk\Revit\Addins\2027\CadMcp.RevitHost.addin"
Remove-Item -Recurse "$env:APPDATA\Autodesk\Revit\Addins\2027\CadMcp.RevitHost"
```
