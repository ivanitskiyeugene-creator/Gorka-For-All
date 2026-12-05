# Early Vibes — автоматический экспорт ITR1 и ITR2 из Steam

## Bridge 2.0 — общий поиск и извлечение

Bridge 2.0 расширяет старый список точных `/Game/...` запросов до поиска по смонтированным игровым каталогам и Raw для обычных content-файлов, а не только `.uasset`. Для Steam ITR2 выбираются **все** штатные `global.utoc` и `pakchunk<N>(optional)-Windows.utoc` верхнего уровня, включая optional и `_sN` partitions. Установщик требует базовый `pakchunk0-Windows.utoc` для подтверждения Steam PC-установки, затем регистрирует все подходящие TOC и требует монтирования каждого content chunk; `global.utoc` может быть metadata-only и не появляться в `MountedVfs`, но его global data должна прочитаться. `~mods`, `_P`-патчи/модпаки и loose-файлы по-прежнему исключены. ITR1 и EA остаются отдельными источниками.

Запрос поиска поддерживает имена/части пути, просмотр каталога по `pathPrefix` и страницы до 500 записей. Поиск регистронезависимый, только по путям/именам файлов, без сканирования игровых свойств и без семантического распознавания класса объекта. Пример:

```json
{
  "version": 1,
  "id": "fragment-search-01",
  "game": "itr2",
  "buildId": "26899127",
  "search": { "query": "Fragment Invisible", "limit": 100 }
}
```

В ZIP будет `asset-search.json` с каноническими путями, размером, расширением и признаком `unreal-package`/`content-file`; `totalMatches`, `hasMore` и `nextOffset` позволяют последовательно просмотреть весь результат. Для просмотра папки без ключевых слов можно задать, например, `"search": { "pathPrefix": "/Game/ITR2/Art/Characters/Mimic/Fragment", "offset": 0, "limit": 100 }`.

Из найденного пути ассистент ставит обычный точный запрос в `assets`. Unreal-пакет можно запросить как `raw`, `properties` или `both`; Raw включает сам пакет и имеющиеся `.uexp`/`.ubulk`/`.uptnl` sidecars. `.umap` остаётся только `properties`. Непакетные файлы, например Wwise `.wem`/`.bnk`, `.locres`, `.tfc` и прочие безопасные entries из смонтированного Content, читаются как `raw`; `properties` к ним не применяется. У одного запроса максимум 8 записей и суммарно 64 МиБ. Properties требуют локальный `.usmap` с совпадающим Steam Build ID. Raw извлекает исходные байты; это не конвертер в PNG, WAV или glTF, форматный анализ выполняется отдельно.

**Статус проверки:** Bridge 2.0 прошёл стандартный Windows `dotnet build`, self-test, smoke test на официальном CUE4Parse NuGet-пакете и self-contained `win-x64` publish в GitHub Actions ([успешный run](https://github.com/ivanitskiyeugene-creator/Gorka-For-All/actions/runs/47516669851)). Workflow сохраняет сборку как artifact `export-bridge-win-x64` на 14 дней. NuGet-restore закреплён за `CUE4Parse 1.2.2.202611` и проверяет identity/SHA-512 в `project.assets.json`. Шесть установочных/удаляющих PowerShell-скриптов прошли AST-проверку синтаксиса; скрипты не исполняли. Исходный пакет с установщиком загружен на [Google Drive](https://drive.google.com/file/d/16myjH6xEO_LksbODSVA2GxncLNYVp3fS/view?usp=drivesdk); это source ZIP без prebuilt `publish/`, поэтому для установки из него требуется .NET 10 SDK. Опубликованный `.exe` прошёл self-test, но его не устанавливали на пользовательский ПК и не регистрировали задачу Планировщика. Проверка на upstream fixture не заменяет live Steam-container test: полного набора игровых IoStore-контейнеров в workspace/Drive нет. В локальном архиве есть `pakchunk0-Windows.utoc` и legacy `.pak`, но отсутствуют соответствующий `.ucas` и optional `.ucas`; PAK-индекс не содержит Fragment-пакетов. Поэтому это не подтверждает live Raw или mapping compatibility. Старый `pending-905-mapping-refresh` — одноразовый pin-helper, не Bridge 2.0 и не инструкция к запуску; helper не запускать.

## Отдельный источник ITR2 EA 0.11.0 — весы на подсумке

[Подключение в один запуск](EA-START-HERE.md) для `E:\SteamLibrary\steamapps\common\ITR2 Old`: `Install-ITR2-EA.cmd` v3 принимает штатную пару `IntoTheRadius2-Windows.utoc` / `.ucas`, либо `pakchunk0-Windows` для другой раскладки, без смешивания архивов. Не требует `global.utoc` и не подменяет источник текущим Steam. Читает адрес уже синхронизируемой очереди из локального моста ITR2, добавляет только задачу EA и создаёт `itr2-ea/inbox` и `itr2-ea/outbox`. Точные запросы EA закреплены на `sourceFingerprint`, отдельно от Steam Build ID.

**Оба моста подтверждены на Windows.** Из EA пришли индекс (67 путей), Raw-компоненты и шесть точных жилетов; один промежуточный ответ был `partial` из-за отсутствующего EA пути к `BP_Vest_Base`. Из Steam `26899127` пришли отдельные ответы для подсумка, жилета, держателя и PC-кандидата на экран. [Квитанции и результат сравнения](../EA_POUCH_SCALE.md). Ничего переустанавливать или повторно выгружать не нужно. Эти ответы доказывают чтение и содержимое пакетов, а не работу экрана в игре.

## v3: добавить ITR1 к работающему мосту

**ITR2 переустанавливать не нужно.** `Install-ITR1.cmd` добавляет отдельную задачу `(ITR1)` в том же Windows-аккаунте, читает путь к очереди из существующего `bridge.json` и не меняет его, конфигурацию ITR2, квитанции или старую задачу. Это исходники установщика, не мод и не универсальный доступ к ПК.

1. Распакуй ZIP в локальную папку **вне Drive и Steam**. `Mappings.usmap` для ITR1 2.7 уже рядом с установщиком, повторно скачивать/выбирать его не нужно.
2. Закрой **ITR1**, оставь Google Drive для компьютера включённым и запусти **`Install-ITR1.cmd`**. Путь уже задан: `D:\Steam\steamapps\common\IntoTheRadius\IntoTheRadius\Content\Paks`. Используется тот же .NET 10 SDK, что и у ITR2. Если Windows блокирует скачанный архив, разблокируй только проверенный ZIP в его свойствах и распакуй заново; не меняй системную политику.
3. Дождись `ITR1 Bridge registered; ITR2 was not changed.`. При доступном Drive и закрытой игре первый ответ появится в `EarlyVibes_Queue/itr1/outbox/itr1-sky-index-01.zip`. Ничего из `Paks` отдельно не загружай. В ZIP только `manifest.json` с `game: itr1`, Build ID и хешем, и `sky-index.json` — до 300 путей миров и 300 кандидатов по небу, без содержимого пакетов. После него можно заказывать точные Properties и Raw без FModel.

Установщик проверяет `appmanifest_1012790.acf` рядом с `steamapps/common`, монтирует штатные `pakchunk<N>-WindowsNoEditor.pak` в режиме UE 4.27 и проверяет загрузку локального `.usmap` **до** регистрации задачи. Дополнения `*_P.pak`, `~mods`, loose-файлы и контейнеры ITR2 не открывает. Если для штатного пака нужен Oodle и его нет в подходящей поставке, установщик попросит доверенную локальную DLL из игры/FModel. Не скачивает и не принимает DLL из очереди. Build ID сверяется отдельно от ITR2; после обновления Steam старый `.usmap` нельзя автоматически применить к новому билду. Успешное чтение маппинга ещё не доказывает корректность всех Properties.

Если путь другой или старая конфигурация очереди недоступна, можно передать аргументы вручную:

```powershell
.\Install-ITR1.ps1 -PaksDirectory 'D:\Steam\steamapps\common\IntoTheRadius\IntoTheRadius\Content\Paks' `
  -QueueDirectory 'G:\My Drive\EarlyVibes_Queue'
```

**Задания ITR1:** exact Raw/Properties requests и общий `search` используют тот же протокол Bridge 2.0; для ITR1 обязательно `"game": "itr1"`, а `buildId` при наличии сверяется с ITR1. Поиск идёт по именам/путям в смонтированном Content/Engine/plugin index и не принимает команды или файловые пути Windows. Raw включает package sidecars либо читает допустимый непакетный content-файл целиком; `.umap` — только `properties`. Старый `"catalog": "sky"` сохраняется для совместимости. Старые задания без `game` по-прежнему относятся к ITR2 и используют корневые `inbox/outbox`.

**Откат:** `Remove-ITR1.ps1` останавливает и снимает только задачу ITR1. Игра, очередь и результаты остаются. При ошибке смотри вывод установки или `%LOCALAPPDATA%\EarlyVibes\ExportBridge-ITR1\app\last-error.txt`. Синтаксис скриптов и тесты очереди/изоляции/лимитов проверены офлайн с подставным ридером.

**Текущий результат v3 для неба:** [индекс ITR1](https://drive.google.com/file/d/1nMizffMqjPgp0NfIRyXz7G6DreXUfXT2/view) и все шесть точечных Raw/Properties-квитанций, включая отдельный Castle, получены из штатной Steam-сборки `12525739`, `status: ok`; CRC и SHA-256 совпали, ссылки на размещённые компоненты пяти PC-сцен разрешились. Получена и точечная Raw-квитанция Town `26899127` по прежней ветке ITR2. [Состав квитанций и результаты](../ITR1_SKY_PORT.md#проверенные-входы). Не нужно переустанавливать Bridge или выгружать эти файлы повторно. Bridge **только читает** исходники — не делает пересборку, cook или проверку в игре.

## Историческая установка ITR2 v2 (не Bridge 2.0)

Описание ниже относится к прежнему сборщику/задаче Windows и сохранено как история. Оно не подтверждает, что код Bridge 2.0 из этого checkout уже опубликован или установлен; этот раздел не является просьбой что-либо запускать. Раньше Планировщик вызывал CUE4Parse каждые две минуты в открытой Windows-сессии, а ассистент передавал точные задания через приватный Drive. Удалённого доступа к ПК, runner на GitHub или выполнения команд из Drive нет.

Это установочный комплект **с исходниками**, не готовый EXE и не мод. Установщик сам собирает экспортёр и не регистрирует задачу, пока не пройдут локальные проверки. **Первая сквозная проверка v2 на Windows прошла:** задача зарегистрирована; `ash-source-01.zip` из штатных Steam-контейнеров дошёл в приватный Drive, `status: ok`, Build ID `26774878`.

**v2:** исправлен ранний отказ `oodle-must-be-local`, когда установщик не нашёл DLL автоматически. Теперь отсутствующий путь не блокирует запрос DLL FModel. Для `Microsoft.Bcl.Memory` закреплена исправленная версия `9.0.14` ([GHSA-73j8-2gch-69rq](https://github.com/advisories/GHSA-73j8-2gch-69rq)); высокий или критический результат проверки NuGet останавливает сборку. Если предыдущая установка остановилась на `No task registered`, просто распакуй v2 отдельно и запусти её, ничего удалять не нужно.

## Исторические параметры установки v2 (справочно)

Прежний Windows-комплект требовал Steam PCVR ITR2, Google Drive Desktop, Microsoft .NET 10 SDK x64, локальный `.usmap` и Oodle, затем создавал задачу Планировщика. Это описание старой версии, не шаги для пользователя в рамках Bridge 2.0. Совместимый mapping всё ещё нужен для Properties, но общий поиск и Raw от него не зависят.


В старой версии установщик читал только локальные Steam-метаданные, искал Oodle в игре/FModel и не загружал DLL из очереди. При отсутствии Oodle/подходящего mapping старые проверки могли остановить регистрацию задачи; эти исторические детали не являются инструкцией обновить установленный ПК.

### Архивный helper для `905` — не запускать

В Drive осталась папка [старого одноразового kit](https://drive.google.com/drive/folders/1SqnHLuuq_-ZwM4OeEa2Vf8trE-U1NjRA). Он меняет только `mappingsFile`/`mappingsBuildId`, поэтому не решает запрос на общий Bridge 2.0 и не должен запускаться как замена этой доработке. Его три Properties-only JSON не были помещены в корневой Bridge inbox; старые квитанции не изменились.

## Дальше без ручных экспортов

- `inbox/ash-source-01.json` — первый запрос, уже в подготовленной очереди. Берёт `BP_Environment_Ash` и два кандидата Niagara. Если выбран новый пустой каталог, установка добавит туда этот запрос. Эффекты в игре не меняются.
- `outbox/ash-source-01.zip` — результат после запуска задачи. `manifest.json` содержит Build ID, список файлов, их размеры и SHA-256, статус `ok`, `partial` или `failed` и ошибки по этапам. Несовпавший запрошенный Build ID и неверный запрос получают `*.rejected.json`. `.tmp` — незавершённая запись, не результат.
- Обрабатывается не больше одного запроса за запуск. Задания не редактируют после отправки; для повторного экспорта нужен новый ID. Пустая очередь не монтирует игру. ПК должен быть включён, Windows-сессия открыта и Drive — доступен. Если игра запущена, проверка пропускается до закрытия игры.
- В Bridge 2.0 ITR2-монтирование выбирает все штатные верхнеуровневые IoStore TOC по `global`/`pakchunk<N>(optional)-Windows`; `.ucas`-partitions закрепляются в snapshot; `global.utoc` читается как CUE4Parse global data и не обязан иметь directory index, но все выбранные content chunks должны смонтироваться. Не читает `~mods`, `_P`-патчи/модпаки или loose-файлы. `search` ищет имена по всему доступному Content и поддерживает prefix/постраничный просмотр; `assets` после поиска всё ещё принимает до 8 точных файлов на запрос. `.umap` — только `properties`, package Raw включает sidecars, непакетные content-файлы — только Raw. Суммарный предел — 64 МиБ. Поиск не читает команды, произвольные каталоги ОС, свойства каждого пакета или зависимости рекурсивно. Если меняются Build ID или container metadata, результат не публикуется.

Для поиска используется `search: { query, pathPrefix, offset, limit }`: достаточно `query` или `pathPrefix`; размер страницы по умолчанию 100, максимум 500. Результат `asset-search.json` содержит canonical `path`, размер, расширение и вид `unreal-package`/`content-file`, плюс total/next offset. Затем exact-запрос использует `assets: [{ path, export }]`, где `export` — `raw`, `properties` или `both`; Build ID необязателен, если он задан — он сверяется с источником. `game` выбирает ITR1/EA; отсутствие поля сохраняет legacy ITR2. У Drive-очереди должен быть только доверенный доступ на запись.

**Если нет результата:** проверь доступность папки, состояние задачи `Early Vibes Asset Export Bridge` и локальный `%LOCALAPPDATA%\EarlyVibes\ExportBridge\app\last-error.txt`, если он есть. Сам `Paks` присылать не нужно. **Остановить:** `Remove-Bridge.ps1` или удалить задачу с этим именем в Планировщике. Игра, очередь, результаты и локальные квитанции обработки остаются.

## Проверки

```powershell
dotnet run --project .\ExportBridge.csproj -- --self-test
```

Сначала офлайн-компиляция и `--self-test` прошли с временным CUE4Parse API-stub. Затем локальный Roslyn/WASM toolchain скомпилировал 2 041 C#-файл официального source tag CUE4Parse `1.2.2.202611` (commit `e76778c10ed25860e11ec488750753224d067d87`; 0 ошибок, upstream warnings сохранены); все 31 NuGet-имя/версия совпали с `Directory.Packages.props` тега. Bridge-компиляция против source-built API прошла без API-ошибок (подавлены только dependency-version `CS1701` warnings), `--self-test` прошёл для ITR2, ITR1 и ITR2 EA.

Полная стандартная проверка выполнена на Windows runner: `dotnet restore` получил точный `CUE4Parse 1.2.2.202611` с nuget.org, в `project.assets.json` проверены package identity и SHA-512; `dotnet build -c Release`, Windows `--self-test`, self-contained `dotnet publish -r win-x64` и self-test опубликованного `.exe` завершились успешно ([run 47506389310](https://github.com/ivanitskiyeugene-creator/Gorka-For-All/actions/runs/47506389310)). Fixture smoke test на этом же официальном NuGet-пакете и данных source tag прошёл с production-версией `GAME_IntotheRadius2`: Uncompressed смонтировал 1 content VFS/111 файлов, нашёл `/Game/Fixtures/Properties/DA_AllProperties.uasset`, round-trip-путь разрешился и Raw вернул 1 member (11 682 байта); `global.utoc` остался metadata-only, global maps — 34 639 names и 36 979 script objects. OodlePartitioned смонтировал 1 VFS, проиндексировал 111 файлов и распознал 5 partitions. Oodle payload намеренно не декодировался.

Это подтверждает сборку и fixture-runtime официального пакета, но не чтение живых Steam-контейнеров: полного набора игровых `pakchunk` нет ни в локальном workspace, ни в подключённом Drive. PowerShell-скрипты синтаксически проверены через AST, но установщик и регистрацию задачи на Windows не запускали; EXE не устанавливался пользователю. Опубликованный `win-x64` artifact хранится в Actions run 47516669851 14 дней; Drive ZIP содержит исходники и установщик, без папки `publish`. У первого `ash-source-01.zip` проверены архив, размеры и SHA-256, три файла Raw совпали с архивным PC TOC; три Properties JSON прочитаны, привязка эффекта в BP подтверждена. Это проверка этих трёх пакетов, не всех типов ассетов или версий `.usmap`.
